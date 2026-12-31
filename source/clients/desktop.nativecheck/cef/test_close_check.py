import subprocess
import tempfile
import unittest
from pathlib import Path
from unittest.mock import patch

from close_check import cleanup


class CleanupTests(unittest.TestCase):
    def setUp(self):
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.root = Path(tmp.name) / 'run'
        self.app = Path(tmp.name) / 'Test.app'
        self.app.mkdir()
        (self.root / 'cef-check-test').mkdir(parents=True)

    def test_only_removes_owned_directory_after_group_exits(self):
        with subprocess.Popen(['/bin/sleep', '1'], start_new_session=True) as proc:
            with self.assertRaises(RuntimeError):
                cleanup(self.root, self.app, proc.pid, limit=0)
            self.assertTrue(self.root.exists())
        self.assertEqual(cleanup(self.root, self.app, proc.pid), 1)
        self.assertFalse(self.root.exists())
        self.assertTrue(self.app.exists())

    def test_detached_helper_blocks_cleanup(self):
        listing = f'123 {self.app}/Contents/Frameworks/Test Helper\n'
        with patch('close_check.sp.check_output', return_value=listing):
            with self.assertRaises(RuntimeError):
                cleanup(self.root, self.app, 222, limit=0)
        self.assertTrue(self.root.exists())

    def test_missing_process_list_preserves_profile(self):
        with patch('close_check.sp.check_output', return_value=''):
            with self.assertRaises(RuntimeError):
                cleanup(self.root, self.app, 222)
        self.assertTrue(self.root.exists())
