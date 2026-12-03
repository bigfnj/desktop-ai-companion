"""docs/agentflow/agentflow_child_identity.py: the card-queue harness's readiness is the launched browser's, not the port's.

Codex B's review of the AgentFlow guard: the harness accepted any answer on its chosen port as "my browser is ready",
whoever was listening. readiness() is pure, so every state is driven here in memory: the running child alone owning the
listener is ready; nobody yet is a wait; another owner, a shared listener, an unreadable table, or a child that has exited
refuses. The one Windows witness reads this test process's OWN listener and its own creation time and connects nowhere.

And its second review: readiness at startup is not enough, because the harness keeps creating, driving and closing tabs
for the whole run. BrowserLink, the one transport for all of it, is driven here through its real calls (new_tab, call,
close_tab, http_json) with a RECORDING transport and CHANGING in-memory ownership: what it sends while the child holds,
and that it sends nothing once the child has exited or its pid names another process, once another owner appears or the
tables cannot be read, or when discovery hands back a URL that is not the browser's own 127.0.0.1:<port>, cleanup
included. Both listener families and an incomplete table are parsed from bytes built here. The direct transports run only
against in-process loopback servers: HTTP follows no redirect and ignores a proxy setting, and the WebSocket client
completes a round trip and refuses a 302 handshake.

    python -m unittest tests.test_agentflow_child_identity        (from the repository root)

Run by hand, like the harness it covers; tests/run_mutation_capture_checks.py lists only the mutation infrastructure's
own tests.
"""

import base64
import hashlib
import http.server
import json
import os
import socket
import struct
import sys
import threading
import unittest
from unittest.mock import Mock, patch

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, os.path.join(os.path.dirname(HERE), "docs", "agentflow"))

import agentflow_child_identity as identity  # noqa: E402

CHILD = 4242


class Readiness(unittest.TestCase):
    def test_ready_only_while_the_running_child_alone_owns_the_port(self):
        self.assertEqual(identity.readiness(True, [CHILD], CHILD), "ready")

    def test_nobody_listening_yet_is_a_wait(self):
        self.assertEqual(identity.readiness(True, [], CHILD), "wait")

    def test_unowned_another_process_holding_the_port_refuses(self):
        self.assertTrue(identity.readiness(True, [777], CHILD).startswith("refuse"))

    def test_unowned_a_listener_shared_with_another_process_refuses(self):
        self.assertTrue(identity.readiness(True, [CHILD, 7777], CHILD).startswith("refuse"))

    def test_unowned_an_unreadable_listener_table_refuses(self):
        self.assertTrue(identity.readiness(True, None, CHILD).startswith("refuse"))

    def test_expired_a_child_that_has_exited_refuses_whatever_the_table_says(self):
        self.assertTrue(identity.readiness(False, [CHILD], CHILD).startswith("refuse"))


def _row(address, port, pid):
    raw_port = ((port & 0xFF) << 8) | ((port >> 8) & 0xFF)
    return struct.pack("<I", 2) + bytes(address) + struct.pack("<IIII", raw_port, 0, 0, pid)


class ListenerTable(unittest.TestCase):
    def test_loopback_and_any_listeners_on_the_port_are_its_owners_and_nothing_else(self):
        rows = [_row([127, 0, 0, 1], 51001, 10), _row([0, 0, 0, 0], 51001, 11), _row([10, 0, 0, 5], 51001, 12),
                _row([127, 0, 0, 1], 51002, 13), _row([127, 0, 0, 2], 51001, 14)]
        table = struct.pack("<I", len(rows)) + b"".join(rows)
        self.assertEqual(identity.listener_owners_in_table(table, 51001), [10, 11])
        self.assertEqual(identity.listener_owners_in_table(table, 51003), [])


class Record(unittest.TestCase):
    def test_the_record_is_the_one_agentflow_parses(self):
        self.assertEqual(identity.allowance_record(51001, CHILD, 133000000000000000), "51001:4242:133000000000000000")


@unittest.skipUnless(sys.platform == "win32", "reads the Windows listener table and process times")
class WindowsWitness(unittest.TestCase):
    def test_this_process_owns_a_listener_it_opened_and_is_alive(self):
        listener = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
        listener.bind(("127.0.0.1", 0))
        listener.listen(1)
        try:
            self.assertEqual(identity.loopback_listener_owners(listener.getsockname()[1]), [os.getpid()])
        finally:
            listener.close()
        self.assertIsInstance(identity.creation_filetime(os.getpid()), int)
        self.assertIsNone(identity.creation_filetime(2 ** 31 - 1))


# ---- the one transport: every request after readiness, cleanup included (Codex B's review of 0f3a3027) -------------------

PORT = 51001
BORN = 133000000000000000


class ChangingOwnership:
    """Who owns which listener and which process is alive, changed by the test between calls."""

    def __init__(self):
        self.owners = {PORT: [CHILD]}
        self.created = {CHILD: BORN}
        self.unreadable = False

    def listener_owners(self, port):
        return None if self.unreadable else sorted(self.owners.get(port, []))

    def creation_filetime(self, pid):
        return self.created.get(pid)


class RecordingTransport:
    """Records every HTTP request and WebSocket the link opens; answers like a browser's DevTools endpoint."""

    def __init__(self):
        self.requests = []
        self.sockets = []
        self.sent = []
        self.discovered = "ws://127.0.0.1:%d/devtools/page/T1" % PORT
        self.status = 200

    def http(self, method, port, path, timeout):
        self.requests.append((method, port, path))
        if path == "/json/new":
            return self.status, json.dumps({"id": "T1", "webSocketDebuggerUrl": self.discovered}).encode("utf-8")
        return self.status, b"Target is closing" if path.startswith("/json/close/") else b"{}"

    def websocket(self, port, path, timeout):
        self.sockets.append((port, path))
        recorder = self

        class Connection:
            def __init__(self):
                self.replies = [json.dumps({"method": "Target.targetInfoChanged", "params": {}}),
                                json.dumps({"id": 1, "result": {"answered": True}})]

            def send(self, text):
                recorder.sent.append(json.loads(text))

            def recv(self):
                return self.replies.pop(0)

            def close(self):
                pass

        return Connection()


def _link():
    ownership, transport = ChangingOwnership(), RecordingTransport()
    link = identity.BrowserLink(PORT, CHILD, BORN, ownership=ownership, http=transport.http,
                                websocket=transport.websocket)
    return link, ownership, transport


class BrowserLinkCalls(unittest.TestCase):
    def test_positive_a_tab_is_created_driven_and_closed_while_the_child_holds(self):
        link, _, transport = _link()
        target = link.new_tab()
        self.assertEqual(link.call(target["webSocketDebuggerUrl"], "Page.navigate", {"url": "about:blank"}),
                         {"answered": True})
        link.close_tab(target["id"])
        self.assertEqual(transport.requests, [("PUT", PORT, "/json/new"), ("GET", PORT, "/json/close/T1")])
        self.assertEqual(transport.sockets, [(PORT, "/devtools/page/T1")])
        self.assertEqual(transport.sent[0]["method"], "Page.navigate")

    def test_expired_the_child_exits_mid_run_so_commands_and_cleanup_send_nothing(self):
        link, ownership, transport = _link()
        target = link.new_tab()
        ownership.created[CHILD] = None
        self.assertRaises(identity.Refused, link.call, target["webSocketDebuggerUrl"], "Page.navigate", {})
        self.assertRaises(identity.Refused, link.close_tab, target["id"])
        self.assertEqual(transport.requests, [("PUT", PORT, "/json/new")])
        self.assertEqual(transport.sockets, [])

    def test_expired_the_pid_now_names_another_process_so_nothing_is_sent(self):
        link, ownership, transport = _link()
        ownership.created[CHILD] = BORN + 1
        self.assertRaises(identity.Refused, link.new_tab)
        self.assertRaises(identity.Refused, link.close_tab, "T1")
        self.assertEqual(transport.requests, [])

    def test_unowned_another_owner_beside_the_child_refuses_before_connecting(self):
        link, ownership, transport = _link()
        ownership.owners[PORT] = [CHILD, 7777]
        self.assertRaises(identity.Refused, link.new_tab)
        self.assertEqual(transport.requests, [])

    def test_unowned_unreadable_listener_tables_refuse_before_connecting(self):
        link, ownership, transport = _link()
        ownership.unreadable = True
        self.assertRaises(identity.Refused, link.new_tab)
        self.assertEqual(transport.requests, [])

    def test_discovery_a_websocket_url_on_another_port_is_refused(self):
        link, _, transport = _link()
        transport.discovered = "ws://127.0.0.1:%d/devtools/page/T1" % (PORT + 1)
        target = link.new_tab()
        self.assertRaises(identity.Refused, link.call, target["webSocketDebuggerUrl"], "Page.navigate", {})
        self.assertEqual(transport.sockets, [])

    def test_discovery_a_websocket_url_on_another_host_is_refused(self):
        link, _, transport = _link()
        for discovered in ("ws://localhost:%d/devtools/page/T1" % PORT, "ws://[::1]:%d/devtools/page/T1" % PORT,
                           "ws://10.0.0.5:%d/devtools/page/T1" % PORT):
            self.assertRaises(identity.Refused, link.call, discovered, "Page.navigate", {})
        self.assertRaises(identity.Refused, link.call, "wss://127.0.0.1:%d/x" % PORT, "Page.navigate", {})
        self.assertRaises(identity.Refused, link.call, "ws://u@127.0.0.1:%d/x" % PORT, "Page.navigate", {})
        self.assertEqual(transport.sockets, [])

    def test_a_non_200_answer_is_an_error_and_never_followed(self):
        link, _, transport = _link()
        transport.status = 302
        self.assertRaises(ConnectionError, link.http_json, "/json/version")
        self.assertEqual(transport.requests, [("GET", PORT, "/json/version")])


class HarnessCallBoundaries(unittest.TestCase):
    """The harness's own helpers (open_page, call, close_tab), imported from agentflow_card_queue_check itself, with
    its LINK pointed at a recording BrowserLink: what a scenario and its cleanup send goes through the checked transport."""

    def setUp(self):
        import agentflow_card_queue_check as harness
        self.harness = harness
        self.saved = harness.LINK
        self.link, self.ownership, self.transport = _link()
        evaluated = self.transport.websocket

        def websocket(port, path, timeout):
            connection = evaluated(port, path, timeout)
            state = json.dumps({"scenario": "queue", "done": False})
            connection.replies = [json.dumps({"id": 1, "result": {"result": {"value": state}}})] * 4
            return connection

        self.link.websocket = websocket
        harness.LINK = self.link

    def tearDown(self):
        self.harness.LINK = self.saved

    def test_positive_a_scenario_tab_is_opened_and_closed_through_the_link(self):
        target, ws_url = self.harness.open_page(PORT, "http://127.0.0.1:1/index.html", "queue")
        self.harness.close_tab(target["id"])
        self.assertEqual(ws_url, "ws://127.0.0.1:%d/devtools/page/T1" % PORT)
        self.assertEqual(self.transport.requests, [("PUT", PORT, "/json/new"), ("GET", PORT, "/json/close/T1")])
        self.assertEqual([sent["method"] for sent in self.transport.sent], ["Page.navigate", "Runtime.evaluate"])

    def test_expired_cleanup_after_the_child_exits_sends_nothing(self):
        target, _ = self.harness.open_page(PORT, "http://127.0.0.1:1/index.html", "queue")
        self.ownership.created[CHILD] = None
        self.harness.close_tab(target["id"])
        self.assertRaises(identity.Refused, self.harness.page_state, "ws://127.0.0.1:%d/devtools/page/T1" % PORT)
        self.assertEqual(self.transport.requests, [("PUT", PORT, "/json/new")])


def _row6(address, port, pid):
    raw_port = ((port & 0xFF) << 8) | ((port >> 8) & 0xFF)
    return bytes(address) + struct.pack("<II", 0, raw_port) + bytes(16) + struct.pack("<IIII", 0, 0, 2, pid)


class BothFamilies(unittest.TestCase):
    def test_ipv6_any_and_mapped_loopback_listeners_are_owners_and_ipv6_loopback_is_not(self):
        mapped = bytes(10) + bytes([0xFF, 0xFF, 127, 0, 0, 1])
        rows = [_row6(bytes(16), PORT, 21), _row6(mapped, PORT, 22), _row6(bytes(15) + bytes([1]), PORT, 23),
                _row6(bytes(16), PORT + 1, 24)]
        table = struct.pack("<I", len(rows)) + b"".join(rows)
        self.assertEqual(identity.listener_owners_in_table(table, PORT, identity.AF_INET6), [21, 22])

    def test_an_incomplete_table_of_either_family_is_unknown(self):
        four = struct.pack("<I", 3) + _row([127, 0, 0, 1], PORT, 10) + _row([127, 0, 0, 1], PORT, 11)
        six = struct.pack("<I", 2) + _row6(bytes(16), PORT, 21)
        self.assertIsNone(identity.listener_owners_in_table(four, PORT, identity.AF_INET))
        self.assertIsNone(identity.listener_owners_in_table(six, PORT, identity.AF_INET6))
        self.assertIsNone(identity.listener_owners_in_table(b"", PORT, identity.AF_INET))

    def test_owners_come_from_both_families_and_either_unknown_is_unknown(self):
        self.assertEqual(identity.combine_owners([10], [21]), [10, 21])
        self.assertIsNone(identity.combine_owners([10], None))
        self.assertIsNone(identity.combine_owners(None, [21]))


class _Counting(http.server.BaseHTTPRequestHandler):
    hits = None

    def do_GET(self):
        type(self).hits.append(self.path)
        if type(self).redirect_to:
            self.send_response(302)
            self.send_header("Location", type(self).redirect_to)
        else:
            self.send_response(200)
        self.send_header("Content-Length", "2")
        self.end_headers()
        self.wfile.write(b"{}")

    def log_message(self, *args):
        pass


def _server(redirect_to=None):
    handler = type("Handler", (_Counting,), {"hits": [], "redirect_to": redirect_to})
    server = http.server.HTTPServer(("127.0.0.1", 0), handler)
    threading.Thread(target=server.serve_forever, daemon=True).start()
    return server, handler


class DirectTransports(unittest.TestCase):
    """The real direct transports against in-process loopback servers only: no browser, nothing else contacted."""

    def test_direct_http_follows_no_redirect_and_reads_no_proxy_setting(self):
        elsewhere, elsewhere_hits = _server()
        bouncer, _ = _server("http://127.0.0.1:%d/json/version" % elsewhere.server_address[1])
        plain, plain_hits = _server()
        saved = {name: os.environ.get(name) for name in ("http_proxy", "HTTP_PROXY")}
        try:
            os.environ["http_proxy"] = os.environ["HTTP_PROXY"] = "http://127.0.0.1:9/"
            status, _ = identity.direct_http("GET", bouncer.server_address[1], "/json/version", 3)
            self.assertEqual(status, 302)
            self.assertEqual(elsewhere_hits.hits, [])
            status, body = identity.direct_http("GET", plain.server_address[1], "/json/version", 3)
            self.assertEqual((status, body), (200, b"{}"))
            self.assertEqual(plain_hits.hits, ["/json/version"])
        finally:
            for name, value in saved.items():
                if value is None:
                    os.environ.pop(name, None)
                else:
                    os.environ[name] = value
            for server in (elsewhere, bouncer, plain):
                server.shutdown()
                server.server_close()

    def test_direct_websocket_round_trip_and_no_redirect(self):
        def serve(listener, answer):
            connection, _ = listener.accept()
            with connection:
                head = b""
                while b"\r\n\r\n" not in head:
                    head += connection.recv(4096)
                key = [line.split(b":", 1)[1].strip() for line in head.split(b"\r\n")
                       if line.lower().startswith(b"sec-websocket-key:")][0]
                if answer == "redirect":
                    connection.sendall(b"HTTP/1.1 302 Found" + b"\r\n" + b"Location: ws://127.0.0.1:9/x" + b"\r\n"
                                       + b"Content-Length: 0" + b"\r\n" + b"\r\n")
                    return
                accept = base64.b64encode(hashlib.sha1(key + identity.WEBSOCKET_GUID.encode("ascii")).digest())
                connection.sendall(b"HTTP/1.1 101 Switching Protocols" + b"\r\n" + b"Upgrade: websocket" + b"\r\n"
                                   + b"Connection: Upgrade" + b"\r\n" + b"Sec-WebSocket-Accept: " + accept + b"\r\n"
                                   + b"\r\n")
                first, second = connection.recv(2)
                length = second & 0x7F
                mask = connection.recv(4)
                payload = bytes(byte ^ mask[index % 4] for index, byte in enumerate(connection.recv(length)))
                request = json.loads(payload.decode("utf-8"))
                reply = json.dumps({"id": request["id"], "result": {"echo": request["method"]}}).encode("utf-8")
                connection.sendall(bytes([0x81, len(reply)]) + reply)
                connection.recv(64)

        for answer in ("accept", "redirect"):
            listener = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
            listener.bind(("127.0.0.1", 0))
            listener.listen(1)
            port = listener.getsockname()[1]
            worker = threading.Thread(target=serve, args=(listener, answer), daemon=True)
            worker.start()
            ownership = ChangingOwnership()
            ownership.owners = {port: [CHILD]}
            link = identity.BrowserLink(port, CHILD, BORN, ownership=ownership)
            try:
                if answer == "accept":
                    self.assertEqual(link.call("ws://127.0.0.1:%d/devtools/page/T1" % port, "Page.enable", {}),
                                     {"echo": "Page.enable"})
                else:
                    self.assertRaises(ConnectionError, link.call, "ws://127.0.0.1:%d/devtools/page/T1" % port,
                                      "Page.enable", {})
            finally:
                worker.join(5)
                listener.close()

    def test_websocket_handshake_requires_both_complete_upgrade_tokens(self):
        nonce = bytes(range(16))
        key = base64.b64encode(nonce)
        accept = base64.b64encode(hashlib.sha1(key + identity.WEBSOCKET_GUID.encode("ascii")).digest())
        for headers, missing in (
                ([b"UpGrAdE: other, WebSocket", b"CONNECTION: keep-alive", b"Connection: UpGrAdE"], None),
                ([b"Upgrade: other", b"Upgrade: WEBSOCKET", b"Connection: keep-alive, Upgrade"], None),
                ([b"Upgrade: websocket", b"Connection: Upgrade", b"Connection: keep-alive"], None),
                ([b"Upgrade: websocket", b"Connection: Upgrade", b"Sec-WebSocket-Accept: wrong"], "did not accept this key"),
                ([b"Connection: Upgrade"], "websocket token in upgrade"),
                ([b"Upgrade: websocket"], "upgrade token in connection"),
                ([b"Upgrade: websockets", b"Connection: Upgrade"], "websocket token in upgrade"),
                ([b"Upgrade: websocket", b"Connection: x-upgrade"], "upgrade token in connection")):
            with self.subTest(headers=headers):
                sock = Mock()
                sock.recv.return_value = b"\r\n".join([b"HTTP/1.1 101 Switching Protocols", *headers,
                                                       b"Sec-WebSocket-Accept: " + accept, b"", b""])
                with patch.object(identity.socket, "create_connection", return_value=sock), \
                        patch.object(identity.os, "urandom", return_value=nonce):
                    if missing:
                        with self.assertRaisesRegex(ConnectionError, missing):
                            identity.DirectWebSocket(PORT, "/synthetic", 1)
                        self.assertEqual(sock.sendall.call_count, 1)
                        sock.close.assert_called_once()
                    else:
                        identity.DirectWebSocket(PORT, "/synthetic", 1).close()


if __name__ == "__main__":
    unittest.main()
