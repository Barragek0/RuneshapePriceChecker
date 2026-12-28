#!/usr/bin/env python3
"""Mirror Sentry issue groups using a strict allowlist of public fields."""

import datetime
import http.client
import json
import os
import re
import subprocess
import sys
import time
import traceback
import urllib.error
import urllib.parse
import urllib.request

BOT = "github-actions[bot]"
MARKER = re.compile(r"<!-- sentry-sync:([0-9]+):([0-9]+):([0-9TZ]+) -->")
SAFE_PATH = re.compile(r"[A-Za-z0-9_./-]+\.cs\Z")
SAFE_TYPES = {
    "STATUS_HEAP_CORRUPTION", "STATUS_STACK_BUFFER_OVERRUN",
    "STATUS_ACCESS_VIOLATION", "STATUS_STACK_OVERFLOW", "STATUS_BREAKPOINT",
    "System.NullReferenceException", "System.InvalidOperationException",
    "System.ArgumentException", "System.ArgumentNullException",
    "System.ArgumentOutOfRangeException", "System.IndexOutOfRangeException",
    "System.IO.IOException", "System.UnauthorizedAccessException",
    "System.ObjectDisposedException", "System.AccessViolationException",
    "System.OutOfMemoryException", "System.TimeoutException",
    "EXCEPTION_ACCESS_VIOLATION", "EXCEPTION_ACCESS_VIOLATION_READ",
    "EXCEPTION_ACCESS_VIOLATION_WRITE", "EXCEPTION_STACK_OVERFLOW",
}
FORMAT_MARKER = "<!-- sentry-sync-format:3 -->"
SAFE_MODULES = {"ntdll.dll", "kernel32.dll", "kernelbase.dll", "ucrtbase.dll",
                "coreclr.dll", "clr.dll", "runeshapepricechecker.exe"}
SAFE_SYMBOLS = {"RtlFreeHeap", "RtlAllocateHeap", "RtlReportFatalFailure", "RtlReportCriticalFailure",
                "RtlpHeapHandleError", "RtlpHpHeapHandleError", "LocalFree", "RtlRaiseException",
                "RtlUserThreadStart", "BaseThreadInitThunk", "RaiseException", "UnhandledExceptionFilter",
                "KiUserExceptionDispatcher", "NtTerminateProcess", "abort", "free", "malloc"}
ADDRESS = re.compile(r"0x[0-9a-fA-F]{4,16}\Z")
VERSION = re.compile(r"(?:runeshape-price-checker@)?([0-9]{1,5}(?:\.[0-9]{1,5}){1,3})\Z")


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
    service = "Sentry" if urllib.parse.urlsplit(url).hostname == "sentry.io" else "GitHub"
    operation = f"{service} {method}"
    # A write may have succeeded before the connection failed. Let the next sync reconcile it.
    attempts = 3 if method == "GET" else 1
    opener = urllib.request.build_opener(NoRedirect())
    for attempt in range(attempts):
        try:
            with opener.open(request, timeout=30) as response:
                return json.load(response), response.headers
        except urllib.error.HTTPError as error:
            failure = f"{operation} failed with HTTP {error.code}"
            if error.code not in (502, 503, 504):
                raise SyncError(failure) from None
        except (urllib.error.URLError, OSError, http.client.HTTPException) as error:
            failure = f"{operation} failed during transport ({type(error).__name__})"
        except ValueError:
            raise SyncError(f"{operation} returned invalid JSON") from None
        if attempt + 1 < attempts:
            time.sleep(2 ** attempt)
    raise SyncError(failure)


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


def array_field(record, key):
    value = record.get(key) if isinstance(record, dict) else None
    return value if isinstance(value, list) else ()


def event_exceptions(event):
    for entry in array_field(event, "entries"):
        if isinstance(entry, dict) and entry.get("type") == "exception":
            for exception in array_field(entry.get("data"), "values"):
                if isinstance(exception, dict):
                    yield exception


def public_crash_details(event, sources):
    """Publish only validated crash fields and known system-module symbols."""
    types = set()
    frames = []
    for exception in event_exceptions(event):
        name = exception.get("type")
        if isinstance(name, str) and name in SAFE_TYPES:
            types.add(name)
        stack = exception.get("stacktrace") or {}
        for frame in array_field(stack, "frames"):
            if not isinstance(frame, dict):
                continue
            line = frame.get("lineNo")
            parts = []
            if type(line) is int and 1 <= line <= 10000000:
                matches = set()
                for filename in (frame.get("filename"), frame.get("absPath"), frame.get("abs_path")):
                    if not isinstance(filename, str) or len(filename) > 4096:
                        continue
                    normalized = filename.replace("\\", "/").lower()
                    matches.update(path for path in sources if normalized == path.lower()
                                   or normalized.endswith("/" + path.lower()))
                if len(matches) == 1:
                    parts.append(next(iter(matches)) + ":" + str(line))
            package = frame.get("package") or frame.get("module") or ""
            module = package.replace("\\", "/").rsplit("/", 1)[-1].lower() if isinstance(package, str) else ""
            if module in SAFE_MODULES:
                symbol = frame.get("function") or frame.get("symbol")
                parts.append(module)
                if isinstance(symbol, str) and symbol in SAFE_SYMBOLS:
                    parts.append(symbol)
            address = frame.get("instructionAddr")
            if isinstance(address, str) and ADDRESS.fullmatch(address):
                parts.append(address)
            if parts:
                frames.append(" ".join(parts))
    return types, frames[-100:]


def event_fields(event):
    event = event if isinstance(event, dict) else {}
    release = event.get("release") or {}
    release = release.get("version", "") if isinstance(release, dict) else release
    match = VERSION.fullmatch(release) if isinstance(release, str) else None
    version = match.group(1) if match else None
    contexts = event.get("contexts") or {}
    os_context = contexts.get("os") or {} if isinstance(contexts, dict) else {}
    os_name = os_context.get("name") if isinstance(os_context, dict) else None
    os_version = os_context.get("version") if isinstance(os_context, dict) else None
    os_build = os_context.get("build") if isinstance(os_context, dict) else None
    os_parts = []
    if os_name == "Windows":
        os_parts.append("Windows")
        for value in (os_version, os_build):
            if isinstance(value, str) and re.fullmatch(r"[0-9]{1,8}(?:\.[0-9]{1,8}){0,4}", value):
                os_parts.append(value)
    handled = None
    for exception in event_exceptions(event):
        mechanism = exception.get("mechanism")
        if isinstance(mechanism, dict) and type(mechanism.get("handled")) is bool:
            handled = mechanism["handled"]
    if handled is None:
        for tag in array_field(event, "tags"):
            if isinstance(tag, dict) and tag.get("key") == "handled" and tag.get("value") in ("yes", "no"):
                handled = tag["value"] == "yes"
    return version, " ".join(os_parts) or None, handled


def additional_fields(event):
    if not isinstance(event, dict):
        return []
    fields = []
    contexts = event.get("contexts") or {}
    if isinstance(contexts, dict):
        device = contexts.get("device") or {}
        arch = device.get("arch") if isinstance(device, dict) else None
        if arch in ("x86", "x86_64", "amd64", "arm", "arm64"):
            fields.append("Architecture: " + arch)
        os_context = contexts.get("os") or {}
        kernel = os_context.get("kernel_version") if isinstance(os_context, dict) else None
        if isinstance(kernel, str) and re.fullmatch(r"[0-9]{1,8}(?:\.[0-9]{1,8}){1,4}", kernel):
            fields.append("OS kernel version: " + kernel)
        runtime = contexts.get("runtime") or {}
        if isinstance(runtime, dict) and runtime.get("name") in (".NET", ".NET Core"):
            version = runtime.get("version")
            if isinstance(version, str) and VERSION.fullmatch(version):
                fields.append("Runtime: " + runtime["name"] + " " + version)
    allowed_tags = {
        "ocr.backend": ("OCR backend", {"windows", "tesseract"}),
        "ocr.capture_mode": ("OCR capture mode", {"printwindow", "desktop"}),
        "ocr.language": ("OCR language", {"eng", "fra", "deu", "spa", "por", "rus", "tha", "chi_tra", "kor", "jpn"}),
        "mechanism": ("Crash mechanism", {"minidump", "generic"}),
        "environment": ("Environment", {"production", "development", "staging"}),
        "level": ("Severity", {"fatal", "error", "warning", "info", "debug"}),
    }
    for tag in array_field(event, "tags"):
        key = tag.get("key") if isinstance(tag, dict) else None
        if isinstance(key, str) and key in allowed_tags:
            label, allowed = allowed_tags[key]
            value = tag.get("value")
            if isinstance(value, str) and value in allowed:
                fields.append(label + ": " + value)
    return fields


def safe_error_excerpt(log_text, sources):
    """Retain recent error boundaries, known messages, and tracked source locations only."""
    if not isinstance(log_text, str):
        return []
    headers = re.compile(r"^(\d{2}:\d{2}:\d{2}\.\d{3}) \[(Error|Critical)\] ([^:\r\n]+): (.*)$")
    next_record = re.compile(r"^\d{2}:\d{2}:\d{2}\.\d{3} \[[A-Za-z]+\] ")
    known_messages = ("Failed to reload settings", "Failed to render overlay snapshot",
                      "OCR snapshot read failed", "Automatic crash reporting initialization failed")
    blocks = []
    current = None
    for line in log_text.splitlines():
        match = headers.match(line)
        if match:
            message = next((value for value in known_messages if match.group(4).startswith(value + ":")
                            or match.group(4) == value), "[message omitted]")
            current = [match.group(1) + " [" + match.group(2) + "] " + message]
            blocks.append(current)
        elif next_record.match(line):
            current = None
        elif current is not None and len(current) < 12:
            for exception_type in sorted(SAFE_TYPES):
                if re.search(r"(?<![A-Za-z0-9_])" + re.escape(exception_type) + r"(?![A-Za-z0-9_])", line):
                    if exception_type not in current:
                        current.append(exception_type)
            location = re.search(r" in (.+):line ([0-9]{1,7})\s*$", line)
            if location:
                path = location.group(1).replace("\\", "/").lower()
                matches = [source for source in sources if path == source.lower() or path.endswith("/" + source.lower())]
                if len(matches) == 1 and int(location.group(2)) > 0:
                    frame = matches[0] + ":" + location.group(2)
                    if frame not in current:
                        current.append(frame)
    return [line for block in blocks[-3:] for line in block]


def fetch_error_excerpt(sentry_base, token, project_id, event, sources):
    """Fetch only the current log; optional attachment failures never block issue creation."""
    event_id = event.get("eventID") if isinstance(event, dict) else None
    match = re.fullmatch(r"https://sentry\.io/api/0/organizations/([A-Za-z0-9_-]+)/", sentry_base)
    if not match or not isinstance(event_id, str) or not re.fullmatch(r"[a-fA-F0-9]{32}", event_id):
        return []
    root = "https://sentry.io/api/0/projects/{}/{}/events/{}/attachments/".format(
        match.group(1), numeric(project_id), event_id)
    try:
        attachments, _ = request_json(root, token)
        if not isinstance(attachments, list):
            return []
        for attachment in attachments:
            if not isinstance(attachment, dict):
                continue
            name = attachment.get("name")
            size = attachment.get("size")
            if not isinstance(name, str) or not re.fullmatch(r"[A-Za-z0-9_.-]+-log\.txt", name):
                continue
            if type(size) is not int or not 0 <= size <= 5 * 1024 * 1024:
                continue
            url = root + numeric(attachment.get("id")) + "/?download=1"
            request = urllib.request.Request(url, headers={"Authorization": "Bearer " + token,
                                                          "User-Agent": "RuneshapePriceChecker-Sentry-Sync"})
            # Do not forward the bearer token to redirected storage hosts.
            try:
                response = urllib.request.build_opener(NoRedirect()).open(request, timeout=30)
            except urllib.error.HTTPError as error:
                if error.code not in (301, 302, 303, 307, 308):
                    raise
                target = error.headers.get("Location", "")
                parsed = urllib.parse.urlsplit(target)
                host = (parsed.hostname or "").lower()
                if parsed.scheme != "https" or parsed.username or parsed.password or not (
                    host.endswith(".sentry.io") or host.endswith(".amazonaws.com") or host.endswith(".googleapis.com")
                ):
                    return []
                response = urllib.request.build_opener(NoRedirect()).open(
                    urllib.request.Request(target, headers={"User-Agent": "RuneshapePriceChecker-Sentry-Sync"}), timeout=30)
            with response:
                content = response.read(5 * 1024 * 1024 + 1)
            if len(content) > 5 * 1024 * 1024:
                return []
            return safe_error_excerpt(content.decode("utf-8", errors="replace"), sources)
    except (SyncError, urllib.error.URLError, ValueError, OSError, http.client.HTTPException):
        return []
    return []


def issue_title(group, event):
    types, _ = public_crash_details(event, [])
    texts = [group.get("title")]
    if isinstance(event, dict):
        texts.append(event.get("title"))
        metadata = event.get("metadata")
        if isinstance(metadata, dict):
            texts.extend([metadata.get("type"), metadata.get("value")])
        for exception in event_exceptions(event):
            texts.extend([exception.get("type"), exception.get("value")])
    texts = [text for text in texts if isinstance(text, str) and len(text) <= 4096]
    for text in texts:
        types.update(name for name in SAFE_TYPES if re.search(r"(?<![A-Za-z0-9_])" + re.escape(name) + r"(?![A-Za-z0-9_])", text))
    name = sorted(types)[0] if types else "Unknown error"
    level = (event or {}).get("level") if isinstance(event, dict) else None
    prefix = "Fatal Error" if level == "fatal" or group.get("level") == "fatal" else "Error"
    # Extract only a structured hexadecimal address; never copy the free-form title.
    address = next((match for text in texts if (match := re.search(r"(?<![A-Za-z0-9])0x[0-9a-fA-F]{4,16}(?![A-Za-z0-9])", text))), None)
    return prefix + ": " + name + (" / " + address.group(0) if address else "")


def state_marker(issue):
    return "<!-- sentry-sync:{}:{}:{} -->".format(numeric(issue["id"]), numeric(issue["count"]), timestamp(issue["lastSeen"]))


def summary(issue, event, sources, error_excerpt=()):
    issue_id = numeric(issue["id"])
    count = numeric(issue["count"])
    first_seen = timestamp(issue["firstSeen"])
    last_seen = timestamp(issue["lastSeen"])
    types, frames = public_crash_details(event, sources)
    version, os_version, handled = event_fields(event)
    lines = [state_marker(issue), FORMAT_MARKER, "Sentry issue ID: `" + issue_id + "`",
             "Occurrences: " + count, "First seen (UTC): `" + first_seen + "`",
             "Last seen (UTC): `" + last_seen + "`"]
    if handled is not None:
        lines.append("Type: " + ("Handled" if handled else "Unhandled"))
    if version:
        lines.append("Version: " + version)
    if os_version:
        lines.append("OS: " + os_version)
    lines.extend(additional_fields(event))
    if types:
        lines.append("Exception type: " + ", ".join("`" + value + "`" for value in sorted(types)))
    if frames:
        lines.extend(["", "Stack trace:", "```text", *frames, "```"])
    if error_excerpt:
        lines.extend(["", "Recent log errors (unrelated errors may appear; unapproved details omitted):", "```text", *error_excerpt, "```"])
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

    labels_ready = False
    for group in sentry_issues(sentry_base, sentry_token, project_id):
        group_id = numeric(group["id"])
        project = group.get("project") or {}
        if numeric(project.get("id")) != project_id:
            raise SyncError("Sentry returned an issue from an unexpected project")
        issue = existing.get(group_id)
        if issue:
            issue_url = github_base + "/issues/" + numeric(issue["number"])
            if group.get("status") in ("resolved", "resolvedInNextRelease") and issue.get("state") == "open":
                request_json(issue_url, github_token, "PATCH", {"state": "closed", "state_reason": "completed"})
            elif (group.get("status") == "unresolved" and group.get("substatus") == "regressed"
                  and issue.get("state") == "closed"):
                # Post before reopening so a retry can find the marker if reopening fails.
                marker = "<!-- sentry-regression:{}:{} -->".format(group_id, timestamp(issue.get("closed_at")))
                comments = github_pages(github_base, github_token, "/issues/" + numeric(issue["number"]) + "/comments")
                if not any((comment.get("user") or {}).get("login") == BOT and marker in (comment.get("body") or "")
                           for comment in comments):
                    event, _ = request_json(sentry_base + "issues/" + group_id + "/events/latest/", sentry_token)
                    body = "Sentry reports this issue has regressed.\n\n" + marker + "\n" + summary(group, event, sources, fetch_error_excerpt(sentry_base, sentry_token, project_id, event, sources))
                    request_json(issue_url + "/comments", github_token, "POST", {"body": body})
                request_json(issue_url, github_token, "PATCH", {"state": "open"})
            continue

        if not labels_ready:
            labels = github_pages(github_base, github_token, "/labels")
            if not any(label.get("name", "").lower() == "sentry" for label in labels):
                request_json(github_base + "/labels", github_token, "POST",
                             {"name": "sentry", "color": "6e40c9", "description": "Reports synchronized from Sentry"})
            labels_ready = True
        event, _ = request_json(sentry_base + "issues/" + group_id + "/events/latest/", sentry_token)
        body = summary(group, event, sources, fetch_error_excerpt(sentry_base, sentry_token, project_id, event, sources))
        body = "Automatically reported from Sentry. Only allowlisted fields are published.\n\n" + body
        created, _ = request_json(github_base + "/issues", github_token, "POST",
                                  {"title": issue_title(group, event), "body": body, "labels": ["sentry"]})
        existing[group_id] = created
        if group.get("status") in ("resolved", "resolvedInNextRelease") and created.get("state") == "open":
            request_json(github_base + "/issues/" + numeric(created["number"]), github_token,
                         "PATCH", {"state": "closed", "state_reason": "completed"})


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


def cli():
    try:
        main()
        return 0
    except SyncError as error:
        print(str(error), file=sys.stderr)
    except Exception as error:
        frame = next((frame for frame in reversed(traceback.extract_tb(error.__traceback__))
                      if frame.filename == __file__), None)
        location = f" in {frame.name}:{frame.lineno}" if frame else ""
        print(f"Sentry issue sync failed ({type(error).__name__}{location}); no event data was logged.",
              file=sys.stderr)
    return 1


if __name__ == "__main__":
    sys.exit(cli())
