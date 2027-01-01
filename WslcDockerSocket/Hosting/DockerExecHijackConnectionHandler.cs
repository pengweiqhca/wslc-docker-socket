namespace WslcDockerSocket.Hosting;

using System.Buffers;
using System.Globalization;
using System.IO.Pipelines;
using System.IO.Pipes;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Api;
using Api.Contracts;
using Engine;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Connections.Features;

/// <summary>
/// Handles Docker's HTTP/1.1 exec hijack before Kestrel's HTTP parser applies normal response framing.
/// </summary>
internal sealed class DockerExecHijackConnectionHandler(WslcDockerEngine engine)
{
    private const int BufferBytes = 81920;
    private static readonly TimeSpan ClientPollInterval = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan DrainTimeout = TimeSpan.FromSeconds(10);
    private static readonly byte[] HeaderTerminator = [.. "\r\n\r\n"u8];

    public async Task HandleAsync(ConnectionContext connection, ConnectionDelegate next)
    {
        var input = connection.Transport.Input;
        while (true)
        {
            ReadResult readResult;
            try
            {
                readResult = await input.ReadAsync(connection.ConnectionClosed).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is ConnectionResetException
                                              || (exception is OperationCanceledException && connection.ConnectionClosed.IsCancellationRequested))
            {
                return; // Closed or reset before it sent a request, which is not an error.
            }

            var buffer = readResult.Buffer;
            var request = TryReadRequest(buffer);
            switch (request.Kind)
            {
                case DockerExecHijackRequestKind.NeedMoreData when !readResult.IsCompleted:
                    input.AdvanceTo(buffer.Start, buffer.End);
                    continue;
                case DockerExecHijackRequestKind.NeedMoreData:
                    input.AdvanceTo(buffer.Start, buffer.Start);
                    await next(connection).ConfigureAwait(false);
                    return;
                case DockerExecHijackRequestKind.PassThrough:
                    // Preserve the request for Kestrel and mark none of it examined so it reads it immediately.
                    input.AdvanceTo(buffer.Start, buffer.Start);
                    await next(connection).ConfigureAwait(false);
                    return;
                case DockerExecHijackRequestKind.Hijack:
                    // Whatever follows the request is already the exec's input and stays in the pipe.
                    input.AdvanceTo(buffer.GetPosition(request.Length), buffer.GetPosition(request.Length));
                    try
                    {
                        await RunExecAsync(connection, request.ExecId!, ReadStartRequest(request.Body!)).ConfigureAwait(false);
                    }
                    catch (DockerApiException exception)
                    {
                        await WriteDockerErrorAsync(connection, exception, connection.ConnectionClosed).ConfigureAwait(false);
                    }
                    finally
                    {
                        await connection.Transport.Output.CompleteAsync().ConfigureAwait(false);
                    }

                    return;
                default:
                    throw new InvalidOperationException("Unknown Docker exec hijack request state.");
            }
        }
    }

    /// <summary>
    /// Relays between the client and the exec until the engine ends the output, which is how Docker's clients know
    /// the exec is over, or until the client is gone.
    /// </summary>
    private async Task RunExecAsync(ConnectionContext connection, string execId, DockerExecStartRequest request)
    {
        var exec = await engine.InspectExecAsync(execId, CancellationToken.None).ConfigureAwait(false);
        var openStdin = exec.TryGetProperty("OpenStdin", out var value) && value.ValueKind == JsonValueKind.True;
        using var attachment = await engine.AttachExecAsync(execId, request, CancellationToken.None).ConfigureAwait(false);

        // The output is written to the pipe or socket itself, which guarantees that all of it is on its way by the
        // time the connection is ended. Kestrel would end a named pipe with DisconnectNamedPipe, which the client
        // reads as an error rather than end of stream; closing the pipe reads as end of stream.
        var pipe = connection.Features.Get<IConnectionNamedPipeFeature>()?.NamedPipe;
        var socket = connection.Features.Get<IConnectionSocketFeature>()?.Socket;
        var client = pipe
            ?? (socket is null
                ? connection.Transport.Output.AsStream(leaveOpen: true)
                : new NetworkStream(socket, ownsSocket: false));

        // Neither side is tied to ConnectionClosed: it also fires when a client merely stops sending, which Docker's
        // CLI does at once for an exec without input.
        using var finished = new CancellationTokenSource();
        var output = SendOutputAsync(attachment, client, finished.Token);
        var clientGone = RelayInputAsync(connection.Transport.Input, attachment.Stream, pipe, openStdin,
            request.Tty, finished.Token);
        await Task.WhenAny(output, clientGone).ConfigureAwait(false);

        await finished.CancelAsync().ConfigureAwait(false);
        // Ends a relay that is blocked on the engine; the command itself keeps running there, as it does with Docker.
        await attachment.Stream.DisposeAsync().ConfigureAwait(false);
        await IgnoreDisconnectAsync(output).ConfigureAwait(false);
        await IgnoreDisconnectAsync(clientGone).ConfigureAwait(false);
        if (pipe is not null) await pipe.DisposeAsync().ConfigureAwait(false);
        else if (socket is not null) await EndSocketAsync(socket, connection.Transport.Input).ConfigureAwait(false);
    }

    /// <summary>
    /// Ends the output and then discards what the client still sends. Closing a socket with input left unread resets
    /// the connection, and the client would lose the end of the output, as when a command exits without reading all of
    /// its input.
    /// </summary>
    private static async Task EndSocketAsync(Socket socket, PipeReader input)
    {
        using var timeout = new CancellationTokenSource(DrainTimeout);
        try
        {
            socket.Shutdown(SocketShutdown.Send);
            ReadResult read;
            do
            {
                read = await input.ReadAsync(timeout.Token).ConfigureAwait(false);
                input.AdvanceTo(read.Buffer.End);
            }
            while (!read.IsCompleted);
        }
        catch (Exception exception) when (exception is OperationCanceledException or IOException or SocketException
                                          or InvalidOperationException)
        {
            // The client is gone, or keeps sending; either way there is nothing left to do for it.
        }
    }

    private static async Task SendOutputAsync(ExecAttachment attachment, Stream client, CancellationToken ct)
    {
        await client.WriteAsync(attachment.Head, ct).ConfigureAwait(false);
        // Never write nothing: on a named pipe that is the end-of-stream message.
        if (attachment.Remainder.Length > 0) await client.WriteAsync(attachment.Remainder, ct).ConfigureAwait(false);
        await client.FlushAsync(ct).ConfigureAwait(false);
        var buffer = new byte[BufferBytes];
        int read;
        while ((read = await attachment.Stream.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
        {
            await client.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
            await client.FlushAsync(ct).ConfigureAwait(false);
        }
    }

    /// <summary>Forwards the client's input, and completes only once the client is gone.</summary>
    private static async Task RelayInputAsync(PipeReader input, EngineStream exec, NamedPipeServerStream? pipe,
        bool openStdin, bool tty, CancellationToken ct)
    {
        var forwarding = openStdin;
        ReadResult read;
        do
        {
            read = await input.ReadAsync(ct).ConfigureAwait(false);
            try
            {
                if (forwarding)
                {
                    foreach (var segment in read.Buffer) await exec.WriteAsync(segment, ct).ConfigureAwait(false);
                    await exec.FlushAsync(ct).ConfigureAwait(false);
                }
            }
            catch (IOException)
            {
                // The exec stopped reading, typically because the command exited; its output says how it went.
                forwarding = false;
            }
            finally
            {
                input.AdvanceTo(read.Buffer.End);
            }
        }
        while (!read.IsCompleted);

        // A terminal's input does not end while the client is there.
        if (openStdin && tty) return;
        if (forwarding) exec.CompleteWriting();

        // The client only stopped sending. A pipe tells when it leaves; over TCP just a failed write can.
        while (pipe is null || IsConnected(pipe)) await Task.Delay(ClientPollInterval, ct).ConfigureAwait(false);
    }

    private static bool IsConnected(NamedPipeServerStream pipe) =>
        NativeMethods.PeekNamedPipe(pipe.SafePipeHandle, 0, 0, 0, 0, 0);

    /// <summary>Awaits a relay that was cut off because the other one finished or the client left.</summary>
    private static async Task IgnoreDisconnectAsync(Task relay)
    {
        try
        {
            await relay.ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is OperationCanceledException or IOException
                                          or InvalidOperationException or ConnectionAbortedException
                                          or ConnectionResetException)
        {
        }
    }

    private static DockerExecStartRequest ReadStartRequest(byte[] body)
    {
        if (body.Length == 0) return new DockerExecStartRequest();
        try
        {
            return JsonSerializer.Deserialize<DockerExecStartRequest>(body, DockerJson.Options) ?? new();
        }
        catch (JsonException)
        {
            throw new DockerApiException(StatusCodes.Status400BadRequest, "Invalid exec start request.");
        }
    }

    private static async Task WriteDockerErrorAsync(ConnectionContext connection, DockerApiException exception,
        CancellationToken ct)
    {
        var body = JsonSerializer.SerializeToUtf8Bytes(new { message = exception.Message });
        var header = $"HTTP/1.1 {exception.StatusCode.ToString(CultureInfo.InvariantCulture)} Error\r\n" +
                     "Content-Type: application/json\r\n" +
                     $"Content-Length: {body.Length.ToString(CultureInfo.InvariantCulture)}\r\n\r\n";
        var output = connection.Transport.Output;
        await output.WriteAsync(Encoding.ASCII.GetBytes(header), ct).ConfigureAwait(false);
        await output.WriteAsync(body, ct).ConfigureAwait(false);
        await output.FlushAsync(ct).ConfigureAwait(false);
    }

    private static DockerExecHijackRequest TryReadRequest(ReadOnlySequence<byte> buffer)
    {
        var data = buffer.ToArray();
        var headerEnd = data.AsSpan().IndexOf(HeaderTerminator);
        if (headerEnd < 0)
        {
            return DockerExecHijackRequest.NeedMoreData;
        }

        var header = Encoding.ASCII.GetString(data, 0, headerEnd);
        var lines = header.Split("\r\n");
        if (lines.Length == 0 || !TryGetExecId(lines[0], out var execId))
        {
            return DockerExecHijackRequest.PassThrough;
        }

        var contentLength = 0;
        var hasUpgrade = false;
        foreach (var line in lines.Skip(1))
        {
            var separator = line.IndexOf(':');
            if (separator < 0)
            {
                continue;
            }

            var name = line[..separator].Trim();
            var value = line[(separator + 1)..].Trim();
            if (name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase)
                && (!int.TryParse(value, out contentLength) || contentLength < 0))
            {
                return DockerExecHijackRequest.PassThrough;
            }

            if (name.Equals("Connection", StringComparison.OrdinalIgnoreCase)
                && value.Split(',', StringSplitOptions.TrimEntries)
                    .Any(token => token.Equals("Upgrade", StringComparison.OrdinalIgnoreCase)))
            {
                hasUpgrade = true;
            }
        }

        if (!hasUpgrade)
        {
            return DockerExecHijackRequest.PassThrough;
        }

        var bodyStart = headerEnd + HeaderTerminator.Length;
        var requestLength = checked(bodyStart + contentLength);
        return data.Length < requestLength
            ? DockerExecHijackRequest.NeedMoreData
            : new DockerExecHijackRequest(DockerExecHijackRequestKind.Hijack, requestLength, execId,
                data[bodyStart..requestLength]);
    }

    private static bool TryGetExecId(string requestLine, out string? execId)
    {
        execId = null;
        var parts = requestLine.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 3 || !parts[0].Equals("POST", StringComparison.OrdinalIgnoreCase)
            || !parts[2].Equals("HTTP/1.1", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var path = parts[1].Split('?', 2)[0];
        var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var offset = segments.Length == 4 && segments[0].StartsWith('v') ? 1 : 0;
        if (segments.Length - offset != 3 || !segments[offset].Equals("exec", StringComparison.OrdinalIgnoreCase)
            || !segments[offset + 2].Equals("start", StringComparison.OrdinalIgnoreCase)
            || string.IsNullOrWhiteSpace(segments[offset + 1]))
        {
            return false;
        }

        execId = Uri.UnescapeDataString(segments[offset + 1]);
        return true;
    }

    private enum DockerExecHijackRequestKind
    {
        NeedMoreData,
        PassThrough,
        Hijack,
    }

    private readonly record struct DockerExecHijackRequest(DockerExecHijackRequestKind Kind, long Length, string? ExecId,
        byte[]? Body)
    {
        public static DockerExecHijackRequest NeedMoreData { get; } =
            new(DockerExecHijackRequestKind.NeedMoreData, 0, null, null);

        public static DockerExecHijackRequest PassThrough { get; } =
            new(DockerExecHijackRequestKind.PassThrough, 0, null, null);
    }
}
