"""The identity of the browser a harness run launched, and the ONE transport every request to it goes through.

Codex B's review of the AgentFlow guard, twice. First: a port number says nothing about who is listening on it, so a
harness that treats "something answered on the port" as "my browser is ready" can end up driving whatever took the port,
the owner's own editor included. Second: checking that once, at startup, is not enough. The harness then creates,
drives and closes tabs over HTTP and WebSocket for the whole run, and an ordinary browser exit after startup hands the
port to anyone.

So the launched child's identity (its pid and its creation time) is captured at launch and carried by BrowserLink, the
one transport the harness sends anything to its browser through, cleanup included. Before EVERY connection it checks
that the destination is exactly 127.0.0.1:<port> (a URL discovery hands back included), that the child is alive with the
creation time captured (a pid reused after it exits has another), and that the child is the ONLY owner of every listener
a connection to 127.0.0.1:<port> could reach, IPv4 and IPv6. Anything missing, uncertain or changed refuses (Refused)
with nothing sent. The connection itself is direct: HTTP through http.client, which follows no redirect and reads no
proxy setting, and WebSocket through a small RFC 6455 client on a socket this module opens to the checked address, which
follows no redirect either. The same identity is what AgentFlow's test-port allowance (CdpGuard) is handed and checks
again at its own every connection.

Windows only for the real providers, through ctypes: GetExtendedTcpTable (AF_INET and AF_INET6) for the listener owners,
OpenProcess / WaitForSingleObject / GetProcessTimes for "still running" and the creation time. Reading them opens no
connection. Everything that decides is pure or injectable, so tests/test_agentflow_child_identity.py drives it with a
recording transport and changing in-memory ownership.
"""

import base64
import ctypes
import hashlib
import http.client
import json
import os
import socket
import struct
import urllib.parse

AF_INET = 2
AF_INET6 = 23
TCP_TABLE_OWNER_PID_LISTENER = 3
ERROR_INSUFFICIENT_BUFFER = 122
PROCESS_QUERY_LIMITED_INFORMATION = 0x1000
SYNCHRONIZE = 0x00100000
WAIT_TIMEOUT = 0x102
LOOPBACK = bytes([127, 0, 0, 1])
ANY = bytes([0, 0, 0, 0])
ANY6 = bytes(16)
MAPPED_LOOPBACK6 = bytes(10) + bytes([0xFF, 0xFF, 127, 0, 0, 1])
ROW_SIZE = {AF_INET: 24, AF_INET6: 56}
WEBSOCKET_GUID = "258EAFA5-E914-47DA-95CA-C5AB0DC85B11"


class Refused(Exception):
    """A request to the browser was refused before any connection: its identity or destination did not hold."""


# ---- the providers ------------------------------------------------------------------------------------------------------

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


def _listener_table(family):
    """One raw MIB_TCP(6)TABLE_OWNER_PID of listeners, or None when it cannot be read."""
    iphlpapi = ctypes.WinDLL("iphlpapi")
    get_table = iphlpapi.GetExtendedTcpTable
    get_table.restype = ctypes.c_uint32
    get_table.argtypes = (ctypes.c_void_p, ctypes.POINTER(ctypes.c_uint32), ctypes.c_int, ctypes.c_uint32,
                          ctypes.c_int, ctypes.c_uint32)
    size = ctypes.c_uint32(0)
    get_table(None, ctypes.byref(size), 0, family, TCP_TABLE_OWNER_PID_LISTENER, 0)
    for _ in range(4):
        if size.value == 0:
            return None
        buffer = ctypes.create_string_buffer(size.value)
        result = get_table(buffer, ctypes.byref(size), 0, family, TCP_TABLE_OWNER_PID_LISTENER, 0)
        if result == ERROR_INSUFFICIENT_BUFFER:
            continue
        if result != 0:
            return None
        return buffer.raw[:size.value]
    return None


def loopback_listener_owners(port):
    """The pids owning every listener a connection to 127.0.0.1:<port> could reach, from BOTH tables, sorted; None
    when either table cannot be read or is incomplete."""
    return combine_owners(listener_owners_in_table(_listener_table(AF_INET), port, AF_INET),
                          listener_owners_in_table(_listener_table(AF_INET6), port, AF_INET6))


def combine_owners(*families):
    """The union of each address family's owners, or None when ANY family's is unknown."""
    owners = set()
    for found in families:
        if found is None:
            return None
        owners.update(found)
    return sorted(owners)


def listener_owners_in_table(raw, port, family=AF_INET):
    """Parse a listener table, or None when it is missing or INCOMPLETE (its count claims more rows than it holds).

    MIB_TCPROW_OWNER_PID is six DWORDs: state, local address, local port, remote address, remote port, pid.
    MIB_TCP6ROW_OWNER_PID is a 16-byte local address, its scope, the local port, a 16-byte remote address, its scope,
    the remote port, the state and the pid. A port is the low 16 bits in network order. A connection to 127.0.0.1 can
    reach an IPv4 listener on 127.0.0.1 or 0.0.0.0, and an IPv6 listener on [::] (a dual-stack socket) or
    ::ffff:127.0.0.1, which is what the C# provider (ListenerOwnership.cs) counts too. Pure, so tests build tables in
    memory."""
    if raw is None or len(raw) < 4:
        return None
    (count,) = struct.unpack_from("<I", raw, 0)
    row = ROW_SIZE[family]
    if len(raw) < 4 + count * row:
        return None   # an incomplete table: who else holds the port cannot be ruled out
    owners = set()
    for index in range(count):
        offset = 4 + index * row
        if family == AF_INET:
            local_address = raw[offset + 4:offset + 8]
            (raw_port,) = struct.unpack_from("<I", raw, offset + 8)
            (pid,) = struct.unpack_from("<I", raw, offset + 20)
            reaches = local_address in (LOOPBACK, ANY)
        else:
            local_address = raw[offset:offset + 16]
            (raw_port,) = struct.unpack_from("<I", raw, offset + 20)
            (pid,) = struct.unpack_from("<I", raw, offset + 52)
            reaches = local_address in (ANY6, MAPPED_LOOPBACK6)
        local_port = ((raw_port & 0xFF) << 8) | ((raw_port >> 8) & 0xFF)
        if local_port == port and reaches:
            owners.add(pid)
    return sorted(owners)


class WindowsOwnership:
    """The real answers, from Windows."""

    def listener_owners(self, port):
        return loopback_listener_owners(port)

    def creation_filetime(self, pid):
        return creation_filetime(pid)


# ---- readiness ----------------------------------------------------------------------------------------------------------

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


# ---- the direct transports ----------------------------------------------------------------------------------------------

def direct_http(method, port, path, timeout):
    """(status, body) from 127.0.0.1:<port>, on a connection to exactly that address: http.client follows no redirect
    and reads no proxy setting, so a 3xx comes back as a 3xx and nothing else is contacted."""
    connection = http.client.HTTPConnection("127.0.0.1", port, timeout=timeout)
    try:
        connection.request(method, path)
        response = connection.getresponse()
        return response.status, response.read()
    finally:
        connection.close()


class DirectWebSocket:
    """A minimal RFC 6455 client on a socket opened to exactly 127.0.0.1:<port>. Text frames out, masked; text frames
    in, reassembled; ping answered; close ends it. The handshake requires a 101, the upgrade tokens and the accept key.
    It opens one direct connection and follows no redirect."""

    def __init__(self, port, path, timeout):
        self._socket = socket.create_connection(("127.0.0.1", port), timeout=timeout)
        try:
            key = base64.b64encode(os.urandom(16)).decode("ascii")
            request = ("GET %s HTTP/1.1" + "\r\n" + "Host: 127.0.0.1:%d" + "\r\n" + "Upgrade: websocket" + "\r\n"
                       + "Connection: Upgrade" + "\r\n" + "Sec-WebSocket-Key: %s" + "\r\n"
                       + "Sec-WebSocket-Version: 13" + "\r\n" + "\r\n") % (path, port, key)
            self._socket.sendall(request.encode("ascii"))
            head = b""
            while b"\r\n\r\n" not in head:
                chunk = self._socket.recv(4096)
                if not chunk:
                    raise ConnectionError("the WebSocket handshake ended early")
                head += chunk
                if len(head) > 65536:
                    raise ConnectionError("the WebSocket handshake answer is too long")
            head, self._pending = head.split(b"\r\n\r\n", 1)
            lines = head.decode("latin-1").split("\r\n")
            status = lines[0].split(" ")
            if len(status) < 2 or status[1] != "101":
                raise ConnectionError("the WebSocket handshake answered %r, not 101; no redirect is followed" % lines[0])
            expected = base64.b64encode(hashlib.sha1((key + WEBSOCKET_GUID).encode("ascii")).digest()).decode("ascii")
            headers = {}
            for line in lines[1:]:
                name, separator, value = line.partition(":")
                if separator:
                    headers.setdefault(name.lower(), []).append(value.strip(" \t"))
            if headers.get("sec-websocket-accept") != [expected]:
                raise ConnectionError("the WebSocket handshake did not accept this key")
            for name, required in (("upgrade", "websocket"), ("connection", "upgrade")):
                if not any(token.strip(" \t").lower() == required
                           for value in headers.get(name, []) for token in value.split(",")):
                    raise ConnectionError(f"the WebSocket handshake lacks the {required} token in {name}")
        except BaseException:
            self._socket.close()
            raise

    def _read(self, count):
        while len(self._pending) < count:
            chunk = self._socket.recv(65536)
            if not chunk:
                raise ConnectionError("the WebSocket closed")
            self._pending += chunk
        data, self._pending = self._pending[:count], self._pending[count:]
        return data

    def _frame(self, opcode, payload):
        header = bytes([0x80 | opcode])
        length = len(payload)
        if length < 126:
            header += bytes([0x80 | length])
        elif length < 65536:
            header += bytes([0x80 | 126]) + struct.pack(">H", length)
        else:
            header += bytes([0x80 | 127]) + struct.pack(">Q", length)
        mask = os.urandom(4)
        masked = bytes(byte ^ mask[index % 4] for index, byte in enumerate(payload))
        self._socket.sendall(header + mask + masked)

    def send(self, text):
        self._frame(0x1, text.encode("utf-8"))

    def recv(self):
        message = b""
        while True:
            first, second = self._read(2)
            opcode, final = first & 0x0F, bool(first & 0x80)
            length = second & 0x7F
            if length == 126:
                (length,) = struct.unpack(">H", self._read(2))
            elif length == 127:
                (length,) = struct.unpack(">Q", self._read(8))
            mask = self._read(4) if second & 0x80 else None
            payload = self._read(length)
            if mask:
                payload = bytes(byte ^ mask[index % 4] for index, byte in enumerate(payload))
            if opcode == 0x8:
                raise ConnectionError("the WebSocket was closed by the browser")
            if opcode == 0x9:
                self._frame(0xA, payload)
                continue
            if opcode == 0xA:
                continue
            message += payload
            if final:
                return message.decode("utf-8")

    def close(self):
        try:
            self._frame(0x8, b"")
        except OSError:
            pass
        finally:
            self._socket.close()


# ---- the one transport --------------------------------------------------------------------------------------------------

class BrowserLink:
    """Every HTTP and WebSocket request the harness sends to the browser it launched, cleanup included.

    It carries the child's captured identity (pid and creation time) and re-proves it before EVERY connection
    (verify), and it accepts no destination but 127.0.0.1:<port>, a URL that discovery handed back included
    (destination). Refused is raised before anything is opened. http and websocket are the direct transports unless a
    test injects recording ones; ownership is WindowsOwnership unless a test injects a changing in-memory one."""

    def __init__(self, port, pid, created, ownership=None, http=None, websocket=None):
        self.port = port
        self.pid = pid
        self.created = created
        self.ownership = ownership if ownership is not None else WindowsOwnership()
        self.http = http if http is not None else direct_http
        self.websocket = websocket if websocket is not None else DirectWebSocket

    def verify(self):
        """The child is alive with its captured creation time, and is the only owner of the port's listeners."""
        created = self.ownership.creation_filetime(self.pid)
        if created is None:
            raise Refused("the browser this run launched (pid %d) is no longer running" % self.pid)
        if created != self.created:
            raise Refused("pid %d is no longer the browser this run launched (another creation time)" % self.pid)
        owners = self.ownership.listener_owners(self.port)
        if owners is None:
            raise Refused("the listener tables could not be read in full, so who holds port %d is unknown" % self.port)
        if owners != [self.pid]:
            raise Refused("port %d is held by pid(s) %s, not only by the browser this run launched (pid %d)" % (
                self.port, ", ".join(str(owner) for owner in owners) or "none", self.pid))

    def destination(self, url, scheme):
        """The path of <url>, provided it names exactly <scheme>://127.0.0.1:<port>; Refused otherwise."""
        parts = urllib.parse.urlsplit(url)
        try:
            port = parts.port
        except ValueError:
            port = None
        if (parts.scheme != scheme or parts.hostname != "127.0.0.1" or port != self.port or parts.username is not None
                or parts.password is not None):
            raise Refused("%r is not the launched browser's %s://127.0.0.1:%d" % (url, scheme, self.port))
        return (parts.path or "/") + ("?" + parts.query if parts.query else "")

    def request(self, path_or_url, method="GET", timeout=3):
        """The body of a 200 answer; Refused before connecting, or an error for any other status (a 3xx included,
        which is never followed)."""
        url = path_or_url if "://" in path_or_url else "http://127.0.0.1:%d%s" % (self.port, path_or_url)
        path = self.destination(url, "http")
        self.verify()
        status, body = self.http(method, self.port, path, timeout)
        if status != 200:
            raise ConnectionError("HTTP %d from %s; a redirect is not followed" % (status, path))
        return body

    def http_json(self, path_or_url, method="GET", timeout=3):
        return json.loads(self.request(path_or_url, method, timeout).decode("utf-8"))

    def call(self, ws_url, method, params):
        """One CDP command on its own WebSocket, to a URL discovery handed back, checked like any other."""
        path = self.destination(ws_url, "ws")
        self.verify()
        connection = self.websocket(self.port, path, 5)
        try:
            connection.send(json.dumps({"id": 1, "method": method, "params": params}))
            while True:
                reply = json.loads(connection.recv())
                if reply.get("id") == 1:
                    return reply.get("result", {})
        finally:
            connection.close()

    def new_tab(self):
        return self.http_json("/json/new", method="PUT")

    def close_tab(self, target_id):
        self.request("/json/close/%s" % urllib.parse.quote(str(target_id), safe=""))
