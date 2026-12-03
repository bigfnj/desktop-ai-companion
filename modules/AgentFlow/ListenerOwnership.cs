using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace DesktopAICompanion.AgentFlow
{
    /// <summary>
    /// Who owns a listener, and whether a process is still the one it was: the evidence the test-port allowance needs
    /// (Codex B's review of the guard). A port number proves nothing about its listener; a pid plus that process's
    /// creation time names one process for its whole life, and a pid reused after it exits has another creation time.
    /// An interface so the self-test drives every state (unowned, another owner, gone, reused, unreadable) in memory.
    /// </summary>
    internal interface IListenerOwnership
    {
        /// <summary>The pids owning every IPv4 listener a connection to 127.0.0.1:<paramref name="port"/> could reach
        /// (bound to 127.0.0.1 or to 0.0.0.0), and every IPv6 listener on [::] or ::ffff:127.0.0.1 that could take it on a
        /// dual-stack socket. False when the tables cannot be read.</summary>
        bool TryLoopbackListenerOwners(int port, out List<int> owners);

        /// <summary>The creation time (FILETIME, UTC) of a RUNNING process, or null when it has exited or cannot be
        /// opened.</summary>
        long? LiveCreationFileTime(int pid);
    }

    /// <summary>The real answers, from Windows: GetExtendedTcpTable and GetProcessTimes. Reading them opens no connection.</summary>
    internal sealed class WindowsListenerOwnership : IListenerOwnership
    {
        internal static readonly WindowsListenerOwnership Instance = new WindowsListenerOwnership();

        private const int AfInet = 2;
        private const int AfInet6 = 23;
        private const int TcpTableOwnerPidListener = 3;
        private const uint ErrorInsufficientBuffer = 122;
        private const uint ProcessQueryLimitedInformation = 0x1000;
        private const uint Synchronize = 0x00100000;
        private const uint WaitTimeout = 0x102;
        // 127.0.0.1 as stored (network order), read as a little-endian DWORD.
        private const uint LoopbackAddress = 0x0100007F;

        public bool TryLoopbackListenerOwners(int port, out List<int> owners)
        {
            owners = new List<int>();
            return ReadTable(AfInet, 24, port, owners) && ReadTable(AfInet6, 56, port, owners);
        }

        /// <summary>One table's listeners on <paramref name="port"/> that a connection to 127.0.0.1 could reach.
        /// MIB_TCPROW_OWNER_PID is six DWORDs (state, local address, local port, remote address, remote port, pid);
        /// MIB_TCP6ROW_OWNER_PID is a 16-byte local address, scope, local port, a 16-byte remote address, scope, remote
        /// port, state, pid. Ports are the low 16 bits in network order.</summary>
        private static bool ReadTable(int family, int rowSize, int port, List<int> owners)
        {
            int size = 0;
            GetExtendedTcpTable(IntPtr.Zero, ref size, false, family, TcpTableOwnerPidListener, 0);
            for (int attempt = 0; attempt < 4; attempt++)
            {
                if (size <= 0) return false;
                int capacity = size;
                IntPtr buffer = Marshal.AllocHGlobal(capacity);
                try
                {
                    uint result = GetExtendedTcpTable(buffer, ref size, false, family, TcpTableOwnerPidListener, 0);
                    if (result == ErrorInsufficientBuffer) continue;
                    if (result != 0) return false;
                    if (!TryGetRowCount(capacity, size, rowSize,
                        () => unchecked((uint)Marshal.ReadInt32(buffer)), out int count)) return false;
                    for (int i = 0; i < count; i++)
                    {
                        IntPtr row = IntPtr.Add(buffer, 4 + i * rowSize);
                        int rawPort, pid;
                        bool reaches;
                        if (family == AfInet)
                        {
                            uint address = unchecked((uint)Marshal.ReadInt32(row, 4));
                            rawPort = Marshal.ReadInt32(row, 8);
                            pid = Marshal.ReadInt32(row, 20);
                            reaches = address == LoopbackAddress || address == 0;
                        }
                        else
                        {
                            var address = new byte[16];
                            Marshal.Copy(row, address, 0, 16);
                            rawPort = Marshal.ReadInt32(row, 20);
                            pid = Marshal.ReadInt32(row, 52);
                            reaches = IsAnyOrMappedLoopback(address);
                        }
                        int localPort = ((rawPort & 0xFF) << 8) | ((rawPort >> 8) & 0xFF);
                        if (localPort == port && reaches && !owners.Contains(pid)) owners.Add(pid);
                    }
                    return true;
                }
                finally { Marshal.FreeHGlobal(buffer); }
            }
            return false;
        }

        /// <summary>Read the unsigned count only once the header fits, then check every row fits before the walk.</summary>
        internal static bool TryGetRowCount(int capacity, int size, int rowSize, Func<uint> readCount, out int count)
        {
            count = 0;
            if (size < sizeof(uint) || size > capacity || rowSize <= 0) return false;
            uint rows = readCount();
            if (rows > (uint)((size - sizeof(uint)) / rowSize)) return false;
            count = (int)rows;
            return true;
        }

        /// <summary>[::] (a dual-stack socket on it can take an IPv4 connection) or ::ffff:127.0.0.1.</summary>
        private static bool IsAnyOrMappedLoopback(byte[] address)
        {
            bool any = true;
            for (int i = 0; i < 16; i++) if (address[i] != 0) { any = false; break; }
            if (any) return true;
            for (int i = 0; i < 10; i++) if (address[i] != 0) return false;
            return address[10] == 0xFF && address[11] == 0xFF && address[12] == 127 && address[13] == 0
                   && address[14] == 0 && address[15] == 1;
        }

        public long? LiveCreationFileTime(int pid)
        {
            if (pid <= 0) return null;
            IntPtr handle = OpenProcess(ProcessQueryLimitedInformation | Synchronize, false, pid);
            if (handle == IntPtr.Zero) return null;
            try
            {
                if (WaitForSingleObject(handle, 0) != WaitTimeout) return null;   // exited, or the wait failed
                long created, exited, kernel, user;
                if (!GetProcessTimes(handle, out created, out exited, out kernel, out user)) return null;
                return created;
            }
            finally { CloseHandle(handle); }
        }

        [DllImport("iphlpapi.dll", SetLastError = true)]
        private static extern uint GetExtendedTcpTable(IntPtr table, ref int size, bool order, int family, int tableClass, uint reserved);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr OpenProcess(uint access, bool inherit, int pid);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetProcessTimes(IntPtr handle, out long created, out long exited, out long kernel, out long user);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CloseHandle(IntPtr handle);
    }
}
