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
using Microsoft.AspNetCore.WebUtilities;

/// <summary>
/// Handles the requests with which Docker's clients take over a connection, exec start and container attach, before
/// Kestrel's HTTP parser applies normal response framing.
/// </summary>
internal sealed class DockerHijackConnectionHandler(WslcDockerEngine engine)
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
                case DockerHijackRequestKind.NeedMoreData when !readResult.IsCompleted:
                    input.AdvanceTo(buffer.Start, buffer.End);
                    continue;
                case DockerHijackRequestKind.NeedMoreData:
                    input.AdvanceTo(buffer.Start, buffer.Start);
                    await next(connection).ConfigureAwait(false);
                    return;
                case DockerHijackRequestKind.PassThrough:
                    // Preserve the request for Kestrel and mark none of it examined so it reads it immediately.
                    input.AdvanceTo(buffer.Start, buffer.Start);
                    await next(connection).ConfigureAwait(false);
                    return;
                case DockerHijackRequestKind.ExecStart:
                case DockerHijackRequestKind.ContainerAttach:
                    // Whatever follows the request is already input and stays in the pipe.
                    input.AdvanceTo(buffer.GetPosition(request.Length), buffer.GetPosition(request.Length));
                    try
                    {
                        using var attachment = await OpenAsync(request).ConfigureAwait(false);
                        await RelayAsync(connection, attachment).ConfigureAwait(false);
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
                    throw new InvalidOperationException("Unknown Docker hijack request state.");
            }
        }
    }

    // Not tied to ConnectionClosed, which also fires when a client has merely stopped sending.
    private Task<EngineAttachment> OpenAsync(DockerHijackRequest request) =>
        request.Kind == DockerHijackRequestKind.ContainerAttach
            ? engine.AttachContainerAsync(request.Id!, new QueryCollection(QueryHelpers.ParseQuery(request.Query)),
                CancellationToken.None)
            : engine.AttachExecAsync(request.Id!, ReadStartRequest(request.Body!), CancellationToken.None);

    /// <summary>
    /// Relays between the client and the engine until the engine ends the output, which is how Docker's clients know
    /// it is over, or until the client is gone.
    /// </summary>
    private static async Task RelayAsync(ConnectionContext connection, EngineAttachment attachment)
    {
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
        // CLI does at once when it has no input.
        using var finished = new CancellationTokenSource();
        var output = SendOutputAsync(attachment, client, finished.Token);
        var clientGone = RelayInputAsync(connection.Transport.Input, attachment, pipe, finished.Token);
        await Task.WhenAny(output, clientGone).ConfigureAwait(false);

        await finished.CancelAsync().ConfigureAwait(false);
        // Ends a relay that is blocked on the engine; the process itself keeps running there, as it does with Docker.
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

    private static async Task SendOutputAsync(EngineAttachment attachment, Stream client, CancellationToken ct)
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
    private static async Task RelayInputAsync(PipeReader input, EngineAttachment attachment, NamedPipeServerStream? pipe,
        CancellationToken ct)
    {
        var engineInput = attachment.Stream;
        var forwarding = attachment.OpenStdin;
        ReadResult read;
        do
        {
            read = await input.ReadAsync(ct).ConfigureAwait(false);
            try
            {
                if (forwarding)
                {
                    foreach (var segment in read.Buffer) await engineInput.WriteAsync(segment, ct).ConfigureAwait(false);
                    await engineInput.FlushAsync(ct).ConfigureAwait(false);
                }
            }
            catch (IOException)
            {
                // The process stopped reading, typically because it exited; its output says how it went.
                forwarding = false;
            }
            finally
            {
                input.AdvanceTo(read.Buffer.End);
            }
        }
        while (!read.IsCompleted);

        // A terminal's input does not end while the client is there.
        if (attachment is { OpenStdin: true, Tty: true }) return;
        if (forwarding) engineInput.CompleteWriting();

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

    private static DockerHijackRequest TryReadRequest(ReadOnlySequence<byte> buffer)
    {
        var data = buffer.ToArray();
        var headerEnd = data.AsSpan().IndexOf(HeaderTerminator);
        if (headerEnd < 0)
        {
            return DockerHijackRequest.NeedMoreData;
        }

        var header = Encoding.ASCII.GetString(data, 0, headerEnd);
        var lines = header.Split("\r\n");
        if (lines.Length == 0 || !TryGetTarget(lines[0], out var kind, out var id, out var query))
        {
            return DockerHijackRequest.PassThrough;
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
                return DockerHijackRequest.PassThrough;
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
            return DockerHijackRequest.PassThrough;
        }

        var bodyStart = headerEnd + HeaderTerminator.Length;
        var requestLength = checked(bodyStart + contentLength);
        return data.Length < requestLength
            ? DockerHijackRequest.NeedMoreData
            : new DockerHijackRequest(kind, requestLength, id, query, data[bodyStart..requestLength]);
    }

    private static bool TryGetTarget(string requestLine, out DockerHijackRequestKind kind, out string? id,
        out string? query)
    {
        kind = DockerHijackRequestKind.PassThrough;
        id = null;
        query = null;
        var parts = requestLine.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 3 || !parts[0].Equals("POST", StringComparison.OrdinalIgnoreCase)
            || !parts[2].Equals("HTTP/1.1", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var target = parts[1].Split('?', 2);
        var segments = target[0].Split('/', StringSplitOptions.RemoveEmptyEntries);
        var offset = segments.Length == 4 && segments[0].StartsWith('v') ? 1 : 0;
        if (segments.Length - offset != 3 || string.IsNullOrWhiteSpace(segments[offset + 1]))
        {
            return false;
        }

        if (segments[offset].Equals("exec", StringComparison.OrdinalIgnoreCase)
            && segments[offset + 2].Equals("start", StringComparison.OrdinalIgnoreCase))
        {
            kind = DockerHijackRequestKind.ExecStart;
        }
        else if (segments[offset].Equals("containers", StringComparison.OrdinalIgnoreCase)
                 && segments[offset + 2].Equals("attach", StringComparison.OrdinalIgnoreCase))
        {
            kind = DockerHijackRequestKind.ContainerAttach;
        }
        else
        {
            return false;
        }

        id = Uri.UnescapeDataString(segments[offset + 1]);
        query = target.Length > 1 ? target[1] : string.Empty;
        return true;
    }

    private enum DockerHijackRequestKind
    {
        NeedMoreData,
        PassThrough,
        ExecStart,
        ContainerAttach,
    }

    private readonly record struct DockerHijackRequest(DockerHijackRequestKind Kind, long Length, string? Id,
        string? Query, byte[]? Body)
    {
        public static DockerHijackRequest NeedMoreData { get; } =
            new(DockerHijackRequestKind.NeedMoreData, 0, null, null, null);

        public static DockerHijackRequest PassThrough { get; } =
            new(DockerHijackRequestKind.PassThrough, 0, null, null, null);
    }
}
