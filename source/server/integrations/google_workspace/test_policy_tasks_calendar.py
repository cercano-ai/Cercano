"""Offline stdlib smoke/negative tests for the inert Tasks/Calendar policy.

Positive expectations are grounded in the pinned runtime's upstream
 gtasks/tasks_tools.py:98-123 and 356-446 (see runtime/provenance.txt).
No upstream imports, credentials, prepared-runtime changes, or I/O are needed.
"""
import copy
import unittest

import policy_tasks_calendar as policy


class PolicyTasksCalendarTests(unittest.TestCase):
    LISTS = 'gtasks.tasks_tools.list_task_lists'
    TASKS = 'gtasks.tasks_tools.list_tasks'
    EVENTS = 'gcalendar.calendar_tools.get_events'
    MANAGE_EVENT = 'gcalendar.calendar_tools.manage_event'
    LIST_URL = ('https://tasks.googleapis.com/tasks/v1/users/@me/lists'
                '?maxResults=1000&alt=json')

    def test_unknown_tool_rejected(self):
        for tool in ('unknown', 'gtasks.tasks_tools.delete_everything', '', None):
            with self.subTest(tool=tool), self.assertRaises(policy.Rejected):
                policy.preflight(tool, {})

    def test_injected_service_and_identity_arguments_rejected(self):
        for tool, base in ((self.LISTS, {}), (self.TASKS, {'task_list_id': '@default'}),
                           (self.EVENTS, {'event_id': 'event123'})):
            for key in ('service', 'user_google_email', 'credentials', 'access_token',
                        'identity', 'service_account', 'quotaUser'):
                with self.subTest(tool=tool, key=key), self.assertRaises(policy.Rejected):
                    policy.preflight(tool, dict(base, **{key: 'injected'}))

    def test_calendar_attachment_branches_deferred(self):
        for value in ([], ['file123'], ['https://example.invalid/file']):
            with self.subTest(attachments=value), self.assertRaises(policy.Deferred):
                policy.preflight(self.MANAGE_EVENT,
                                 {'action': 'update', 'event_id': 'event123',
                                  'attachments': value})
        with self.assertRaises(policy.Deferred):
            policy.preflight(self.EVENTS, {'event_id': 'event123',
                                          'include_attachments': True})

    def test_recurring_split_deferred(self):
        with self.assertRaises(policy.Deferred):
            policy.preflight(self.MANAGE_EVENT,
                             {'action': 'update', 'event_id': 'event123',
                              'summary': 'Changed', 'this_and_following': True})

    def test_task_lists_positive_exact_source_call(self):
        # upstream/gtasks/tasks_tools.py:98-123: default maxResults=1000;
        # pageToken only when supplied; service.tasklists().list(**params).
        arguments = {'max_results': 25, 'page_token': 'next-page'}
        original = copy.deepcopy(arguments)
        selected = policy.preflight(self.LISTS, arguments)
        self.assertEqual(arguments, original)
        operation, kwargs = policy.expected_call(selected)
        self.assertEqual(operation, 'tasks.tasklists.list')
        self.assertEqual(kwargs, {'maxResults': 25, 'pageToken': 'next-page'})
        self.assertIsNone(policy.validate_call(selected, operation, kwargs,
                                               service='tasks', version='v1'))
        self.assertIsNone(policy.validate_http(
            selected, operation, 'GET',
            'https://tasks.googleapis.com/tasks/v1/users/@me/lists'
            '?pageToken=next-page&alt=json&maxResults=25'))

    def test_list_tasks_positive_filters_and_paging(self):
        # upstream/gtasks/tasks_tools.py:395-446: booleans, inclusive dueMax
        # adjustment and remaining-page maxResults converted to str.
        selected = policy.preflight(self.TASKS, {'task_list_id': '@default',
                                                'max_results': 3,
                                                'due_max': '2026-11-29T00:00:00Z'})
        expected = {'tasklist': '@default', 'maxResults': 3,
                    'showCompleted': True, 'showDeleted': False,
                    'showHidden': False, 'showAssigned': False,
                    'dueMax': '2026-11-30T00:00:00Z'}
        operation, kwargs = policy.expected_call(selected)
        self.assertEqual((operation, kwargs), ('tasks.tasks.list', expected))
        responses = ({'items': [{'id': 'task1'}], 'nextPageToken': 'page2'},)
        operation, kwargs = policy.expected_call(selected, 1, responses=responses)
        self.assertEqual(kwargs, dict(expected, maxResults='2', pageToken='page2'))
        self.assertIsNone(policy.validate_call(selected, operation, kwargs, 1,
                                               service='tasks', version='v1',
                                               responses=responses))

    def test_wrong_call_service_or_operation_rejected(self):
        selected = policy.preflight(self.LISTS, {})
        operation, kwargs = policy.expected_call(selected)
        for service, version, op, params in (
                ('calendar', 'v1', operation, kwargs),
                ('tasks', 'v3', operation, kwargs),
                ('tasks', 'v1', 'tasks.tasklists.delete', kwargs),
                ('tasks', 'v1', operation, dict(kwargs, access_token='secret'))):
            with self.subTest(service=service, version=version, op=op, params=params):
                with self.assertRaises(policy.Rejected):
                    policy.validate_call(selected, op, params,
                                         service=service, version=version)

    def test_http_credential_and_quota_overrides_rejected(self):
        selected = policy.preflight(self.LISTS, {})
        for key in ('key', 'access_token', 'oauth_token', 'quotaUser', 'userIp',
                    '$.xgafv', 'user_google_email'):
            with self.subTest(key=key), self.assertRaises(policy.Rejected):
                policy.validate_http(selected, 'tasks.tasklists.list', 'GET',
                                     self.LIST_URL + '&' + key + '=injected')

    def test_http_wrong_destinations_and_noncanonical_query_rejected(self):
        selected = policy.preflight(self.LISTS, {})
        for url in (
                self.LIST_URL.replace('https:', 'http:'),
                self.LIST_URL.replace('tasks.googleapis.com', 'example.invalid'),
                self.LIST_URL.replace('tasks.googleapis.com', 'user@tasks.googleapis.com'),
                self.LIST_URL + '#fragment',
                self.LIST_URL + '&alt=json',
                self.LIST_URL + '&broken',
                self.LIST_URL.replace('1000', '%31%30%30%30'),
                self.LIST_URL.replace('1000', '%2531%2530%2530%2530'),
                self.LIST_URL.replace('alt=json', 'alt=%ZZ')):
            with self.subTest(url=url), self.assertRaises(policy.Rejected):
                policy.validate_http(selected, 'tasks.tasklists.list', 'GET', url)

    def test_http_malformed_authority_rejected_with_public_exception(self):
        selected = policy.preflight(self.LISTS, {})
        with self.assertRaises(policy.Rejected):
            policy.validate_http(selected, 'tasks.tasklists.list', 'GET',
                                 self.LIST_URL.replace('tasks.googleapis.com', '[broken'))

    def test_http_embedded_newline_rejected(self):
        selected = policy.preflight(self.LISTS, {})
        with self.assertRaises(policy.Rejected):
            policy.validate_http(selected, 'tasks.tasklists.list', 'GET',
                                 self.LIST_URL.replace('tasks.googleapis.com',
                                                       'tasks.googleapis.com\n'))

    def test_paging_requires_prior_response_provenance(self):
        selected = policy.preflight(self.TASKS, {'task_list_id': '@default'})
        with self.assertRaises(policy.Rejected):
            policy.expected_call(selected, 1)
        with self.assertRaises(policy.Rejected):
            policy.expected_call(selected, 1, responses=({'items': []},))


if __name__ == '__main__':
    unittest.main()
