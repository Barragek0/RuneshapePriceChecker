#!/usr/bin/env python3
"""Mirror Sentry issue groups using a strict allowlist of public fields."""

import datetime
import json
import os
import re
import subprocess
import sys
import urllib.error
import urllib.parse
import urllib.request

BOT = "github-actions[bot]"
MARKER = re.compile(r"<!-- sentry-sync:([0-9]+):([0-9]+):([0-9TZ]+) -->")
SAFE_PATH = re.compile(r"[A-Za-z0-9_./-]+\.cs\Z")
SAFE_TYPES = {
    "System.NullReferenceException", "System.InvalidOperationException",
    "System.ArgumentException", "System.ArgumentNullException",
    "System.ArgumentOutOfRangeException", "System.IndexOutOfRangeException",
    "System.IO.IOException", "System.UnauthorizedAccessException",
    "System.ObjectDisposedException", "System.AccessViolationException",
    "System.OutOfMemoryException", "System.TimeoutException",
    "EXCEPTION_ACCESS_VIOLATION", "EXCEPTION_ACCESS_VIOLATION_READ",
    "EXCEPTION_ACCESS_VIOLATION_WRITE", "EXCEPTION_STACK_OVERFLOW",
}


class SyncError(Exception):
    pass


class NoRedirect(urllib.request.HTTPRedirectHandler):
    def redirect_request(self, req, fp, code, msg, headers, newurl):
        return None


def numeric(value):
    text = str(value)
    if not re.fullmatch(r"[0-9]{1,20}", text):
        raise SyncError("Invalid numeric field in an API response")
    return text


def timestamp(value):
    if not isinstance(value, str) or len(value) > 40:
        raise SyncError("Invalid timestamp in an API response")
    try:
        parsed = datetime.datetime.fromisoformat(value.replace("Z", "+00:00"))
        if parsed.tzinfo is None:
            raise ValueError()
        return parsed.astimezone(datetime.timezone.utc).strftime("%Y%m%dT%H%M%SZ")
    except ValueError:
        raise SyncError("Invalid timestamp in an API response") from None


def request_json(url, token, method="GET", payload=None):
    data = None if payload is None else json.dumps(payload).encode("utf-8")
    request = urllib.request.Request(url, data=data, method=method, headers={
        "Authorization": "Bearer " + token,
        "Accept": "application/json",
        "Content-Type": "application/json",
        "User-Agent": "RuneshapePriceChecker-Sentry-Sync",
    })
    try:
        with urllib.request.build_opener(NoRedirect()).open(request, timeout=30) as response:
            return json.load(response), response.headers
    except urllib.error.HTTPError as error:
        raise SyncError("API request failed with HTTP " + str(error.code)) from None
    except (urllib.error.URLError, TimeoutError, ValueError, OSError):
        raise SyncError("API request failed or returned invalid JSON") from None


def github_pages(base_url, token, path, query=None):
    page = 1
    while True:
        params = dict(query or {}, per_page=100, page=page)
        result, _ = request_json(base_url + path + "?" + urllib.parse.urlencode(params), token)
        if not isinstance(result, list):
            raise SyncError("GitHub returned an unexpected response")
        yield from result
        if len(result) < 100:
            return
        page += 1


def sentry_issues(base_url, token, project_id):
    cursor = None
    seen_cursors = set()
    while True:
        params = {"project": project_id, "query": "issue.category:error", "sort": "date", "limit": 100}
        if cursor:
            params["cursor"] = cursor
        result, headers = request_json(base_url + "issues/?" + urllib.parse.urlencode(params), token)
        if not isinstance(result, list):
            raise SyncError("Sentry returned an unexpected response")
        yield from result
        cursor = None
        for part in headers.get("Link", "").split(","):
            if 'rel="next"' in part and 'results="true"' in part:
                match = re.search(r'cursor="([0-9:]+)"', part)
                if not match:
                    raise SyncError("Sentry pagination cursor was invalid")
                cursor = match.group(1)
                break
        if not cursor:
            return
        if cursor in seen_cursors:
            raise SyncError("Sentry pagination repeated a cursor")
        seen_cursors.add(cursor)


def tracked_sources():
    result = subprocess.run(["git", "ls-files", "--", "*.cs"], check=True, capture_output=True, text=True)
    return sorted({path for path in result.stdout.splitlines() if SAFE_PATH.fullmatch(path)})


def public_crash_details(event, sources):
    """Never copy free-form event fields, paths, function names, or values."""
    types = set()
    frames = []
    if not isinstance(event, dict):
        return types, frames
    for entry in event.get("entries", []):
        if not isinstance(entry, dict) or entry.get("type") != "exception":
            continue
        data = entry.get("data") or {}
        for exception in data.get("values", []):
            if not isinstance(exception, dict):
                continue
            name = exception.get("type")
            if isinstance(name, str) and name in SAFE_TYPES:
                types.add(name)
            stack = exception.get("stacktrace") or {}
            for frame in stack.get("frames", []):
                if not isinstance(frame, dict):
                    continue
                filename = frame.get("filename")
                line = frame.get("lineNo")
                if not isinstance(filename, str) or len(filename) > 4096:
                    continue
                if type(line) is not int or not 1 <= line <= 10000000:
                    continue
                normalized = filename.replace("\\", "/").lower()
                matches = [path for path in sources if normalized == path.lower() or normalized.endswith("/" + path.lower())]
                if len(matches) == 1:
                    frame_text = "`" + matches[0] + ":" + str(line) + "`"
                    if frame_text not in frames:
                        frames.append(frame_text)
    return types, frames[-15:]


def state_marker(issue):
    return "<!-- sentry-sync:{}:{}:{} -->".format(numeric(issue["id"]), numeric(issue["count"]), timestamp(issue["lastSeen"]))


def summary(issue, event, sources):
    issue_id = numeric(issue["id"])
    count = numeric(issue["count"])
    first_seen = timestamp(issue["firstSeen"])
    last_seen = timestamp(issue["lastSeen"])
    types, frames = public_crash_details(event, sources)
    lines = [state_marker(issue), "Sentry issue ID: `" + issue_id + "`",
             "Occurrences: " + count, "First seen (UTC): `" + first_seen + "`",
             "Last seen (UTC): `" + last_seen + "`"]
    if types:
        lines.append("Exception type: " + ", ".join("`" + value + "`" for value in sorted(types)))
    if frames:
        lines.extend(["", "Repository source locations:", *["- " + frame for frame in frames]])
    return "\n".join(lines)


def sync(sentry_base, sentry_token, project_id, github_base, github_token, sources):
    existing = {}
    for issue in github_pages(github_base, github_token, "/issues", {"state": "all"}):
        if issue.get("pull_request") or (issue.get("user") or {}).get("login") != BOT:
            continue
        matches = MARKER.findall(issue.get("body") or "")
        if matches:
            group_id = matches[0][0]
            if group_id in existing:
                raise SyncError("Duplicate generated GitHub issues require manual resolution")
            existing[group_id] = issue

    for group in sentry_issues(sentry_base, sentry_token, project_id):
        group_id = numeric(group["id"])
        project = group.get("project") or {}
        if numeric(project.get("id")) != project_id:
            raise SyncError("Sentry returned an issue from an unexpected project")
        marker = state_marker(group)
        issue = existing.get(group_id)
        if issue:
            known = marker in (issue.get("body") or "")
            if not known:
                number = numeric(issue["number"])
                for comment in github_pages(github_base, github_token, "/issues/" + number + "/comments"):
                    if (comment.get("user") or {}).get("login") == BOT and marker in (comment.get("body") or ""):
                        known = True
                        break
            if known:
                continue

        event, _ = request_json(sentry_base + "issues/" + group_id + "/events/latest/", sentry_token)
        body = summary(group, event, sources)
        if issue:
            request_json(github_base + "/issues/" + numeric(issue["number"]) + "/comments", github_token,
                         "POST", {"body": body})
        else:
            body = "Automatically reported from Sentry. Only allowlisted fields are published.\n\n" + body
            created, _ = request_json(github_base + "/issues", github_token, "POST",
                                      {"title": "Sentry crash " + group_id, "body": body})
            existing[group_id] = created


def main():
    organization = os.environ.get("SENTRY_ORGANIZATION", "")
    project = os.environ.get("SENTRY_PROJECT_ID", "")
    sentry_token = os.environ.get("SENTRY_AUTH_TOKEN", "")
    github_token = os.environ.get("GITHUB_TOKEN", "")
    repository = os.environ.get("GITHUB_REPOSITORY", "")
    if not re.fullmatch(r"[a-zA-Z0-9][a-zA-Z0-9_-]{0,62}", organization):
        raise SyncError("SENTRY_ORGANIZATION is missing or invalid")
    if not sentry_token or not github_token:
        raise SyncError("A required API token is missing")
    if not re.fullmatch(r"[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+", repository):
        raise SyncError("GITHUB_REPOSITORY is missing or invalid")
    sentry_base = "https://sentry.io/api/0/organizations/" + organization + "/"
    github_base = "https://api.github.com/repos/" + repository
    sync(sentry_base, sentry_token, numeric(project), github_base, github_token, tracked_sources())
    print("Sentry issue sync completed.")


if __name__ == "__main__":
    try:
        main()
    except SyncError as error:
        print(str(error), file=sys.stderr)
        sys.exit(1)
    except Exception:
        print("Sentry issue sync failed; no event data was logged.", file=sys.stderr)
        sys.exit(1)
