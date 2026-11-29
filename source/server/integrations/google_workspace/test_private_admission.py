"""Offline, real ASGI calls; no upstream imports or network permissions."""
import sys


def guard(event, args):
    if (event.startswith(("socket.connect", "socket.bind", "socket.getaddrinfo",
                          "socket.gethost", "socket.sendto", "subprocess.", "os.exec",
                          "os.spawn", "os.system"))
            or event == "socket.__new__" and args[1] != 1):
        raise RuntimeError("offline audit denial")
    if event == "open" and ((isinstance(args[1], str) and any(c in args[1] for c in "wax+"))
                            or isinstance(args[2], int) and args[2] & 3):
        raise RuntimeError("offline write denial")


sys.addaudithook(guard)
import asyncio
import base64
import copy
from dataclasses import FrozenInstanceError
import hashlib
import json
from pathlib import Path
import unittest
sys.path.insert(0, str(Path(__file__).resolve().parent))
import private_admission as p


class Tests(unittest.IsolatedAsyncioTestCase):
    def setUp(self):
        self.wall = 1000
        self.mono = 10
        self.owner = p._Owner(frozenset({"scope:a"}), wall=lambda: self.wall,
                              mono=lambda: self.mono, replay_capacity=2)
        self.calls = []
        self.body = b'{"hello": 1}'
        self.record = dict(version=1, bearer_sha256=hashlib.sha256(b"synthetic-secret").hexdigest(),
                           body_sha256=hashlib.sha256(self.body).hexdigest(),
                           endpoint="http://private.invalid/mcp", method="POST", target="/mcp",
                           session=None, protocol_headers={"mcp-protocol-version": None,
                           "content-type": "application/json", "accept": None}, nonce="n"*22,
                           generation="g"*22, credential_revision="r"*22, connection="c"*22,
                           client_id="trusted-client", subject="subject", email="me@example.invalid",
                           granted_scopes=["scope:a"], issued_at=1000, accept_until=1020,
                           token_expires_at=1100)

    async def app(self, scope, receive, send):
        a = p.current_admission()
        with self.assertRaises(FrozenInstanceError):
            a.subject = "bad"
        self.assertIsInstance(a.granted_scopes, frozenset)
        self.assertEqual(p._credential_token(), "synthetic-secret")
        self.assertFalse(any(k in (b"authorization", b"x-cercano-private-metadata") for k, v in scope["headers"]))
        self.assertEqual((await receive())["body"], self.body)
        await asyncio.sleep(0)
        self.assertIs(a, p.current_admission())
        self.calls.append(a)
        await send({"type": "http.response.start", "status": 204, "headers": []})
        await send({"type": "http.response.body", "body": b""})

    async def call(self, record=None, *, headers=None, body=None, scope_changes=None, app=None, raw=None):
        record = self.record if record is None else record
        encoded = base64.b64encode(json.dumps(record).encode() if raw is None else raw)
        scope = dict(type="http", scheme="http", method="POST", raw_path=b"/mcp", query_string=b"",
                     headers=[(b"host", b"private.invalid"), (b"authorization", b"Bearer synthetic-secret"),
                              (b"content-type", b"application/json"), (b"x-cercano-private-metadata", encoded)])
        if headers is not None:
            scope["headers"] = headers(scope["headers"])
        scope.update(scope_changes or {})
        sent = []
        async def receive():
            return {"type": "http.request", "body": self.body if body is None else body}
        async def send(message):
            sent.append(message)
        await p.PrivateAdmissionMiddleware(app or self.app, _owner=self.owner)(scope, receive, send)
        with self.assertRaises(p.AdmissionDenied):
            p.current_admission()
        if sent[0]["status"] == 403:
            self.assertEqual(sent[-1]["body"], b"private request rejected")
        return sent[0]["status"]

    async def test_success_replay_and_parallel(self):
        self.assertEqual(sorted(await asyncio.gather(self.call(), self.call())), [204, 403])
        self.assertEqual(len(self.calls), 1)

    async def test_parallel_isolation(self):
        other = copy.deepcopy(self.record)
        other.update(nonce="o"*22, granted_scopes=["scope:a", "scope:b"])
        self.assertEqual(await asyncio.gather(self.call(), self.call(other)), [204, 204])
        self.assertEqual({a.granted_scopes for a in self.calls},
                         {frozenset({"scope:a"}), frozenset({"scope:a", "scope:b"})})

    async def test_every_field_missing_or_wrong_type(self):
        for key in self.record:
            for replacement in ("missing", "wrong"):
                m = copy.deepcopy(self.record)
                if replacement == "missing":
                    del m[key]
                else:
                    m[key] = {} if key != "protocol_headers" else []
                with self.subTest(key=key, replacement=replacement):
                    self.assertEqual(await self.call(m), 403)
        self.assertEqual(self.calls, [])

    async def test_schema_strictness(self):
        variants = [{**self.record, "extra": 1}]
        for field in ("issued_at", "accept_until", "token_expires_at"):
            for value in (True, 1000.0, "1000", -1):
                variants.append({**self.record, field: value})
        for scopes in ([], ["scope:a", "scope:a"], ["scope:a", 3], ["scope:a", "bad scope"]):
            variants.append({**self.record, "granted_scopes": scopes})
        for m in variants:
            self.assertEqual(await self.call(m), 403)
        raw = json.dumps(self.record).replace('"content-type": "application/json"',
                  '"content-type": "application/json", "content-type": "application/json"').encode()
        self.assertEqual(await self.call(raw=raw), 403)
        self.assertEqual(self.calls, [])

    async def test_bound_field_mutations(self):
        self.assertEqual(await self.call(), 204)
        for field in ("generation", "credential_revision", "connection", "client_id", "subject", "email"):
            m = copy.deepcopy(self.record)
            m.update(nonce="o"*22)
            m[field] = "x" + m[field]
            with self.subTest(field=field):
                self.assertEqual(await self.call(m), 403)

    async def test_binding_mutations(self):
        mutations = {"version": True, "bearer_sha256": "0"*64, "body_sha256": "0"*64,
                     "endpoint": "http://evil.invalid/mcp", "method": "GET", "target": "/mcp?x=%2F",
                     "session": "session", "protocol_headers": {}, "granted_scopes": ["scope:b"],
                     "issued_at": 1001, "accept_until": 1031, "token_expires_at": 1049,
                     "nonce": "short"}
        for key, value in mutations.items():
            m = copy.deepcopy(self.record)
            m[key] = value
            with self.subTest(key=key):
                self.assertEqual(await self.call(m), 403)
        self.assertEqual(await self.call(body=b"mutated"), 403)
        for changes in ({"method": "DELETE"}, {"query_string": b"x=%2f"}, {"scheme": "https"}, {"raw_path": b"/%6dcp"}):
            self.assertEqual(await self.call(scope_changes=changes), 403)

    async def test_headers_encoding_cardinality(self):
        for name in (b"host", b"authorization", b"content-type", b"x-cercano-private-metadata"):
            self.assertEqual(await self.call(headers=lambda hs: [(k, v) for k, v in hs if k != name]), 403)
            self.assertEqual(await self.call(headers=lambda hs: hs + [next(h for h in hs if h[0] == name)]), 403)
        for extra in (b"mcp-session-id", b"mcp-protocol-version", b"accept"):
            self.assertEqual(await self.call(headers=lambda hs: hs + [(extra, b"a"), (extra, b"a")]), 403)
        for raw in (b'{"version":1,"version":1}', b'[]', b'{', b'{"x":NaN}', b'['*2000):
            self.assertEqual(await self.call(raw=raw), 403)
        for value in (b"!", b"a"*16385):
            self.assertEqual(await self.call(headers=lambda hs: [(k, value if k == b"x-cercano-private-metadata" else v) for k, v in hs]), 403)
        self.assertEqual(await self.call(body=b"x"*(1048576+1)), 403)

    async def test_capacity_no_eviction(self):
        self.assertEqual(await self.call(), 204)
        m = copy.deepcopy(self.record)
        m["nonce"] = "o"*22
        self.assertEqual(await self.call(m), 204)
        m["nonce"] = "p"*22
        self.assertEqual(await self.call(m), 403)
        self.assertEqual(await self.call(), 403)
        self.wall += 20
        self.mono += 20
        m.update(issued_at=1020, accept_until=1040)
        self.assertEqual(await self.call(m), 204)

    async def test_expiry_rollback_and_monotonic(self):
        self.wall = 1020
        self.assertEqual(await self.call(), 403)
        self.wall = 1000  # rollback permanently closes
        self.assertEqual(await self.call(), 403)
        self.assertFalse(self.owner.alive)
        self.setUp()
        self.mono += 21  # frozen wall cannot extend deadline
        self.assertEqual(await self.call(), 403)

    async def test_ownerclose_and_use_time_expiry(self):
        async def app(scope, receive, send):
            self.assertEqual(p._credential_token(), "synthetic-secret")
            self.wall = 1070
            with self.assertRaises(p.AdmissionDenied):
                p._credential_token()
            self.owner.close()
            with self.assertRaises(p.AdmissionDenied):
                p.current_admission()
            await send({"type": "http.response.start", "status": 204})
        self.assertEqual(await self.call(app=app), 204)
        self.assertEqual(await self.call(), 403)

    async def test_context_child_task_revoked_after_return(self):
        release = asyncio.Event()
        child = None
        async def later():
            await release.wait()
            with self.assertRaises(p.AdmissionDenied):
                p._credential_token()
        async def app(scope, receive, send):
            nonlocal child
            child = asyncio.create_task(later())
            await send({"type": "http.response.start", "status": 204})
        self.assertEqual(await self.call(app=app), 204)
        release.set()
        await child

    async def test_downstream_failure_consumes_nonce(self):
        async def broken(*args):
            raise RuntimeError("synthetic downstream failure")
        with self.assertRaises(RuntimeError):
            await self.call(app=broken)
        self.assertEqual(await self.call(), 403)

    async def test_offline_guard(self):
        import socket
        import subprocess
        for op in (lambda: socket.socket(socket.AF_INET), lambda: socket.getaddrinfo("example.invalid", 80),
                   lambda: subprocess.run(["false"])):
            with self.assertRaisesRegex(RuntimeError, "offline audit denial"):
                op()


if __name__ == "__main__":
    unittest.main()
