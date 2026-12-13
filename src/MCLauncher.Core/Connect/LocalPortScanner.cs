using System.Diagnostics;
using System.Net;
using System.Runtime.InteropServices;

namespace MCLauncher.Core.Connect;

public sealed record LocalListeningPort(int Port, string ProcessName);

public static class LocalPortScanner
{
    private const int AddressFamilyInet = 2;

    private const int TableClassListener = 3;

    // MIB_TCPROW_OWNER_PID：5 个 DWORD + PID = 24 字节。
    private const int RowSize = 24;

    private const int ErrorInsufficientBuffer = 122;

    public static IReadOnlyList<LocalListeningPort> GetListeningTcpPorts()
    {
        var buffer = IntPtr.Zero;

        try
        {
            var size = 0;
            _ = GetExtendedTcpTable(IntPtr.Zero, ref size, false, AddressFamilyInet, TableClassListener, 0);
            if (size <= 0)
            {
                return Array.Empty<LocalListeningPort>();
            }

            buffer = Marshal.AllocHGlobal(size);
            var result = 0;

            // 探完长度再取还可能撞上 122：端口又多了。此时 size 已是新长度，重分配再取。
            for (var attempt = 0; attempt < 3; attempt++)
            {
                result = GetExtendedTcpTable(buffer, ref size, false, AddressFamilyInet, TableClassListener, 0);
                if (result != ErrorInsufficientBuffer || size <= 0)
                {
                    break;
                }

                // 先分配成功再释放旧指针：分配失败时 buffer 仍是有效内存，否则 finally 会二次释放。
                var previous = buffer;
                buffer = Marshal.AllocHGlobal(size);
                Marshal.FreeHGlobal(previous);
            }

            if (result != 0)
            {
                return Array.Empty<LocalListeningPort>();
            }

            var count = Marshal.ReadInt32(buffer);
            var table = IntPtr.Add(buffer, 4);
            var processNames = new Dictionary<int, string>();
            var ports = new Dictionary<int, LocalListeningPort>();

            for (var i = 0; i < count; i++)
            {
                var row = IntPtr.Add(table, i * RowSize);
                var port = ReadLocalPort(row);
                if (port == 0 || ports.ContainsKey(port))
                {
                    continue;
                }

                var pid = Marshal.ReadInt32(row, 20);
                if (!processNames.TryGetValue(pid, out var name))
                {
                    name = ResolveProcessName(pid);
                    processNames[pid] = name;
                }

                ports[port] = new LocalListeningPort(port, name);
            }

            return ports.Values.OrderBy(p => p.Port).ToList();
        }
        catch (Exception ex) when (ex is DllNotFoundException
                                       or EntryPointNotFoundException
                                       or MarshalDirectiveException
                                       or OutOfMemoryException)
        {
            return Array.Empty<LocalListeningPort>();
        }
        finally
        {
            if (buffer != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
    }

    // dwLocalPort 是网络字节序。
    private static ushort ReadLocalPort(IntPtr row) =>
        (ushort)IPAddress.NetworkToHostOrder((short)Marshal.ReadInt32(row, 8));

    private static string ResolveProcessName(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return process.ProcessName;
        }
        catch (Exception ex) when (ex is ArgumentException
                                       or InvalidOperationException
                                       or System.ComponentModel.Win32Exception)
        {
            return string.Empty;
        }
    }

    [DllImport("iphlpapi.dll", SetLastError = true)]
    private static extern int GetExtendedTcpTable(
        IntPtr tcpTable,
        ref int size,
        bool order,
        int addressFamily,
        int tableClass,
        int reserved);
}
