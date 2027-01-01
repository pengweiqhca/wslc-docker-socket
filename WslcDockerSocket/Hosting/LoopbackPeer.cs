namespace WslcDockerSocket.Hosting;

using System.Net;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

/// <summary>
/// Tells whether the other end of an IPv4 loopback connection is a process of the user this adapter runs as. A TCP
/// port, unlike the named pipe, cannot carry an access list, and every account on the machine can reach it.
/// </summary>
internal static class LoopbackPeer
{
    private const int InterNetwork = 2;
    private const int ConnectionsWithOwner = 4;
    private const int InsufficientBuffer = 122;
    private const int RowSize = 24;
    private const int QueryLimitedInformation = 0x1000;
    private const int DuplicateAndQueryToken = 0x0002 | 0x0008;

    public static bool IsCurrentUser(IPEndPoint peer, IPEndPoint listener)
    {
        if (FindProcess(peer, listener) is not { } processId) return false;
        using var process = OpenProcess(QueryLimitedInformation, false, processId);
        // Opening the token of another account's process is refused, which is an answer in itself.
        if (process.IsInvalid || !OpenProcessToken(process, DuplicateAndQueryToken, out var token)) return false;
        using (token)
        {
            using var other = new WindowsIdentity(token.DangerousGetHandle());
            using var current = WindowsIdentity.GetCurrent();
            return other.User == current.User;
        }
    }

    /// <summary>Looks up which process holds the client end of the connection.</summary>
    private static int? FindProcess(IPEndPoint peer, IPEndPoint listener)
    {
        var address = BitConverter.ToInt32(peer.Address.MapToIPv4().GetAddressBytes());
        var size = 0;
        var table = nint.Zero;
        try
        {
            int result;
            while ((result = GetExtendedTcpTable(table, ref size, false, InterNetwork, ConnectionsWithOwner, 0))
                   == InsufficientBuffer)
            {
                Marshal.FreeHGlobal(table);
                table = Marshal.AllocHGlobal(size);
            }

            if (result != 0 || table == 0) return null;
            var count = Marshal.ReadInt32(table);
            for (var index = 0; index < count; index++)
            {
                // A row is state, local address, local port, remote address, remote port, and process id.
                var row = table + 4 + index * RowSize;
                if (Marshal.ReadInt32(row, 4) == address
                    && ReadPort(row, 8) == peer.Port
                    && ReadPort(row, 16) == listener.Port)
                {
                    return Marshal.ReadInt32(row, 20);
                }
            }

            return null;
        }
        finally
        {
            Marshal.FreeHGlobal(table);
        }
    }

    /// <summary>Ports are stored in network byte order in the low half of their field.</summary>
    private static int ReadPort(nint row, int offset) =>
        (ushort)IPAddress.NetworkToHostOrder(Marshal.ReadInt16(row, offset));

    [DllImport("iphlpapi.dll")]
    private static extern int GetExtendedTcpTable(nint table, ref int size, bool sort, int addressFamily,
        int tableClass, int reserved);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(int access, bool inheritHandle, int processId);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(SafeProcessHandle process, int access, out SafeAccessTokenHandle token);
}
