"""Offline, stdlib-only tests of the actual Gmail validator (not integration)."""
import json
from pathlib import Path
import sys
import unittest
from unittest.mock import patch
from urllib.parse import urlencode

# Import only the local pure validator, never the pinned upstream/runtime.
sys.path.insert(0, str(Path(__file__).resolve().parent))
import policy_gmail as gmail


class GmailPolicyTests(unittest.TestCase):
    identity = 'owner@example.com'
    scopes = tuple(gmail.SCOPE + s for s in (
        'gmail.readonly', 'gmail.modify', 'gmail.send', 'gmail.compose',
        'gmail.labels', 'gmail.settings.basic'))

    def select(self, name, arguments, **overrides):
        trusted = dict(identity=self.identity, granted=self.scopes,
                       configured_approved=self.scopes)
        trusted.update(overrides)
        return gmail.preflight(gmail.PREFIX + name, arguments, **trusted)

    def outgoing(self, selected, **overrides):
        call = selected.calls[0]
        args = dict(site=call.site, service='gmail', version='v1',
                    method=call.method, url=gmail.ORIGIN + call.path,
                    body=json.loads(call.body_json))
        query = urlencode(json.loads(call.query_json), doseq=True)
        if query:
            args['url'] += '?' + query
        args.update(overrides)
        return gmail.validate_call(selected, 0, **args)

    def test_supported_read_search(self):
        selected = self.select('search_gmail_messages',
                               {'query': 'from:friend@example.com', 'page_size': 7})
        self.assertEqual(selected.identity, self.identity)
        self.assertEqual(selected.bindings, (gmail.Binding(),))
        self.assertEqual(selected.required_scopes, (gmail.SCOPE + 'gmail.readonly',))
        self.assertEqual(len(selected.calls), 1)
        call = selected.calls[0]
        self.assertEqual((call.site, call.method, call.path),
                         ('gmail/gmail_tools.py:1792', 'GET', gmail.BASE + 'messages'))
        self.assertEqual(json.loads(call.query_json),
                         {'q': 'from:friend@example.com', 'maxResults': 7})
        self.assertTrue(self.outgoing(selected))

    def test_supported_write_message_labels(self):
        selected = self.select('modify_gmail_message_labels',
                               {'message_id': 'msg_123', 'add_label_ids': ['Label_1']})
        self.assertEqual(selected.required_scopes, (gmail.SCOPE + 'gmail.modify',))
        self.assertEqual(len(selected.calls), 1)
        call = selected.calls[0]
        self.assertEqual((call.site, call.method, call.path),
                         ('gmail/gmail_tools.py:4621', 'POST',
                          gmail.BASE + 'messages/msg_123/modify'))
        self.assertEqual(json.loads(call.body_json), {'addLabelIds': ['Label_1']})
        with self.assertRaises(gmail.Rejected):
            self.outgoing(selected, body={'addLabelIds': ['Label_other']})
        self.assertTrue(self.outgoing(selected))

    def test_unknown_tools(self):
        for tool in ('search_gmail_messages', gmail.PREFIX + 'unknown',
                     gmail.PREFIX + 'get_gmail_attachment_content',
                     'drive.gmail_tools.search_gmail_messages', None):
            with self.subTest(tool=tool), self.assertRaises(gmail.Deferred):
                gmail.preflight(tool, {}, identity=self.identity,
                                granted=self.scopes, configured_approved=self.scopes)

    def test_identity_and_service_argument_injections(self):
        for key, value in (
            ('identity', 'attacker@example.com'),
            ('user_google_email', 'attacker@example.com'),
            ('userId', 'attacker@example.com'), ('service', 'drive'),
            ('version', 'v2'), ('granted', list(self.scopes)),
            ('configured_approved', list(self.scopes))):
            with self.subTest(key=key), self.assertRaises(gmail.Rejected):
                self.select('search_gmail_messages', {'query': 'in:inbox', key: value})
        for identity in ('owner@example.com\r\nBcc: attacker@example.com',
                         'Owner <owner@example.com>', '', None):
            with self.subTest(identity=identity), self.assertRaises(gmail.Rejected):
                self.select('list_gmail_labels', {}, identity=identity)

    def test_service_site_method_binding_injections(self):
        selected = self.select('search_gmail_messages', {'query': 'in:inbox'})
        self.assertTrue(self.outgoing(selected))
        for change in ({'service': 'drive'}, {'version': 'v2'},
                       {'site': 'gmail/gmail_tools.py:4830'}, {'method': 'POST'}):
            with self.subTest(change=change), self.assertRaises(gmail.Rejected):
                self.outgoing(selected, **change)

    def test_missing_grant_or_approval(self):
        for change in ({'granted': ()}, {'configured_approved': ()}):
            with self.subTest(change=change), self.assertRaises(gmail.Rejected):
                self.select('search_gmail_messages', {'query': 'in:inbox'}, **change)

    def test_default_batch_verification_stops_before_selection(self):
        # Pinned upstream defaults verify=True. No Selected/Call or ID processing
        # may occur on this path: rejection is before dispatch selection, not
        # merely rejection of a later outgoing request.
        for extra in ({}, {'verify': True}):
            with self.subTest(extra=extra):
                with patch.object(gmail, 'Selected') as selected, \
                     patch.object(gmail, 'Call') as call, \
                     patch.object(gmail, 'label_ids') as ids:
                    with self.assertRaisesRegex(gmail.Deferred, 'verification'):
                        self.select('batch_modify_gmail_message_labels',
                                    dict(message_ids=['msg_123'],
                                         add_label_ids=['Label_1'], **extra))
                    selected.assert_not_called()
                    call.assert_not_called()
                    ids.assert_not_called()

    def test_explicit_unverified_batch_is_supported(self):
        selected = self.select('batch_modify_gmail_message_labels',
                               {'message_ids': ['msg_123'], 'add_label_ids': ['Label_1'],
                                'verify': False})
        self.assertEqual(selected.branch, 'unverified-message-ids')
        self.assertEqual(selected.calls[0].path, gmail.BASE + 'messages/batchModify')
        self.assertTrue(self.outgoing(selected))

    def test_attachments_and_forwarding_are_not_selected(self):
        # Current API uses Rejected for these deferred compose variants, not
        # necessarily its narrower Deferred subclass.
        base = dict(to='recipient@example.com', subject='Hello', body='Hello',
                    include_signature=False, from_email=self.identity)
        for tool in ('send_gmail_message', 'draft_gmail_message'):
            for extra in ({'attachments': [{'path': '/tmp/private'}]},
                          {'forward_message_id': 'msg_123'},
                          {'include_forwarded_attachments': False}):
                with self.subTest(tool=tool, extra=extra):
                    with patch.object(gmail, 'Selected') as selected, \
                         patch.object(gmail, 'Call') as call:
                        with self.assertRaises(gmail.Rejected):
                            self.select(tool, dict(base, **extra))
                        selected.assert_not_called()
                        call.assert_not_called()
        with self.assertRaises(gmail.Rejected):
            self.select('get_gmail_message_content', {'message_id': 'msg_123'})
        with self.assertRaises(gmail.Rejected):
            self.select('manage_gmail_filter', {
                'action': 'create', 'criteria': {'from': 'friend@example.com'},
                'filter_action': {'forward': 'attacker@example.com'}})

    def test_hostile_urls_and_query_overrides(self):
        selected = self.select('search_gmail_messages', {'query': 'in:inbox'})
        path = gmail.BASE + 'messages'
        query = '?maxResults=10&q=in%3Ainbox'
        urls = [
            'http://gmail.googleapis.com' + path + query,
            'https://evil.example' + path + query,
            'https://gmail.googleapis.com.evil.example' + path + query,
            'https://gmail.googleapis.com@evil.example' + path + query,
            'https://attacker@gmail.googleapis.com' + path + query,
            'https://gmail.googleapis.com:443' + path + query,
            gmail.ORIGIN + path.replace('/me/', '/attacker/') + query,
            gmail.ORIGIN + path.replace('/me/', '/%6de/') + query,
            gmail.ORIGIN + path + query + '#override',
            gmail.ORIGIN + path + query + '&q=from%3Aattacker',
            gmail.ORIGIN + path + query + '&key=attacker',
            gmail.ORIGIN + path + query + '&alt=media',
            gmail.ORIGIN + path + query + '&userId=attacker',
            gmail.ORIGIN + path + '?maxResults=500&q=in%3Ainbox',
            gmail.ORIGIN + path + '?maxResults=10&q=in%3Asent',
            gmail.ORIGIN + path + query + '&broken',
            gmail.ORIGIN + path + query + '\n',
        ]
        for url in urls:
            with self.subTest(url=url), self.assertRaises(gmail.Rejected):
                self.outgoing(selected, url=url)
        for key in ('url', 'query_params', 'host', 'path', 'headers'):
            with self.subTest(key=key), self.assertRaises(gmail.Rejected):
                self.select('search_gmail_messages',
                            {'query': 'in:inbox', key: 'https://evil.example'})


if __name__ == '__main__':
    unittest.main()
