"""External test hook: only final httplib2 HTTPS connection is synthetic.
Executes unchanged entry; never intercepts run_private_workspace/private_launcher.
"""
import importlib.abc
import importlib.machinery
from pathlib import Path
import runpy
import sys
root = Path(sys.argv[1])
calls = 0
class Hook(importlib.abc.MetaPathFinder):
    def find_spec(self, fullname, path=None, target=None):
        if fullname != 'httplib2':
            return None
        spec = importlib.machinery.PathFinder.find_spec(fullname,path)
        original = spec.loader
        class Loader(importlib.abc.Loader):
            def create_module(self, spec):
                return original.create_module(spec)
            def exec_module(self, module):
                original.exec_module(module)
                class Synthetic(module.HTTPSConnectionWithTimeout):
                    def connect(self):
                        self.sock = object() # no DNS/TCP/TLS; final connection fixture
                    def close(self):
                        self.sock = None
                    def request(self, method, uri, body=None, headers=None, **kw):
                        global calls
                        from cercano_google_strict import private_admission as a, upstream_strict as s
                        current = a.current_admission()
                        assert current.email == 'test@example.test'
                        assert headers['authorization'] == 'Bearer old-access'
                        s.check_destination(method,'https://'+self.host+uri)
                        calls += 1
                        self.sequence = calls
                        if calls == 4:
                            raise ConnectionResetError('SYNTHETIC_DROP')
                    def getresponse(self):
                        import http.client, io
                        code = 401 if self.sequence == 2 else 200
                        content = ('{"items":[{"id":"synthetic","title":"offline-call-%d"}]}' % self.sequence).encode()
                        wire = b'HTTP/1.1 '+str(code).encode()+b' Synthetic\r\nContent-Type: application/json\r\nContent-Length: '+str(len(content)).encode()+b'\r\n\r\n'+content
                        class Wire:
                            def makefile(self,*a,**k): return io.BytesIO(wire)
                        response = http.client.HTTPResponse(Wire())
                        response.begin()
                        return response
                module.SCHEME_TO_CONNECTION['https'] = Synthetic
        spec.loader = Loader()
        return spec
sys.meta_path.insert(0,Hook())
sys.argv = [str(root/'entry.py')]
runpy.run_path(sys.argv[0],run_name='__main__')
print('PRIVATE_EXIT sends=',calls,flush=True)
