"""Synthetic OS-pipe integration; Python is only a fixed fake peer, not MCP transport."""
import base64
import fcntl
import json
import os
from pathlib import Path
import resource
import select
import signal
import struct
import subprocess
import tempfile
import time
import unittest
from unittest.mock import patch
import zlib

import ownership

HERE = Path(__file__).resolve().parent


def remap(reader, writer, witness, output):
    resource.setrlimit(resource.RLIMIT_CORE, (0, 0))
    # Snapshot before dup2: source descriptors can collide with fixed ABI slots.
    saved = [fcntl.fcntl(fd, fcntl.F_DUPFD, 100) for fd in (reader, writer, witness, output)]
    for src, dst in zip(saved, (3, 4, 5, 1)):
        os.dup2(src, dst, inheritable=True)
    null = os.open(os.devnull, os.O_RDWR)
    os.dup2(null, 0)
    os.dup2(null, 2)
    os.closerange(6, resource.getrlimit(resource.RLIMIT_NOFILE)[0])


def result(mode):
    if mode == 'refused':
        return dict(isError=True, content=[dict(type='text', text='synthetic refusal')])
    def chunk(kind, data):
        return struct.pack('!I', len(data)) + kind + data + struct.pack('!I', zlib.crc32(kind + data))
    png = b'\x89PNG\r\n\x1a\n' + chunk(b'IHDR', struct.pack('!IIBBBBB', 2, 3, 8, 6, 0, 0, 0))
    png += chunk(b'IDAT', zlib.compress(b'\0' * 27)) + chunk(b'IEND', b'')
    if mode == 'corrupt_png':
        png = png[:-12]  # valid header; full decoder must reject missing IEND
    meta = dict(pid=123, window_id=456, screenshot_width=2, screenshot_height=3,
                screenshot_scale=1, screenshot_frame_valid=True, capture_id='synthetic',
                snapshot_id='synthetic', tree_markdown='CERCANO_SYNTHETIC_OBSERVATION_7F42', elements_complete=True)
    if mode == 'missing_marker':
        meta['tree_markdown'] = 'synthetic'
    return dict(content=[dict(type='image', mimeType='image/png', data=base64.b64encode(png).decode())], structuredContent=meta)


def peer(mode):
    # Exact scripted sequence; bounded fixture reads and no forwarding/logging.
    with os.fdopen(3, 'rb', buffering=0) as r, os.fdopen(4, 'wb', buffering=0) as w:
        def receive(method):
            msg = json.loads(r.readline(65536))
            if msg.get('method') != method:
                os._exit(2)
            return msg
        def send(msg):
            w.write(json.dumps(msg).encode() + b'\n')
        init = receive('initialize')
        if mode in ('worker_exit', 'worker_kill', 'worker_stall'):
            if mode == 'worker_exit':
                w.close()  # Go initialization sees EOF and exits nonzero.
            else:
                os.write(1, b'peer_ready\n')  # Go has issued initialize.
            while True:
                signal.pause()
        if mode == 'malformed_init':
            w.write(b'{invalid\n')
        else:
            send(dict(jsonrpc='2.0', id=init['id'], result=dict(protocolVersion='2025-06-18', capabilities={'tools': {}}, serverInfo={'name': 'synthetic', 'version': '1'})))
            receive('notifications/initialized')
            call = receive('tools/call')
            if call['params']['name'] != 'get_window_state':
                os._exit(2)
            if mode not in ('deadline', 'stall'):
                send(dict(jsonrpc='2.0', id=call['id'], result={} if mode == 'malformed_result' else result(mode)))
        # Peer deliberately remains alive even when worker closes streams.
        while True:
            signal.pause()


def run_case(binary, mode):
    a, b = os.pipe()  # worker -> peer
    c, d = os.pipe()  # peer -> worker
    out, output = os.pipe()
    fds = (a, b, c, d, out, output)
    transport = worker = None
    valid = False
    try:
        def fake(witness):
            remap(a, d, witness, output)
            peer(mode)
        transport = ownership.Owned(fake)
        def execute(witness):
            remap(c, b, witness, output)
            os.execve(str(binary), [str(binary), '--synthetic-pipes'], dict(os.environ, GOTRACEBACK='none'))
        worker = ownership.Owned(execute)
        for fd in (a, b, c, d, output):
            os.close(fd)
        fds = (out,)
        if mode in ('worker_kill', 'worker_stall'):
            if not select.select([out], [], [], 1)[0] or os.read(out, 64) != b'peer_ready\n':
                raise RuntimeError('synthetic_readiness_failed')
            # PID is retained by sole reaper; this is the exec'd Go process.
            os.kill(worker.pid, signal.SIGKILL if mode == 'worker_kill' else signal.SIGSTOP)
        deadline = time.monotonic() + (0.15 if mode == 'deadline' else 3)
        while time.monotonic() < deadline:
            if worker.observe(min(0.02, max(0, deadline-time.monotonic()))):
                if select.select([out], [], [], 0)[0]:
                    valid = os.read(out, 64) == b'synthetic_validated\n'
                break
        # No waitpid/poll before finish sends the final group signal.
    finally:
        try:
            if worker is not None and transport is not None:
                passed = ownership.finish(worker, transport, valid)
            elif transport is not None:
                transport.close()
        finally:
            for fd in fds:
                os.close(fd)
    return passed, worker, transport


@unittest.skipUnless(hasattr(select, 'kqueue'), 'Darwin kqueue required')
class PipesTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.temp = tempfile.TemporaryDirectory()
        cls.binary = Path(cls.temp.name) / 'synthetic-worker'
        env = dict(os.environ, GOPROXY='off', GOSUMDB='off', GOTOOLCHAIN='local', GOWORK='off')
        p = subprocess.run(['go', 'build', '-mod=readonly', '-o', str(cls.binary), '.'], cwd=HERE,
                           env=env, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, timeout=90)
        if p.returncode:
            cls.temp.cleanup()
            raise RuntimeError('synthetic_build_failed')

    @classmethod
    def tearDownClass(cls):
        cls.temp.cleanup()

    def test_validation_cannot_override_cleanup_failure(self):
        close = ownership.Owned.close
        def failed(owner, *args, **kwargs):
            close(owner, *args, **kwargs)
            raise ownership.CleanupFailed()
        with patch.object(ownership.Owned, "close", failed):
            passed, worker, transport = run_case(self.binary, "success")
        self.assertFalse(passed)
        self.assertTrue(worker.reaped and transport.reaped)

    def test_matrix(self):
        def stall(_):
            while True:
                signal.pause()
        sentinel = ownership.Owned(stall)
        try:
            for mode in ('success', 'malformed_init', 'malformed_result', 'refused', 'missing_marker', 'corrupt_png',
                         'worker_exit', 'worker_kill', 'worker_stall', 'stall', 'deadline'):
                with self.subTest(mode=mode):
                    start = time.monotonic()
                    passed, worker, transport = run_case(self.binary, mode)
                    self.assertEqual(passed, mode == 'success')
                    self.assertTrue(worker.result and transport.result)
                    self.assertTrue(worker.reaped and transport.reaped)
                    self.assertLess(time.monotonic()-start, 5)
                    self.assertFalse(sentinel.observe(0))
        finally:
            sentinel.close()


if __name__ == '__main__':
    unittest.main()
