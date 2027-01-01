namespace WslcDockerSocket.Engine;

using System.Diagnostics;

/// <summary>A raw connection to the Docker Engine API of the dockerd inside the WSLC session.</summary>
internal abstract class EngineStream : Stream
{
    public override bool CanRead => true;

    public override bool CanWrite => true;

    public override bool CanSeek => false;

    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    /// <summary>Half-closes the connection: the engine sees the end of the input while its output keeps arriving.</summary>
    public abstract void CompleteWriting();

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();
}

/// <summary>A connection relayed by the standard input and output of a process, which ends with the connection.</summary>
internal sealed class ProcessEngineStream(Process process, Task<string> standardError) : EngineStream
{
    private bool _received;
    private int _disposed;

    public override int Read(byte[] buffer, int offset, int count) =>
        process.StandardOutput.BaseStream.Read(buffer, offset, count);

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        var read = await process.StandardOutput.BaseStream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
        if (read > 0)
        {
            _received = true;
        }
        // Output that ends before anything arrived means the relay itself failed, and only stderr says why.
        else if (!buffer.IsEmpty && !_received && _disposed == 0)
        {
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            if (process.ExitCode != 0) throw new IOException((await standardError.ConfigureAwait(false)).Trim());
        }

        return read;
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override void Write(byte[] buffer, int offset, int count) =>
        process.StandardInput.BaseStream.Write(buffer, offset, count);

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
        process.StandardInput.BaseStream.WriteAsync(buffer, cancellationToken);

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override void Flush() => process.StandardInput.BaseStream.Flush();

    public override Task FlushAsync(CancellationToken cancellationToken) =>
        process.StandardInput.BaseStream.FlushAsync(cancellationToken);

    public override void CompleteWriting() => process.StandardInput.Close();

    protected override void Dispose(bool disposing)
    {
        if (disposing && Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            try
            {
                if (!process.HasExited) process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException)
            {
                // The process exited between the check and Kill.
            }

            process.Dispose();
        }

        base.Dispose(disposing);
    }

}
