using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace AgentBroker.Worker.Adapters;

internal sealed record OwnedTcpConnection(IPEndPoint Local, IPEndPoint Remote, int Pid, int State);

internal static class LoopbackConnectionOwner
{
    internal static int? Resolve(IPEndPoint client, IPEndPoint listener)
    {
        client = Normalize(client);
        listener = Normalize(listener);
        if (!IPAddress.IsLoopback(client.Address) || client.Port == 0 || listener.Port == 0 ||
            client.AddressFamily != listener.AddressFamily ||
            !(listener.Address.Equals(IPAddress.Loopback) || listener.Address.Equals(IPAddress.IPv6Loopback))) return null;
        return Match(Read(client.AddressFamily, client.Port, listener.Port), client, listener, Environment.ProcessId);
    }

    internal static int? Match(IEnumerable<OwnedTcpConnection> rows, IPEndPoint client, IPEndPoint listener, int workerPid)
    {
        int? owner = null;
        bool foundWorker = false;
        foreach (var row in rows)
        {
            if (row.State != 5) continue; // MIB_TCP_STATE_ESTAB
            if (row.Local.Equals(client) && row.Remote.Equals(listener))
            {
                if (owner.HasValue || row.Pid <= 4) return null;
                owner = row.Pid;
            }
            else if (row.Local.Equals(listener) && row.Remote.Equals(client))
            {
                if (foundWorker || row.Pid != workerPid) return null;
                foundWorker = true;
            }
        }
        return foundWorker ? owner : null;
    }

    private static IPEndPoint Normalize(IPEndPoint endpoint) => endpoint.Address.IsIPv4MappedToIPv6
        ? new(endpoint.Address.MapToIPv4(), endpoint.Port) : endpoint;

    private static IReadOnlyList<OwnedTcpConnection> Read(AddressFamily family, int clientPort, int listenerPort)
    {
        if (family is not (AddressFamily.InterNetwork or AddressFamily.InterNetworkV6)) return [];
        byte[]? buffer = null;
        int size = 0;
        for (int attempt = 0; attempt < 4; attempt++)
        {
            uint status = GetExtendedTcpTable(buffer, ref size, false, (int)family, 4, 0);
            if (status == 122 && size is >= 4 and <= 16 * 1024 * 1024)
            {
                buffer = new byte[size];
                continue;
            }
            if (status != 0 || buffer is null || size < 4 || size > buffer.Length) return [];
            bool v4 = family == AddressFamily.InterNetwork;
            int stride = v4 ? 24 : 56;
            int count = BinaryPrimitives.ReadInt32LittleEndian(buffer);
            if (count < 0 || count > (size - 4) / stride) return [];
            var rows = new List<OwnedTcpConnection>(2);
            for (int i = 0; i < count; i++)
            {
                var row = buffer.AsSpan(4 + i * stride, stride);
                int localPort = BinaryPrimitives.ReadUInt16BigEndian(row[(v4 ? 8 : 20)..]);
                int remotePort = BinaryPrimitives.ReadUInt16BigEndian(row[(v4 ? 16 : 44)..]);
                // Inspect the machine table once. Materialize endpoints only for the requested
                // port pair. Match still requires both exact addresses and opposite owners.
                if (!((localPort == clientPort && remotePort == listenerPort) ||
                      (localPort == listenerPort && remotePort == clientPort))) continue;
                var local = v4 ? new IPAddress(row.Slice(4, 4)) : new IPAddress(row[..16], BinaryPrimitives.ReadUInt32LittleEndian(row[16..]));
                var remote = v4 ? new IPAddress(row.Slice(12, 4)) : new IPAddress(row.Slice(24, 16), BinaryPrimitives.ReadUInt32LittleEndian(row[40..]));
                int pid = BinaryPrimitives.ReadInt32LittleEndian(row[(v4 ? 20 : 52)..]);
                int state = BinaryPrimitives.ReadInt32LittleEndian(row[(v4 ? 0 : 48)..]);
                rows.Add(new(new(local, localPort), new(remote, remotePort), pid, state));
            }
            return rows;
        }
        return [];
    }

    [DllImport("iphlpapi.dll")] private static extern uint GetExtendedTcpTable([Out] byte[]? table,
        ref int size, bool order, int family, int tableClass, uint reserved);
}
