import json,os,socket,subprocess,sys,tempfile
from pathlib import Path
import private_socket_controls as psc
import real_bundle
from descriptor_controls import main as descriptors

def main():
    here=Path(__file__).resolve().parent
    e=json.loads(Path(sys.argv[1]).read_text());root=Path(e['relocated'])
    work=Path(tempfile.mkdtemp(prefix='controls-',dir=Path(sys.argv[2]).resolve()))
    descriptors(work) # fail closed before Go or target
    outside=Path(tempfile.mkdtemp(prefix='gpc2-',dir='/private/tmp'))
    sb=psc.profile(root,str(outside/'s'))
    env={'HOME':str(outside),'TMPDIR':str(outside),'PATH':'/NONEXISTENT','LC_ALL':'C'}
    (work/'sandbox.sb').write_text(sb)
    records=[]
    def run(label,code,args=(),fds=()):
        cmd=['/usr/bin/sandbox-exec','-p',sb,'/usr/bin/perl','-e',code,*map(str,args)]
        p=subprocess.run(cmd,pass_fds=fds,cwd=outside,env=env,capture_output=True,text=True,timeout=20)
        records.append(dict(label=label,command=cmd,exit=p.returncode,stdout=p.stdout,stderr=p.stderr))
        (work/'results.json').write_text(json.dumps(dict(environment=env,records=records),indent=2)+'\n')
        assert p.returncode==0,(label,p.stdout,p.stderr)
    denied=[outside/x for x in ['.aws/credentials','.config/gcloud/application_default_credentials.json','.ssh/id_ed25519','token.json']]
    for f in denied:f.parent.mkdir(parents=True,exist_ok=True);f.write_text('NONSECRET\n')
    old,new=outside/'OLD',outside/'NEW';old.write_text('unchanged\n')
    run('credential read/write plus TCP connect UDP send',real_bundle.CONTROL,[new,old,*denied])
    assert old.read_text()=='unchanged\n' and not new.exists() and all(f.read_text()=='NONSECRET\n' for f in denied)
    stream=socket.socket(socket.AF_UNIX);stream.bind(str(outside/'s'));stream.listen()
    dg=socket.socket(socket.AF_UNIX,socket.SOCK_DGRAM);dg.bind(str(outside/'d'))
    net=r'''use Errno qw(EPERM); use Socket qw(AF_INET AF_INET6 AF_UNIX SOCK_STREAM SOCK_DGRAM inet_pton sockaddr_in sockaddr_in6 sockaddr_un); sub denied {my($name,$ok)=@_; die "$name unexpectedly succeeded" if $ok; die "$name wrong errno $!" unless $! == EPERM; print "DENIED $name EPERM\n";} for my $af (AF_INET,AF_INET6) { for my $type (SOCK_STREAM,SOCK_DGRAM) {my $addr=$af==AF_INET?sockaddr_in(9,inet_pton(AF_INET,'127.0.0.1')):sockaddr_in6(9,inet_pton(AF_INET6,'::1')); my $zero=$af==AF_INET?sockaddr_in(0,inet_pton(AF_INET,'127.0.0.1')):sockaddr_in6(0,inet_pton(AF_INET6,'::1')); socket(my $s,$af,$type,0) or die $!; denied("bind $af/$type",bind($s,$zero)); close($s); socket($s,$af,$type,0) or die $!; denied("connect $af/$type",connect($s,$addr)); close($s); if($type==SOCK_DGRAM){socket($s,$af,$type,0) or die $!;denied("send $af/$type",defined(send($s,'NONSECRET',0,$addr)));close($s);} }} for my $type (SOCK_STREAM,SOCK_DGRAM){socket(my $s,AF_UNIX,$type,0) or die $!; denied("unix bind $type",bind($s,sockaddr_un("new-$type")));close($s);socket($s,AF_UNIX,$type,0) or die $!;denied("unix connect $type",connect($s,sockaddr_un($type==SOCK_STREAM?'s':'d')));close($s);} socketpair(my $a,my $b,AF_UNIX,SOCK_STREAM,0) or die "socketpair $!"; print "ALLOWED anonymous socketpair (asyncio wakeup)\n";'''
    run('new endpoint denials and allowed socketpair',net)
    peer=socket.socket(socket.AF_UNIX);peer.connect(str(outside/'s'))
    run('queued inherited listener positive no exception',r'''open(my $s,'+<&=',$ARGV[0]) or die $!; defined(accept(my $p,$s)) or die $!; print "ACCEPT queued inherited capability\n";''',[stream.fileno()],[stream.fileno()])
    peer.close();stream.close();dg.close()
    for f in [outside/'s',outside/'d']:f.unlink()
    # Sentinels retained NONSECRET; all evidence under scratch.
    print(work,flush=True)
if __name__=='__main__':main()
