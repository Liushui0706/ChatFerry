#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""Create a GitHub Release for this repository and upload the packaged app to it.

The release asset is where the bundled frameworks live: ``runtime/`` (NapCat + wcferry) is
too large and too third-party to commit, so it ships inside the release zip instead of in git.

Authentication looks for a token in this order:

1. ``GITHUB_TOKEN`` / ``GH_TOKEN`` environment variable.
2. ``git credential fill`` for the repository's host (i.e. whatever Git Credential Manager
   already has stored for you).

Usage
-----
    python tools/publish_release.py --tag v1.0.0 --asset artifacts/ChatFerry-1.0.0-win-x64.zip
    python tools/publish_release.py --tag v1.0.0 --asset ... --draft
    python tools/publish_release.py --tag v1.0.0 --asset ... --notes-file RELEASE_NOTES.md
"""

from __future__ import annotations

import argparse
import http.client
import json
import mimetypes
import os
import re
import subprocess
import sys
import time
import urllib.error
import urllib.parse
import urllib.request
from typing import Any, Dict, Optional, Tuple

GITHUB_API = "https://api.github.com"


def log(message: str) -> None:
    print(message, flush=True)


# ---------------------------------------------------------------------------
# Repository / authentication
# ---------------------------------------------------------------------------


def git(*args: str) -> Tuple[int, str, str]:
    proc = subprocess.run(
        ["git", *args], capture_output=True, text=True, encoding="utf-8", errors="replace"
    )
    return proc.returncode, proc.stdout.strip(), proc.stderr.strip()


def detect_repo() -> str:
    """Reads ``owner/name`` from the origin remote."""
    code, out, err = git("remote", "get-url", "origin")
    if code != 0:
        raise RuntimeError(f"cannot read origin remote: {err}")

    match = re.search(r"github\.com[:/](?P<repo>[^/]+/[^/]+?)(?:\.git)?/?$", out)
    if not match:
        raise RuntimeError(f"origin is not a GitHub URL: {out}")

    return match.group("repo")


def token_from_git_credentials(host: str) -> Optional[str]:
    """Asks Git Credential Manager for the stored login, without ever printing it."""
    try:
        proc = subprocess.run(
            ["git", "credential", "fill"],
            input=f"protocol=https\nhost={host}\n\n",
            capture_output=True,
            text=True,
            encoding="utf-8",
            errors="replace",
            timeout=60,
        )
    except (OSError, subprocess.SubprocessError):
        return None

    if proc.returncode != 0:
        return None

    for line in proc.stdout.splitlines():
        if line.startswith("password="):
            value = line.split("=", 1)[1].strip()
            return value or None

    return None


def resolve_token(repo: str) -> str:
    for name in ("GITHUB_TOKEN", "GH_TOKEN"):
        value = os.environ.get(name)
        if value and value.strip():
            return value.strip()

    token = token_from_git_credentials("github.com")
    if token:
        return token

    raise RuntimeError(
        "No GitHub token. Set GITHUB_TOKEN, or make sure Git Credential Manager is logged in "
        f"for github.com (repo {repo})."
    )


# ---------------------------------------------------------------------------
# API
# ---------------------------------------------------------------------------


def api(
    method: str,
    path: str,
    token: str,
    payload: Optional[Dict[str, Any]] = None,
    raw: Optional[bytes] = None,
    content_type: Optional[str] = None,
) -> Tuple[int, Any]:
    url = GITHUB_API + path

    headers = {
        "Authorization": f"Bearer {token}",
        "Accept": "application/vnd.github+json",
        "X-GitHub-Api-Version": "2022-11-28",
        "User-Agent": "ChatFerry-release-script",
    }

    data: Optional[bytes] = None

    if raw is not None:
        data = raw
        if content_type:
            headers["Content-Type"] = content_type
    elif payload is not None:
        data = json.dumps(payload).encode("utf-8")
        headers["Content-Type"] = "application/json"

    request = urllib.request.Request(url, data=data, headers=headers, method=method)

    try:
        with urllib.request.urlopen(request, timeout=600) as response:
            body = response.read()
            parsed = json.loads(body) if body else None
            return response.status, parsed
    except urllib.error.HTTPError as exc:
        body = exc.read().decode("utf-8", "replace")
        try:
            return exc.code, json.loads(body)
        except json.JSONDecodeError:
            return exc.code, {"message": body}


def upload_asset(upload_url_template: str, token: str, asset_path: str, name: str, attempts: int = 3) -> Any:
    """Uploads one file to a release, streaming it with an explicit Content-Length.

    The template contains a ``{?name,label}`` URI template. Streaming matters here: the package
    is ~70 MB, and reading it into one bytes object both wastes memory and makes an interrupted
    upload impossible to retry cheaply. GitHub's upload endpoint wants a Content-Length (chunked
    encoding is not accepted), so the size is sent explicitly and the body written in blocks.
    """
    base = upload_url_template.split("{")[0]
    url = base + "?" + urllib.parse.urlencode({"name": name})

    parsed = urllib.parse.urlparse(url)
    size = os.path.getsize(asset_path)
    guessed = mimetypes.guess_type(asset_path)[0] or "application/octet-stream"

    last_error: Optional[BaseException] = None

    for attempt in range(1, attempts + 1):
        log(f"   uploading {name} ({size / 1048576:.1f} MB, attempt {attempt}/{attempts})…")

        connection = http.client.HTTPSConnection(parsed.hostname, parsed.netloc and 443 or 443, timeout=1800)

        try:
            connection.putrequest("POST", parsed.path + ("?" + parsed.query if parsed.query else ""))
            connection.putheader("Authorization", f"Bearer {token}")
            connection.putheader("Accept", "application/vnd.github+json")
            connection.putheader("X-GitHub-Api-Version", "2022-11-28")
            connection.putheader("User-Agent", "ChatFerry-release-script")
            connection.putheader("Content-Type", guessed)
            connection.putheader("Content-Length", str(size))
            connection.endheaders()

            with open(asset_path, "rb") as fh:
                while True:
                    block = fh.read(1024 * 1024)
                    if not block:
                        break
                    connection.send(block)

            response = connection.getresponse()
            body = response.read().decode("utf-8", "replace")

            if response.status in (200, 201):
                log("   upload complete")
                return json.loads(body)

            raise RuntimeError(f"asset upload failed ({response.status}): {body}")

        except RuntimeError:
            raise
        except Exception as exc:  # noqa: BLE001 — network errors are worth retrying
            last_error = exc
            log(f"   attempt {attempt} failed: {exc}")

            if attempt < attempts:
                time.sleep(5 * attempt)
        finally:
            try:
                connection.close()
            except OSError:
                pass

    raise RuntimeError(f"asset upload failed after {attempts} attempts: {last_error}")


# ---------------------------------------------------------------------------
# Entry point
# ---------------------------------------------------------------------------


def main(argv=None) -> int:
    parser = argparse.ArgumentParser(description="Publish a ChatFerry GitHub release")
    parser.add_argument("--tag", required=True, help="release tag, e.g. v1.0.0")
    parser.add_argument("--asset", action="append", default=[], help="file to attach (repeatable)")
    parser.add_argument("--name", default="", help="release title (default: tag)")
    parser.add_argument("--notes", default="", help="release body, or use --notes-file")
    parser.add_argument("--notes-file", default="", help="read the release body from a file")
    parser.add_argument("--draft", action="store_true", help="create as a draft")
    parser.add_argument("--prerelease", action="store_true", help="mark as a prerelease")
    args = parser.parse_args(argv)

    if args.notes_file:
        with open(args.notes_file, encoding="utf-8") as fh:
            body = fh.read()
    else:
        body = args.notes

    repo = detect_repo()
    log(f"repository: {repo}")
    log(f"tag:        {args.tag}")

    token = resolve_token(repo)
    log("token:      resolved (not shown)")

    for asset in args.asset:
        if not os.path.isfile(asset):
            raise RuntimeError(f"asset not found: {asset}")

    # Reuse an existing release for the tag so the script is safe to re-run.
    status, existing = api("GET", f"/repos/{repo}/releases/tags/{args.tag}", token)

    if status == 200 and isinstance(existing, dict):
        log(f"release for {args.tag} already exists (id {existing['id']}); reusing it")
        release = existing
    else:
        log("creating release…")
        status, release = api(
            "POST",
            f"/repos/{repo}/releases",
            token,
            payload={
                "tag_name": args.tag,
                "target_commitish": "main",
                "name": args.name or args.tag,
                "body": body,
                "draft": bool(args.draft),
                "prerelease": bool(args.prerelease),
            },
        )

        if status not in (200, 201) or not isinstance(release, dict):
            raise RuntimeError(f"release creation failed ({status}): {release}")

        log(f"release created: {release.get('html_url')}")

    upload_template = release.get("upload_url")
    if not upload_template:
        raise RuntimeError("release payload has no upload_url (permissions?)")

    existing_assets = {a["name"]: a for a in (release.get("assets") or [])}

    for asset_path in args.asset:
        name = os.path.basename(asset_path)

        if name in existing_assets:
            asset_id = existing_assets[name]["id"]
            log(f"   replacing existing asset {name} (id {asset_id})")
            delete_status, _ = api("DELETE", f"/repos/{repo}/releases/assets/{asset_id}", token)
            if delete_status not in (200, 204, 404):
                log(f"   warning: could not delete old asset (status {delete_status})")

        uploaded = upload_asset(upload_template, token, asset_path, name)
        log(f"   uploaded: {uploaded.get('browser_download_url')}")

    log("")
    log("done: " + str(release.get("html_url")))
    return 0


if __name__ == "__main__":
    sys.exit(main())
