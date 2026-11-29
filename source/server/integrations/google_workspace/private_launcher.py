"""Trusted library entry point for an inherited private listener; no CLI/app loader.

The owning Go process supplies a clean environment and fd3/4/5. Required scopes
are trusted static bootstrap, NOT request claims. No token/metadata bootstrap.
"""
from __future__ import annotations

import asyncio
import errno
import fcntl
import logging
import os
import select
import socket
import stat
import sys

if __package__:
    from .private_admission import PrivateAdmissionMiddleware, _Owner
else:  # trusted script bootstrap with this module's directory on sys.path
    from private_admission import PrivateAdmissionMiddleware, _Owner


def _descriptors():
    if sys.platform not in ("darwin", "linux"):
        raise ValueError("private launcher unavailable")
    for fd in (3, 4, 5):
        os.set_inheritable(fd, False)
    for fd, direction in ((4, os.O_WRONLY), (5, os.O_RDONLY)):
        if (not stat.S_ISFIFO(os.fstat(fd).st_mode)
                or fcntl.fcntl(fd, fcntl.F_GETFL) & os.O_ACCMODE != direction):
            raise ValueError("invalid control descriptor")
    if os.path.samestat(os.fstat(4), os.fstat(5)):
        raise ValueError("aliased control descriptors")
    listener = socket.socket(fileno=3)  # owns fd, no duplicated listener
    try:
        if (listener.family != socket.AF_UNIX
                or listener.getsockopt(socket.SOL_SOCKET, socket.SO_TYPE) != socket.SOCK_STREAM
                or not stat.S_ISSOCK(os.fstat(3).st_mode)
                or not listener.getsockname()):
            raise ValueError("invalid private listener")
        # SO_ACCEPTCONN is unsupported for AF_UNIX on Darwin. A nonblocking
        # accept distinguishes listening sockets there too; pre-READY peers fail
        # bootstrap closed rather than being consumed silently.
        listener.setblocking(False)
        try:
            peer, _ = listener.accept()
        except BlockingIOError:
            pass
        else:
            peer.close()
            raise ValueError("unexpected pre-readiness peer")
        return listener
    except BaseException:
        listener.close()
        raise


async def serve_private(app_factory, *, required_scopes: frozenset[str]):
    """Run one trusted ASGI factory over fd3 only, until terminal owner EOF.

    Factory is reviewed application code, not a user-configurable module path.
    It must create a resource-server-only app: no OAuth/provider/startup side
    effects or credential persistence. This API does not sandbox trusted code.
    """
    owner = _Owner(required_scopes)
    listener = None
    loop = asyncio.get_running_loop()
    server = None
    reader = False
    ready_open = True
    # Suppress dependency request/exception logging and credential reflections.
    logging.disable(sys.maxsize)
    try:
        listener = _descriptors()
        os.set_blocking(5, False)

        def check_owner():
            if not owner.alive:
                return
            if select.select([5], [], [], 0)[0]:
                # fd5 is EOF-only; any byte is a protocol violation, also terminal.
                os.read(5, 1)
                owner.close()
                # EOF stays readable forever; avoid a busy callback loop while
                # an in-progress trusted lifespan cooperatively finishes.
                loop.remove_reader(5)
                if server is not None:
                    server.should_exit = True
                    for acceptor in getattr(server, "servers", ()):
                        acceptor.close()

        loop.add_reader(5, check_owner)
        reader = True
        check_owner()
        if not owner.alive:
            return
        # Wrap BEFORE uvicorn loads or starts application lifespan.
        app = PrivateAdmissionMiddleware(app_factory(), _owner=owner)
        import uvicorn

        class PrivateServer(uvicorn.Server):
            async def startup(self, sockets=None):
                nonlocal ready_open
                await super().startup(sockets=sockets)
                # Synchronous EOF poll fences queued add_reader/READY races.
                check_owner()
                if self.started and owner.alive and not self.should_exit:
                    os.write(4, b"READY\n")
                os.close(4)
                ready_open = False

        config = uvicorn.Config(
            app, loop="asyncio", http="h11", ws="none", lifespan="on",
            access_log=False, log_config=None, log_level="critical",
            server_header=False, date_header=False, proxy_headers=False,
            timeout_keep_alive=2, timeout_graceful_shutdown=1,
            limit_concurrency=8, h11_max_incomplete_event_size=32768,
        )
        server = PrivateServer(config)
        await server.serve(sockets=[listener])  # NEVER host/port/uds fallback
        if (server.lifespan.startup_failed or server.lifespan.shutdown_failed
                or server.lifespan.error_occurred):
            raise RuntimeError("private lifespan failed")
        if not server.started and owner.alive:
            raise RuntimeError("private startup failed")
    finally:
        owner.close()
        if reader:
            loop.remove_reader(5)
        if listener is not None:
            listener.close()
        # fd4 may already have been reused by the app after readiness; never
        # close that numeric descriptor twice. Likewise listener owns fd3.
        remaining = [5]
        if ready_open:
            remaining.append(4)
        if listener is None:
            remaining.append(3)
        for fd in remaining:
            try:
                os.close(fd)
            except OSError as error:
                if error.errno != errno.EBADF:
                    raise


def run_private(app_factory, *, required_scopes: frozenset[str]):
    """Trusted process boundary: cleanup first, then fixed diagnostics on failure.

    Owner EOF is a normal return. Exceptions (including task cancellation and
    SystemExit from trusted bootstrap) are terminal nonzero failures, never
    exception strings or tracebacks. Callers must not resume serving afterward.
    """
    try:
        asyncio.run(serve_private(app_factory, required_scopes=required_scopes))
    except BaseException:
        try:
            os.write(2, b"private launcher failed\n")
        except OSError:
            pass  # A closed stderr must not expose a replacement traceback.
        raise SystemExit(1) from None
