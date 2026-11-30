"""System-only unit coverage; real descriptor roles are covered by descriptor_controls."""
import ctypes
from pathlib import Path
import sys
import unittest
from unittest.mock import patch
sys.path.insert(0, str(Path(__file__).resolve().parent))
import audit

class FakeCall:
    def __init__(self, replies):
        self.replies = iter(replies)
        self.sizes = []
    def __call__(self, pid, flavor, arg, buf, size):
        self.sizes.append(size)
        reply = next(self.replies)
        if reply == 'full':
            return size
        if reply == 'oversize':
            return size + 8
        if isinstance(reply, list):
            for item, fd in zip(buf, reply):
                item.fd = fd
            return len(reply) * 8
        return reply

class InventoryTests(unittest.TestCase):
    def run_inventory(self, replies):
        call = FakeCall(replies)
        lib = type('Lib', (), {'proc_pidinfo': call})()
        with patch.object(ctypes, 'CDLL', return_value=lib):
            result = audit.inventory()
        return result, call
    def test_grows_and_sorts_complete_inventory(self):
        result, call = self.run_inventory(['full', 'full', [90, 5, 0, 4, 1, 3, 2]])
        self.assertEqual(result, [0, 1, 2, 3, 4, 5, 90])
        self.assertEqual(call.sizes, [512, 1024, 2048])
    def test_malformed_lengths_fail_closed(self):
        for reply in [0, -1, 1, 7, 'oversize']:
            with self.subTest(reply=reply), self.assertRaisesRegex(RuntimeError, 'cannot inventory'):
                self.run_inventory([reply])
    def test_growth_is_bounded(self):
        with self.assertRaisesRegex(RuntimeError, 'overflow'):
            self.run_inventory(['full'] * 15)
    def test_fd_set_rejected_before_role_inspection(self):
        for fds in [[], list(range(5)), list(range(7)), [0,1,2,3,4,5,90], [0,1,2,3,4,4], [-1,0,1,2,3,4]]:
            with self.subTest(fds=fds), patch.object(audit, 'inventory', return_value=fds), patch.object(audit.os, 'fstat') as role:
                with self.assertRaisesRegex(RuntimeError, 'unexpected descriptors'):
                    audit.audit('/nonexistent/not-accessed')
                role.assert_not_called()
if __name__ == '__main__':
    unittest.main()
