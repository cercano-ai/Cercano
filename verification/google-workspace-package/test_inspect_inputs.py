import base64
import csv
import hashlib
import io
import pathlib
import stat
import sys
import tarfile
import unittest
import zipfile
sys.path.insert(0, str(pathlib.Path(__file__).resolve().parent))
import inspect_inputs as a


class InspectionTests(unittest.TestCase):
    def test_paths(self):
        for name in ('/a', '../a', 'a/../b', 'a//b', 'a\\b', 'C:x', 'a\n'):
            with self.subTest(name=name), self.assertRaises(ValueError):
                a.safe(name)

    def test_aliases(self):
        for first, second in [('a', 'a'), ('A/x', 'a/y'), ('a', 'a/b'), ('a/b', 'a')]:
            p = a.Paths()
            p.add(first)
            with self.assertRaises(ValueError):
                p.add(second)

    def test_implicit_directories(self):
        p = a.Paths()
        p.add('a/x')
        p.add('a/y')
        p.add('a', True)

    def test_record(self):
        b = b'payload'
        h = base64.urlsafe_b64encode(hashlib.sha256(b).digest()).rstrip(b'=').decode()
        files = {'a': (b, 0o644), 'x/RECORD': (('a,sha256=' + h + ',7\nx/RECORD,,\n').encode(), 0o644)}
        a.record_check(files, 'x/RECORD')
        files['a'] = (b'changed', 0o644)
        with self.assertRaisesRegex(ValueError, 'RECORD integrity'):
            a.record_check(files, 'x/RECORD')

    def test_record_coverage_and_duplicates(self):
        for text in ('x/RECORD,,\n', 'x/RECORD,,\nx/RECORD,,\n', '../a,,\n'):
            with self.subTest(text=text), self.assertRaises(ValueError):
                a.record_check({'a': (b'', 0o644), 'x/RECORD': (text.encode(), 0o644)}, 'x/RECORD')

    def test_zip_links_and_traversal(self):
        for name, mode in [('a', stat.S_IFLNK | 0o777), ('../a', stat.S_IFREG | 0o644)]:
            b = io.BytesIO()
            with zipfile.ZipFile(b, 'w') as z:
                i = zipfile.ZipInfo(name)
                i.external_attr = mode << 16
                z.writestr(i, b'hello')
            with self.assertRaises(ValueError):
                a.wheel_files(b.getvalue())

    def test_zip_crc_and_regular(self):
        b = io.BytesIO()
        with zipfile.ZipFile(b, 'w') as z:
            z.writestr('a', b'payload')
        self.assertEqual(a.wheel_files(b.getvalue())['a'][0], b'payload')
        with self.assertRaises(zipfile.BadZipFile):
            a.wheel_files(b.getvalue().replace(b'payload', b'changed', 1))

    def test_runtime_links(self):
        for target in ('python3.13', '../escape', 'missing'):
            b = io.BytesIO()
            with tarfile.open(fileobj=b, mode='w:gz') as t:
                i = tarfile.TarInfo('python/bin/python3.13')
                i.size = 3
                t.addfile(i, io.BytesIO(b'abc'))
                i = tarfile.TarInfo('python/bin/python3')
                i.type = tarfile.SYMTYPE
                i.linkname = target
                t.addfile(i)
            if target == 'python3.13':
                files, report = a.runtime_files(b.getvalue())
                self.assertEqual(files['bin/python3'][0], b'abc')
            else:
                with self.assertRaises(ValueError):
                    a.runtime_files(b.getvalue())

    def test_metadata_versions(self):
        for version in ('1.0', '1.1', '1.2', '2.1', '2.2', '2.3', '2.4', '2.5'):
            with self.subTest(version=version):
                msg = a.metadata(f'Metadata-Version: {version}\nName: example\nVersion: 1\n\n'.encode())
                self.assertEqual(msg['Metadata-Version'], version)
        for version in ('99.0', '2.6', '2.0', '2', '2.5.0', ''):
            with self.subTest(version=version), self.assertRaisesRegex(ValueError, 'unsupported Metadata-Version'):
                a.metadata(f'Metadata-Version: {version}\nName: example\nVersion: 1\n\n'.encode())

    def test_metadata_requires_python_multiplicity(self):
        base = b'Metadata-Version: 2.5\nName: example\nVersion: 1\n'
        for headers in (b'', b'Requires-Python: >=3.11\n'):
            with self.subTest(headers=headers):
                a.metadata(base + headers + b'\n')
        for second in (b'>=3.11', b'<3', b''):
            with self.subTest(second=second), self.assertRaisesRegex(ValueError, 'Requires-Python multiplicity'):
                a.metadata(base + b'Requires-Python: >=3.11\nrequires-python: ' + second + b'\n\n')

    def test_runtime_alias_exclusions(self):
        # Each alias points directly to retained bytes; its *own* name must
        # still obey the same policy as a regular file. No disk extraction.
        names = ('lib/python3.13/sitecustomize.py',
                 'lib/python3.13/usercustomize.py', 'lib/python3.13/STARTUP.PTH',
                 'lib/python3.13/cache.pyc', 'lib/python3.13/cache.pyo',
                 'lib/python3.13/__pycache__/cached', 'lib/python3.13/.git/config',
                 'lib/python3.13/pyvenv.cfg', 'lib/python3.13/site-packages/alias.py',
                 'bin/pip', 'bin/pip3.13', 'bin/python3')
        for name in names:
            with self.subTest(name=name):
                target = str(pathlib.PurePosixPath(name).parent / 'payload')
                b = io.BytesIO()
                with tarfile.open(fileobj=b, mode='w:gz') as t:
                    # Direct same-directory targets are retained except when
                    # a directory component is itself excluded. Such aliases
                    # must be omitted too, rather than materialized or failing.
                    i = tarfile.TarInfo('python/' + target)
                    i.size = 3
                    t.addfile(i, io.BytesIO(b'abc'))
                    i = tarfile.TarInfo('python/' + name)
                    i.type = tarfile.SYMTYPE
                    i.linkname = 'payload'
                    t.addfile(i)
                files, report = a.runtime_files(b.getvalue())
                if name == 'bin/python3':
                    self.assertEqual(files[name], (b'abc', 0o644))
                    self.assertEqual(report['links_materialized'], {name: target})
                else:
                    self.assertNotIn(name, files)
                    self.assertIn(name, report['excluded'])
                    self.assertNotIn(name, report['links_materialized'])

    def test_runtime_retained_alias_to_excluded_target(self):
        b = io.BytesIO()
        with tarfile.open(fileobj=b, mode='w:gz') as t:
            i = tarfile.TarInfo('python/bin/pip')
            i.size = 3
            t.addfile(i, io.BytesIO(b'abc'))
            i = tarfile.TarInfo('python/bin/python3')
            i.type = tarfile.SYMTYPE
            i.linkname = 'pip'
            t.addfile(i)
        with self.assertRaisesRegex(ValueError, 'link to excluded runtime member'):
            a.runtime_files(b.getvalue())

    def test_dist_info_suffix_regression(self):
        # Initial real-input probe failed on legitimate suffix: rsplit split
        # '.dist-info', not the distribution/version separator. Retain probe.
        root = 'aiofiles-24.1.0.dist-info'
        self.assertNotEqual(root.rsplit('-', 1)[1], '24.1.0.dist-info')
        self.assertEqual(root.removesuffix('.dist-info').rsplit('-', 1), ['aiofiles', '24.1.0'])

    def test_limits_and_startup(self):
        with self.assertRaises(ValueError):
            a.limits([a.MAX_FILE + 1])
        for name in ('a.pth', 'a/__pycache__/x', 'sitecustomize.py', 'x.pyc'):
            self.assertTrue(a.forbidden(name))


if __name__ == '__main__':
    unittest.main()
