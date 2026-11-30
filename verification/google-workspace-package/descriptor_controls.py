import json,os,socket,subprocess,sys,tempfile
from pathlib import Path
here=Path(__file__).resolve().parent

def main(work):
    results=[]
    for case in ['exact','socket90','pipe90','wrong-listener','valid-alternate-listener','wrong-pipe-direction']:
        directory=Path(tempfile.mkdtemp(prefix='gpa-',dir='/private/tmp'))
        path=directory/'s'
        s=socket.socket(socket.AF_UNIX);s.bind(str(path));s.listen();os.chmod(path,0o600)
        r,w=os.pipe();r2,w2=os.pipe()
        extra=socket.socket(socket.AF_UNIX)
        if case=='valid-alternate-listener':
            extra.bind(str(directory/'other'));extra.listen();os.chmod(directory/'other',0o600)
        marker=work/(case+'.EXECUTED')
        pid=os.fork()
        if pid==0:
            try:
                # Move all roles above the destination range before remapping.
                import fcntl
                sources=[os.open('/dev/null',os.O_RDONLY),os.open('/dev/null',os.O_WRONLY),os.open('/dev/null',os.O_WRONLY),s.fileno(),w,r2]
                copies=[fcntl.fcntl(fd,fcntl.F_DUPFD,100) for fd in sources]
                badpipe=fcntl.fcntl(r,fcntl.F_DUPFD,100)
                ambient=fcntl.fcntl(extra.fileno() if case=='socket90' else r,fcntl.F_DUPFD,100)
                for fd,source in enumerate(copies): os.dup2(source,fd,inheritable=True)
                if case in ['socket90','pipe90']:
                    os.dup2(ambient,90,inheritable=True)
                if case=='wrong-pipe-direction': os.dup2(badpipe,4,inheritable=True)
                os.closerange(6,90)
                if case not in ['socket90','pipe90']: os.close(90) if 90 in copies else None
                os.closerange(91,1048576)
                expected=str(path) if case not in ['wrong-listener','valid-alternate-listener'] else str(directory/'other')
                os.execv(sys.executable,[sys.executable,'-I','-B',str(here/'audit.py'),expected,str(marker)])
            except BaseException:
                import traceback
                (work/(case+'.error')).write_text(traceback.format_exc())
                os._exit(98)
        _,status=os.waitpid(pid,0)
        rc=os.waitstatus_to_exitcode(status)
        results.append(dict(case=case,exit=rc,target_exec=marker.exists()))
        if case=='valid-alternate-listener':
            assert 'wrong listener address' in Path(str(marker)+'.REJECTED').read_text()
        assert (rc==0 and marker.exists()) if case=='exact' else (rc!=0 and not marker.exists())
        for fd in [r,w,r2,w2]:os.close(fd)
        s.close();extra.close();path.unlink();(directory/'other').unlink(missing_ok=True);directory.rmdir()
    (work/'descriptor-controls.json').write_text(json.dumps(results,indent=2)+'\n')
    print(json.dumps(results))

if __name__=='__main__':main(here)
