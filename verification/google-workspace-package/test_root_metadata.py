"""LOCAL stdlib-only root comparison; not a resolver or frozen-lock check.

Run with a host Python >=3.11: python3 -I -S -B test_root_metadata.py -v
Only reads the original local TOML inputs. Synthetic fixtures are in memory.
"""
from collections import Counter
from copy import deepcopy
import hashlib
from pathlib import Path
import re
import tomllib
import unittest


UPSTREAM = Path(__file__).resolve().parents[2] / 'scratch/google-upstream-runtime/upstream'
IDENT = r'[A-Za-z0-9]+(?:[-_.][A-Za-z0-9]+)*'
VERSION = r'[0-9]+(?:\.[0-9]+)*(?:\.post[0-9]+)?'
SPEC = rf'>={VERSION}(?:,<{VERSION})?'
REQUIREMENT = re.compile(rf'({IDENT})(?:\[({IDENT})\])?({SPEC})')
MARKER = re.compile(rf"extra == '({IDENT})'")
PINS = {
    'pyproject.toml': (4585, 'e661927d803fa176e6c9f12a50b3254b2d27388db00b26ab06332f4bc14e2837'),
    'uv.lock': (338260, '4e56338a4d89639630f9465f862c6ede42826d06a7a842c2b25a99b3ab790e06'),
}


def name(value):
    if not isinstance(value, str) or not re.fullmatch(IDENT, value):
        raise ValueError(f'unsupported name: {value!r}')
    return re.sub(r'[-_.]+', '-', value).lower()


def extras(values):
    if not isinstance(values, list) or len(values) != 1:
        raise ValueError(f'unsupported extras (one observed extra only): {values!r}')
    return (name(values[0]),)


def marker(value):
    if value == '':
        return value
    if not isinstance(value, str) or not MARKER.fullmatch(value):
        raise ValueError(f'unsupported marker: {value!r}')
    return value  # Literal comparison, never evaluation.


def requirement(text, extra_marker=''):
    if not isinstance(text, str) or not (match := REQUIREMENT.fullmatch(text)):
        raise ValueError(f'unsupported requirement: {text!r}')
    distribution, extra, specifier = match.groups()
    return name(distribution), (name(extra),) if extra else (), specifier, marker(extra_marker)


def record(value):
    if not isinstance(value, dict) or not {'name', 'specifier'} <= value.keys() or value.keys() - {'name', 'specifier', 'extras', 'marker'}:
        raise ValueError(f'unsupported requirement record: {value!r}')
    specifier = value['specifier']
    if not isinstance(specifier, str) or not re.fullmatch(SPEC, specifier):
        raise ValueError(f'unsupported specifier: {specifier!r}')
    return (name(value['name']), extras(value['extras']) if 'extras' in value else (),
            specifier, marker(value.get('marker', '')))


def edge(value):
    if not isinstance(value, dict) or 'name' not in value or value.keys() - {'name', 'extra'}:
        raise ValueError(f'unsupported root edge: {value!r}')
    return name(value['name']), extras(value['extra']) if 'extra' in value else ()


def equal(label, expected, actual):
    if expected != actual:
        raise AssertionError(f'{label}: expected {expected!r}; observed {actual!r}')


def compare(project_document, lock):
    """Compare only root declarations/edges and manifest constraints, not closure."""
    project = project_document['project']
    roots = [p for p in lock['package'] if name(p['name']) == name(project['name'])]
    equal('unique root', 1, len(roots))
    root = roots[0]
    equal('root name', 'workspace-mcp', name(project['name']))
    equal('root source', {'editable': '.'}, root['source'])
    equal('documented version discrepancy', ('2.7.1', '2.4.2'),
          (project['version'], root['version']))
    equal('Python requirement', project['requires-python'], lock['requires-python'])
    optional = project['optional-dependencies']
    metadata = root['metadata']
    equal('provided extras', Counter(optional.keys()), Counter(metadata['provides-extras']))
    base = [requirement(s) for s in project['dependencies']]
    expected = base + [requirement(s, f"extra == '{name(group)}'")
                       for group, values in optional.items() for s in values]
    actual = [record(r) for r in metadata['requires-dist']]
    equal('base requirements', Counter(base), Counter(r for r in actual if not r[3]))
    equal('all requirements including literal extra markers', Counter(expected), Counter(actual))
    equal('base edges', Counter(r[:2] for r in base), Counter(map(edge, root['dependencies'])))
    for label, declarations, recorded, edges in (
        ('optional', optional, None, root['optional-dependencies']),
        ('groups', project_document['dependency-groups'], metadata['requires-dev'], root['dev-dependencies']),
    ):
        equal(label + ' edge keys', set(declarations), set(edges))
        if recorded is not None:
            equal(label + ' metadata keys', set(declarations), set(recorded))
        for group, values in declarations.items():
            name(group)
            requirements = list(map(requirement, values))
            equal(label + ' edges ' + group, Counter(r[:2] for r in requirements), Counter(map(edge, edges[group])))
            if recorded is not None:
                equal(label + ' requirements ' + group, Counter(requirements), Counter(map(record, recorded[group])))
    equal('constraints', Counter(map(requirement, project_document['tool']['uv']['constraint-dependencies'])),
          Counter(map(record, lock['manifest']['constraints'])))
    return len(base), len(expected) - len(base), len(optional), len(project_document['dependency-groups'])


def load():
    return tuple(tomllib.loads((UPSTREAM / filename).read_text(encoding='utf-8'))
                 for filename in PINS)


class LocalRootTests(unittest.TestCase):
    def test_original_local_byte_pins(self):
        for filename, (size, digest) in PINS.items():
            with self.subTest(filename=filename):
                data = (UPSTREAM / filename).read_bytes()
                self.assertEqual((len(data), hashlib.sha256(data).hexdigest()), (size, digest))

    def test_original_root_metadata(self):
        self.assertEqual(compare(*load()), (18, 25, 7, 5))


class RegressionTests(unittest.TestCase):
    def setUp(self):
        # Minimal synthetic root using only observed syntax; no disk writes.
        self.project = {'project': {'name': 'workspace-mcp', 'version': '2.7.1',
            'requires-python': '>=3.11', 'dependencies': ['Some_Pkg>=1.0'],
            'optional-dependencies': {'disk': ['Some_Pkg[filetree]>=1.0']}},
            'dependency-groups': {'dev': ['ruff>=0.15.22,<0.16']},
            'tool': {'uv': {'constraint-dependencies': ['mcp>=2.2.0']}}}
        self.root = {'name': 'workspace-mcp', 'version': '2.4.2', 'source': {'editable': '.'},
            'dependencies': [{'name': 'some-pkg'}],
            'optional-dependencies': {'disk': [{'name': 'some-pkg', 'extra': ['filetree']}]},
            'dev-dependencies': {'dev': [{'name': 'ruff'}]},
            'metadata': {'provides-extras': ['disk'], 'requires-dist': [
                {'name': 'some-pkg', 'specifier': '>=1.0'},
                {'name': 'some-pkg', 'extras': ['filetree'], 'specifier': '>=1.0', 'marker': "extra == 'disk'"}],
                'requires-dev': {'dev': [{'name': 'ruff', 'specifier': '>=0.15.22,<0.16'}]}}}
        self.lock = {'requires-python': '>=3.11', 'package': [self.root],
                     'manifest': {'constraints': [{'name': 'mcp', 'specifier': '>=2.2.0'}]}}

    def test_supported_fixture_and_order_independence(self):
        compare(self.project, self.lock)
        self.root['metadata']['requires-dist'].reverse()
        compare(self.project, self.lock)

    def test_mismatch_fixtures(self):
        mutations = [
            lambda p, l, r: r['metadata']['requires-dist'][0].update(specifier='>=1.1'),
            lambda p, l, r: r['metadata']['requires-dist'].append(deepcopy(r['metadata']['requires-dist'][0])),
            lambda p, l, r: r['metadata']['requires-dist'][1].update(marker="extra == 'other'"),
            lambda p, l, r: r['metadata']['requires-dist'][1].update(extras=['valkey']),
            lambda p, l, r: r['metadata']['requires-dev']['dev'][0].update(specifier='>=0.15.23,<0.16'),
            lambda p, l, r: l['manifest']['constraints'][0].update(specifier='>=2.3.0'),
            lambda p, l, r: r['dependencies'].clear(),
            lambda p, l, r: r['optional-dependencies']['disk'][0].update(extra=['valkey']),
            lambda p, l, r: r['dev-dependencies'].clear(),
            lambda p, l, r: r['metadata']['provides-extras'].append('disk'),
            lambda p, l, r: r.update(version='2.7.1'),
            lambda p, l, r: r.update(source={'registry': 'local-fixture'}),
            lambda p, l, r: l['package'].append(deepcopy(r)),
            lambda p, l, r: l.update({'requires-python': '>=3.12'}),
        ]
        for index, mutate in enumerate(mutations):
            with self.subTest(index=index):
                p, l = deepcopy((self.project, self.lock))
                mutate(p, l, l['package'][0])
                with self.assertRaises(AssertionError):
                    compare(p, l)

    def test_unsupported_project_syntax(self):
        for text in ('x', 'x==1.0', 'x~=1.0', 'x>=1.*', 'x>=1.0rc1',
                     'x @ https://invalid/x.whl', 'x>=1; python_version > "3"',
                     'x[a,b]>=1', 'x >=1', 'x>=1,<2,!=1.5',
                     {'include-group': 'test'}):
            with self.subTest(text=text), self.assertRaises(ValueError):
                requirement(text)

    def test_unsupported_lock_syntax(self):
        changes = [{'marker': "python_version >= '3.11'"},
                   {'marker': 'extra == "disk"'},
                   {'marker': "extra == 'disk' or extra == 'dev'"},
                   {'specifier': '==1.0'}, {'extras': ['a', 'b']},
                   {'url': 'https://invalid/x.whl'}, {'extras': []}]
        for change in changes:
            with self.subTest(change=change), self.assertRaises(ValueError):
                record(dict(name='x', specifier='>=1.0') | change)
        with self.assertRaises(ValueError):
            edge({'name': 'x', 'marker': "sys_platform == 'darwin'"})

    def test_group_includes_fail_closed(self):
        self.project['dependency-groups']['dev'] = [{'include-group': 'test'}]
        with self.assertRaises(ValueError):
            compare(self.project, self.lock)


if __name__ == '__main__':
    unittest.main()
