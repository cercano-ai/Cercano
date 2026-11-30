"""HOST trusted-fixture gate; Darwin full proc_pidinfo inventory, not product sanitizer."""
import ctypes
import fcntl
import os
from pathlib import Path
import socket
import stat

def inventory():
    lib = ctypes.CDLL('/usr/lib/libproc.dylib', use_errno=True)
    class FD(ctypes.Structure):
        _fields_ = [('fd',ctypes.c_int32),('kind',ctypes.c_uint32)]
    fn = lib.proc_pidinfo
    fn.argtypes = [ctypes.c_int,ctypes.c_int,ctypes.c_uint64,ctypes.c_void_p,ctypes.c_int]
    fn.restype = ctypes.c_int
    count = 64
    while True:
        buf = (FD * count)()
        n = fn(os.getpid(),1,0,buf,ctypes.sizeof(buf)) # PROC_PIDLISTFDS
        if n <= 0 or n > ctypes.sizeof(buf) or n % ctypes.sizeof(FD):
            raise RuntimeError('cannot inventory descriptors')
        if n < ctypes.sizeof(buf):
            return sorted(x.fd for x in buf[:n//ctypes.sizeof(FD)])
        count *= 2
        if count > 1048576:
            raise RuntimeError('inventory overflow')

def audit(expected_path):
    if not __debug__:
        raise RuntimeError("descriptor assertions must be enabled")
    expected_path = Path(expected_path)
    fds = inventory()
    if fds != list(range(6)):
        raise RuntimeError('unexpected descriptors: '+repr(fds))
    rows = []
    null = os.stat('/dev/null')
    for fd, access in [(0,os.O_RDONLY),(1,os.O_WRONLY),(2,os.O_WRONLY),(4,os.O_WRONLY),(5,os.O_RDONLY)]:
        st = os.fstat(fd)
        assert fcntl.fcntl(fd,fcntl.F_GETFL) & os.O_ACCMODE == access, ('direction',fd)
        if fd < 3:
            assert stat.S_ISCHR(st.st_mode) and st.st_rdev == null.st_rdev, ('stdio',fd)
        else:
            assert stat.S_ISFIFO(st.st_mode), ('pipe',fd)
        rows.append(dict(fd=fd,mode=st.st_mode,access=access,dev=st.st_dev,ino=st.st_ino))
    a,b = os.fstat(4),os.fstat(5)
    assert (a.st_dev,a.st_ino) != (b.st_dev,b.st_ino), 'same pipe'
    st = os.lstat(expected_path)
    assert stat.S_ISSOCK(st.st_mode) and st.st_uid == os.getuid() and stat.S_IMODE(st.st_mode)==0o600
    listener_stat = os.fstat(3)
    assert fcntl.fcntl(3,fcntl.F_GETFL) & os.O_ACCMODE == os.O_RDWR, 'listener direction'
    assert all(os.get_inheritable(fd) for fd in (3,4,5)), 'handoff must survive exec'
    rows.append(dict(fd=3,mode=listener_stat.st_mode,access=os.O_RDWR,dev=listener_stat.st_dev,ino=listener_stat.st_ino))
    s = socket.socket(fileno=3)
    try:
        assert s.family == socket.AF_UNIX and s.type == socket.SOCK_STREAM
        assert s.getsockopt(socket.SOL_SOCKET,socket.SO_TYPE) == socket.SOCK_STREAM
        # Darwin AF_UNIX lacks SO_ACCEPTCONN; empty nonblocking accept proves listening.
        blocking = os.get_blocking(3)
        s.setblocking(False)
        try:
            try:
                peer, _ = s.accept()
            except BlockingIOError:
                pass
            else:
                peer.close()
                raise RuntimeError('unexpected pre-ready peer')
        finally:
            s.setblocking(blocking)
        assert s.getsockname() == str(expected_path), 'wrong listener address'
        assert stat.S_ISSOCK(os.fstat(3).st_mode)
    finally:
        s.detach()
    after = os.lstat(expected_path)
    assert (st.st_dev,st.st_ino) == (after.st_dev,after.st_ino), 'listener path changed'
    assert inventory() == list(range(6))
    return dict(fds=fds,roles=rows,listener=str(expected_path),path_identity=[st.st_dev,st.st_ino],mechanism='Darwin PROC_PIDLISTFDS complete inventory')

if __name__ == '__main__':
    import sys,json
    if not __debug__: raise SystemExit('assertions required')
    try:
        result = audit(sys.argv[1])
    except BaseException:
        import traceback
        Path(sys.argv[2]+'.REJECTED').write_text(traceback.format_exc())
        raise
    Path(sys.argv[2]+'.audit').write_text(json.dumps(result,indent=2))
    # Regression-only target-exec witness, never bundled code.
    os.execv('/usr/bin/touch',['/usr/bin/touch',sys.argv[2]])
