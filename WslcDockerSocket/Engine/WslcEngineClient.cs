namespace WslcDockerSocket.Engine;

using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using Api;
using Api.Contracts;

/// <summary>A connection that carries the input and output of an exec or a container.</summary>
/// <param name="Stream">Carries the input and output.</param>
/// <param name="Head">The engine's response header block, to be passed on to the client.</param>
/// <param name="Remainder">Output that arrived together with the header block.</param>
internal sealed record EngineAttachment(EngineStream Stream, byte[] Head, byte[] Remainder) : IDisposable
{
    /// <summary>Whether the client's input is to be forwarded.</summary>
    public bool OpenStdin { get; init; }

    /// <summary>Whether the other end is a terminal.</summary>
    public bool Tty { get; init; }

    public void Dispose() => Stream.Dispose();
}
/// <summary>
/// Calls the Docker Engine API of the dockerd inside the WSLC session for what the wslc CLI cannot serve:
/// <c>wslc container exec</c> has no interactive mode over pipes, and <c>wslc container cp</c> cuts off an archive
/// read from one, <c>wslc container logs</c> drops the fraction of a time bound, and wslc offers no attach, wait
/// condition, or terminal size for a container. Only the requests and fields listed here are passed on.
/// </summary>
internal sealed class WslcEngineClient : IDisposable
{
    public const string PathStatHeader = "X-Docker-Container-Path-Stat";
    private const int MaximumHeadBytes = 16 * 1024;
    private readonly IWslcCommandRunner _runner;
    private readonly HttpClient _http;

    public WslcEngineClient(IWslcCommandRunner runner)
    {
        _runner = runner;
        _http = new HttpClient(new SocketsHttpHandler
        {
            ConnectCallback = (_, _) => ValueTask.FromResult<Stream>(runner.ConnectEngine()),
            // Each connection is a wslc process, so idle ones are not kept for long.
            PooledConnectionIdleTimeout = TimeSpan.FromSeconds(30),
        })
        {
            BaseAddress = new Uri("http://engine"),
            // An archive upload takes as long as it takes; requests end with their caller's cancellation.
            Timeout = Timeout.InfiniteTimeSpan,
        };
    }

    public void Dispose() => _http.Dispose();

    /// <summary>Streams a tar archive into a directory of the container.</summary>
    public async Task UploadArchiveAsync(string containerId, string path, bool noOverwriteDirNonDir, bool copyUidGid,
        Stream archive, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Put, ArchivePath(containerId, path)
            + (noOverwriteDirNonDir ? "&noOverwriteDirNonDir=true" : string.Empty)
            + (copyUidGid ? "&copyUIDGID=true" : string.Empty));
        request.Content = new StreamContent(archive);
        request.Content.Headers.ContentType = new("application/x-tar");
        // Lets the engine refuse, for example a missing path, before the archive is on its way.
        request.Headers.ExpectContinue = true;
        using var response = await SendAsync(request, ct).ConfigureAwait(false);
    }

    /// <summary>Returns the engine's description of a path, in the form it puts into its response header.</summary>
    public async Task<string> StatArchiveAsync(string containerId, string path, CancellationToken ct)
    {
        using var response = await SendAsync(HttpMethod.Head, ArchivePath(containerId, path), null, ct)
            .ConfigureAwait(false);
        return response.Headers.TryGetValues(PathStatHeader, out var values)
            ? values.First()
            : throw Unreachable($"no {PathStatHeader} header in the response");
    }

    /// <summary>Returns the archive of a path; the caller relays the response.</summary>
    public Task<HttpResponseMessage> DownloadArchiveAsync(string containerId, string path, CancellationToken ct) =>
        SendAsync(HttpMethod.Get, ArchivePath(containerId, path), null, ct);

    public async Task<JsonElement> InspectContainerAsync(string containerId, CancellationToken ct)
    {
        using var response = await SendAsync(HttpMethod.Get, $"/containers/{containerId}/json", null, ct)
            .ConfigureAwait(false);
        return await ReadJsonAsync(response, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Returns as soon as the engine is waiting; the body of the response arrives once the condition is met.
    /// </summary>
    public Task<HttpResponseMessage> WaitContainerAsync(string containerId, string? condition, CancellationToken ct) =>
        SendAsync(HttpMethod.Post, string.IsNullOrEmpty(condition)
            ? $"/containers/{containerId}/wait"
            : $"/containers/{containerId}/wait?condition={condition}", null, ct);

    public Task ResizeContainerAsync(string containerId, int height, int width, CancellationToken ct) =>
        ResizeAsync($"/containers/{containerId}", height, width, ct);

    public async Task RenameContainerAsync(string containerId, string name, CancellationToken ct)
    {
        using var response = await SendAsync(HttpMethod.Post,
            $"/containers/{containerId}/rename?name={Uri.EscapeDataString(name)}", null, ct).ConfigureAwait(false);
    }

    /// <summary>Returns the log stream, framed as the container calls for; the caller relays the response.</summary>
    public Task<HttpResponseMessage> LogsAsync(string containerId, QueryString query, CancellationToken ct) =>
        SendAsync(HttpMethod.Get, $"/containers/{containerId}/logs{query.Value}", null, ct);

    public Task<EngineAttachment> AttachContainerAsync(string containerId, QueryString query, CancellationToken ct) =>
        UpgradeAsync($"/containers/{containerId}/attach{query.Value}", [], ct);

    public async Task<string> CreateExecAsync(string containerId, DockerExecCreateRequest request, CancellationToken ct)
    {
        var body = new
        {
            request.AttachStdin,
            request.AttachStdout,
            request.AttachStderr,
            request.Tty,
            request.Cmd,
            request.Env,
            request.WorkingDir,
            request.User,
            request.DetachKeys,
            request.ConsoleSize,
        };
        using var response = await SendAsync(HttpMethod.Post, $"/containers/{containerId}/exec", body, ct)
            .ConfigureAwait(false);
        var created = await ReadJsonAsync(response, ct).ConfigureAwait(false);
        return created.GetProperty("Id").GetString()!;
    }

    public async Task<JsonElement> InspectExecAsync(string execId, CancellationToken ct)
    {
        using var response = await SendAsync(HttpMethod.Get, $"/exec/{execId}/json", null, ct).ConfigureAwait(false);
        return await ReadJsonAsync(response, ct).ConfigureAwait(false);
    }

    public Task ResizeExecAsync(string execId, int height, int width, CancellationToken ct) =>
        ResizeAsync($"/exec/{execId}", height, width, ct);

    private async Task ResizeAsync(string target, int height, int width, CancellationToken ct)
    {
        var path = string.Create(CultureInfo.InvariantCulture, $"{target}/resize?h={height}&w={width}");
        using var response = await SendAsync(HttpMethod.Post, path, null, ct).ConfigureAwait(false);
    }

    /// <summary>Starts an exec for a client that did not ask to upgrade the connection; the caller relays the response.</summary>
    public Task<HttpResponseMessage> StartExecAsync(string execId, DockerExecStartRequest request, CancellationToken ct) =>
        SendAsync(HttpMethod.Post, $"/exec/{execId}/start", StartBody(request), ct);

    /// <summary>Starts an exec on a connection of its own, which then carries the exec's input and output.</summary>
    public Task<EngineAttachment> AttachExecAsync(string execId, DockerExecStartRequest request, CancellationToken ct) =>
        UpgradeAsync($"/exec/{execId}/start",
            JsonSerializer.SerializeToUtf8Bytes(StartBody(request), DockerJson.Options), ct);

    private async Task<EngineAttachment> UpgradeAsync(string path, byte[] body, CancellationToken ct)
    {
        var stream = _runner.ConnectEngine();
        try
        {
            var head = Encoding.ASCII.GetBytes(string.Create(CultureInfo.InvariantCulture,
                $"POST {path} HTTP/1.1\r\nHost: engine\r\nConnection: Upgrade\r\nUpgrade: tcp\r\nContent-Type: application/json\r\nContent-Length: {body.Length}\r\n\r\n"));
            await stream.WriteAsync((byte[])[.. head, .. body], ct).ConfigureAwait(false);
            await stream.FlushAsync(ct).ConfigureAwait(false);
            return await ReadUpgradeAsync(stream, ct).ConfigureAwait(false);
        }
        catch (IOException exception)
        {
            await stream.DisposeAsync().ConfigureAwait(false);
            throw Unreachable(exception.Message);
        }
        catch
        {
            await stream.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static object StartBody(DockerExecStartRequest request) =>
        // The engine refuses a console size for an exec without a terminal.
        request is { Tty: true, ConsoleSize: { } size }
            ? new { request.Detach, request.Tty, ConsoleSize = size }
            : new { request.Detach, request.Tty };

    private static async Task<EngineAttachment> ReadUpgradeAsync(EngineStream stream, CancellationToken ct)
    {
        var received = new MemoryStream();
        var buffer = new byte[4096];
        int end;
        while ((end = received.GetBuffer().AsSpan(0, (int)received.Length).IndexOf("\r\n\r\n"u8)) < 0)
        {
            var read = await stream.ReadAsync(buffer, ct).ConfigureAwait(false);
            if (read == 0 || received.Length + read > MaximumHeadBytes) throw Unreachable("no valid response");
            received.Write(buffer, 0, read);
        }

        var bytes = received.ToArray();
        var head = bytes[..(end + 4)];
        var text = Encoding.ASCII.GetString(head);
        var parts = text.Split(' ', 3);
        if (parts.Length < 2 || !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var status))
        {
            throw Unreachable("no valid response");
        }

        if (status is (int)HttpStatusCode.SwitchingProtocols or (int)HttpStatusCode.OK)
        {
            return new EngineAttachment(stream, head, bytes[head.Length..]);
        }

        // A refusal carries the reason as a JSON body of a declared length.
        var length = text.Split("\r\n").Select(line => line.Split(':', 2))
            .Where(header => header.Length == 2 && header[0].Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
            .Select(header => int.TryParse(header[1].Trim(), CultureInfo.InvariantCulture, out var value) ? value : 0)
            .FirstOrDefault();
        length = Math.Clamp(length, 0, MaximumHeadBytes);
        while (received.Length - head.Length < length)
        {
            var read = await stream.ReadAsync(buffer, ct).ConfigureAwait(false);
            if (read == 0) break;
            received.Write(buffer, 0, read);
        }

        var body = received.ToArray().AsSpan(head.Length);
        throw new DockerApiException(status, ReadErrorMessage(Encoding.UTF8.GetString(body)));
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, object? body, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, path);
        if (body is not null)
        {
            request.Content = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(body, DockerJson.Options));
            request.Content.Headers.ContentType = new("application/json");
        }

        return await SendAsync(request, ct).ConfigureAwait(false);
    }

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        HttpResponseMessage response;
        try
        {
            response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        }
        catch (HttpRequestException exception)
        {
            throw Unreachable(exception.InnerException?.Message ?? exception.Message);
        }

        if (response.IsSuccessStatusCode) return response;
        using (response)
        {
            var message = ReadErrorMessage(await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
            // A refused HEAD request has no body to explain itself.
            throw new DockerApiException((int)response.StatusCode,
                message.Length > 0 ? message : response.ReasonPhrase ?? "Request failed");
        }
    }

    private static string ArchivePath(string containerId, string path) =>
        $"/containers/{containerId}/archive?path={Uri.EscapeDataString(path)}";

    private static async Task<JsonElement> ReadJsonAsync(HttpResponseMessage response, CancellationToken ct)
    {
        using var document = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false));
        return document.RootElement.Clone();
    }

    private static string ReadErrorMessage(string body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("message", out var message)
                && message.GetString() is { Length: > 0 } text)
            {
                return text;
            }
        }
        catch (JsonException)
        {
        }

        return body.Trim();
    }

    private static DockerApiException Unreachable(string detail) => new(StatusCodes.Status500InternalServerError,
        $"Cannot reach the container engine inside the WSLC session: {detail}");
}
