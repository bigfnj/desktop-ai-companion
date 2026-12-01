"""The identity of the browser a harness run launched, and of the listener it owns (Codex B's review of the AgentFlow guard).

A port number says nothing about who is listening on it. A browser that failed to bind, or exited, leaves its port to
whatever takes it next, the owner's own editor included, so a harness that treats "something answered on the port" as
"my browser is ready" can end up driving that something. Readiness here is the launched child itself still running AND
being the only owner of every IPv4 listener a connection to 127.0.0.1:<port> could reach. The same identity, the child's
pid and its creation time, is what AgentFlow's test-port allowance (CdpGuard) is handed, and AgentFlow checks it again
at every connection, so a listener that changes hands after readiness is refused there too.

Windows only, through ctypes: GetExtendedTcpTable for the listener owners, OpenProcess / WaitForSingleObject /
GetProcessTimes for "still running" and the creation time. Reading these opens no connection to anything.
"""

import ctypes
import struct

AF_INET = 2
TCP_TABLE_OWNER_PID_LISTENER = 3
ERROR_INSUFFICIENT_BUFFER = 122
PROCESS_QUERY_LIMITED_INFORMATION = 0x1000
SYNCHRONIZE = 0x00100000
WAIT_TIMEOUT = 0x102
LOOPBACK = bytes([127, 0, 0, 1])
ANY = bytes([0, 0, 0, 0])


def _kernel32():
    k32 = ctypes.WinDLL("kernel32", use_last_error=True)
    k32.OpenProcess.restype = ctypes.c_void_p
    k32.OpenProcess.argtypes = (ctypes.c_uint32, ctypes.c_int, ctypes.c_uint32)
    k32.WaitForSingleObject.restype = ctypes.c_uint32
    k32.WaitForSingleObject.argtypes = (ctypes.c_void_p, ctypes.c_uint32)
    k32.GetProcessTimes.restype = ctypes.c_int
    k32.GetProcessTimes.argtypes = (ctypes.c_void_p,) + (ctypes.POINTER(ctypes.c_uint64),) * 4
    k32.CloseHandle.restype = ctypes.c_int
    k32.CloseHandle.argtypes = (ctypes.c_void_p,)
    return k32


def creation_filetime(pid):
    """The creation time (FILETIME, 100 ns since 1601, UTC) of a RUNNING process, or None when it has exited or cannot
    be opened. The same value AgentFlow reads (CdpGuard's WindowsListenerOwnership)."""
    if not isinstance(pid, int) or pid <= 0:
        return None
    k32 = _kernel32()
    handle = k32.OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION | SYNCHRONIZE, 0, pid)
    if not handle:
        return None
    try:
        if k32.WaitForSingleObject(handle, 0) != WAIT_TIMEOUT:
            return None
        created, exited, kernel, user = (ctypes.c_uint64() for _ in range(4))
        if not k32.GetProcessTimes(handle, ctypes.byref(created), ctypes.byref(exited), ctypes.byref(kernel),
                                   ctypes.byref(user)):
            return None
        return created.value
    finally:
        k32.CloseHandle(handle)


def loopback_listener_owners(port):
    """The pids owning every IPv4 listener a connection to 127.0.0.1:<port> could reach (bound to 127.0.0.1 or to
    0.0.0.0), sorted; None when the table cannot be read."""
    iphlpapi = ctypes.WinDLL("iphlpapi")
    get_table = iphlpapi.GetExtendedTcpTable
    get_table.restype = ctypes.c_uint32
    get_table.argtypes = (ctypes.c_void_p, ctypes.POINTER(ctypes.c_uint32), ctypes.c_int, ctypes.c_uint32,
                          ctypes.c_int, ctypes.c_uint32)
    size = ctypes.c_uint32(0)
    get_table(None, ctypes.byref(size), 0, AF_INET, TCP_TABLE_OWNER_PID_LISTENER, 0)
    for _ in range(4):
        if size.value == 0:
            return None
        buffer = ctypes.create_string_buffer(size.value)
        result = get_table(buffer, ctypes.byref(size), 0, AF_INET, TCP_TABLE_OWNER_PID_LISTENER, 0)
        if result == ERROR_INSUFFICIENT_BUFFER:
            continue
        if result != 0:
            return None
        return listener_owners_in_table(buffer.raw, port)
    return None


def listener_owners_in_table(raw, port):
    """Parse a MIB_TCPTABLE_OWNER_PID: a DWORD count, then rows of six DWORDs (state, local address, local port, remote
    address, remote port, owning pid). The address is in network order as stored; the port is the low 16 bits in
    network order. Pure, so the test drives it with a table built in memory."""
    (count,) = struct.unpack_from("<I", raw, 0)
    owners = set()
    for index in range(count):
        offset = 4 + index * 24
        local_address = raw[offset + 4:offset + 8]
        (raw_port,) = struct.unpack_from("<I", raw, offset + 8)
        local_port = ((raw_port & 0xFF) << 8) | ((raw_port >> 8) & 0xFF)
        (pid,) = struct.unpack_from("<I", raw, offset + 20)
        if local_port == port and local_address in (LOOPBACK, ANY):
            owners.add(pid)
    return sorted(owners)


def readiness(child_running, owners, child_pid):
    """'ready', 'wait', or 'refuse: <why>'. Pure: the caller reads the three facts and acts on the answer.

    Ready only while the launched child is still running and is the ONLY owner of the port's listeners. Nobody
    listening yet is a wait. Anything else refuses, and a refusal means no request is sent to the port at all."""
    if not child_running:
        return "refuse: the browser this run launched is no longer running"
    if owners is None:
        return "refuse: the TCP listener table could not be read, so who holds the port is unknown"
    if not owners:
        return "wait"
    if owners != [child_pid]:
        return "refuse: the port is held by pid(s) %s, not by the browser this run launched (pid %d)" % (
            ", ".join(str(owner) for owner in owners), child_pid)
    return "ready"


def allowance_record(port, pid, created):
    """The record AgentFlow's DESKTOP_AI_COMPANION_AGENTFLOW_CDP_TEST_PORTS takes: <port>:<pid>:<creation FILETIME>."""
    return "%d:%d:%d" % (port, pid, created)
