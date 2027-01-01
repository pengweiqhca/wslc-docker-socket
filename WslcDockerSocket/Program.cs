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

var hyperVTcpAddress = socketOptions.DisableHyperVTcp
    ? null
    : IPAddress.Parse(socketOptions.HyperVTcpAddress!);

// Containers need a listener they can actually reach to get Docker-socket-mount requests translated into a
// DOCKER_HOST TCP endpoint (see DockerSocketMount). Loopback and the docker-bridge gateway are both internal
// to the WSLC VM/container and never reach Windows, so only the Hyper-V virtual switch address works here.
builder.Services.AddSingleton(hyperVTcpAddress is null
    ? DockerSocketMountAdvertisement.None
    : new DockerSocketMountAdvertisement(new Uri($"tcp://{hyperVTcpAddress}:{socketOptions.TcpPort}")));

builder.Services.AddSingleton<IConfigureOptions<KestrelServerOptions>>(provider =>
    new ConfigureNamedOptions<KestrelServerOptions, DockerExecHijackConnectionHandler>(null,
        provider.GetRequiredService<DockerExecHijackConnectionHandler>(),
        (options, execHijackHandler) =>
        {
            void Configure(ListenOptions listener) =>
                listener.Use(next => connection => execHijackHandler.HandleAsync(connection, next));

            if (socketOptions.EnableTcp) options.ListenLocalhost(socketOptions.TcpPort, Configure);
            if (hyperVTcpAddress is not null) options.Listen(new IPEndPoint(hyperVTcpAddress, socketOptions.TcpPort), Configure);
            if (!socketOptions.DisableNamedPipe) options.ListenNamedPipe(socketOptions.NamedPipe, Configure);
        }));

builder.Services.PostConfigure<NamedPipeTransportOptions>(options =>
{
    if (socketOptions.DisableNamedPipe || !OperatingSystem.IsWindows()) return;

    options.CurrentUserOnly = false;

    var security = new PipeSecurity();

    security.AddAccessRule(new PipeAccessRule(
        new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null),
        PipeAccessRights.ReadWrite | PipeAccessRights.CreateNewInstance,
        AccessControlType.Allow));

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
builder.Services.AddSingleton<DockerExecHijackConnectionHandler>();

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
