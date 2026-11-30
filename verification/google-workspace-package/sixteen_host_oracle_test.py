"""Offline tests for the installed16 fixture oracle; no installed runtime needed."""
import base64
import json
from types import SimpleNamespace
import unittest
from urllib.parse import urlencode, urlsplit

from sixteen_host_payload import AttemptOracle, CASES, verify_gmail_mime


class OracleTests(unittest.TestCase):
    def setUp(self):
        self.gmail = next(c for c in CASES if c['tool'] == 'gmail.gmail_tools.send_gmail_message')
        self.lines = self.gmail['mime_crlf_lines']
        self.boundary = '0000000000000123456789abcdef'
        self.wire = '\r\n'.join(line.replace('{boundary}', self.boundary)
                                for line in self.lines).encode('ascii')
        self.oracle = AttemptOracle()

    @staticmethod
    def envelope(wire):
        return {'raw': base64.urlsafe_b64encode(wire).decode('ascii')}

    def request(self, case, body=None, **identity):
        principal = dict(subject='test-subject', email='test@example.test',
                         client_id='configured-test-client', granted_scopes=set(case['scopes']))
        principal.update(identity)
        return self.oracle.request(
            lambda: SimpleNamespace(**principal), case['method'], urlsplit(case['origin']).netloc,
            case['path'] + '?' + urlencode(case['query']), body,
            {'authorization': 'Bearer old-access'},
        )

    def test_exact_mime_allows_only_a_well_formed_boundary_to_vary(self):
        for wire in (self.wire, self.wire.replace(self.boundary.encode(), b'0' * 12 + b'f' * 16)):
            verify_gmail_mime(self.envelope(wire), self.lines)
        for old, new in (
            (b'From: test@example.test', b'From: other@example.test'),
            (b'To: recipient@example.invalid', b'To: other@example.invalid'),
            (b'dir=3D"ltr"', b'dir=3D"rtl"'),
            (b'\r\nOffline body\r\n', b'\r\nother body\r\n'),
            (b'\r\n', b'\n'),
            (self.boundary.encode(), b'invalid-boundary'),
        ):
            with self.subTest(old=old), self.assertRaises(AssertionError):
                verify_gmail_mime(self.envelope(self.wire.replace(old, new)), self.lines)
        envelope = self.envelope(self.wire)
        for bad in ({**envelope, 'threadId': 'extra'}, {'raw': envelope['raw'] + '\n'}):
            with self.subTest(keys=list(bad)), self.assertRaises(AssertionError):
                verify_gmail_mime(bad, self.lines)

    def test_rejected_identity_and_mime_remain_in_attempt_denominator(self):
        body = json.dumps(self.envelope(self.wire))
        for field in ('subject', 'email', 'client_id'):
            with self.subTest(field=field), self.assertRaises(AssertionError):
                self.request(self.gmail, body, **{field: 'wrong'})
        bad_body = json.dumps(self.envelope(self.wire.replace(b'From: test@', b'From: wrong@')))
        with self.assertRaisesRegex(AssertionError, 'exact MIME bytes'):
            self.request(self.gmail, bad_body)
        with self.assertRaisesRegex(AssertionError, 'duplicate JSON member'):
            self.request(self.gmail, '{"raw":"duplicate",' + body[1:])
        self.assertEqual(self.request(self.gmail, body), ('attempts-invalid,invalid,invalid,invalid,invalid,15', 0))
        self.assertEqual(self.request(CASES[0]), ('attempts-invalid,invalid,invalid,invalid,invalid,15,0', 0))

    def test_401_and_ambiguous_attempts_remain_in_journal(self):
        docs = CASES[8]
        for count in range(1, 4):
            self.assertEqual(self.request(docs, json.dumps(docs['body'])),
                             ('attempts-' + ','.join(['8'] * count), count))
        self.assertEqual(self.request(CASES[0]), ('attempts-8,8,8,0', 0))


if __name__ == '__main__':
    unittest.main()
