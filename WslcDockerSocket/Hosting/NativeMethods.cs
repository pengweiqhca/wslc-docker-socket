namespace WslcDockerSocket.Hosting;

using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

/// <summary>Win32 calls of the hosting layer.</summary>
internal static class NativeMethods
{
    public const int SwHide = 0;
    public const int SwRestore = 9;

    [DllImport("kernel32.dll")]
    public static extern IntPtr GetConsoleWindow();

    /// <summary>Fails once the other end of the pipe has been closed, which is all it is used to find out.</summary>
    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool PeekNamedPipe(SafePipeHandle pipe, IntPtr buffer, int bufferSize, IntPtr bytesRead,
        IntPtr totalBytesAvailable, IntPtr bytesLeftThisMessage);

    [DllImport("user32.dll")]
    public static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    public static extern bool SetForegroundWindow(IntPtr hWnd);

    /// <summary>Releases the HICON produced by <see cref="Bitmap.GetHicon"/> in <see cref="EmojiIcon"/>.</summary>
    [DllImport("user32.dll")]
    public static extern bool DestroyIcon(IntPtr hIcon);
}
