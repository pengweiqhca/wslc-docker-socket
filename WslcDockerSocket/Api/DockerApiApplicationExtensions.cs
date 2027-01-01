namespace WslcDockerSocket.Api;

using System.Text.Json;
using Contracts;
using Engine;
using Microsoft.AspNetCore.Http.Features;

internal static partial class DockerApiApplicationExtensions
{
    private const string ImageHistoryUnsupported =
        "Image history is not supported by the WSLC Docker socket because WSLC reports no per-layer build history.";

    public static IApplicationBuilder UseDockerApiExceptionHandler(this IApplicationBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        return app.Use(async (context, next) =>
        {
            try
            {
                await next(context).ConfigureAwait(false);
#if DEBUG
                if (context.Response.StatusCode >= 400)
                    context.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("DockerApi")
                        .LogDockerApiRequestStatusCode(context.Request.Method, context.Request.FullPath(),
                            context.Response.StatusCode);
#endif
            }
            catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
            {
            }
            catch (Exception exception)
            {
                if (exception is not DockerApiException)
                    context.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("DockerApi")
                        .LogDockerApiRequestFailed(context.Request.Method, context.Request.FullPath(), exception);
                await DockerResults.WriteErrorAsync(context,
                    exception is DockerApiException dae ? dae.StatusCode : StatusCodes.Status500InternalServerError,
                    exception.Message, context.RequestAborted).ConfigureAwait(false);
            }
        });
    }

    /// <summary>
    /// Moves Docker's optional <c>/v{major}.{minor}</c> API prefix into <see cref="HttpRequest.PathBase"/> so each
    /// endpoint is registered once. Must run before routing, otherwise matching sees the versioned path.
    /// </summary>
    public static IApplicationBuilder UseDockerApiVersionPathBase(this IApplicationBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        return app.Use(async (context, next) =>
        {
            if (TryGetVersionPrefix(context.Request.Path, out var prefix)
                && context.Request.Path.StartsWithSegments(prefix, out var remaining))
            {
                context.Request.PathBase = context.Request.PathBase.Add(prefix);
                context.Request.Path = remaining.HasValue ? remaining : "/";
            }

            await next(context).ConfigureAwait(false);
        });
    }

    private static bool TryGetVersionPrefix(PathString path, out PathString prefix)
    {
        prefix = default;
        var value = path.Value;
        if (string.IsNullOrEmpty(value) || value[0] != '/') return false;
        var end = value.IndexOf('/', 1);
        if (!IsDockerApiVersion(end < 0 ? value.AsSpan(1) : value.AsSpan(1, end - 1))) return false;
        prefix = new PathString(end < 0 ? value : value[..end]);
        return true;
    }

    /// <summary>Matches Docker's version segment shape that per-route regex constraints previously enforced.</summary>
    private static bool IsDockerApiVersion(ReadOnlySpan<char> segment)
    {
        if (segment.Length < 4 || (segment[0] != 'v' && segment[0] != 'V')) return false;
        var version = segment[1..];
        var separator = version.IndexOf('.');
        return separator > 0 && separator < version.Length - 1
            && IsAsciiDigits(version[..separator]) && IsAsciiDigits(version[(separator + 1)..]);
    }

    private static bool IsAsciiDigits(ReadOnlySpan<char> value)
    {
        foreach (var character in value)
        {
            if (!char.IsAsciiDigit(character)) return false;
        }

        return true;
    }

    public static void MapDockerApi(this WebApplication app)
    {
        ArgumentNullException.ThrowIfNull(app);
        app.MapGet("/", () => Results.Text("wslc-docker-socket", "text/plain"));
        app.MapGet("/_ping", () => Results.Text("OK", "text/plain"));
        app.MapMethods("/_ping", ["HEAD"], () => Results.Ok());
        app.MapGet("/version", () => Results.Json(WslcDockerEngine.GetVersion()));
        app.MapGet("/info",
            async (WslcDockerEngine engine, CancellationToken ct) =>
                Results.Json(await engine.GetInfoAsync(ct).ConfigureAwait(false)));

        app.MapGet("/images/json",
            async (HttpContext context, WslcDockerEngine engine, CancellationToken ct) =>
                Results.Json(await engine.ListImagesAsync(context.Request.Query, ct).ConfigureAwait(false)));
        // Repository names may contain slashes, so image subresources are matched on the catch-all segment.
        app.MapGet("/images/{**image}",
            async (string image, HttpContext context, WslcDockerEngine engine, CancellationToken ct) =>
                image.EndsWith("/json", StringComparison.Ordinal)
                    ? Results.Json(await engine.InspectImageAsync(image[..^"/json".Length], ct).ConfigureAwait(false))
                    : image.EndsWith("/history", StringComparison.Ordinal)
                        ? DockerResults.Error(StatusCodes.Status501NotImplemented, ImageHistoryUnsupported)
                        : DockerResults.NotImplemented(context));
        app.MapPost("/images/create", PullImageAsync);

        app.MapPost("/containers/create", async (HttpContext context, DockerCreateContainerRequest request,
            WslcDockerEngine engine, CancellationToken ct) => Results.Json(new
        {
            Id = await engine.CreateContainerAsync(context.Request.Query["name"].ToString(), request, ct)
                .ConfigureAwait(false),
            Warnings = Array.Empty<string>()
        }, statusCode: StatusCodes.Status201Created));

        app.MapPost("/containers/{id}/start",
            async (string id, WslcDockerEngine engine, CancellationToken ct) => Results.StatusCode(
                await engine.StartContainerAsync(id, ct).ConfigureAwait(false)
                    ? StatusCodes.Status204NoContent
                    : StatusCodes.Status304NotModified));
        app.MapPost("/containers/{id}/stop",
            async (string id, WslcDockerEngine engine, CancellationToken ct) => Results.StatusCode(
                await engine.StopContainerAsync(id, ct).ConfigureAwait(false)
                    ? StatusCodes.Status204NoContent
                    : StatusCodes.Status304NotModified));
        app.MapPost("/containers/{id}/restart",
            async (string id, HttpContext context, WslcDockerEngine engine, CancellationToken ct) =>
            {
                await engine.RestartContainerAsync(id, DockerQuery.ReadInt32(context.Request.Query, "t"), ct)
                    .ConfigureAwait(false);
                return Results.StatusCode(StatusCodes.Status204NoContent);
            });
        app.MapPost("/containers/{id}/wait",
            async (string id, HttpContext context, WslcDockerEngine engine, CancellationToken ct) =>
                await engine.WaitForContainerAsync(id, context.Request.Query["condition"].ToString(), context.Response, ct)
                    .ConfigureAwait(false));
        app.MapPost("/containers/{id}/rename",
            async (string id, HttpContext context, WslcDockerEngine engine, CancellationToken ct) =>
            {
                await engine.RenameContainerAsync(id, context.Request.Query["name"].ToString(), ct).ConfigureAwait(false);
                return Results.StatusCode(StatusCodes.Status204NoContent);
            });
        app.MapPost("/containers/{id}/kill",
            async (string id, HttpContext context, WslcDockerEngine engine, CancellationToken ct) =>
            {
                await engine.KillContainerAsync(id, context.Request.Query["signal"].ToString(), ct).ConfigureAwait(false);
                return Results.StatusCode(StatusCodes.Status204NoContent);
            });
        app.MapGet("/containers/json",
            async (HttpContext context, WslcDockerEngine engine, CancellationToken ct) =>
                Results.Json(await engine.ListContainersAsync(context.Request.Query, ct).ConfigureAwait(false)));
        app.MapGet("/containers/{id}/json", async (string id, WslcDockerEngine engine, CancellationToken ct) =>
            Results.Json(await engine.InspectContainerAsync(id, ct).ConfigureAwait(false)));
        app.MapGet("/containers/{id}/logs", WriteLogsAsync);
        app.MapPut("/containers/{id}/archive", CopyArchiveAsync);
        app.MapMethods("/containers/{id}/archive", ["HEAD"], StatArchiveAsync);
        app.MapGet("/containers/{id}/archive", DownloadArchiveAsync);
        // An attach that upgrades the connection never gets here; DockerHijackConnectionHandler takes it over.
        app.MapPost("/containers/{id}/attach", () => DockerResults.Error(StatusCodes.Status501NotImplemented,
            "Attach without a connection upgrade is not supported by the WSLC Docker socket."));
        app.MapPost("/containers/{id}/resize",
            async (string id, HttpContext context, WslcDockerEngine engine, CancellationToken ct) =>
            {
                await engine.ResizeContainerAsync(id, DockerQuery.ReadInt32(context.Request.Query, "h") ?? 0,
                    DockerQuery.ReadInt32(context.Request.Query, "w") ?? 0, ct).ConfigureAwait(false);
                return Results.StatusCode(StatusCodes.Status200OK);
            });
        app.MapPost("/exec/{id}/resize",
            async (string id, HttpContext context, WslcDockerEngine engine, CancellationToken ct) =>
            {
                await engine.ResizeExecAsync(id, DockerQuery.ReadInt32(context.Request.Query, "h") ?? 0,
                    DockerQuery.ReadInt32(context.Request.Query, "w") ?? 0, ct).ConfigureAwait(false);
                return Results.StatusCode(StatusCodes.Status200OK);
            });

        app.MapPost("/containers/{id}/exec",
            async (string id, DockerExecCreateRequest request, WslcDockerEngine engine, CancellationToken ct) =>
                Results.Json(new { Id = await engine.CreateExecAsync(id, request, ct).ConfigureAwait(false) },
                    statusCode: StatusCodes.Status201Created));
        app.MapPost("/exec/{id}/start", StartExecAsync);
        app.MapGet("/exec/{id}/json", async (string id, WslcDockerEngine engine, CancellationToken ct) =>
            Results.Json(await engine.InspectExecAsync(id, ct).ConfigureAwait(false)));

        app.MapDelete("/containers/{id}",
            async (string id, HttpContext context, WslcDockerEngine engine, CancellationToken ct) =>
            {
                await engine
                    .DeleteContainerAsync(id, DockerQuery.ReadBoolean(context.Request.Query, "force", false),
                        DockerQuery.ReadBoolean(context.Request.Query, "v", false), ct)
                    .ConfigureAwait(false);
                return Results.StatusCode(StatusCodes.Status204NoContent);
            });

        app.MapGet("/events", WriteEventsAsync);

        app.MapGet("/volumes",
            async (HttpContext context, WslcDockerEngine engine, CancellationToken ct) =>
                Results.Json(await engine.ListVolumesAsync(context.Request.Query, ct).ConfigureAwait(false)));
        app.MapGet("/volumes/{name}",
            async (string name, WslcDockerEngine engine, CancellationToken ct) =>
                Results.Json(await engine.InspectVolumeAsync(name, ct).ConfigureAwait(false)));
        app.MapGet("/networks",
            async (HttpContext context, WslcDockerEngine engine, CancellationToken ct) =>
                Results.Json(await engine.ListNetworksAsync(context.Request.Query, ct).ConfigureAwait(false)));
        app.MapGet("/networks/{id}",
            async (string id, WslcDockerEngine engine, CancellationToken ct) =>
                Results.Json(await engine.InspectNetworkAsync(id, ct).ConfigureAwait(false)));
        app.MapPost("/networks/create",
            async (DockerCreateNetworkRequest request, WslcDockerEngine engine, CancellationToken ct) =>
            {
                var (id, warning) = await engine.CreateNetworkAsync(request, ct).ConfigureAwait(false);
                return Results.Json(new { Id = id, Warning = warning }, statusCode: StatusCodes.Status201Created);
            });
        app.MapPost("/networks/{id}/connect",
            async (string id, DockerNetworkConnectRequest request, WslcDockerEngine engine, CancellationToken ct) =>
            {
                await engine.ConnectNetworkAsync(id, request, ct).ConfigureAwait(false);
                return Results.StatusCode(StatusCodes.Status200OK);
            });
        app.MapPost("/networks/{id}/disconnect",
            async (string id, DockerNetworkDisconnectRequest request, WslcDockerEngine engine, CancellationToken ct) =>
            {
                await engine.DisconnectNetworkAsync(id, request, ct).ConfigureAwait(false);
                return Results.StatusCode(StatusCodes.Status200OK);
            });
        app.MapDelete("/networks/{id}", async (string id, WslcDockerEngine engine, CancellationToken ct) =>
        {
            await engine.DeleteNetworkAsync(id, ct).ConfigureAwait(false);
            return Results.StatusCode(StatusCodes.Status204NoContent);
        });
        app.MapDelete("/volumes/{name}", async (string name, WslcDockerEngine engine, CancellationToken ct) =>
        {
            await engine.DeleteVolumeAsync(name, ct).ConfigureAwait(false);
            return Results.StatusCode(StatusCodes.Status204NoContent);
        });
        app.MapDelete("/images/{**image}", async (string image, HttpContext context, WslcDockerEngine engine,
            CancellationToken ct) => Results.Json(await engine.DeleteImageAsync(image,
            DockerQuery.ReadBoolean(context.Request.Query, "force", false),
            DockerQuery.ReadBoolean(context.Request.Query, "noprune", false), ct).ConfigureAwait(false)));

        app.MapGet("/{**path}", DockerResults.NotImplemented);
        app.MapPost("/{**path}", DockerResults.NotImplemented);
        app.MapDelete("/{**path}", DockerResults.NotImplemented);
        app.MapPut("/{**path}", DockerResults.NotImplemented);
        app.MapMethods("/{**path}", ["PATCH"], DockerResults.NotImplemented);
    }

    private static async Task CopyArchiveAsync(string id, HttpContext context, WslcDockerEngine engine,
        CancellationToken ct)
    {
        // The archive is streamed through, so Kestrel's default cap on request bodies would only limit file sizes.
        if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
        {
            limit.MaxRequestBodySize = null;
        }

        var query = context.Request.Query;
        await engine.CopyArchiveToContainerAsync(id, query["path"].ToString(),
                DockerQuery.ReadBoolean(query, "noOverwriteDirNonDir", false),
                DockerQuery.ReadBoolean(query, "copyUIDGID", false), context.Request.Body, ct)
            .ConfigureAwait(false);
        context.Response.StatusCode = StatusCodes.Status200OK;
    }

    private static async Task StatArchiveAsync(string id, HttpContext context, WslcDockerEngine engine,
        CancellationToken ct)
    {
        context.Response.Headers[WslcEngineClient.PathStatHeader] = await engine
            .StatArchiveAsync(id, context.Request.Query["path"].ToString(), ct)
            .ConfigureAwait(false);
        context.Response.StatusCode = StatusCodes.Status200OK;
    }

    private static async Task DownloadArchiveAsync(string id, HttpContext context, WslcDockerEngine engine,
        CancellationToken ct)
    {
        using var archive = await engine.DownloadArchiveAsync(id, context.Request.Query["path"].ToString(), ct)
            .ConfigureAwait(false);
        context.Response.StatusCode = StatusCodes.Status200OK;
        context.Response.ContentType = "application/x-tar";
        if (archive.Headers.TryGetValues(WslcEngineClient.PathStatHeader, out var stat))
        {
            context.Response.Headers[WslcEngineClient.PathStatHeader] = stat.ToArray();
        }

        var content = await archive.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        await content.CopyToAsync(context.Response.Body, ct).ConfigureAwait(false);
    }

    private static async Task PullImageAsync(HttpContext context, WslcDockerEngine engine, CancellationToken ct)
    {
        var image = DockerImageReference.FromPullQuery(context.Request.Query);
        // Fields only: nothing is sent until the first progress message, so a pull that fails before then, such as
        // one for a missing image, still gets an error status.
        context.Response.StatusCode = StatusCodes.Status200OK;
        context.Response.ContentType = "application/json";
        try
        {
            await engine.PullImageAsync(image, context.Request.Headers["X-Registry-Auth"].ToString(),
                    (progress, cancellationToken) => WriteJsonLineAsync(context.Response, progress, cancellationToken), ct)
                .ConfigureAwait(false);
        }
        catch (DockerApiException exception) when (context.Response.HasStarted)
        {
            // The status has already been sent, so Docker reports a late failure inside the stream.
            await WriteJsonLineAsync(context.Response,
                new { errorDetail = new { message = exception.Message }, error = exception.Message }, ct)
                .ConfigureAwait(false);
        }
    }

    private static async ValueTask WriteJsonLineAsync<T>(HttpResponse response, T message, CancellationToken ct)
    {
        await JsonSerializer.SerializeAsync(response.Body, message, DockerJson.Options, ct).ConfigureAwait(false);
        await response.WriteAsync("\n", ct).ConfigureAwait(false);
        await response.Body.FlushAsync(ct).ConfigureAwait(false);
    }

    private static async Task WriteLogsAsync(string id, HttpContext context, WslcDockerEngine engine,
        CancellationToken ct)
    {
        using var logs = await engine.GetLogsAsync(id, context.Request.Query, ct).ConfigureAwait(false);
        await RelayAsync(context.Response, logs, ct).ConfigureAwait(false);
    }

    /// <summary>Passes an engine response on as it arrives.</summary>
    private static async Task RelayAsync(HttpResponse response, HttpResponseMessage source, CancellationToken ct)
    {
        response.StatusCode = (int)source.StatusCode;
        response.ContentType = source.Content.Headers.ContentType?.ToString();
        // A followed log can stay silent for a long time, and clients wait for the headers before anything else.
        await response.Body.FlushAsync(ct).ConfigureAwait(false);
        var content = await source.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        await content.CopyToAsync(response.Body, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Serves a start that did not ask to upgrade the connection, such as a detached one. The upgraded ones never get
    /// here; <c>DockerHijackConnectionHandler</c> takes them over.
    /// </summary>
    private static async Task StartExecAsync(string id, DockerExecStartRequest request, HttpContext context,
        WslcDockerEngine engine, CancellationToken ct)
    {
        using var response = await engine.StartExecAsync(id, request, ct).ConfigureAwait(false);
        await RelayAsync(context.Response, response, ct).ConfigureAwait(false);
    }

    /// <summary>Writes events as plain JSON lines, each flushed as it happens.</summary>
    private static async Task WriteEventsAsync(HttpContext context, WslcDockerEngine engine, CancellationToken ct)
    {
        // Status code and content type are only set as fields here, matching WriteLogsAsync; nothing is sent to
        // the client until the first event's flush below, so an unsupported filter still surfaces as a normal 501
        // through the exception middleware instead of a response that already claims 200.
        context.Response.StatusCode = StatusCodes.Status200OK;
        context.Response.ContentType = "application/json";
        await engine.StreamEventsAsync(context.Request.Query, async (dockerEvent, cancellationToken) =>
        {
            await context.Response.WriteAsync(dockerEvent, cancellationToken).ConfigureAwait(false);
            await context.Response.WriteAsync("\n", cancellationToken).ConfigureAwait(false);
            await context.Response.Body.FlushAsync(cancellationToken).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }

    [LoggerMessage(LogLevel.Error, "Docker API request {Method} {Path} failed.")]
    static partial void LogDockerApiRequestFailed(this ILogger logger, string method, string path,
        Exception exception);

    [LoggerMessage(LogLevel.Information, "Docker API request {Method} {Path} returned status code {StatusCode}.")]
    static partial void LogDockerApiRequestStatusCode(this ILogger logger, string method, string path,
        int statusCode);
}

internal static class DockerQuery
{
    public static bool ReadBoolean(IQueryCollection query, string name, bool defaultValue)
    {
        var value = query[name].ToString();
        if (string.IsNullOrEmpty(value)) return defaultValue;
        if (value is "1" || value.Equals("true", StringComparison.OrdinalIgnoreCase)) return true;
        if (value is "0" || value.Equals("false", StringComparison.OrdinalIgnoreCase)) return false;
        throw new DockerApiException(StatusCodes.Status400BadRequest, $"Invalid boolean query parameter '{name}'.");
    }

    public static int? ReadInt32(IQueryCollection query, string name)
    {
        var value = query[name].ToString();
        if (string.IsNullOrEmpty(value)) return null;
        return int.TryParse(value, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : throw new DockerApiException(StatusCodes.Status400BadRequest, $"Invalid integer query parameter '{name}'.");
    }
}

internal static class DockerRequestExtensions
{
    /// <summary>Restores the client's original path, including the API version moved into PathBase.</summary>
    public static string FullPath(this HttpRequest request) => $"{request.PathBase}{request.Path}";
}

internal static class DockerResults
{
    public static IResult Error(int statusCode, string message) =>
        Results.Json(new { message }, statusCode: statusCode);

    public static IResult NotImplemented(HttpContext context) => Error(StatusCodes.Status404NotFound,
        $"endpoint not implemented: {context.Request.Method} {context.Request.FullPath()}");

    public static async Task WriteErrorAsync(HttpContext context, int statusCode, string message, CancellationToken ct)
    {
        if (context.Response.HasStarted) return;
        context.Response.Clear();
        context.Response.StatusCode = statusCode;
        context.Response.ContentType = "application/json";
        await JsonSerializer.SerializeAsync(context.Response.Body, new { message }, DockerJson.Options, ct)
            .ConfigureAwait(false);
    }
}
