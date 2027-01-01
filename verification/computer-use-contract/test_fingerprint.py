"""Independent standard-library consumer of the documented bundle encoding."""
import hashlib
import json
from pathlib import Path
import re
import struct
import unittest


def fingerprint(sources):
    if not sources:
        raise ValueError('empty contract bundle')
    names = [s['Name'] for s in sources]
    if len(set(names)) != len(names) or any(
        not re.fullmatch(r'[A-Za-z0-9_-]+(/[A-Za-z0-9_-]+)*\.proto', n)
        for n in names
    ):
        raise ValueError('invalid or duplicate contract path')
    digest = hashlib.sha256(b'cercano-contract-source-v1\x00')
    digest.update(struct.pack('>Q', len(sources)))
    for source in sorted(sources, key=lambda s: s['Name']):
        for value in (source['Name'], source['Text']):
            data = value.encode('utf-8')
            digest.update(struct.pack('>Q', len(data)))
            digest.update(data)
    return digest.hexdigest()


class FingerprintTest(unittest.TestCase):
    def test_vectors(self):
        vectors = json.loads(Path(__file__).with_name('vectors.json').read_text())
        for vector in vectors:
            with self.subTest(vector=vector['Name']):
                self.assertEqual(fingerprint(vector['Sources']), vector['Digest'])
                self.assertEqual(fingerprint(vector['Sources'][::-1]), vector['Digest'])

    def test_reject(self):
        for name in ('../a.proto', '/a.proto', 'a\\b.proto', 'a//b.proto', 'a.proto\n', 'é.proto'):
            with self.assertRaises(ValueError):
                fingerprint([{'Name': name, 'Text': ''}])
        with self.assertRaises(ValueError):
            fingerprint([])
        with self.assertRaises(ValueError):
            fingerprint([{'Name': 'a.proto', 'Text': ''}] * 2)

    def test_changes(self):
        source = {'Name': 'a.proto', 'Text': 'message A {}'}
        baseline = fingerprint([source])
        for changed in ({**source, 'Text': source['Text'] + '\n'},
                        {**source, 'Name': 'b.proto'},
                        {**source, 'Text': 'message B {}'}):
            self.assertNotEqual(baseline, fingerprint([changed]))


if __name__ == '__main__':
    unittest.main()
