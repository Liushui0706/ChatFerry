#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""Assemble the ``runtime/`` folder that ChatFerry ships inside its release package.

The application does **not** need this script at run time -- it only needs the folder
the script produces.  This script exists so the bundled third-party frameworks can be
reproduced from source instead of being committed as opaque binaries.

What it gathers
---------------
``runtime/wcferry/``
    The ``wcferry`` (WeChatFerry) Python package: ``wcf.exe`` (the injector / RPC
    host), ``sdk.dll``, ``spy.dll``, ``spy_debug.dll`` and the Python client.  Taken
    from the official PyPI wheel, which is self-contained.

``runtime/napcat/``
    ``NapCat.Shell`` -- the headless NapCat that hooks into QQNT.  Upstream
    ``NapNeko/NapCatQQ`` has been deleted ("到这里告一段落"), so this is copied from a
    local copy supplied by the user rather than downloaded.  Non-Windows native addons
    are pruned: they are dead weight on Windows and are ~55 MB of the ~90 MB.

``runtime/bridge/``
    ``wcferry_http_bridge.py`` -- this repository's own local HTTP shim.

Usage
-----
    python tools/fetch_runtimes.py
    python tools/fetch_runtimes.py --napcat-source E:\\NapCat.Shell
    python tools/fetch_runtimes.py --skip-napcat
"""

from __future__ import annotations

import argparse
import fnmatch
import hashlib
import json
import os
import shutil
import sys
import urllib.request
import zipfile
from typing import Any, Dict, List, Optional

REPO_ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
RUNTIME_DIR = os.path.join(REPO_ROOT, "runtime")

WCFERRY_PYPI_JSON = "https://pypi.org/pypi/wcferry/json"
WCFERRY_SOURCE_REPO = "https://github.com/lich0821/WeChatFerry"
# The WeChat build the bundled wcferry is pinned against. Not redistributed here; the
# README links to the official installer.
WECHAT_REQUIRED_VERSION = "3.9.12.51"
WECHAT_INSTALLER_URL = (
    "https://github.com/lich0821/WeChatFerry/releases/download/v39.5.2/"
    "WeChatSetup-3.9.12.51.exe"
)

# NapCat ships native addons for every OS/arch. Only the Windows x64 ones can ever load,
# and the platform is sometimes in the file name (...linux.x64.node) and sometimes in a
# directory (native/pty/linux.x64/pty.node), so match the whole relative path.
PRUNED_NATIVE_MARKERS = ("linux", "darwin", "macos")

# Runtime state directories a fresh install must not inherit.
#
# "config" is included on purpose and matters for privacy: NapCat names its config files after
# the logged-in account (onebot11_<uin>.json, napcat_<uin>.json) and webui.json holds a WebUI
# token. Copying those into a package that gets published would leak the account number and a
# credential. NapCat recreates its config on first run.
PRUNED_NAPCAT_DIRS = ("cache", "logs", "temp", "config")

# Root-level state files a fresh install must not inherit (e.g. the guild cache database and any
# account-scoped config that landed outside config/).
PRUNED_NAPCAT_ROOT_PATTERNS = ("*.db", "*.db-shm", "*.db-wal")

# Files the wcferry package needs at run time.
WCFERRY_KEEP = (
    "wcf.exe",
    "sdk.dll",
    "spy.dll",
    "spy_debug.dll",
    "client.py",
    "wcf_pb2.py",
    "wxmsg.py",
    "__init__.py",
    "DISCLAIMER.md",
)


def log(message: str) -> None:
    print(message, flush=True)


def sha256_of(path: str) -> str:
    digest = hashlib.sha256()
    with open(path, "rb") as fh:
        for chunk in iter(lambda: fh.read(1024 * 1024), b""):
            digest.update(chunk)
    return digest.hexdigest()


def human(size: int) -> str:
    return "{:.1f} MB".format(size / (1024 * 1024))


# ---------------------------------------------------------------------------
# wcferry
# ---------------------------------------------------------------------------


def fetch_wcferry(work_dir: str) -> Dict[str, Any]:
    """Download the official wcferry wheel and extract its runtime files."""
    log("== wcferry ==")

    req = urllib.request.Request(WCFERRY_PYPI_JSON, headers={"User-Agent": "ChatFerry"})
    meta = json.loads(urllib.request.urlopen(req, timeout=60).read())

    version = meta["info"]["version"]
    wheels = [u for u in meta["urls"] if u["filename"].endswith(".whl")]
    if not wheels:
        raise RuntimeError("no wheel published for wcferry " + version)

    wheel = wheels[0]
    os.makedirs(work_dir, exist_ok=True)
    wheel_path = os.path.join(work_dir, wheel["filename"])

    if not os.path.exists(wheel_path) or os.path.getsize(wheel_path) != wheel["size"]:
        log("   downloading {} ({})".format(wheel["filename"], human(wheel["size"])))
        req = urllib.request.Request(wheel["url"], headers={"User-Agent": "ChatFerry"})
        with urllib.request.urlopen(req, timeout=300) as resp, open(wheel_path, "wb") as fh:
            shutil.copyfileobj(resp, fh)
    else:
        log("   using cached {}".format(wheel["filename"]))

    target = os.path.join(RUNTIME_DIR, "wcferry")
    if os.path.isdir(target):
        shutil.rmtree(target)
    os.makedirs(target, exist_ok=True)

    copied: List[str] = []
    with zipfile.ZipFile(wheel_path) as zf:
        for name in zf.namelist():
            leaf = os.path.basename(name)
            if name.startswith("wcferry/") and leaf in WCFERRY_KEEP:
                with zf.open(name) as src, open(os.path.join(target, leaf), "wb") as dst:
                    shutil.copyfileobj(src, dst)
                copied.append(leaf)

    missing = [n for n in WCFERRY_KEEP if n not in copied]
    if missing:
        raise RuntimeError("wheel is missing expected files: " + ", ".join(missing))

    log("   extracted {} files -> runtime/wcferry".format(len(copied)))

    return {
        "version": version,
        "source": "PyPI wcferry {}".format(version),
        "sourceUrl": "https://pypi.org/project/wcferry/",
        "upstream": WCFERRY_SOURCE_REPO,
        "license": "MIT",
        "files": sorted(copied),
        "wechatRequiredVersion": WECHAT_REQUIRED_VERSION,
        "wechatInstallerUrl": WECHAT_INSTALLER_URL,
        "pythonRequires": ["protobuf>=4.25.0", "pynng", "requests"],
    }


# ---------------------------------------------------------------------------
# NapCat
# ---------------------------------------------------------------------------


def fetch_napcat(source: str) -> Dict[str, Any]:
    """Copy a local NapCat.Shell tree into runtime/napcat, pruning dead weight."""
    log("== napcat ==")

    if not os.path.isdir(source):
        raise RuntimeError("NapCat source directory not found: " + source)

    required = ["NapCatWinBootMain.exe", "NapCatWinBootHook.dll", "napcat.mjs", "qqnt.json"]
    absent = [n for n in required if not os.path.exists(os.path.join(source, n))]
    if absent:
        raise RuntimeError(
            "{} does not look like a NapCat.Shell folder; missing: {}".format(
                source, ", ".join(absent)
            )
        )

    target = os.path.join(RUNTIME_DIR, "napcat")
    if os.path.isdir(target):
        shutil.rmtree(target)

    copied_files = 0
    copied_bytes = 0
    pruned_files = 0
    pruned_bytes = 0
    pruned_examples: List[str] = []

    for root, dirs, files in os.walk(source):
        rel_dir = os.path.relpath(root, source)

        # Skip runtime state directories at the root level only.
        if rel_dir == ".":
            dirs[:] = [d for d in dirs if d not in PRUNED_NAPCAT_DIRS]
        else:
            # Drop non-Windows native addons wherever they live.
            keep = []
            for d in dirs:
                keep.append(d)
            dirs[:] = keep

        for name in files:
            src_path = os.path.join(root, name)
            rel_path = os.path.normpath(os.path.join(rel_dir, name)) if rel_dir != "." else name

            # Skip root-level runtime state (cached databases, etc.).
            if rel_dir == "." and any(fnmatch.fnmatch(name, pat) for pat in PRUNED_NAPCAT_ROOT_PATTERNS):
                pruned_files += 1
                pruned_bytes += os.path.getsize(src_path)
                if len(pruned_examples) < 5:
                    pruned_examples.append(rel_path)
                continue

            if any(marker in name or marker in rel_path for marker in PRUNED_NATIVE_MARKERS):
                pruned_files += 1
                pruned_bytes += os.path.getsize(src_path)
                if len(pruned_examples) < 5:
                    pruned_examples.append(rel_path)
                continue

            dst_path = os.path.join(target, rel_path)
            os.makedirs(os.path.dirname(dst_path), exist_ok=True)
            shutil.copy2(src_path, dst_path)
            copied_files += 1
            copied_bytes += os.path.getsize(src_path)

    log("   copied {} files ({})".format(copied_files, human(copied_bytes)))
    log(
        "   pruned {} non-Windows native files ({})".format(
            pruned_files, human(pruned_bytes)
        )
    )
    for example in pruned_examples:
        log("      - " + example)

    packed_version = ""
    qqnt_json = os.path.join(target, "qqnt.json")
    try:
        with open(qqnt_json, encoding="utf-8") as fh:
            packed_version = json.load(fh).get("version", "")
    except Exception:  # noqa: BLE001
        pass

    return {
        "version": packed_version or "unknown",
        "source": "local NapCat.Shell folder",
        "sourcePath": source,
        "upstream": "https://github.com/NapNeko/NapCatQQ (deleted upstream)",
        "license": "see runtime/napcat/LICENSE if present",
        "files": copied_files,
        "bytes": copied_bytes,
        "prunedFiles": pruned_files,
        "prunedBytes": pruned_bytes,
        "targetQqntVersion": packed_version,
    }


# ---------------------------------------------------------------------------
# Bridge
# ---------------------------------------------------------------------------


def fetch_bridge() -> Dict[str, Any]:
    log("== bridge ==")

    src = os.path.join(REPO_ROOT, "tools", "wcferry_http_bridge.py")
    if not os.path.exists(src):
        raise RuntimeError("missing " + src)

    target_dir = os.path.join(RUNTIME_DIR, "bridge")
    os.makedirs(target_dir, exist_ok=True)
    dst = os.path.join(target_dir, "wcferry_http_bridge.py")
    shutil.copy2(src, dst)

    log("   copied wcferry_http_bridge.py")
    return {
        "version": "1.0",
        "source": "this repository",
        "sha256": sha256_of(dst),
    }


# ---------------------------------------------------------------------------
# Entry point
# ---------------------------------------------------------------------------


def main(argv: Optional[List[str]] = None) -> int:
    parser = argparse.ArgumentParser(description="Assemble ChatFerry's runtime/ folder")
    parser.add_argument(
        "--napcat-source",
        default=r"E:\NapCat.Shell",
        help="a local NapCat.Shell folder (default: E:\\NapCat.Shell)",
    )
    parser.add_argument(
        "--skip-napcat",
        action="store_true",
        help="do not copy NapCat (for example when it is not available locally)",
    )
    parser.add_argument(
        "--wheel-cache",
        default=os.path.join(REPO_ROOT, ".cache", "wheels"),
        help="where to cache downloaded wheels",
    )
    args = parser.parse_args(argv)

    os.makedirs(RUNTIME_DIR, exist_ok=True)
    manifest: Dict[str, Any] = {"generatedBy": "tools/fetch_runtimes.py"}

    manifest["wcferry"] = fetch_wcferry(args.wheel_cache)

    if args.skip_napcat:
        log("== napcat == skipped (--skip-napcat)")
        manifest["napcat"] = {"skipped": True}
    else:
        manifest["napcat"] = fetch_napcat(args.napcat_source)

    manifest["bridge"] = fetch_bridge()

    total = 0
    for root, _dirs, files in os.walk(RUNTIME_DIR):
        for name in files:
            total += os.path.getsize(os.path.join(root, name))
    manifest["totalBytes"] = total

    manifest_path = os.path.join(RUNTIME_DIR, "manifest.json")
    with open(manifest_path, "w", encoding="utf-8") as fh:
        json.dump(manifest, fh, ensure_ascii=False, indent=2)

    log("")
    log("runtime/ assembled: {}".format(human(total)))
    log("manifest: " + manifest_path)
    return 0


if __name__ == "__main__":
    sys.exit(main())
