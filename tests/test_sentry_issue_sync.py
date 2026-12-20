import importlib.util
import pathlib
import unittest
from unittest import mock
from urllib.parse import parse_qs, urlparse


SCRIPT = pathlib.Path(__file__).resolve().parents[1] / ".github" / "scripts" / "sentry_issue_sync.py"
spec = importlib.util.spec_from_file_location("sentry_issue_sync", SCRIPT)
sync = importlib.util.module_from_spec(spec)
spec.loader.exec_module(sync)


class SentryIssueSyncTests(unittest.TestCase):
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
        self.assertIn("`src/Program.cs:19`", result)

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

    def test_group_is_created_once_and_updated_once_per_changed_state(self):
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
            if path.endswith("/repos/owner/repo/issues") and method == "GET":
                return list(stored_issues), {}
            if path.endswith("/repos/owner/repo/issues") and method == "POST":
                issue = {"number": 10, "body": payload["body"], "user": {"login": sync.BOT}}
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
        self.assertEqual(len(posts), 2)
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

    def test_invalid_fields_are_rejected(self):
        for value in ["42 secret", "-1", "1\nextra", None]:
            with self.subTest(value=value), self.assertRaises(sync.SyncError):
                sync.numeric(value)
        with self.assertRaises(sync.SyncError):
            sync.timestamp("2026-12-20T12:00:00")


if __name__ == "__main__":
    unittest.main()
