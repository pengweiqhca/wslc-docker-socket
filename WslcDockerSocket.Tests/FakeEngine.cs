using System.Collections.Concurrent;
using System.IO.Pipelines;
using WslcDockerSocket.Engine;

namespace WslcDockerSocket.Tests;

/// <summary>An in-memory stand-in for the dockerd connections that <see cref="IWslcCommandRunner"/> opens.</summary>
internal sealed class FakeEngine(Func<FakeEngine.Request, FakeEngine.Reply> respond)
{
    public ConcurrentQueue<Request> Requests { get; } = new();

    /// <summary>Everything a client sent after upgrading a connection, completed once it stops sending.</summary>
    public TaskCompletionSource<string> UpgradedInput { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public int Connections { get; private set; }

    public EngineStream Connect()
    {
        Connections++;
        var toEngine = new Pipe();
        var fromEngine = new Pipe();
        _ = ServeAsync(toEngine.Reader, fromEngine.Writer);
        return new Connection(fromEngine.Reader.AsStream(), toEngine.Writer);
    }

    public static Reply Json(string body, int status = 200) =>
        new($"HTTP/1.1 {status} X\r\nContent-Type: application/json\r\nContent-Length: {Encoding.UTF8.GetByteCount(body)}\r\n\r\n{body}");

    /// <summary>Switches the connection to raw mode, then sends the output once the input has ended.</summary>
    public static Reply Upgrade(string output, bool waitForInput = false) =>
        new("HTTP/1.1 101 UPGRADED\r\nContent-Type: application/vnd.docker.raw-stream\r\nConnection: Upgrade\r\nUpgrade: tcp\r\n\r\n",
            output, waitForInput);

    private async Task ServeAsync(PipeReader input, PipeWriter output)
    {
        var reader = input.AsStream();
        while (await ReadRequestAsync(reader, output) is { } request)
        {
            Requests.Enqueue(request);
            var reply = respond(request);
            await output.WriteAsync(Encoding.UTF8.GetBytes(reply.Head));
            if (reply.Output is null) continue;

            var received = new MemoryStream();
            var reading = reader.CopyToAsync(received)
                .ContinueWith(_ => UpgradedInput.TrySetResult(Encoding.UTF8.GetString(received.ToArray())),
                    TaskScheduler.Default);
            if (reply.WaitForInput) await reading;
            await output.WriteAsync(Encoding.UTF8.GetBytes(reply.Output));
            break;
        }

        await output.CompleteAsync();
    }

    private static async Task<Request?> ReadRequestAsync(Stream input, PipeWriter output)
    {
        var head = new StringBuilder();
        var one = new byte[1];
        while (!head.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal))
        {
            if (await input.ReadAsync(one) == 0) return null;
            head.Append((char)one[0]);
        }

        var lines = head.ToString().Split("\r\n");
        var length = lines.Where(line => line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
            .Select(line => int.Parse(line["Content-Length:".Length..], System.Globalization.CultureInfo.InvariantCulture))
            .FirstOrDefault();
        if (lines.Any(line => line.Equals("Expect: 100-continue", StringComparison.OrdinalIgnoreCase)))
        {
            await output.WriteAsync("HTTP/1.1 100 Continue\r\n\r\n"u8.ToArray());
        }

        var body = new byte[length];
        await input.ReadExactlyAsync(body);
        var request = lines[0].Split(' ');
        if (lines.Any(line => line.Equals("Transfer-Encoding: chunked", StringComparison.OrdinalIgnoreCase)))
        {
            body = await ReadChunksAsync(input);
        }

        return new Request(request[0], request[1], Encoding.UTF8.GetString(body));
    }

    private static async Task<byte[]> ReadChunksAsync(Stream input)
    {
        var body = new MemoryStream();
        while (true)
        {
            var size = int.Parse(await ReadLineAsync(input), System.Globalization.NumberStyles.HexNumber,
                System.Globalization.CultureInfo.InvariantCulture);
            var chunk = new byte[size];
            await input.ReadExactlyAsync(chunk);
            body.Write(chunk);
            await ReadLineAsync(input);
            if (size == 0) return body.ToArray();
        }
    }

    private static async Task<string> ReadLineAsync(Stream input)
    {
        var line = new StringBuilder();
        var one = new byte[1];
        while (await input.ReadAsync(one) > 0 && one[0] != '\n') line.Append((char)one[0]);
        return line.ToString().TrimEnd('\r');
    }

    internal sealed record Request(string Method, string Path, string Body);

    internal sealed record Reply(string Head, string? Output = null, bool WaitForInput = false);

    private sealed class Connection(Stream read, PipeWriter write) : EngineStream
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            read.ReadAsync(buffer, cancellationToken);

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            read.ReadAsync(buffer, offset, count, cancellationToken);

        public override int Read(byte[] buffer, int offset, int count) => read.Read(buffer, offset, count);

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
            await write.WriteAsync(buffer, cancellationToken);

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override void Flush()
        {
        }

        public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public override void CompleteWriting() => write.Complete();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                write.Complete();
                read.Dispose();
            }

            base.Dispose(disposing);
        }
    }
}
