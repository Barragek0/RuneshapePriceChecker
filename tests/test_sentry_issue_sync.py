import importlib.util
import http.client
import io
import pathlib
import unittest
import urllib.error
from contextlib import redirect_stderr
from unittest import mock
from urllib.parse import parse_qs, urlparse


SCRIPT = pathlib.Path(__file__).resolve().parents[1] / ".github" / "scripts" / "sentry_issue_sync.py"
spec = importlib.util.spec_from_file_location("sentry_issue_sync", SCRIPT)
sync = importlib.util.module_from_spec(spec)
spec.loader.exec_module(sync)


class SentryIssueSyncTests(unittest.TestCase):
    def test_read_retries_after_truncated_response(self):
        class Response(io.BytesIO):
            headers = {}

        opener = mock.Mock()
        opener.open.side_effect = [
            http.client.IncompleteRead(b"partial private response"),
            Response(b"[]"),
        ]
        with mock.patch.object(sync.urllib.request, "build_opener", return_value=opener), \
             mock.patch.object(sync.time, "sleep") as pause:
            self.assertEqual(sync.request_json("https://sentry.io/api/0/example", "token"), ([], {}))
        self.assertEqual(opener.open.call_count, 2)
        pause.assert_called_once_with(1)

    def test_ambiguous_github_write_is_reported_without_retrying_or_leaking_data(self):
        opener = mock.Mock()
        opener.open.side_effect = http.client.IncompleteRead(b"private response body")
        with mock.patch.object(sync.urllib.request, "build_opener", return_value=opener), \
             mock.patch.object(sync.time, "sleep") as pause:
            with self.assertRaisesRegex(sync.SyncError, r"^GitHub POST failed during transport \(IncompleteRead\)$"):
                sync.request_json("https://api.github.com/repos/example/private-project/issues",
                                  "private-token", "POST", {"body": "private event data"})
        opener.open.assert_called_once()
        pause.assert_not_called()

    def test_permission_denial_is_reported_immediately(self):
        url = "https://sentry.io/api/0/organizations/private-project/issues/"
        opener = mock.Mock()
        opener.open.side_effect = urllib.error.HTTPError(url, 403, "private error payload", {}, None)
        with mock.patch.object(sync.urllib.request, "build_opener", return_value=opener):
            with self.assertRaisesRegex(sync.SyncError, r"^Sentry GET failed with HTTP 403$"):
                sync.request_json(url, "private-token")
        opener.open.assert_called_once()

    def test_unexpected_error_logs_type_without_the_exception_message(self):
        stderr = io.StringIO()
        with mock.patch.object(sync, "main", side_effect=TypeError("private crash payload")), redirect_stderr(stderr):
            self.assertEqual(sync.cli(), 1)
        self.assertIn("TypeError", stderr.getvalue())
        self.assertNotIn("private crash payload", stderr.getvalue())

    def test_nullable_event_details_do_not_break_the_allowlisted_summary(self):
        group = {"id": "42", "count": "1", "firstSeen": "2026-12-20T01:00:00Z",
                 "lastSeen": "2026-12-20T02:00:00Z"}
        for entries in (None, [{"type": "exception", "data": {"values": None}}],
                        [{"type": "exception", "data": {"values": [{"stacktrace": {"frames": None}}]}}]):
            with self.subTest(entries=entries):
                event = {"entries": entries, "tags": None, "message": "private crash payload"}
                self.assertEqual(sync.issue_title(group, event), "Error: Unknown error")
                result = sync.summary(group, event, [])
                self.assertIn("Occurrences: 1", result)
                self.assertNotIn("private crash payload", result)

    def test_allowlist_never_copies_sensitive_fields(self):
        private = "alice@example.com C:\\Users\\Alice\\secret-token"
        group = {
            "id": "42", "count": "3", "firstSeen": "2026-12-20T01:00:00Z",
            "lastSeen": "2026-12-20T02:00:00Z", "title": private,
            "metadata": {"value": private},
        }
        event = {
            "user": {"email": private}, "message": private,
            "entries": [{"type": "exception", "data": {"values": [{
                "type": "System.NullReferenceException", "value": private,
                "stacktrace": {"frames": [
                    {"filename": "C:\\Users\\Alice\\work\\src\\Program.cs", "lineNo": 19, "function": private},
                    {"filename": private, "lineNo": 1, "context": private},
                ]},
            }]}}],
        }
        result = sync.summary(group, event, ["src/Program.cs"])
        self.assertNotIn("Alice", result)
        self.assertNotIn("example.com", result)
        self.assertNotIn("secret-token", result)
        self.assertIn("System.NullReferenceException", result)
        self.assertIn("src/Program.cs:19", result)

    def test_symbolicated_managed_frame_cannot_publish_private_frame_data(self):
        secret = "Alice-private-token@example.com"
        group = {"id": "42", "count": "1", "firstSeen": "2026-12-20T01:00:00Z",
                 "lastSeen": "2026-12-20T02:00:00Z", "title": secret}
        event = {"message": secret, "user": {"email": secret}, "entries": [{"type": "exception",
                 "data": {"values": [{"type": "System.InvalidOperationException", "value": secret,
                 "stacktrace": {"frames": [{"filename": "C:/Users/Alice/work/src/Program.cs",
                 "abs_path": secret, "function": secret, "context_line": secret,
                 "pre_context": [secret], "post_context": [secret], "vars": {"password": secret},
                 "lineNo": 42}]}}]}}]}
        result = sync.issue_title(group, event) + "\n" + sync.summary(group, event, ["src/Program.cs"])
        self.assertIn("src/Program.cs:42", result)
        for forbidden in (secret, "Alice", "password", "context_line"):
            self.assertNotIn(forbidden, result)

    def test_log_excerpt_excludes_private_text_and_non_error_entries(self):
        log = ("10:00:00.000 [Information] App: private info\n"
               "10:00:01.000 [Error] App: Failed to reload settings: Alice@example.com token\n"
               "System.InvalidOperationException: C:/Users/Alice/secret\n"
               " at Private.Method() in C:/Users/Alice/work/src/Program.cs:line 42\n"
               "10:00:02.000 [Warning] App: skip private warning\n"
               "10:00:03.000 [Error] App: an unknown Alice@example.com message\n")
        lines = sync.safe_error_excerpt(log, ["src/Program.cs"])
        rendered = "\n".join(lines)
        self.assertIn("[Error] Failed to reload settings", rendered)
        self.assertIn("System.InvalidOperationException", rendered)
        self.assertIn("src/Program.cs:42", rendered)
        self.assertIn("[message omitted]", rendered)
        for value in ("Alice", "example.com", "token", "private info", "private warning", "Private.Method"):
            self.assertNotIn(value, rendered)

    def test_log_attachment_is_bounded_and_only_safe_excerpt_is_returned(self):
        from io import BytesIO
        class Response(BytesIO):
            pass
        response = Response(b"10:00:00.000 [Error] App: Failed to reload settings: secret\n")
        opener = mock.Mock()
        opener.open.return_value = response
        event = {"eventID": "a" * 32}
        attachments = [{"id": "3", "name": "20261220-abc-log.txt", "size": 100}]
        with mock.patch.object(sync, "request_json", return_value=(attachments, {})), \
             mock.patch.object(sync.urllib.request, "build_opener", return_value=opener):
            lines = sync.fetch_error_excerpt("https://sentry.io/api/0/organizations/acme/", "token", "123", event, [])
        self.assertEqual(lines, ["10:00:00.000 [Error] Failed to reload settings"])
        self.assertNotIn("secret", str(lines))

    def test_attachment_redirect_does_not_send_sentry_token_to_storage(self):
        import io
        from urllib.error import HTTPError
        redirect = HTTPError("https://sentry.io/path", 302, "Found",
                             {"Location": "https://bucket.s3.amazonaws.com/file?signature=test"}, None)
        response = io.BytesIO(b"10:00:00.000 [Error] App: Failed to reload settings: private\n")
        opener = mock.Mock()
        opener.open.side_effect = [redirect, response]
        event = {"eventID": "b" * 32}
        attachments = [{"id": "4", "name": "abc-log.txt", "size": 100}]
        with mock.patch.object(sync, "request_json", return_value=(attachments, {})), \
             mock.patch.object(sync.urllib.request, "build_opener", return_value=opener):
            result = sync.fetch_error_excerpt("https://sentry.io/api/0/organizations/acme/", "secret", "123", event, [])
        self.assertEqual(result, ["10:00:00.000 [Error] Failed to reload settings"])
        first = opener.open.call_args_list[0].args[0]
        second = opener.open.call_args_list[1].args[0]
        self.assertEqual(first.get_header("Authorization"), "Bearer secret")
        self.assertIsNone(second.get_header("Authorization"))

    def test_untrusted_attachment_redirect_is_ignored(self):
        from urllib.error import HTTPError
        redirect = HTTPError("https://sentry.io/path", 302, "Found", {"Location": "https://evil.example/path"}, None)
        opener = mock.Mock()
        opener.open.side_effect = redirect
        with mock.patch.object(sync, "request_json", return_value=([{"id": "4", "name": "abc-log.txt", "size": 10}], {})), \
             mock.patch.object(sync.urllib.request, "build_opener", return_value=opener):
            result = sync.fetch_error_excerpt("https://sentry.io/api/0/organizations/acme/", "secret", "123", {"eventID": "b" * 32}, [])
        self.assertEqual(result, [])
        self.assertEqual(opener.open.call_count, 1)

    def test_truncated_optional_attachment_does_not_block_issue_creation(self):
        response = mock.MagicMock()
        response.__enter__.return_value.read.side_effect = http.client.IncompleteRead(b"private log")
        opener = mock.Mock()
        opener.open.return_value = response
        attachments = [{"id": "4", "name": "abc-log.txt", "size": 10}]
        with mock.patch.object(sync, "request_json", return_value=(attachments, {})), \
             mock.patch.object(sync.urllib.request, "build_opener", return_value=opener):
            result = sync.fetch_error_excerpt("https://sentry.io/api/0/organizations/acme/",
                                              "secret", "123", {"eventID": "b" * 32}, [])
        self.assertEqual(result, [])

    def test_managed_absolute_path_is_reduced_to_tracked_relative_path(self):
        event = {"entries": [{"type": "exception", "data": {"values": [{
            "type": "System.InvalidOperationException", "stacktrace": {"frames": [{
                "filename": "Program.cs", "absPath": "C:/Users/Alice/work/src/Program.cs", "lineNo": 17,
                "function": "alice@example.com"}]}}]}}]}
        _, frames = sync.public_crash_details(event, ["src/Program.cs"])
        self.assertEqual(frames, ["src/Program.cs:17"])
        self.assertNotIn("Alice", str(frames))

    def test_conflicting_managed_paths_are_omitted(self):
        event = {"entries": [{"type": "exception", "data": {"values": [{
            "stacktrace": {"frames": [{"filename": "src/One.cs", "absPath": "C:/Users/Alice/src/Two.cs", "lineNo": 2}]}}]}}]}
        _, frames = sync.public_crash_details(event, ["src/One.cs", "src/Two.cs"])
        self.assertEqual(frames, [])

    def test_native_crash_details_are_useful_and_exclude_private_values(self):
        event = {
            "level": "fatal", "release": {"version": "runeshape-price-checker@1.1.0.0"},
            "contexts": {"os": {"name": "Windows", "version": "10.0.26100", "build": "26100"}},
            "entries": [{"type": "exception", "data": {"values": [{
                "type": "STATUS_HEAP_CORRUPTION", "mechanism": {"handled": False},
                "value": "C:/Users/Alice/private@example.com",
                "stacktrace": {"frames": [
                    {"package": "C:/Windows/System32/ntdll.dll", "function": "RtlFreeHeap", "instructionAddr": "0x7ff99e7a2f75"},
                    {"package": "ntdll.dll", "function": "AlicePrivate"},
                    {"package": "C:/Users/Alice/secret.dll", "function": "AlicePrivate", "filename": "C:/Users/Alice/private.cs"},
                ]},
            }]}}],
        }
        group = {"id": "42", "count": "1", "firstSeen": "2026-12-20T01:00:00Z",
                 "lastSeen": "2026-12-20T02:00:00Z", "title": "STATUS_HEAP_CORRUPTION / 0x7ff99e7a2f75"}
        text = sync.summary(group, event, [])
        self.assertEqual(sync.issue_title(group, event), "Fatal Error: STATUS_HEAP_CORRUPTION / 0x7ff99e7a2f75")
        for expected in ("Unhandled", "1.1.0.0", "Windows 10.0.26100 26100", "ntdll.dll RtlFreeHeap 0x7ff99e7a2f75"):
            self.assertIn(expected, text)
        for forbidden in ("Alice", "example.com", "secret.dll"):
            self.assertNotIn(forbidden, text)

    def test_unknown_exception_and_ambiguous_or_invalid_paths_are_not_published(self):
        event = {"entries": [{"type": "exception", "data": {"values": [{
            "type": "SensitiveException_user@example.com",
            "stacktrace": {"frames": [
                {"filename": "C:/private/src/Program.cs", "lineNo": 2},
                {"filename": "C:/private/Program.cs", "lineNo": -1},
            ]},
        }]}}]}
        types, frames = sync.public_crash_details(event, ["src/Program.cs", "Program.cs"])
        self.assertEqual(types, set())
        self.assertEqual(frames, [])

    def test_title_extracts_safe_native_status_from_exception_value(self):
        group = {"title": "RtlReportFatalFailure", "level": "fatal"}
        event = {"entries": [{"type": "exception", "data": {"values": [{
            "type": "Fatal Error", "value": "STATUS_HEAP_CORRUPTION / 0x7ff99e7a2f75 C:/Users/Alice/private@example.com"
        }]}}]}
        title = sync.issue_title(group, event)
        self.assertEqual(title, "Fatal Error: STATUS_HEAP_CORRUPTION / 0x7ff99e7a2f75")
        self.assertNotIn("Alice", title)
        self.assertNotIn("example.com", title)

    def test_additional_fields_only_publish_known_safe_values(self):
        event = {"contexts": {"device": {"arch": "x86_64", "name": "Alice PC"},
                              "os": {"kernel_version": "10.0.26100.10248"},
                              "runtime": {"name": ".NET", "version": "8.0.27"}},
                 "tags": [{"key": "ocr.backend", "value": "windows"},
                          {"key": "ocr.capture_mode", "value": "printwindow"},
                          {"key": "ocr.language", "value": "eng"},
                          {"key": "mechanism", "value": "minidump"},
                          {"key": "user.email", "value": "alice@example.com"},
                          {"key": "environment", "value": "alice@example.com"}]}
        fields = "\n".join(sync.additional_fields(event))
        for expected in ("x86_64", "10.0.26100.10248", ".NET 8.0.27", "windows", "printwindow", "eng", "minidump"):
            self.assertIn(expected, fields)
        self.assertNotIn("Alice", fields)
        self.assertNotIn("example.com", fields)

    def test_group_is_created_once_without_commenting_on_later_events(self):
        group = {"id": "42", "count": "1", "firstSeen": "2026-12-20T01:00:00Z",
                 "lastSeen": "2026-12-20T02:00:00Z", "project": {"id": "123"}}
        stored_issues = []
        comments = []
        posts = []

        def fake_request(url, token, method="GET", payload=None):
            path = urlparse(url).path
            if path.endswith("/organizations/acme/issues/"):
                return [dict(group)], {}
            if path.endswith("/organizations/acme/issues/42/events/latest/"):
                return {"entries": [], "user": {"email": "private@example.com"}}, {}
            if path.endswith("/repos/owner/repo/labels") and method == "GET":
                return [{"name": "sentry"}], {}
            if path.endswith("/repos/owner/repo/issues") and method == "GET":
                return list(stored_issues), {}
            if path.endswith("/repos/owner/repo/issues") and method == "POST":
                issue = {"number": 10, "title": payload["title"], "labels": [{"name": "sentry"}], "body": payload["body"], "user": {"login": sync.BOT}}
                stored_issues.append(issue)
                posts.append(payload)
                return issue, {}
            if path.endswith("/repos/owner/repo/issues/10/comments") and method == "GET":
                return list(comments), {}
            if path.endswith("/repos/owner/repo/issues/10/comments") and method == "POST":
                comments.append({"body": payload["body"], "user": {"login": sync.BOT}})
                posts.append(payload)
                return comments[-1], {}
            raise AssertionError("Unexpected request")

        with mock.patch.object(sync, "request_json", side_effect=fake_request):
            for _ in range(2):
                sync.sync("https://sentry.io/api/0/organizations/acme/", "token", "123",
                          "https://api.github.com/repos/owner/repo", "token", [])
            self.assertEqual(len(posts), 1)
            group["count"] = "2"
            group["lastSeen"] = "2026-12-20T03:00:00Z"
            for _ in range(2):
                sync.sync("https://sentry.io/api/0/organizations/acme/", "token", "123",
                          "https://api.github.com/repos/owner/repo", "token", [])
        self.assertEqual(len(posts), 1)
        self.assertNotIn("private@example.com", str(posts))

    def test_sentry_pagination_uses_only_cursor_from_link(self):
        calls = []

        def fake_request(url, token):
            calls.append(url)
            if len(calls) == 1:
                return [{"id": "1"}], {"Link": '<https://evil.example/steal>; rel="next"; results="true"; cursor="0:100:0"'}
            return [{"id": "2"}], {}

        with mock.patch.object(sync, "request_json", side_effect=fake_request):
            result = list(sync.sentry_issues("https://sentry.io/api/0/organizations/acme/", "token", "123"))
        self.assertEqual([item["id"] for item in result], ["1", "2"])
        self.assertEqual(urlparse(calls[1]).hostname, "sentry.io")
        self.assertEqual(parse_qs(urlparse(calls[1]).query)["cursor"], ["0:100:0"])

    def test_existing_issue_is_not_commented_on_or_recreated(self):
        group = {"id": "42", "count": "1", "firstSeen": "2026-12-20T01:00:00Z",
                 "lastSeen": "2026-12-20T02:00:00Z", "project": {"id": "123"}}
        issue = {"number": 10, "title": "Sentry crash 42", "labels": [],
                 "body": sync.state_marker(group), "user": {"login": sync.BOT}}
        mutations = []

        def fake_request(url, token, method="GET", payload=None):
            path = urlparse(url).path
            if method != "GET":
                mutations.append((method, path, payload))
                return {}, {}
            if path.endswith("/organizations/acme/issues/"):
                return [group], {}
            if path.endswith("/repos/owner/repo/issues"):
                return [issue], {}
            raise AssertionError(path)

        with mock.patch.object(sync, "request_json", side_effect=fake_request):
            for _ in range(2):
                sync.sync("https://sentry.io/api/0/organizations/acme/", "token", "123",
                          "https://api.github.com/repos/owner/repo", "token", [])
        self.assertEqual(mutations, [])

    def test_only_resolved_sentry_groups_close_their_open_github_issues(self):
        base = {"count": "1", "firstSeen": "2026-12-20T01:00:00Z",
                "lastSeen": "2026-12-20T02:00:00Z", "project": {"id": "123"}}
        groups = [dict(base, id="42", status="resolved"), dict(base, id="43", status="unresolved"),
                  dict(base, id="44", status="resolved")]
        issues = [{"number": int(g["id"]), "state": "closed" if g["id"] == "44" else "open",
                   "body": sync.state_marker(g) + sync.FORMAT_MARKER, "user": {"login": sync.BOT}} for g in groups]
        patches = []

        def fake_request(url, token, method="GET", payload=None):
            path = urlparse(url).path
            if method == "PATCH":
                patches.append((path, payload))
                return {}, {}
            if path.endswith("/organizations/acme/issues/"):
                return groups, {}
            if path.endswith("/repos/owner/repo/issues"):
                return issues, {}
            raise AssertionError(path)

        with mock.patch.object(sync, "request_json", side_effect=fake_request):
            sync.sync("https://sentry.io/api/0/organizations/acme/", "token", "123",
                      "https://api.github.com/repos/owner/repo", "token", [])
        self.assertEqual(patches, [("/repos/owner/repo/issues/42", {"state": "closed", "state_reason": "completed"})])

    def test_regression_reopens_once_and_retries_without_duplicate_comments(self):
        group = {"id": "42", "count": "3", "firstSeen": "2026-12-20T01:00:00Z",
                 "lastSeen": "2026-12-20T02:00:00Z", "project": {"id": "123"},
                 "status": "unresolved", "substatus": "regressed"}
        issue = {"number": 10, "state": "closed", "closed_at": "2026-12-20T01:30:00Z",
                 "body": sync.state_marker(group), "user": {"login": sync.BOT}}
        comments = []
        fail_reopen = [True]

        def fake_request(url, token, method="GET", payload=None):
            path = urlparse(url).path
            if path.endswith("/organizations/acme/issues/"):
                return [group], {}
            if path.endswith("/organizations/acme/issues/42/events/latest/"):
                return {"user": {"email": "private@example.com"}}, {}
            if path.endswith("/repos/owner/repo/issues"):
                return [issue], {}
            if path.endswith("/issues/10/comments"):
                if method == "POST":
                    comments.append({"body": payload["body"], "user": {"login": sync.BOT}})
                    return comments[-1], {}
                return comments, {}
            if path.endswith("/issues/10") and method == "PATCH":
                if fail_reopen[0]:
                    fail_reopen[0] = False
                    raise sync.SyncError("temporary failure")
                issue["state"] = "open"
                return issue, {}
            raise AssertionError(path)

        args = ("https://sentry.io/api/0/organizations/acme/", "token", "123",
                "https://api.github.com/repos/owner/repo", "token", [])
        with mock.patch.object(sync, "request_json", side_effect=fake_request):
            with self.assertRaises(sync.SyncError):
                sync.sync(*args)
            sync.sync(*args)
            group["count"] = "4"
            sync.sync(*args)
        self.assertEqual(issue["state"], "open")
        self.assertEqual(len(comments), 1)
        self.assertNotIn("private@example.com", comments[0]["body"])

    def test_closed_issue_is_not_reopened_without_regression(self):
        group = {"id": "42", "count": "1", "firstSeen": "2026-12-20T01:00:00Z",
                 "lastSeen": "2026-12-20T02:00:00Z", "project": {"id": "123"}, "status": "unresolved"}
        issue = {"number": 10, "state": "closed", "body": sync.state_marker(group), "user": {"login": sync.BOT}}
        def fake_request(url, token, method="GET", payload=None):
            if urlparse(url).path.endswith("/organizations/acme/issues/"):
                return [group], {}
            if urlparse(url).path.endswith("/repos/owner/repo/issues"):
                return [issue], {}
            raise AssertionError("Unexpected request")
        with mock.patch.object(sync, "request_json", side_effect=fake_request):
            sync.sync("https://sentry.io/api/0/organizations/acme/", "token", "123",
                      "https://api.github.com/repos/owner/repo", "token", [])

    def test_invalid_fields_are_rejected(self):
        for value in ["42 secret", "-1", "1\nextra", None]:
            with self.subTest(value=value), self.assertRaises(sync.SyncError):
                sync.numeric(value)
        with self.assertRaises(sync.SyncError):
            sync.timestamp("2026-12-20T12:00:00")


if __name__ == "__main__":
    unittest.main()
