#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""Local HTTP bridge that exposes a WeChat client over plain JSON/HTTP.

The third-party ``wcferry`` package (WeChatFerry) talks to WeChat over a
native DLL + TCP protocol that a .NET desktop application cannot reasonably
consume.  This script is a thin, dependency-installation-free shim: it runs
``http.server.ThreadingHTTPServer`` (standard library only) and forwards JSON
requests to ``wcferry``.  ``wcferry`` is the only third-party import and it is
loaded lazily and defensively, so the module still imports and serves
``/health`` when wcferry is missing.

Run it with::

    python tools/wcferry_http_bridge.py                 # 127.0.0.1:10089
    python tools/wcferry_http_bridge.py --port 10099 --debug

Port 10089 is the default because 10086 belongs to the wcferry daemon itself and
10087 is commonly taken by other local agents; pass ``--port`` to move it.

HTTP contract (every response is JSON, UTF-8, HTTP 200 unless noted)::

    GET  /health                      -> {ok, wcferryInstalled, loggedIn, wxid, version}
    GET  /me                          -> {ok, userId, displayName, avatarUrl}
    GET  /sessions?kind=all|friend|group -> {ok, sessions:[{id,name,isGroup,avatarUrl}]}
    GET  /messages?session=<id>&limit=<n> -> {ok, messages:[<message>]}
    POST /send_text   {session, text}  -> {ok, messageId}
    POST /send_file   {session, path}  -> {ok, messageId}
    POST /send_forward{session, title, summary, inheritSelfIdentity, items}
                                       -> {ok, messageId, strategy}
    POST /reconnect                    -> {ok}

<message> is::

    {senderId, senderName, avatarUrl, time, kind, content,
     fileName, fileSize, durationSec}

Unknown routes answer HTTP 404 with ``{"ok": false, "error": "not found"}``.
Every other failure (bad JSON, missing field, wcferry blowing up) answers
HTTP 200 with ``{"ok": false, "error": "<message>"}`` so one bad call can
never take the server down.
"""

from __future__ import annotations

import argparse
import importlib
import json
import os
import re
import sys
import threading
import time
import traceback
from collections import deque
from datetime import datetime
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from typing import Any, Callable, Dict, List, Optional
from urllib.parse import parse_qs, urlparse
from xml.sax.saxutils import escape as xml_escape

# --------------------------------------------------------------------------- #
# Constants
# --------------------------------------------------------------------------- #

VERSION = "1.0"

DEFAULT_HOST = "127.0.0.1"      # HTTP bind address
DEFAULT_PORT = 10089            # HTTP bind port
DEFAULT_WCF_HOST = "127.0.0.1"  # wcferry (WeChatFerry) address
DEFAULT_WCF_PORT = 10086        # wcferry (WeChatFerry) port

RING_BUFFER_MAX = 1000          # messages kept per session
DEFAULT_MESSAGE_LIMIT = 200     # default value of /messages?limit=
FORWARD_TEXT_LIMIT = 4000       # hard cap for the text-fallback body
FORWARD_TRUNCATION_MARKER = "\n…[合并转发内容过长，已截断]"
CONTACT_CACHE_TTL = 60.0        # seconds a contact index is reused
CONNECT_RETRY_COOLDOWN = 5.0    # seconds between wcferry connect attempts

# wcferry / WeChat message type -> bridge ``kind``.
KIND_BY_TYPE = {
    1: "text",
    3: "image",
    34: "voice",
    43: "video",
    47: "emoji",
    49: "text",       # app message: refined to "forward"/"file" by inspection
    10000: "system",
    10002: "system",
}

# WeChat system/notification message types live in the 0x21xxxxxx range.
SYSTEM_TYPE_MASK = 0xFF000000
SYSTEM_TYPE_PREFIX = 0x21000000

GROUP_ID_SUFFIX = "@chatroom"

# Best-effort XML probes used to enrich non-text messages (never fatal).
TITLE_RE = re.compile(r"<title>(?:<!\[CDATA\[)?(.*?)(?:\]\]>)?</title>", re.S)
APPMSG_TYPE_RE = re.compile(r"<type>\s*(\d+)\s*</type>")
APPMSG_TOTAL_LEN_RE = re.compile(r"<totallen>\s*(\d+)\s*</totallen>")
VOICE_LENGTH_RE = re.compile(r'voicelength="(\d+)"')
VIDEO_LENGTH_RE = re.compile(r"<playlength>\s*(\d+)\s*</playlength>")

# Method names that can send a raw appmsg/XML payload across wcferry versions.
APPMSG_SENDERS = ("send_xml", "send_app_msg", "send_appmsg", "send_app_msg_xml")


# --------------------------------------------------------------------------- #
# Small, dependency-free helpers
# --------------------------------------------------------------------------- #

def _first_callable(obj: Any, *names: str) -> Optional[Callable[..., Any]]:
    """Return the first callable attribute of ``obj`` among ``names``."""
    for name in names:
        fn = getattr(obj, name, None)
        if callable(fn):
            return fn
    return None


def _get_field(obj: Any, *names: str, default: Any = "") -> Any:
    """Read the first present, non-empty field from a dict or an object.

    wcferry returns plain dicts in some versions and small objects (``WxMsg``,
    ``Contact``) in others, and the key names drift between releases, so all
    lookups go through this tolerant accessor.  Callable attributes are called;
    anything that explodes simply yields the next candidate.
    """
    if obj is None:
        return default

    if isinstance(obj, dict):
        # Exact match first, then a case-insensitive pass.
        for name in names:
            value = obj.get(name)
            if value not in (None, ""):
                return value
        lowered = {str(key).lower(): value for key, value in obj.items()}
        for name in names:
            value = lowered.get(name.lower())
            if value not in (None, ""):
                return value
        return default

    for name in names:
        if not hasattr(obj, name):
            continue
        try:
            value = getattr(obj, name)
            if callable(value):
                value = value()
        except Exception:
            continue
        if value not in (None, ""):
            return value
    return default


def _as_int(value: Any, default: int = 0) -> int:
    """Best-effort int conversion that never raises."""
    try:
        return int(value)
    except (TypeError, ValueError):
        return default


def _as_str(value: Any) -> str:
    """Best-effort str conversion that never raises on odd objects."""
    if value is None:
        return ""
    if isinstance(value, str):
        return value
    try:
        return str(value)
    except Exception:
        return ""


def _to_iso_time(ts: Any) -> str:
    """Convert a wcferry epoch timestamp into an ISO-8601 string with offset."""
    seconds = _as_int(ts, 0)
    if seconds > 10_000_000_000:  # tolerate millisecond timestamps
        seconds //= 1000
    if seconds <= 0:
        moment = datetime.now().astimezone()
    else:
        try:
            moment = datetime.fromtimestamp(seconds).astimezone()
        except (OSError, OverflowError, ValueError):
            moment = datetime.now().astimezone()
    return moment.isoformat(timespec="seconds")


def _to_display_time(value: Any) -> str:
    """Convert an ISO-8601 string into ``YYYY-MM-DD HH:MM:SS`` for wcferry."""
    text = _as_str(value).strip()
    if not text:
        return datetime.now().strftime("%Y-%m-%d %H:%M:%S")
    candidate = text.replace("Z", "+00:00")
    try:
        return datetime.fromisoformat(candidate).strftime("%Y-%m-%d %H:%M:%S")
    except ValueError:
        pass
    for fmt in ("%Y-%m-%d %H:%M:%S", "%Y/%m/%d %H:%M:%S"):
        try:
            return datetime.strptime(text, fmt).strftime("%Y-%m-%d %H:%M:%S")
        except ValueError:
            continue
    return datetime.now().strftime("%Y-%m-%d %H:%M:%S")


def _human_size(num_bytes: int) -> str:
    """Render a byte count for the text fallback (e.g. ``1.2 MB``)."""
    if num_bytes <= 0:
        return "0 B"
    units = ("B", "KB", "MB", "GB", "TB")
    size = float(num_bytes)
    index = 0
    while size >= 1024 and index < len(units) - 1:
        size /= 1024.0
        index += 1
    if index == 0:
        return "%d %s" % (int(size), units[index])
    return "%.1f %s" % (size, units[index])


def _escape_cdata(text: str) -> str:
    """Escape ``]]>`` so ``text`` can be embedded inside a CDATA section.

    Closing the CDATA, re-opening it and splitting the terminator keeps the
    enclosing document well formed; nested CDATA (which the merged-forward
    record payload contains) depends on this.
    """
    return _as_str(text).replace("]]>", "]]]]><![CDATA[>")


def _escape_attr(text: str) -> str:
    """XML-escape a value that goes inside a double-quoted attribute."""
    return xml_escape(_as_str(text), {'"': "&quot;", "'": "&apos;"})


def _error_message(exc: BaseException) -> str:
    """Turn an exception into a single-line, user-facing message."""
    message = _as_str(exc).strip() or exc.__class__.__name__
    return message.replace("\r", " ").replace("\n", " ")


# --------------------------------------------------------------------------- #
# wcferry access layer
# --------------------------------------------------------------------------- #

def import_wcferry() -> Optional[Any]:
    """Import ``wcferry`` lazily; return ``None`` when it is unavailable.

    Both "not installed" and "installed but broken" (missing native DLL,
    unsupported Python, ...) collapse to ``None`` so the bridge can keep
    serving ``/health``.
    """
    try:
        return importlib.import_module("wcferry")
    except Exception:
        return None


class WcFerryBridge:
    """Owns the wcferry client, the background collector and the ring buffers."""

    def __init__(
        self,
        wcf_host: str = DEFAULT_WCF_HOST,
        wcf_port: int = DEFAULT_WCF_PORT,
        debug: bool = False,
    ) -> None:
        self.wcf_host = wcf_host
        self.wcf_port = wcf_port
        self.debug = debug

        # --- wcferry client state ------------------------------------------ #
        self._client: Optional[Any] = None
        self._client_lock = threading.RLock()
        self._client_error: str = ""
        self._last_connect_attempt: float = 0.0
        self._wcferry_module: Optional[Any] = None
        self._wcferry_checked: bool = False
        self._installed: bool = False

        # --- message buffers ----------------------------------------------- #
        self._buffer_lock = threading.Lock()
        self._buffers: Dict[str, deque] = {}

        # --- background collector ------------------------------------------ #
        self._collector_lock = threading.Lock()
        self._collector_thread: Optional[threading.Thread] = None
        self._stop_event = threading.Event()
        self._collector_generation = 0

        # --- contact cache (id -> {name, avatar}) --------------------------- #
        self._contact_lock = threading.Lock()
        self._contact_cache: Dict[str, Dict[str, str]] = {}
        self._contact_cache_time: float = 0.0

    # -- logging ------------------------------------------------------------ #

    def log(self, message: str) -> None:
        """Print a diagnostic line (debug output goes to stdout)."""
        if self.debug:
            print("[bridge] %s" % message, flush=True)

    # -- wcferry availability / connection ---------------------------------- #

    def wcferry_installed(self) -> bool:
        """Return True when the ``wcferry`` package can be imported."""
        with self._client_lock:
            if not self._wcferry_checked:
                self._wcferry_module = import_wcferry()
                self._installed = self._wcferry_module is not None
                self._wcferry_checked = True
        return self._installed

    def connect(self, force: bool = False) -> Optional[Any]:
        """Create (or reuse) the wcferry client.

        Never raises: on failure the reason is kept in ``_client_error`` and
        ``None`` is returned.  Repeated calls are throttled by
        ``CONNECT_RETRY_COOLDOWN`` unless ``force`` is set.
        """
        with self._client_lock:
            if self._client is not None and not force:
                return self._client

            now = time.monotonic()
            if not force and self._last_connect_attempt:
                if now - self._last_connect_attempt < CONNECT_RETRY_COOLDOWN:
                    return self._client
            self._last_connect_attempt = now

            if force:
                self._drop_client_locked()

            module = self._wcferry_module if self._wcferry_checked else import_wcferry()
            self._wcferry_module = module
            self._wcferry_checked = True
            self._installed = module is not None
            if module is None:
                self._client_error = "wcferry is not installed"
                return None

            # ``Wcf`` is the documented entry point; tolerate older names.
            factory = None
            for name in ("Wcf", "WeChatFerry", "WCF", "Client"):
                candidate = getattr(module, name, None)
                if candidate is not None:
                    factory = candidate
                    break
            if factory is None:
                self._client_error = "wcferry module exposes no Wcf client class"
                return None

            kwargs_variants: List[Dict[str, Any]] = [
                {"host": self.wcf_host, "port": self.wcf_port, "debug": bool(self.debug)},
                {"host": self.wcf_host, "port": self.wcf_port},
                {},
            ]
            for kwargs in kwargs_variants:
                try:
                    self._client = factory(**kwargs)
                    break
                except TypeError:
                    # Signature mismatch across wcferry versions: try the next.
                    continue
                except Exception as exc:
                    # The most common case: WeChat is not running / DLL missing.
                    self._client_error = "cannot connect to wcferry: %s" % _error_message(exc)
                    self._client = None
                    return None

            if self._client is None:
                self._client_error = "cannot instantiate the wcferry client"
                return None

            self._client_error = ""
            self.log("connected to wcferry at %s:%s" % (self.wcf_host, self.wcf_port))
            return self._client

    def _drop_client_locked(self) -> None:
        """Forget the current client (caller holds ``_client_lock``)."""
        client, self._client = self._client, None
        if client is not None:
            # Best effort: stop the old receive loop so the DLL releases it.
            disable = _first_callable(client, "disable_recv_msg", "disable_receiving_msg")
            if disable is not None:
                try:
                    disable()
                except Exception:
                    pass

    def client(self) -> Optional[Any]:
        """Return the live client, attempting a connect if we have none."""
        return self.connect()

    def client_error(self) -> str:
        """Why the last connect attempt failed (empty when healthy)."""
        return self._client_error

    # -- self identity ------------------------------------------------------ #

    def self_wxid(self) -> str:
        """Return the logged-in user's wxid, or ``""`` when unknown."""
        wc = self.client()
        if wc is None:
            return ""
        for name in ("get_self_wxid", "get_wxid", "get_login_wxid"):
            fn = getattr(wc, name, None)
            if not callable(fn):
                continue
            try:
                value = fn()
            except Exception:
                continue
            text = _as_str(value).strip()
            if text:
                return text
        info = self.self_info()
        return _as_str(info.get("wxid", "")).strip()

    def self_info(self) -> Dict[str, Any]:
        """Return the logged-in user's profile dict (empty when unavailable)."""
        wc = self.client()
        if wc is None:
            return {}
        for name in ("get_info", "get_user_info", "get_self_info", "get_my_info"):
            fn = getattr(wc, name, None)
            if not callable(fn):
                continue
            try:
                value = fn()
            except Exception:
                continue
            if isinstance(value, dict):
                return value
            if value is not None:
                # Object-style profile: flatten the fields we care about.
                flattened: Dict[str, Any] = {}
                for key in ("wxid", "name", "nickname", "mobile", "avatar", "avatarUrl", "head"):
                    field = _get_field(value, key, default="")
                    if field not in (None, ""):
                        flattened[key] = field
                if flattened:
                    return flattened
        return {}

    # -- contacts ----------------------------------------------------------- #

    def _call_list(self, wc: Any, *names: str) -> List[Any]:
        """Call the first available accessor and normalise it into a list."""
        for name in names:
            fn = getattr(wc, name, None)
            if not callable(fn):
                continue
            try:
                result = fn()
            except Exception as exc:
                self.log("%s() failed: %s" % (name, _error_message(exc)))
                continue
            if result is None:
                continue
            if isinstance(result, dict):
                # Some versions return {wxid: contact}; keep the key as the id.
                items: List[Any] = []
                for key, value in result.items():
                    if isinstance(value, dict):
                        value = dict(value)
                        value.setdefault("wxid", key)
                    items.append(value)
                return items
            if isinstance(result, (list, tuple, set)):
                return list(result)
            return [result]
        return []

    def raw_contacts(self) -> List[Any]:
        """Friends and chatrooms straight from wcferry (no caching)."""
        wc = self.client()
        if wc is None:
            return []
        friends = self._call_list(wc, "get_friends", "get_contacts", "get_friend_list")
        rooms = self._call_list(wc, "get_chatrooms", "get_rooms", "get_chatroom_list", "get_contacts")
        # Deduplicate raw rows by id, friends first, so callers see each once.
        seen: Dict[str, Any] = {}
        for row in friends + rooms:
            row_id = _as_str(
                _get_field(row, "wxid", "id", "userName", "username", default="")
            ).strip()
            if row_id and row_id in seen:
                continue
            if row_id:
                seen[row_id] = row
        return list(seen.values())

    def contact_index(self) -> Dict[str, Dict[str, str]]:
        """Cached ``id -> {name, avatar}`` map used to decorate messages."""
        with self._contact_lock:
            fresh = (
                self._contact_cache
                and (time.monotonic() - self._contact_cache_time) < CONTACT_CACHE_TTL
            )
            if fresh:
                return self._contact_cache

        index: Dict[str, Dict[str, str]] = {}
        for row in self.raw_contacts():
            row_id = _as_str(
                _get_field(row, "wxid", "id", "userName", "username", default="")
            ).strip()
            if not row_id:
                continue
            name = _as_str(
                _get_field(row, "name", "remark", "nickname", "nickName", "title", default="")
            ).strip()
            avatar = _as_str(
                _get_field(
                    row,
                    "avatar", "avatarUrl", "avatar_url", "headimgurl",
                    "bigheadimgurl", "head", "headImg", default="",
                )
            ).strip()
            index[row_id] = {"name": name, "avatar": avatar}

        with self._contact_lock:
            self._contact_cache = index
            self._contact_cache_time = time.monotonic()
        return index

    def invalidate_contacts(self) -> None:
        """Force the next ``contact_index`` call to re-read wcferry."""
        with self._contact_lock:
            self._contact_cache = {}
            self._contact_cache_time = 0.0

    # -- background message collector --------------------------------------- #

    def start(self) -> None:
        """Connect to wcferry (if possible) and start the collector thread."""
        self._stop_event.clear()
        if self.client() is not None:
            self.start_collector()

    def stop(self) -> None:
        """Stop the collector thread; safe to call more than once."""
        self._stop_event.set()
        with self._client_lock:
            self._drop_client_locked()
        thread = self._collector_thread
        if thread is not None and thread.is_alive():
            thread.join(timeout=2.0)
        self._collector_thread = None

    def start_collector(self) -> bool:
        """Start the daemon thread that drains ``get_msg()`` into the buffers."""
        wc = self.client()
        if wc is None:
            return False
        with self._collector_lock:
            thread = self._collector_thread
            if thread is not None and thread.is_alive():
                return True

            enable = _first_callable(
                wc, "enable_receiving_msg", "enable_recv_msg", "enable_receive_msg"
            )
            if enable is not None:
                try:
                    enable()
                except Exception as exc:
                    self.log("enable receiving failed: %s" % _error_message(exc))
            else:
                self.log("wcferry exposes no enable_receiving_msg(); collector may stay idle")

            self._stop_event.clear()
            self._collector_generation += 1
            generation = self._collector_generation
            thread = threading.Thread(
                target=self._collector_loop,
                args=(wc, generation),
                name="wcferry-collector",
                daemon=True,
            )
            self._collector_thread = thread
            thread.start()
            self.log("message collector started")
            return True

    def _collector_loop(self, wc: Any, generation: int) -> None:
        """Drain wcferry's receive queue forever (daemon thread)."""
        while not self._stop_event.is_set():
            # Stop if a reconnect replaced the client this thread was bound to.
            if generation != self._collector_generation:
                return
            if self._client is not wc:
                return
            try:
                msg = wc.get_msg()
            except Exception as exc:
                if self._stop_event.is_set():
                    return
                self.log("get_msg() failed: %s" % _error_message(exc))
                # Avoid a hot loop when the underlying DLL is unhappy.
                time.sleep(0.5)
                continue
            if not msg:
                # get_msg() timed out or returned nothing: yield briefly.
                time.sleep(0.05)
                continue
            try:
                self.record_message(msg)
            except Exception as exc:  # never let one bad message kill the loop
                self.log("failed to buffer message: %s" % _error_message(exc))

    # -- message normalisation ---------------------------------------------- #

    def record_message(self, msg: Any) -> None:
        """Normalise one wcferry message and append it to its session buffer."""
        session_id = self._message_session_id(msg)
        if not session_id:
            return
        entry = self.message_to_dict(msg)
        with self._buffer_lock:
            buffer = self._buffers.get(session_id)
            if buffer is None:
                buffer = deque(maxlen=RING_BUFFER_MAX)
                self._buffers[session_id] = buffer
            buffer.append(entry)

    def _message_session_id(self, msg: Any) -> str:
        """Session a message belongs to: the room for groups, the peer otherwise."""
        room_id = _as_str(_get_field(msg, "roomid", "room_id", default="")).strip()
        if room_id:
            return room_id
        return self._message_sender_id(msg)

    def _message_sender_id(self, msg: Any) -> str:
        """The individual who sent a message (unwrapping group envelopes)."""
        room_id = _as_str(_get_field(msg, "roomid", "room_id", default="")).strip()
        # ``from_wxid()`` unwraps the group envelope; fall back to ``sender``.
        for key in ("from_wxid", "sender", "sender_wxid", "wxid"):
            value = _as_str(_get_field(msg, key, default="")).strip()
            if not value:
                continue
            # In group messages some versions report the room as the sender.
            if room_id and value == room_id:
                continue
            return value
        return ""

    def message_to_dict(self, msg: Any) -> Dict[str, Any]:
        """Build the bridge's ``<message>`` object from a wcferry message.

        All keys are always present, which is what the .NET client relies on.
        """
        msg_type = _as_int(_get_field(msg, "type", default=0), 0)
        xml = _as_str(_get_field(msg, "xml", default=""))
        content = _as_str(_get_field(msg, "content", default=""))
        kind = map_kind(msg_type, xml, content)

        sender_id = self._message_sender_id(msg)
        index = self.contact_index()
        contact = index.get(sender_id, {})
        sender_name = contact.get("name", "")
        avatar_url = contact.get("avatar", "")
        if not sender_name:
            # wcferry sometimes embeds the display name in the XML payload.
            sender_name = _as_str(_get_field(msg, "sender_name", "senderName", default="")).strip()

        file_name = ""
        file_size = 0
        duration_sec = 0

        if kind == "file":
            file_name = (_xml_title(xml) or _xml_title(content)).strip()
            file_size = _xml_int(APPMSG_TOTAL_LEN_RE, xml or content)
        elif kind == "voice":
            duration_sec = _xml_int(VOICE_LENGTH_RE, xml or content) // 1000
        elif kind == "video":
            duration_sec = _xml_int(VIDEO_LENGTH_RE, xml or content)
        elif kind == "text" and msg_type == 49:
            # 49/* that is not a merged-forward record: still surface file metadata
            # (WeChat delivers file attachments as appmsg subtype 6) when present.
            title = _xml_title(xml or content).strip()
            total_len = _xml_int(APPMSG_TOTAL_LEN_RE, xml or content)
            if title and total_len:
                kind = "file"
                file_name = title
                file_size = total_len

        return {
            "senderId": sender_id,
            "senderName": sender_name,
            "avatarUrl": avatar_url,
            "time": _to_iso_time(_get_field(msg, "ts", "timestamp", "time", default=0)),
            "kind": kind,
            "content": content,
            "fileName": file_name,
            "fileSize": int(file_size),
            "durationSec": int(duration_sec),
        }

    def messages_for(self, session_id: str, limit: int) -> List[Dict[str, Any]]:
        """Return up to ``limit`` buffered messages, newest last."""
        if limit <= 0:
            limit = DEFAULT_MESSAGE_LIMIT
        limit = min(limit, RING_BUFFER_MAX)
        with self._buffer_lock:
            buffer = self._buffers.get(session_id)
            if not buffer:
                return []
            # deque is oldest-first; slicing the tail gives the newest messages.
            return list(buffer)[-limit:]

    def buffered_sessions(self) -> List[str]:
        """Session ids that currently have buffered messages (diagnostics)."""
        with self._buffer_lock:
            return sorted(self._buffers.keys())

    # -- HTTP-facing operations --------------------------------------------- #

    def health(self) -> Dict[str, Any]:
        """``GET /health`` payload."""
        installed = self.wcferry_installed()
        logged_in = False
        wxid: Optional[str] = None
        if installed:
            wc = self.client()
            if wc is not None:
                login_check = _first_callable(wc, "is_login", "islogin", "is_logged_in")
                if login_check is not None:
                    try:
                        logged_in = bool(login_check())
                    except Exception:
                        logged_in = False
                wxid = self.self_wxid() or None
        return {
            "ok": True,
            "wcferryInstalled": bool(installed),
            "loggedIn": bool(logged_in),
            "wxid": wxid,
            "version": VERSION,
        }

    def me(self) -> Dict[str, Any]:
        """``GET /me`` payload."""
        wc = self.client()
        if wc is None:
            raise RuntimeError(self._no_client_reason())

        info = self.self_info()
        index = self.contact_index()
        user_id = self.self_wxid() or _as_str(info.get("wxid", "")).strip()
        display_name = _as_str(
            _get_field(info, "name", "nickname", "nickName", "displayName", default="")
        ).strip()
        avatar_url = _as_str(
            _get_field(
                info,
                "avatar", "avatarUrl", "avatar_url", "headimgurl",
                "bigheadimgurl", "head", default="",
            )
        ).strip()
        if user_id and user_id in index:
            contact = index[user_id]
            display_name = display_name or contact.get("name", "")
            avatar_url = avatar_url or contact.get("avatar", "")

        return {
            "ok": True,
            "userId": user_id,
            "displayName": display_name,
            "avatarUrl": avatar_url,
        }

    def sessions(self, kind: str = "all") -> Dict[str, Any]:
        """``GET /sessions`` payload: groups first, then friends, sorted by name."""
        wc = self.client()
        if wc is None:
            raise RuntimeError(self._no_client_reason())

        wanted = (kind or "all").strip().lower()
        if wanted not in ("all", "friend", "group"):
            # Be forgiving: an unexpected value behaves like "all".
            self.log("unknown kind %r, treating as 'all'" % kind)
            wanted = "all"

        friends = self._call_list(wc, "get_friends", "get_friend_list", "get_contacts")
        rooms = self._call_list(wc, "get_chatrooms", "get_rooms", "get_chatroom_list")

        # Build the union, deduplicated by id. Friend rows come first so their
        # classification is authoritative: ``get_contacts()`` (used as a
        # fallback for both lists) and sloppy wcferry builds can return the
        # same wxid from both accessors, and a friend must not turn into a group.
        entries: Dict[str, Dict[str, Any]] = {}
        for row in friends:
            entry = _session_entry(row, force_group=False)
            if entry["id"]:
                # Deduplicate by id, keeping the first row we saw for it.
                entries.setdefault(entry["id"], entry)
        for row in rooms:
            entry = _session_entry(row, force_group=True)
            if not entry["id"]:
                continue
            existing = entries.get(entry["id"])
            if existing is None:
                entries[entry["id"]] = entry
            else:
                # Keep the existing classification, fill in a missing name/avatar.
                existing["name"] = existing["name"] or entry["name"]
                existing["avatarUrl"] = existing["avatarUrl"] or entry["avatarUrl"]

        result = [
            entry for entry in entries.values()
            if wanted == "all"
            or (wanted == "group" and entry["isGroup"])
            or (wanted == "friend" and not entry["isGroup"])
        ]
        # Groups first, then friends, each alphabetical by name (stable tiebreak
        # on id so the order never flickers between calls).
        result.sort(key=lambda e: (0 if e["isGroup"] else 1, e["name"].lower(), e["id"]))
        return {"ok": True, "sessions": result}

    def messages(self, session_id: str, limit: int) -> Dict[str, Any]:
        """``GET /messages`` payload, served from the ring buffer."""
        session_id = _as_str(session_id).strip()
        if not session_id:
            raise ValueError("missing required query parameter: session")
        return {"ok": True, "messages": self.messages_for(session_id, limit)}

    def send_text(self, session_id: str, text: str) -> Dict[str, Any]:
        """``POST /send_text`` payload."""
        wc = self.client()
        if wc is None:
            raise RuntimeError(self._no_client_reason())
        sender = _first_callable(wc, "send_text", "send_msg", "send_wxmsg")
        if sender is None:
            raise RuntimeError("wcferry client exposes no send_text() method")
        _invoke_send(sender, _as_str(text), session_id)
        return {"ok": True, "messageId": ""}

    def send_file(self, session_id: str, path: str) -> Dict[str, Any]:
        """``POST /send_file`` payload."""
        wc = self.client()
        if wc is None:
            raise RuntimeError(self._no_client_reason())
        sender = _first_callable(wc, "send_file", "send_image", "send_attachment")
        if sender is None:
            raise RuntimeError("wcferry client exposes no send_file() method")
        # wcferry reads the file itself, so a wrong path must fail loudly here.
        if not path or not os.path.isfile(path):
            raise FileNotFoundError("file not found: %s" % (path or "<empty>"))
        _invoke_send(sender, path, session_id)
        return {"ok": True, "messageId": ""}

    def send_forward(
        self,
        session_id: str,
        title: str,
        summary: str,
        items: List[Dict[str, Any]],
        inherit_self_identity: bool = True,
    ) -> Dict[str, Any]:
        """``POST /send_forward`` payload.

        Public wcferry has no merged-forward send API, so we walk a strategy
        chain and report which rung we landed on:

        1. ``"appmsg"``        - send a hand-built type-19 merged-forward appmsg
                                 through a raw XML/appmsg sender when available.
        2. ``"text-fallback"`` - render the record as readable text and send it
                                 with ``send_text``.
        3. otherwise raise, so the caller gets ``{"ok": false, "error": ...}``.
        """
        wc = self.client()
        if wc is None:
            raise RuntimeError(self._no_client_reason())

        title = _as_str(title).strip() or "聊天记录"
        summary = _as_str(summary).strip()

        # --- strategy 1: native appmsg -------------------------------------- #
        appmsg_sender = _first_callable(wc, *APPMSG_SENDERS)
        if appmsg_sender is not None:
            from_username = self.self_wxid() if inherit_self_identity else ""
            xml = build_wechat_forward_xml(title, summary, items, from_username)
            try:
                _invoke_send(appmsg_sender, xml, session_id)
                return {"ok": True, "messageId": "", "strategy": "appmsg"}
            except Exception as exc:
                # WeChat rejects malformed appmsgs; degrade instead of failing.
                self.log("appmsg strategy failed (%s); falling back" % _error_message(exc))

        # --- strategy 2: readable text -------------------------------------- #
        text_sender = _first_callable(wc, "send_text", "send_msg", "send_wxmsg")
        if text_sender is not None:
            text = format_forward_as_text(title, summary, items, FORWARD_TEXT_LIMIT)
            _invoke_send(text_sender, text, session_id)
            return {"ok": True, "messageId": "", "strategy": "text-fallback"}

        # --- strategy 3: nothing left to try -------------------------------- #
        raise RuntimeError(
            "no usable send strategy: wcferry exposes neither a raw appmsg "
            "sender nor send_text()"
        )

    def reconnect(self) -> Dict[str, Any]:
        """``POST /reconnect`` payload: rebuild the client and restart receiving."""
        self.log("reconnect requested")
        self._stop_event.set()
        with self._client_lock:
            self._drop_client_locked()
            self._last_connect_attempt = 0.0
            self._wcferry_checked = False
        self._collector_generation += 1
        self.invalidate_contacts()

        wc = self.connect(force=True)
        if wc is None:
            return {"ok": True}
        self._stop_event.clear()
        self.start_collector()
        return {"ok": True}

    def _no_client_reason(self) -> str:
        """Human-readable reason why the wcferry client is unavailable."""
        if not self.wcferry_installed():
            return "wcferry is not installed"
        return self._client_error or "wcferry client is not connected"


def _session_entry(row: Any, force_group: bool) -> Dict[str, Any]:
    """Normalise one friend/chatroom row into the ``/sessions`` shape."""
    row_id = _as_str(_get_field(row, "wxid", "id", "userName", "username", default="")).strip()
    name = _as_str(
        _get_field(row, "name", "remark", "nickname", "nickName", "title", default="")
    ).strip()
    avatar = _as_str(
        _get_field(
            row,
            "avatar", "avatarUrl", "avatar_url", "headimgurl",
            "bigheadimgurl", "head", "headImg", default="",
        )
    ).strip()
    is_group = force_group or row_id.endswith(GROUP_ID_SUFFIX)
    return {
        "id": row_id,
        "name": name or row_id,
        "isGroup": bool(is_group),
        "avatarUrl": avatar,
    }


def _invoke_send(sender: Callable[..., Any], payload: str, session_id: str) -> Any:
    """Call a wcferry sender with ``(payload, receiver)`` and return its result.

    wcferry's senders take ``(msg, receiver)`` positionally; a few versions
    additionally accept ``receiver=`` as a keyword, so a signature mismatch is
    retried once that way before giving up.
    """
    try:
        return sender(payload, session_id)
    except TypeError:
        return sender(payload, receiver=session_id)


def _xml_title(xml: str) -> str:
    """Extract the first ``<title>`` value from a message XML blob."""
    match = TITLE_RE.search(_as_str(xml))
    return _as_str(match.group(1)).strip() if match else ""


def _xml_int(pattern: "re.Pattern[str]", xml: str) -> int:
    """Extract an integer captured by ``pattern`` from a message XML blob."""
    match = pattern.search(_as_str(xml))
    return _as_int(match.group(1), 0) if match else 0


def map_kind(msg_type: int, xml: str = "", content: str = "") -> str:
    """Map a wcferry message type to the bridge's ``kind`` vocabulary."""
    if msg_type in (10000, 10002):
        return "system"
    if msg_type == 49:
        # App messages: subtype 19-style shared chat records become "forward",
        # everything else (links, files, mini programs) stays plain text.
        blob = "%s\n%s" % (_as_str(xml), _as_str(content))
        if "记录" in blob:
            return "forward"
        return "text"
    if (msg_type & SYSTEM_TYPE_MASK) == SYSTEM_TYPE_PREFIX:
        return "system"
    kind = KIND_BY_TYPE.get(msg_type)
    if kind is not None:
        return kind
    return "text"


# --------------------------------------------------------------------------- #
# Merged-forward payload builders
# --------------------------------------------------------------------------- #

def _xml_item_payload(item: Dict[str, Any]) -> Dict[str, Any]:
    """Describe one forward item: its CDATA body and its appmsg datatype."""
    kind = _as_str(item.get("kind", "text")).strip().lower() or "text"
    content = _as_str(item.get("content"))

    if kind == "image":
        return {"datatype": 2, "desc": "[图片]"}
    if kind == "emoji":
        return {"datatype": 2, "desc": "[表情]"}
    if kind == "voice":
        seconds = _as_int(item.get("durationSec", 0), 0)
        return {"datatype": 1, "desc": "[语音] %ds" % seconds if seconds else "[语音]"}
    if kind == "video":
        seconds = _as_int(item.get("durationSec", 0), 0)
        return {"datatype": 1, "desc": "[视频] %ds" % seconds if seconds else "[视频]"}
    if kind == "file":
        name = _as_str(item.get("fileName")).strip() or "文件"
        size = _as_int(item.get("fileSize", 0), 0)
        label = "[文件] %s (%s)" % (name, _human_size(size)) if size else "[文件] %s" % name
        return {"datatype": 1, "desc": label}
    return {"datatype": 1, "desc": content}


def _xml_item_label(item: Dict[str, Any]) -> str:
    """Readable one-line body for an item in the text fallback."""
    return _as_str(_xml_item_payload(item).get("desc", "")).strip()


def build_wechat_forward_xml(
    title: str,
    summary: str,
    items: List[Dict[str, Any]],
    from_username: str = "",
) -> str:
    """Build a WeChat merged-forward ``appmsg`` (type 19) XML document.

    This is the raw material for the ``appmsg`` strategy: WeChat renders the
    nested ``<recorditem>`` CDATA as a chat-record card.  ``from_username`` is
    the logged-in user's own wxid and becomes the message-level
    ``<fromusername>``, which is what makes the forwarded record inherit the
    sender's own username/avatar instead of showing a stranger.
    """
    safe_title = xml_escape(_as_str(title).strip() or "聊天记录")
    safe_summary = xml_escape(_as_str(summary).strip())
    safe_user = _escape_attr(_as_str(from_username).strip())

    dataitems: List[str] = []
    for item in items or []:
        if not isinstance(item, dict):
            continue
        payload = _xml_item_payload(item)
        source_name = _escape_attr(
            _as_str(item.get("senderName")).strip()
            or _as_str(item.get("senderId")).strip()
            or safe_user
        )
        source_time = _escape_attr(_to_display_time(item.get("time")))
        attributes = [
            'datatype="%d"' % _as_int(payload["datatype"], 1),
            'dataid=""',
            'sourcename="%s"' % source_name,
            'sourcetime="%s"' % source_time,
        ]
        dataitems.append(
            "<dataitem %s><desc><![CDATA[%s]]></desc></dataitem>"
            % (" ".join(attributes), _escape_cdata(payload["desc"]))
        )

    record = (
        '<?xml version="1.0"?>'
        "<recordinfo><info><title>%s</title></info>"
        "<datalist>%s</datalist></recordinfo>"
        % (safe_title, "".join(dataitems))
    )

    # Identity: WeChat attributes the card to the account named in the message-level
    # <fromusername>, which is where "inherit my own username/avatar" comes from.
    # This mirrors src/ChatFerry.Core/WeChat/WeChatMergeForwardXml.cs so the bridge
    # and the desktop app emit byte-compatible payloads.
    tail = "<fromusername>%s</fromusername>" % safe_user if safe_user else ""
    tail += "<appinfo><version>1</version></appinfo>"

    return (
        '<msg><appmsg appid="" sdkver="0">'
        "<title>%s</title>"
        "<des>%s</des>"
        "<action>viewapp</action>"
        "<type>19</type>"
        "<showtype>1</showtype>"
        "<content>%s</content>"
        "<url>https://support.weixin.qq.com/cgi-bin/mmsupport-bin/"
        "readtemplate?t=page/favorite_record__w_4&amp;from=</url>"
        "<recorditem><![CDATA[%s]]></recorditem>"
        "</appmsg>%s</msg>"
    ) % (safe_title, safe_summary, safe_summary, _escape_cdata(record), tail)


def format_forward_as_text(
    title: str,
    summary: str,
    items: List[Dict[str, Any]],
    limit: int = FORWARD_TEXT_LIMIT,
) -> str:
    """Render a forward record as readable text for the ``text-fallback``."""
    lines: List[str] = ["[合并转发] %s" % (_as_str(title).strip() or "聊天记录")]
    if _as_str(summary).strip():
        lines.append(_as_str(summary).strip())

    for item in items or []:
        if not isinstance(item, dict):
            continue
        sender = (
            _as_str(item.get("senderName")).strip()
            or _as_str(item.get("senderId")).strip()
            or "未知发送者"
        )
        stamp = _to_display_time(item.get("time"))
        lines.append("%s (%s): %s" % (sender, stamp, _xml_item_label(item)))

    text = "\n".join(lines)
    if limit > 0 and len(text) > limit:
        # Leave room for the marker so the result never exceeds ``limit``.
        keep = max(0, limit - len(FORWARD_TRUNCATION_MARKER))
        text = text[:keep] + FORWARD_TRUNCATION_MARKER
    return text


# --------------------------------------------------------------------------- #
# HTTP layer
# --------------------------------------------------------------------------- #

class BridgeHandler(BaseHTTPRequestHandler):
    """Minimal JSON request router on top of ``BaseHTTPRequestHandler``."""

    server_version = "wcferry-http-bridge/" + VERSION
    sys_version = ""

    # -- plumbing ----------------------------------------------------------- #

    @property
    def bridge(self) -> WcFerryBridge:
        """The shared bridge instance owned by the server."""
        return getattr(self.server, "bridge")

    @property
    def debug_enabled(self) -> bool:
        """True when the server was started with ``--debug``."""
        return bool(getattr(self.server, "debug", False))

    def log_message(self, format: str, *args: Any) -> None:
        """Silence per-request logging unless ``--debug`` was requested."""
        if self.debug_enabled:
            sys.stdout.write("[http] %s - %s\n" % (self.address_string(), format % args))
            sys.stdout.flush()

    def _send_json(self, status: int, payload: Dict[str, Any]) -> None:
        """Write a JSON response with the contract's headers."""
        body = json.dumps(payload, ensure_ascii=False).encode("utf-8")
        try:
            self.send_response(status)
            self.send_header("Content-Type", "application/json; charset=utf-8")
            self.send_header("Content-Length", str(len(body)))
            self.send_header("Cache-Control", "no-store")
            self.end_headers()
            self.wfile.write(body)
        except (BrokenPipeError, ConnectionResetError):
            # The client hung up mid-response; there is nobody left to tell.
            pass

    def _read_raw_body(self) -> bytes:
        """Read the request body, supporting chunked transfer encoding."""
        transfer = (self.headers.get("Transfer-Encoding") or "").lower()
        if "chunked" in transfer:
            chunks: List[bytes] = []
            while True:
                line = self.rfile.readline().strip()
                if not line:
                    break
                try:
                    size = int(line.split(b";")[0], 16)
                except ValueError:
                    raise ValueError("malformed chunked request body")
                if size == 0:
                    while True:  # consume optional trailers
                        trailer = self.rfile.readline()
                        if trailer in (b"\r\n", b"\n", b""):
                            break
                    break
                chunks.append(self.rfile.read(size))
                self.rfile.read(2)  # trailing CRLF
            return b"".join(chunks)

        raw_length = self.headers.get("Content-Length")
        if raw_length is None:
            return b""
        try:
            length = int(raw_length)
        except ValueError:
            raise ValueError("invalid Content-Length header")
        if length <= 0:
            return b""
        return self.rfile.read(length)

    def _read_json_body(self) -> Dict[str, Any]:
        """Parse the request body as a JSON object, with clean error messages."""
        raw = self._read_raw_body()
        if not raw.strip():
            raise ValueError("request body is required")
        try:
            # ``utf-8-sig`` silently drops a BOM, which .NET HTTP clients and
            # Windows editors emit far more often than they should; the extra
            # lstrip covers bodies that ended up with more than one.
            text = raw.decode("utf-8-sig").lstrip("\ufeff")
        except UnicodeDecodeError:
            raise ValueError("request body is not valid UTF-8")
        try:
            data = json.loads(text)
        except ValueError as exc:
            raise ValueError("request body is not valid JSON: %s" % _error_message(exc))
        if not isinstance(data, dict):
            raise ValueError("request body must be a JSON object")
        return data

    def _query_value(self, query: Dict[str, List[str]], name: str, default: str = "") -> str:
        """First value of a query parameter, or ``default``."""
        values = query.get(name)
        if not values:
            return default
        return values[0]

    # -- verbs -------------------------------------------------------------- #

    def do_GET(self) -> None:  # noqa: N802 - name mandated by http.server
        """Handle every GET route."""
        self._dispatch("GET")

    def do_POST(self) -> None:  # noqa: N802 - name mandated by http.server
        """Handle every POST route."""
        self._dispatch("POST")

    # -- routing ------------------------------------------------------------ #

    def _dispatch(self, method: str) -> None:
        """Route ``self.path`` and always answer exactly one JSON response."""
        status = 200
        payload: Dict[str, Any]
        try:
            parsed = urlparse(self.path)
            path = parsed.path.rstrip("/") or "/"
            query = parse_qs(parsed.query, keep_blank_values=True)
            payload = self._route(method, path, query)
            if payload is None:
                status = 404
                payload = {"ok": False, "error": "not found"}
        except Exception as exc:
            # A single bad call must never take the bridge down.
            payload = {"ok": False, "error": _error_message(exc)}
            if self.debug_enabled:
                traceback.print_exc()
        self._send_json(status, payload)

    def _route(
        self,
        method: str,
        path: str,
        query: Dict[str, List[str]],
    ) -> Optional[Dict[str, Any]]:
        """Return the response payload, or ``None`` for an unknown route."""
        bridge = self.bridge

        if method == "GET":
            if path == "/health":
                return bridge.health()
            if path == "/me":
                return bridge.me()
            if path == "/sessions":
                return bridge.sessions(self._query_value(query, "kind", "all"))
            if path == "/messages":
                return bridge.messages(
                    self._query_value(query, "session", ""),
                    _as_int(self._query_value(query, "limit", str(DEFAULT_MESSAGE_LIMIT)),
                            DEFAULT_MESSAGE_LIMIT),
                )
            return None

        if method == "POST":
            if path == "/send_text":
                body = self._read_json_body()
                return bridge.send_text(
                    _required_str(body, "session"),
                    _required_str(body, "text", allow_empty=True),
                )
            if path == "/send_file":
                body = self._read_json_body()
                return bridge.send_file(
                    _required_str(body, "session"),
                    _required_str(body, "path"),
                )
            if path == "/send_forward":
                body = self._read_json_body()
                items = body.get("items")
                if not isinstance(items, list):
                    raise ValueError("'items' must be an array of message objects")
                return bridge.send_forward(
                    _required_str(body, "session"),
                    _as_str(body.get("title", "")),
                    _as_str(body.get("summary", "")),
                    [item for item in items if isinstance(item, dict)],
                    bool(body.get("inheritSelfIdentity", True)),
                )
            if path == "/reconnect":
                return bridge.reconnect()
            return None

        return None


def _required_str(body: Dict[str, Any], name: str, allow_empty: bool = False) -> str:
    """Read a mandatory string field from a JSON body with a clear error."""
    if name not in body:
        raise ValueError("missing required field: %s" % name)
    value = _as_str(body.get(name))
    if not allow_empty and not value.strip():
        raise ValueError("field '%s' must not be empty" % name)
    return value


class BridgeHTTPServer(ThreadingHTTPServer):
    """Threading HTTP server with SO_REUSEADDR and daemon worker threads."""

    # Rebinding right after a restart is common during development.
    allow_reuse_address = True
    daemon_threads = True
    request_queue_size = 64

    def __init__(self, server_address: Any, handler: Any, bridge: Any = None, debug: bool = False):
        self.bridge = bridge
        self.debug = debug
        super().__init__(server_address, handler)


# --------------------------------------------------------------------------- #
# Entry point
# --------------------------------------------------------------------------- #

def build_arg_parser() -> argparse.ArgumentParser:
    """CLI definition for the bridge."""
    parser = argparse.ArgumentParser(
        description="Expose a WeChat client (wcferry) over local JSON/HTTP.",
    )
    parser.add_argument(
        "--host",
        default=DEFAULT_HOST,
        help="HTTP bind address (default: %s)" % DEFAULT_HOST,
    )
    parser.add_argument(
        "--port",
        type=int,
        default=DEFAULT_PORT,
        help="HTTP bind port (default: %d)" % DEFAULT_PORT,
    )
    parser.add_argument(
        "--debug",
        action="store_true",
        help="print per-request and wcferry diagnostics to stdout",
    )
    parser.add_argument(
        "--wcf-host",
        default=DEFAULT_WCF_HOST,
        help="address of the wcferry/WeChatFerry service (default: %s)" % DEFAULT_WCF_HOST,
    )
    parser.add_argument(
        "--wcf-port",
        type=int,
        default=DEFAULT_WCF_PORT,
        help="port of the wcferry/WeChatFerry service (default: %d)" % DEFAULT_WCF_PORT,
    )
    return parser


def main(argv: Optional[List[str]] = None) -> int:
    """Start the bridge and serve until interrupted."""
    args = build_arg_parser().parse_args(argv)

    bridge = WcFerryBridge(wcf_host=args.wcf_host, wcf_port=args.wcf_port, debug=args.debug)
    bridge.start()  # best effort: /health reports wcferry state either way

    try:
        server = BridgeHTTPServer((args.host, args.port), BridgeHandler, bridge=bridge,
                                  debug=args.debug)
    except OSError as exc:
        print("[bridge] cannot bind %s:%d: %s" % (args.host, args.port, exc), flush=True)
        bridge.stop()
        return 1

    url = "http://%s:%d" % (args.host, args.port)
    print("wcferry HTTP bridge %s" % VERSION, flush=True)
    print("  listening on : %s" % url, flush=True)
    print("  wcferry      : %s:%d (installed=%s)"
          % (args.wcf_host, args.wcf_port, bridge.wcferry_installed()), flush=True)
    print("  routes       : GET /health /me /sessions /messages"
          "  POST /send_text /send_file /send_forward /reconnect", flush=True)
    print("  press Ctrl+C to stop", flush=True)

    try:
        server.serve_forever(poll_interval=0.5)
    except KeyboardInterrupt:
        print("\n[bridge] shutting down ...", flush=True)
    finally:
        bridge.stop()
        server.server_close()
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
