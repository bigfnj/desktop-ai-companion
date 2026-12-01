"""docs/agentflow/agentflow_child_identity.py: the card-queue harness's readiness is the launched browser's, not the port's.

Codex B's review of the AgentFlow guard: the harness accepted any answer on its chosen port as "my browser is ready",
whoever was listening. readiness() is pure, so every state is driven here in memory: the running child alone owning the
listener is ready; nobody yet is a wait; another owner, a shared listener, an unreadable table, or a child that has exited
refuses. The one Windows witness reads this test process's OWN listener and its own creation time and connects nowhere.

    python -m unittest tests.test_agentflow_child_identity        (from the repository root)

Run by hand, like the harness it covers; tests/run_mutation_capture_checks.py lists only the mutation infrastructure's
own tests.
"""

import os
import socket
import struct
import sys
import unittest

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


if __name__ == "__main__":
    unittest.main()
