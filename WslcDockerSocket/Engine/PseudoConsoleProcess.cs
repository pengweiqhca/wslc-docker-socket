namespace WslcDockerSocket.Engine;

using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

/// <summary>
/// Runs a program attached to a Windows pseudo console. wslc renders transfer progress only when it believes it is
/// writing to a terminal; redirected to a pipe it prints bare status lines, and those arrive only when it exits.
/// </summary>
internal sealed class PseudoConsoleProcess : IDisposable
{
    // Wide enough that wslc never truncates a progress line, and tall enough that no line scrolls out of reach of
    // the cursor movements wslc redraws them with.
    private const short Columns = 200;
    private const short Rows = 1000;

    private const int ProcThreadAttributePseudoConsole = 0x00020016;
    private const uint ExtendedStartupInfoPresent = 0x00080000;
    private const int StartfUseStdHandles = 0x00000100;

    private readonly SafePseudoConsoleHandle _console;
    private readonly SafeProcessHandle _process;
    private readonly FileStream _output;
    private readonly SafeFileHandle _input;

    private PseudoConsoleProcess(SafePseudoConsoleHandle console, SafeProcessHandle process, SafeFileHandle output,
        SafeFileHandle input)
    {
        _console = console;
        _process = process;
        _output = new FileStream(output, FileAccess.Read);
        _input = input;
        Completion = WaitForExitAsync();
    }

    /// <summary>The terminal output as VT sequences. It ends once the program has exited.</summary>
    public Stream Output => _output;

    /// <summary>
    /// Completes with the exit code after the pseudo console has been closed. <see cref="Output"/> must be read
    /// meanwhile, because closing a pseudo console waits for its output to be drained on older Windows releases.
    /// </summary>
    public Task<int> Completion { get; }

    public static PseudoConsoleProcess Start(IReadOnlyList<string> commandLine)
    {
        SafeFileHandle? inputRead = null, inputWrite = null, outputRead = null, outputWrite = null;
        SafePseudoConsoleHandle? console = null;
        try
        {
            if (!CreatePipe(out inputRead, out inputWrite, 0, 0) || !CreatePipe(out outputRead, out outputWrite, 0, 0))
            {
                throw new Win32Exception();
            }

            Marshal.ThrowExceptionForHR(CreatePseudoConsole(new Coordinate(Columns, Rows), inputRead, outputWrite, 0,
                out var handle));
            console = new SafePseudoConsoleHandle(handle);
            var process = StartAttached(BuildCommandLine(commandLine), console);
            return new PseudoConsoleProcess(console, process, outputRead, inputWrite);
        }
        catch
        {
            // The read end goes first so that closing the console cannot wait on output nobody will read.
            outputRead?.Dispose();
            console?.Dispose();
            inputWrite?.Dispose();
            throw;
        }
        finally
        {
            // The pseudo console holds its own duplicates of these two ends.
            inputRead?.Dispose();
            outputWrite?.Dispose();
        }
    }

    public void Kill() => TerminateProcess(_process, 1);

    public void Dispose()
    {
        Kill();
        _output.Dispose();
        _console.Dispose();
        _input.Dispose();
        _process.Dispose();
    }

    /// <summary>Joins arguments so that the C runtime of the started program splits them back unchanged.</summary>
    internal static string BuildCommandLine(IReadOnlyList<string> arguments)
    {
        var line = new StringBuilder();
        foreach (var argument in arguments)
        {
            if (line.Length > 0) line.Append(' ');
            if (argument.Length > 0 && argument.AsSpan().IndexOfAny(" \t\n\v\"") < 0)
            {
                line.Append(argument);
                continue;
            }

            line.Append('"');
            var backslashes = 0;
            foreach (var character in argument)
            {
                if (character == '\\')
                {
                    backslashes++;
                    continue;
                }

                // Backslashes are literal unless they precede a quote, where each one has to be doubled.
                if (character == '"') line.Append('\\', backslashes * 2 + 1);
                else line.Append('\\', backslashes);
                line.Append(character);
                backslashes = 0;
            }

            line.Append('\\', backslashes * 2).Append('"');
        }

        return line.ToString();
    }

    private async Task<int> WaitForExitAsync()
    {
        using var processExit = new ManualResetEvent(false);
        processExit.SafeWaitHandle = new SafeWaitHandle(_process.DangerousGetHandle(), ownsHandle: false);
        var exited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var registration = ThreadPool.RegisterWaitForSingleObject(processExit,
            static (state, _) => ((TaskCompletionSource)state!).TrySetResult(), exited, Timeout.Infinite,
            executeOnlyOnce: true);
        await exited.Task.ConfigureAwait(false);
        registration.Unregister(null);
        if (!GetExitCodeProcess(_process, out var exitCode)) throw new Win32Exception();

        // Closing flushes what is still unrendered and then ends the output pipe.
        _console.Dispose();
        return exitCode;
    }

    private static SafeProcessHandle StartAttached(string commandLine, SafePseudoConsoleHandle console)
    {
        nint size = 0;
        // The first call only reports the size the list needs.
        InitializeProcThreadAttributeList(0, 1, 0, ref size);
        var attributes = Marshal.AllocHGlobal(size);
        try
        {
            if (!InitializeProcThreadAttributeList(attributes, 1, 0, ref size)) throw new Win32Exception();
            try
            {
                if (!UpdateProcThreadAttribute(attributes, 0, ProcThreadAttributePseudoConsole,
                        console.DangerousGetHandle(), nint.Size, 0, 0))
                {
                    throw new Win32Exception();
                }

                var startup = new StartupInfoEx { AttributeList = attributes };
                startup.StartupInfo.Size = Marshal.SizeOf<StartupInfoEx>();
                // Empty standard handles stop the child from picking up this process's redirected ones, which would
                // bypass the console.
                startup.StartupInfo.Flags = StartfUseStdHandles;
                var buffer = (commandLine + '\0').ToCharArray();
                if (!CreateProcess(null, buffer, 0, 0, false, ExtendedStartupInfoPresent, 0, null, ref startup,
                        out var information))
                {
                    throw new Win32Exception();
                }

                CloseHandle(information.Thread);
                return new SafeProcessHandle(information.Process, ownsHandle: true);
            }
            finally
            {
                DeleteProcThreadAttributeList(attributes);
            }
        }
        finally
        {
            Marshal.FreeHGlobal(attributes);
        }
    }

    private sealed class SafePseudoConsoleHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        public SafePseudoConsoleHandle(nint console) : base(ownsHandle: true) => SetHandle(console);

        protected override bool ReleaseHandle()
        {
            ClosePseudoConsole(handle);
            return true;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly struct Coordinate(short x, short y)
    {
        public readonly short X = x;
        public readonly short Y = y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfo
    {
        public int Size;
        public nint Reserved, Desktop, Title;
        public int X, Y, XSize, YSize, XCountChars, YCountChars, FillAttribute, Flags;
        public short ShowWindow, Reserved2Size;
        public nint Reserved2, StandardInput, StandardOutput, StandardError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfoEx
    {
        public StartupInfo StartupInfo;
        public nint AttributeList;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformation
    {
        public nint Process, Thread;
        public int ProcessId, ThreadId;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CreatePipe(out SafeFileHandle read, out SafeFileHandle write, nint security, int size);

    [DllImport("kernel32.dll")]
    private static extern int CreatePseudoConsole(Coordinate size, SafeFileHandle input, SafeFileHandle output,
        uint flags, out nint console);

    [DllImport("kernel32.dll")]
    private static extern void ClosePseudoConsole(nint console);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool InitializeProcThreadAttributeList(nint list, int count, int flags, ref nint size);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool UpdateProcThreadAttribute(nint list, uint flags, nint attribute, nint value, nint size,
        nint previousValue, nint returnSize);

    [DllImport("kernel32.dll")]
    private static extern void DeleteProcThreadAttributeList(nint list);

    [DllImport("kernel32.dll", EntryPoint = "CreateProcessW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateProcess(string? applicationName, char[] commandLine, nint processSecurity,
        nint threadSecurity, bool inheritHandles, uint flags, nint environment, string? currentDirectory,
        ref StartupInfoEx startup, out ProcessInformation information);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(nint handle);

    [DllImport("kernel32.dll")]
    private static extern bool TerminateProcess(SafeProcessHandle process, int exitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetExitCodeProcess(SafeProcessHandle process, out int exitCode);
}
