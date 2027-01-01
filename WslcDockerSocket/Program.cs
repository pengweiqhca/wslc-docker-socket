using System.IO.Pipes;
using System.Net;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.Server.Kestrel.Transport.NamedPipes;
using Microsoft.Extensions.Options;
#if DEBUG
using Microsoft.OpenApi;
#endif
using WslcDockerSocket.Api;
using WslcDockerSocket.Engine;
using WslcDockerSocket.Hosting;

// Checked and acted on before WebApplication.CreateBuilder so the console window never becomes visible at
// all in tray-icon mode, rather than flashing on screen and then disappearing.
var trayIconMode = ConsoleTrayIcon.IsRequested(args);
if (trayIconMode) ConsoleTrayIcon.HideConsoleWindow();

var builder = WebApplication.CreateBuilder(args);

builder.Configuration.AddJsonFile("appsettings.user.json", optional: true, reloadOnChange: true);

var socketOptions = DockerSocketOptions.From(builder.Configuration);

// A request to mount the Docker socket is turned into this endpoint, see DockerSocketMount.
builder.Services.AddSingleton(socketOptions.DisableContainerAccess
    ? DockerSocketMountAdvertisement.None
    : new DockerSocketMountAdvertisement(new Uri($"tcp://{socketOptions.ContainerHost}:{socketOptions.TcpPort}")));

builder.Services.AddSingleton<IConfigureOptions<KestrelServerOptions>>(provider =>
    new ConfigureNamedOptions<KestrelServerOptions, DockerHijackConnectionHandler>(null,
        provider.GetRequiredService<DockerHijackConnectionHandler>(),
        (options, hijackHandler) =>
        {
            void Configure(ListenOptions listener) =>
                listener.Use(next => connection => hijackHandler.HandleAsync(connection, next));

            var logger = provider.GetRequiredService<ILoggerFactory>().CreateLogger("DockerSocket");
            // One loopback listener serves both this machine and, through it, containers. WSLC carries their
            // connections out in a process of this user, so they pass the same check.
            if (socketOptions.EnableTcp || !socketOptions.DisableContainerAccess)
            {
                options.Listen(IPAddress.Loopback, socketOptions.TcpPort, listener =>
                {
                    if (!socketOptions.AllowLocalUsers)
                    {
                        listener.Use(next => connection =>
                        {
                            if (connection is { RemoteEndPoint: IPEndPoint peer, LocalEndPoint: IPEndPoint local }
                                && LoopbackPeer.IsCurrentUser(peer, local))
                            {
                                return next(connection);
                            }

                            logger.LogForeignConnection(connection.RemoteEndPoint);
                            connection.Abort();
                            return Task.CompletedTask;
                        });
                    }

                    Configure(listener);
                });
            }

            if (!socketOptions.DisableNamedPipe) options.ListenNamedPipe(socketOptions.NamedPipe, Configure);
        }));

builder.Services.PostConfigure<NamedPipeTransportOptions>(options =>
{
    if (socketOptions.DisableNamedPipe || !OperatingSystem.IsWindows()) return;

    // CurrentUserOnly would also require the same elevation level, which locks an elevated adapter's own user out of it.
    options.CurrentUserOnly = false;

    var security = new PipeSecurity();
    using var identity = WindowsIdentity.GetCurrent();
    security.AddAccessRule(new PipeAccessRule(identity.User!, PipeAccessRights.FullControl, AccessControlType.Allow));
    if (socketOptions.AllowLocalUsers)
    {
        // Clients open the pipe for generic write, which includes the right to create an instance.
        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null),
            PipeAccessRights.ReadWrite | PipeAccessRights.CreateNewInstance,
            AccessControlType.Allow));
    }

    options.PipeSecurity = security;

    // Over a named pipe Docker's clients signal the end of their input with an empty message, which only a
    // message-mode pipe carries; dockerd's own pipe is one. Without it `docker exec -i` never sees its input end.
    options.CreateNamedPipeServerStream = context => NamedPipeServerStreamAcl.Create(
        context.NamedPipeEndPoint.PipeName, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances,
        PipeTransmissionMode.Message, context.PipeOptions, inBufferSize: 0, outBufferSize: 0, context.PipeSecurity);
});

builder.Services.ConfigureHttpJsonOptions(options =>
{
    options.SerializerOptions.PropertyNamingPolicy = null;
    options.SerializerOptions.PropertyNameCaseInsensitive = true;
});
builder.Services.AddSingleton(provider => new WslcDockerEngine(new WslcCommandRunner(socketOptions.Session),
    new WslRuntimeDiagnosticsProvider(), provider.GetRequiredService<DockerSocketMountAdvertisement>()));
builder.Services.AddSingleton<DockerHijackConnectionHandler>();
builder.Services.AddHostedService<ContainerNameRecovery>();

#if DEBUG
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(options =>
    options.SwaggerDoc("v1", new OpenApiInfo
    {
        Title = "WSLC Docker Socket API",
        Version = "v1",
        Description = "Docker Remote API compatibility surface backed by Microsoft WSL Containers.",
    }));
#endif

var app = builder.Build();

app.Lifetime.ApplicationStopping.Register(app.Services.GetRequiredService<WslcDockerEngine>().Dispose);

// Console behavior is otherwise unchanged; pass --type=trayIcon to run headless behind a tray icon instead.
var trayIcon = trayIconMode ? ConsoleTrayIcon.Start(app.Lifetime) : null;
if (trayIcon is not null) app.Lifetime.ApplicationStopping.Register(trayIcon.Dispose);

// The version prefix must move into PathBase before routing, so UseRouting is placed explicitly:
// WebApplication would otherwise match endpoints ahead of all application middleware.
app.UseDockerApiVersionPathBase();
app.UseDockerApiExceptionHandler();
// Named pipe connections have no address; the pipe's access list covers them.
app.Use((context, next) => context.Connection.RemoteIpAddress is null
                           || DockerClientRequest.IsExpected(context.Request, socketOptions.ContainerHost)
    ? next(context)
    : DockerResults.WriteErrorAsync(context, StatusCodes.Status403Forbidden,
        "Requests from web pages are not accepted by the WSLC Docker socket.", context.RequestAborted));
app.UseRouting();
#if DEBUG
app.UseSwagger();
app.UseSwaggerUI(options =>
{
    options.DocumentTitle = "WSLC Docker Socket API";
    options.SwaggerEndpoint("/swagger/v1/swagger.json", "WSLC Docker Socket API v1");
});
#endif
app.MapDockerApi();
app.Run();

public partial class Program;

internal static partial class ProgramLog
{
    [LoggerMessage(LogLevel.Warning, "Refused a connection from {Peer}, which is not a process of the current user.")]
    public static partial void LogForeignConnection(this ILogger logger, EndPoint? peer);
}
