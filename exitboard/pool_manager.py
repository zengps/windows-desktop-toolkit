"""Management backend for the local exit pool.

This module has no import-time I/O. All writes are explicit operations.
"""
from __future__ import annotations

import base64
from contextlib import contextmanager
from functools import wraps
import hashlib
import http.client
import sys
import concurrent.futures
import datetime
import importlib.util
import ipaddress
import json
import os
import re
import shutil
import secrets
import socket
import ssl
import statistics
import subprocess
import tempfile
import threading
import time
import unicodedata
import urllib.error
import urllib.parse
import urllib.request
from pathlib import Path

import yaml

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / "any" / "scripts"))
from clash import pipe as legacy_control
from clash.pool_format import parse_pool, parse_exits, validate_exits
from clash.yaml_config import ConfigLoader
if __package__:
    from . import independent_runtime
else:
    import independent_runtime

BUILDER_PATH = ROOT / "any" / "scripts" / "build-pool.py"
LEGACY_SCRIPTS = Path(__file__).resolve().parent.parent / "any" / "scripts" / "clash"
DRAFT = independent_runtime.DATA / "draft.json"
POOL_DIR = independent_runtime.DATA / "work"

# Legacy files are used by explicit migration/apply and read-only observations.
LEGACY_VERGE = Path(os.path.expandvars(
    r"%APPDATA%\io.github.clash-verge-rev.clash-verge-rev"))
LEGACY_RUNTIME = LEGACY_VERGE / "clash-verge.yaml"
LEGACY_SCRIPT = LEGACY_VERGE / "profiles" / "Script.js"
LEGACY_CORE = Path("D:/APP/Clash Verge/verge-mihomo.exe")
VERGE = independent_runtime.DATA
PROFILES = independent_runtime.PROFILES
SCRIPT = independent_runtime.POOL_SCRIPT
RUNTIME = independent_runtime.RUNTIME
CORE = independent_runtime.CORE
EXIT_COUNT = 10
MAX_NEW_EXITS = 20
# DEPTH arrives further down, right after _builder(); one number, one owner.
# Same admission thresholds as the pool builder: a node past these is a stall,
# not a slow backup. Kept here so a draft cannot admit what --emit would reject.
SAMPLES = 3
MAX_MEDIAN_MS = 1500
MAX_SAMPLE_MS = 4000
# Concurrency here is measured, not assumed, and split by purpose. Measured
# 2026-09-15 on 8 live nodes across 3 airports:
#   serial    36.7s   baseline, the shape that measured true on 2026-08-31
#   2 shards  19.4s   no false deaths, nothing crossed the 1500ms admission line
#   4 shards  13.6s   P42 falsely 2/3, Y09 inflated 616 -> 1785ms (over the line)
#   8 shards  ~14s    3 false deaths, medians up to 4x
#
# Those false deaths are why TIMING stays strictly serial: MAX_MEDIAN_MS is a
# gate, not a display value, and even 2 shards drifted the median 40% on average.
#
# SCREENING is a different question -- "did this node answer at all" -- and it is
# one-sided: load can lose a probe but cannot invent a reply, so a pass is proof
# and only a miss is doubtful. Every miss then gets a serial second chance below,
# which is what makes wide screening safe: measured on a 24-node registry slice,
# the confirm pass recovered every node the wide screen missed (0 false deaths).
# So screening runs wide, and the width only costs extra confirm probes.
SCREEN_WORKERS = 8
TIMING_WORKERS = 1
# A single failed probe NEVER kills a node. One pass through these exits once
# reported four of them dead and every one answered on retry seconds later
# (E:\OMP\签到\fpbrowser\NOTES.md, 2026-08-23), and the run on 2026-09-15 lost
# P40 the same way. These are real nodes over the public internet, so an
# occasional reset or timeout is normal: a screening miss only means "not proven
# alive yet", and death requires failing the serial confirmation too.
SCREEN_SAMPLES = 1
CONFIRM_SAMPLES = 1
# Two probes to one server back to back is the shape that lied on 2026-08-31.
# Only needed when a shard holds a single node; otherwise its siblings already
# space the repeats apart.
SAME_SERVER_WAIT = 1.2
LABEL_RE = re.compile(r"^[A-Za-z][A-Za-z0-9]{0,31}$")
DELAY_URL = "http://www.gstatic.com/generate_204"
FAST_DELAY_URL = "http://cp.cloudflare.com/generate_204"
FAST_DELAY_TIMEOUT_MS = 10000
FAST_DELAY_WORKERS = 10
EGRESS_SOURCES = (("icanhazip", "icanhazip.com"), ("ipify", "api64.ipify.org"))
EGRESS_TIMEOUT = 4.5
EGRESS_BODY_LIMIT = 256
EGRESS_FIELDS = ("egress", "egress_source", "egress_at", "egress_error", "egress_skipped_at")
LAST_SUCCESS_FIELDS = ("last_success_ip", "last_success_at", "last_success_source")
CHECK_FIELDS = ("check_at", "check_status", "check_error")
# Targets, allowed statuses, weights and user agent below are Sub2API 0.2.3's
# own proxy quality check (backend/internal/service/admin_service.go at commit
# 8fa67d4), so a grade here means what it means on that panel. An unauthorized
# answer proves reachability: these probes carry no credentials.
QUALITY_UA = ("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 "
              "(KHTML, like Gecko) Chrome/136.0.0.0 Safari/537.36")
QUALITY_TARGETS = (
    ("openai", "https://api.openai.com/v1/models", (401,)),
    ("anthropic", "https://api.anthropic.com/v1/messages", (400, 401, 404, 405)),
    ("gemini",
     "https://generativelanguage.googleapis.com/$discovery/rest?version=v1beta",
     (200,)),
    ("grok", "https://api.x.ai/v1/models", (401,)),
)


def clean(value):
    """Show invisible characters (controls, format/bidi marks) as [U+XXXX]."""
    return "".join(c if (c in "\t\n\r" or unicodedata.category(c) not in ("Cc", "Cf", "Cs", "Zl", "Zp"))
                   else "[U+%04X]" % ord(c) for c in str(value or ""))


def _display(value):
    """Readable node name: the [U+XXXX] escapes are noise in a table cell.

    Same treatment as board.py display_name(): older registry entries hold the
    airports' decorations as escapes, which would fill the whole column.
    """
    text = re.sub(r"(?:\[U\+[0-9A-F]{4,6}\])+", "", clean(value))
    return re.sub(r"\s{2,}", " ", text).strip(" -|")


# Region is derived from the node name, because that is the only country signal
# an airport actually publishes: the endpoint host is usually a CDN or a rotated
# domain, and the registry stores no country field.
#
# THE AIRPORTS CHANGE, SO THIS MUST NOT ENCODE ANY ONE OF THEM. Nothing here
# names a provider or a subscription: the table is countries, their cities in
# both Chinese scripts, their English names, and their IATA codes, so a new
# airport is classified by the next refresh without editing this file. Whatever
# still cannot be identified becomes OTHER_REGION -- visible and filterable,
# never quietly filed under a neighbour.
#
# ASCII keys match on WORD BOUNDARIES, not substrings. Substring matching put
# "Busan 1" in the United States because BUSAN contains USA, and "PING measure"
# in India because it contains IN. A country code is only a country when it
# stands alone as a token.
REGION_RULES = (
    ("香港", ("香港", "香江", "HONGKONG", "HONG KONG", "HKG", "PCCW", "HK")),
    ("台湾", ("台湾", "臺灣", "台北", "臺北", "台中", "高雄", "TAIWAN", "TAIPEI",
              "HINET", "TPE", "KHH", "TW")),
    ("日本", ("日本", "東京", "东京", "大阪", "京都", "名古屋", "横滨", "橫濱",
              "JAPAN", "TOKYO", "TOKIO", "NIPPON", "OSAKA", "KANSAI", "KYOTO",
              "NAGOYA", "NRT", "HND", "KIX", "ITM", "NGO", "TYO", "JP")),
    ("韩国", ("韩国", "韓國", "首尔", "首爾", "釜山", "仁川", "济州", "KOREA", "SEOUL",
              "BUSAN", "INCHEON", "JEJU", "ICN", "GMP", "PUS", "KR")),
    ("新加坡", ("新加坡", "狮城", "獅城", "SINGAPORE", "SGP", "SIN", "SG")),
    ("马来西亚", ("马来西亚", "馬來西亞", "吉隆坡", "MALAYSIA", "KUALA LUMPUR",
                  "CYBERJAYA", "KUL", "MY")),
    ("泰国", ("泰国", "泰國", "曼谷", "THAILAND", "BANGKOK", "BKK", "TH")),
    ("越南", ("越南", "河内", "胡志明", "VIETNAM", "HANOI", "SGN", "HAN", "VN")),
    ("菲律宾", ("菲律宾", "菲律賓", "马尼拉", "PHILIPPINES", "MANILA", "MNL", "PH")),
    ("印尼", ("印尼", "印度尼西亚", "雅加达", "INDONESIA", "JAKARTA", "CGK", "ID")),
    ("印度", ("印度", "孟买", "海得拉巴", "班加罗尔", "INDIA", "MUMBAI", "HYDERABAD",
              "BANGALORE", "BOM", "DEL", "IN")),
    ("阿联酋", ("迪拜", "阿联酋", "UAE", "DUBAI", "DXB", "AE")),
    ("土耳其", ("土耳其", "伊斯坦布尔", "TURKEY", "ISTANBUL", "IST", "TR")),
    ("伊朗", ("伊朗", "德黑兰", "IRAN", "TEHRAN", "IR")),
    ("以色列", ("以色列", "特拉维夫", "ISRAEL", "TEL AVIV", "TLV", "IL")),
    ("美国", ("美国", "美國", "洛杉", "圣何", "西雅图", "纽约", "硅谷", "芝加哥",
              "达拉斯", "阿什本", "弗里蒙特", "UNITED STATES", "LOS ANGELES",
              "SAN JOSE", "SILICON VALLEY", "SILLICON VALLEY", "SEATTLE",
              "NEW YORK", "CHICAGO", "DALLAS", "PHOENIX", "ASHBURN", "FREMONT",
              "MIAMI", "ATLANTA", "DENVER", "LAX", "SJC", "ORD", "DFW", "IAD",
              "EWR", "JFK", "MIA", "ATL", "USA", "US")),
    ("加拿大", ("加拿大", "多伦多", "温哥华", "CANADA", "TORONTO", "VANCOUVER",
                "MONTREAL", "YYZ", "YVR", "CA")),
    ("墨西哥", ("墨西哥", "克雷塔罗", "MEXICO", "QUERETARO", "MEX", "MX")),
    ("巴西", ("巴西", "圣保罗", "BRAZIL", "SAO PAULO", "GRU", "BR")),
    ("智利", ("智利", "圣地亚哥", "CHILE", "SANTIAGO", "SCL", "CL")),
    ("厄瓜多尔", ("厄瓜多尔", "ECUADOR", "QUITO", "EC")),
    ("英国", ("英国", "英國", "伦敦", "倫敦", "UNITED KINGDOM", "LONDON",
              "MANCHESTER", "LHR", "LGW", "GB", "UK")),
    ("爱尔兰", ("爱尔兰", "愛爾蘭", "都柏林", "IRELAND", "DUBLIN", "DUB", "IE")),
    ("德国", ("德国", "德國", "法兰克福", "柏林", "慕尼黑", "GERMANY", "FRANKFURT",
              "BERLIN", "MUNICH", "FRA", "MUC", "DE")),
    ("荷兰", ("荷兰", "荷蘭", "阿姆斯特丹", "NETHERLANDS", "AMSTERDAM", "AMS", "NL")),
    ("法国", ("法国", "法國", "巴黎", "马赛", "FRANCE", "PARIS", "MARSEILLE",
              "CDG", "FR")),
    ("西班牙", ("西班牙", "马德里", "巴塞罗那", "SPAIN", "MADRID", "BARCELONA",
                "MAD", "BCN", "ES")),
    ("意大利", ("意大利", "米兰", "罗马", "ITALY", "MILAN", "ROME", "MXP", "FCO",
                "IT")),
    ("瑞士", ("瑞士", "苏黎世", "日内瓦", "SWITZERLAND", "ZURICH", "GENEVA",
              "ZRH", "CH")),
    ("瑞典", ("瑞典", "斯德哥尔摩", "SWEDEN", "STOCKHOLM", "ARN", "SE")),
    ("挪威", ("挪威", "奥斯陆", "NORWAY", "OSLO", "OSL")),
    ("芬兰", ("芬兰", "赫尔辛基", "FINLAND", "HELSINKI", "HEL", "FI")),
    ("丹麦", ("丹麦", "哥本哈根", "DENMARK", "COPENHAGEN", "CPH", "DK")),
    ("波兰", ("波兰", "华沙", "POLAND", "WARSAW", "WAW", "PL")),
    ("捷克", ("捷克", "布拉格", "CZECH", "PRAGUE", "PRG", "CZ")),
    ("罗马尼亚", ("罗马尼亚", "布加勒斯特", "ROMANIA", "BUCHAREST", "OTP", "RO")),
    ("塞尔维亚", ("塞尔维亚", "贝尔格莱德", "SERBIA", "BELGRADE", "BEG", "RS")),
    ("拉脱维亚", ("拉脱维亚", "里加", "LATVIA", "RIGA", "LV")),
    ("俄罗斯", ("俄罗斯", "莫斯科", "RUSSIA", "MOSCOW", "SVO", "DME", "RU")),
    ("澳大利亚", ("澳大利亚", "澳洲", "悉尼", "墨尔本", "AUSTRALIA", "SYDNEY",
                  "MELBOURNE", "SYD", "MEL", "AU")),
    ("新西兰", ("新西兰", "奥克兰", "NEW ZEALAND", "AUCKLAND", "AKL", "NZ")),
    ("南非", ("南非", "约翰内斯堡", "SOUTH AFRICA", "JOHANNESBURG", "JNB", "ZA")),
    ("尼日利亚", ("尼日利亚", "拉各斯", "NIGERIA", "LAGOS", "NG")),
    ("阿根廷", ("阿根廷", "布宜诺斯艾利斯", "ARGENTINA", "BUENOS AIRES", "EZE", "AR")),
)
OTHER_REGION = "其他"


def _region_matcher(keys):
    """One region's keys as (compiled ASCII word matcher, CJK substrings).

    CJK has no word boundaries, so those stay substring tests. ASCII keys are
    anchored against adjacent LETTERS on both sides and a DIGIT on the left:
    airports number their nodes right after the code (HK2-HY2, US1-HY2,
    JP10-HY2), so a trailing digit must stay allowed, but a leading one is a
    quantity -- "5GB" / "100GB" traffic notes read as Britain and "2IN1" as
    India. Letter anchoring is what stops BUSAN from reading as USA and PING as IN.
    """
    ascii_keys, cjk_keys = [], []
    for key in keys:
        if key.isascii():
            escaped = re.escape(key).replace("\\ ", " ").replace(" ", r"[\s\-_]+")
            ascii_keys.append(escaped)
        else:
            cjk_keys.append(key)
    pattern = None
    if ascii_keys:
        ascii_keys.sort(key=len, reverse=True)
        pattern = re.compile(r"(?<![A-Z0-9])(?:%s)(?![A-Z])" % "|".join(ascii_keys))
    return pattern, tuple(cjk_keys)


_REGION_MATCHERS = tuple((name,) + _region_matcher(keys)
                         for name, keys in REGION_RULES)


def _region(value):
    """Which country this node sits in, read from its published name.

    Never a guess dressed up as a fact: a name carrying no country signal
    returns OTHER_REGION, so an unrecognised naming style shows up as
    unclassified instead of being attributed to the wrong country.
    """
    text = _display(value).upper()
    if not text:
        return OTHER_REGION
    for name, pattern, cjk in _REGION_MATCHERS:
        if any(key in text for key in cjk):
            return name
        if pattern is not None and pattern.search(text):
            return name
    return OTHER_REGION


def _ok(**values):
    return {"ok": True, **values}


def _clean_value(value):
    if isinstance(value, dict):
        return {clean(key): _clean_value(item) for key, item in value.items()}
    if isinstance(value, list):
        return [_clean_value(item) for item in value]
    if isinstance(value, tuple):
        return [_clean_value(item) for item in value]
    return clean(value) if isinstance(value, str) else value

def _error(message, **values):
    return {"ok": False, "errors": [clean(message)], "warnings": [], **values}


class _PoolBusy(RuntimeError):
    pass


class _PoolFailure(RuntimeError):
    """An emit/apply failure reason assembled here, never from a proxy definition."""


class _CoreReloadFailure(_PoolFailure):
    """Safe reload status plus whether the running core may have changed."""

    def __init__(self, message, *, may_have_applied):
        super().__init__(message)
        self.may_have_applied = may_have_applied


def _shown(exc):
    """What an emit/apply failure may tell the operator: our own reasons, else the type."""
    if isinstance(exc, independent_runtime._ControllerHTTPError):
        return "独立控制端 HTTP %d" % exc.status
    return clean(str(exc) if isinstance(exc, (_PoolBusy, _PoolFailure)) else type(exc).__name__)


# The value of a credential field a proxy definition can carry; the core's -t
# echoes config fragments, and validate.py may repeat what it fed the core, so
# no line of either reaches the operator until these are masked.
_SECRET_VALUE = re.compile(
    r"pass|uuid|auth|token|secret|private|psk|pre-shared|short-id|password|username|user-info",
    re.IGNORECASE)
_UUID = re.compile(r"\b[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}\b",
                   re.IGNORECASE)


def _secret_values(proxies):
    """Every credential string in these proxy definitions, longest first."""
    found = set()
    stack = [(proxies, False)]
    while stack:
        value, secret = stack.pop()
        if isinstance(value, dict):
            stack.extend((item, secret or bool(_SECRET_VALUE.search(str(key))))
                         for key, item in value.items())
        elif isinstance(value, list):
            stack.extend((item, secret) for item in value)
        elif secret and isinstance(value, (str, int)) and not isinstance(value, bool):
            text = str(value)
            if text:
                found.add(text)
    return sorted(found, key=len, reverse=True)


def _redact(text, secrets=()):
    """Command output with every known or credential-shaped value masked."""
    text = str(text or "")
    for secret in secrets:
        text = text.replace(secret, "***")
    lines = [line for line in text.splitlines() if not _SECRET_VALUE.search(line)]
    return clean(_UUID.sub("***", "\n".join(lines)))


_operation_mutex = threading.RLock()
_operation_local = threading.local()


@contextmanager
def _operation():
    """One pool edit/apply at a time across threads and desktop processes."""
    if not _operation_mutex.acquire(blocking=False):
        raise _PoolBusy("池子正在被其他操作使用, 请稍后刷新")
    try:
        if getattr(_operation_local, "active", False):
            yield
            return
        DRAFT.parent.mkdir(parents=True, exist_ok=True)
        with (DRAFT.parent / ".pool-operations.lock").open("a+b") as handle:
            handle.seek(0)
            try:
                if os.name == "nt":
                    import msvcrt
                    msvcrt.locking(handle.fileno(), msvcrt.LK_NBLCK, 1)
                else:
                    import fcntl
                    fcntl.flock(handle, fcntl.LOCK_EX | fcntl.LOCK_NB)
            except OSError:
                raise _PoolBusy("池子正在被其他窗口使用, 请稍后刷新") from None
            _operation_local.active = True
            try:
                yield
            finally:
                _operation_local.active = False
                handle.seek(0)
                if os.name == "nt":
                    msvcrt.locking(handle.fileno(), msvcrt.LK_UNLCK, 1)
                else:
                    fcntl.flock(handle, fcntl.LOCK_UN)
    finally:
        _operation_mutex.release()


def _locked(action):
    @wraps(action)
    def wrapped(*args, **kwargs):
        try:
            with _operation():
                return action(*args, **kwargs)
        except (_PoolBusy, _PoolFailure) as exc:
            return _error(str(exc))
    return wrapped


def _serialized(action):
    # Don't let a slow subscription refresh or admission test hold the rollback lock.
    @_locked
    @wraps(action)
    def change(*args, **kwargs):
        if independent_runtime._home:
            record = _trial_record()
            if _trial_active(record) or (record and record["phase"] == "conflict"):
                return _error("请先处理上一笔试发布，未执行其他修改", trial=_trial_view(record))
        return action(*args, **kwargs)
    return change


_TRIAL_ACTIVE = ("preparing", "pending", "rollback_failed")
_TRIAL_PHASES = (*_TRIAL_ACTIVE, "confirmed", "rolled_back", "conflict")
_TRIAL_ATTEMPTS = 3


def _trial_root():
    return VERGE / "var" / "exitboard-trial"


def _trial_file():
    return _trial_root() / "active.json"


def _trial_dir(trial_id):
    return _trial_root() / trial_id


def _trial_record():
    if not independent_runtime._home:
        return None
    try:
        record = json.loads(_trial_file().read_bytes())
    except FileNotFoundError:
        return None
    except (OSError, ValueError):
        raise _PoolFailure("试发布状态损坏，拒绝覆盖") from None
    if (not isinstance(record, dict) or not isinstance(record.get("id"), str)
            or not re.fullmatch(r"[0-9a-f]{32}", record["id"])
            or record.get("phase") not in _TRIAL_PHASES
            or type(record.get("seconds")) is not int or not 30 <= record["seconds"] <= 1800
            or (record["phase"] == "pending" and (type(record.get("deadline")) not in (int, float)
                                                 or not 0 < record["deadline"] < 1e11))):
        raise _PoolFailure("试发布状态无效，拒绝覆盖")
    for key in ("old_hashes", "new_hashes"):
        hashes = record.get(key)
        if (not isinstance(hashes, dict) or set(hashes) != {SCRIPT.name, RUNTIME.name}
                or not all(isinstance(h, str) and re.fullmatch(r"[0-9a-f]{64}", h) for h in hashes.values())):
            raise _PoolFailure("试发布校验记录无效，拒绝覆盖")
    return record


def _trial_active(record):
    return bool(record and record["phase"] in _TRIAL_ACTIVE)


def _trial_view(record):
    if not record:
        return {"phase": "idle"}
    deadline = record["deadline"] if record["phase"] == "pending" else 0
    return {"id": record["id"], "phase": record["phase"], "seconds": record["seconds"],
            "remaining": max(0, int(deadline - time.time() + .999)), "deadline": deadline,
            "message": clean(record.get("message"))}


def _safe_trial_view():
    try:
        return _trial_view(_trial_record())
    except _PoolFailure as exc:
        return {"phase": "conflict", "message": str(exc)}


def trial_status():
    """All reads are passive, including web GETs and desktop polling."""
    return _ok(trial=_safe_trial_view())


def _write_trial(record):
    _atomic_json(_trial_file(), record)
    try:
        with (_trial_root() / "events.jsonl").open("a", encoding="utf-8") as log:
            print(json.dumps({"at": time.time(), **_trial_view(record)}, ensure_ascii=False), file=log)
    except OSError:
        pass  # The atomic state, not the optional event log, controls recovery.


def _finish_trial(record, phase, message):
    record.update(phase=phase, message=message)
    _write_trial(record)
    if phase in ("confirmed", "rolled_back"):
        shutil.rmtree(_trial_dir(record["id"]), ignore_errors=True)
    return _trial_view(record)


def _spawn_trial_watcher(trial_id):
    watcher = Path(__file__).with_name("rollback_watch.py")
    ready = _trial_dir(trial_id) / "watcher-ready"
    ready.unlink(missing_ok=True)
    flags = (subprocess.CREATE_NEW_PROCESS_GROUP | subprocess.DETACHED_PROCESS
             if os.name == "nt" else 0)
    process = subprocess.Popen([sys.executable, "-E", "-s", str(watcher), "--trial", trial_id],
                               cwd=str(ROOT), stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL,
                               stderr=subprocess.DEVNULL, env=dict(os.environ, EXITBOARD_HOME=str(VERGE)),
                               creationflags=flags, start_new_session=os.name != "nt")
    end = time.monotonic() + 10
    while process.poll() is None and time.monotonic() < end:
        if ready.is_file():
            return process
        time.sleep(.05)
    if process.poll() is None:
        process.terminate()
        process.wait(timeout=3)
    raise _PoolFailure("自动回滚计时器未能就绪，未发布")


def _prepare_trial(seconds, backups, initial, candidate_hashes):
    if not independent_runtime._home or set(backups) != {SCRIPT, RUNTIME}:
        raise _PoolFailure("试发布需要完整的独立出口旧配置")
    if not SCRIPT.is_file() or not RUNTIME.is_file():
        raise _PoolFailure("找不到上一份发布配置")
    if type(seconds) is not int or not 30 <= seconds <= 1800:
        raise _PoolFailure("自动回滚时限须为 30–1800 秒")
    trial_id = secrets.token_hex(16)
    directory = _trial_dir(trial_id)
    directory.mkdir(parents=True, mode=0o700)
    record = {"id": trial_id, "phase": "preparing", "seconds": seconds, "message": "正在切换",
              "old_hashes": {path.name: digest for path, digest in initial.items()},
              "new_hashes": {path.name: digest for path, digest in candidate_hashes.items()},
              "old_pid": independent_runtime._recorded_pid()}
    try:
        for path, source in backups.items():
            saved = directory / source.name
            shutil.copy2(source, saved)
            _require_hash(saved, initial[path])
        _write_trial(record)
        watcher = _spawn_trial_watcher(trial_id)
        record["watcher_pid"] = watcher.pid
        _write_trial(record)
        return record, watcher
    except Exception:
        current = _trial_record()
        if current and current["id"] == trial_id:
            _trial_file().unlink(missing_ok=True)
        shutil.rmtree(directory, ignore_errors=True)
        raise


def _check_trial_live(rows):
    groups = _readback(rows)
    _check_listener_ports(rows, active=True)
    if any(group["now"] not in group["all"] for group in groups):
        raise _PoolFailure("出口尚未选中有效成员")
    return groups


def _rollback_trial_locked(record):
    directory = _trial_dir(record["id"])
    try:
        # Check both sides of the pair BEFORE restoring either. During a crash
        # or retry one side can already be old. No other digest belongs to us.
        copies = {}
        for path in (SCRIPT, RUNTIME):
            old = record["old_hashes"][path.name]
            backup = directory / (path.name + ".bak")
            _require_hash(backup, old)
            current = _file_hash(path)
            if current == old:
                continue
            if current != record["new_hashes"][path.name]:
                message = "运行文件被其他操作修改，未覆盖，已保留回滚副本"
                return _error(message, trial=_finish_trial(record, "conflict", message))
            copies[path] = (backup, current)
        rows = parse_exits((directory / (SCRIPT.name + ".bak")).read_text(encoding="utf-8-sig"))
        validate_exits(rows, DEPTH, len(rows))
        for path, (backup, digest) in copies.items():
            _replace_across_volumes(backup, path, expected=digest)
        for path in (SCRIPT, RUNTIME):
            _require_hash(path, record["old_hashes"][path.name])
        # The original process has never read the candidate. A retry after
        # restoring the old process must not kill it again either.
        pid = independent_runtime._recorded_pid()
        if pid and pid not in (record.get("old_pid"), record.get("restored_pid")):
            if record.get("new_pid") and pid != record["new_pid"]:
                raise _PoolFailure("核心已由其他操作更换，未停止进程")
            independent_runtime.stop()
        independent_runtime.ensure_started()
        record["restored_pid"] = independent_runtime._recorded_pid()
        groups = _check_trial_live(rows)
    except Exception as exc:
        record["attempts"] = record.get("attempts", 0) + 1
        message = "回滚未确认，已保留回滚副本：" + _shown(exc)
        return _error(message, trial=_finish_trial(record, "rollback_failed", message))
    return _ok(trial=_finish_trial(record, "rolled_back", "已恢复并回读旧出口"), groups=groups)


@_locked
def rollback_trial(trial_id, *, automatic=False):
    record = _trial_record()
    if not record or not _trial_active(record) or record["id"] != trial_id:
        return _error("试发布已结束或编号不匹配", trial=_trial_view(record))
    if automatic and record["phase"] == "pending" and time.time() < record["deadline"]:
        return _error("自动回滚时限尚未到", trial=_trial_view(record))
    return _rollback_trial_locked(record)


@_locked
def confirm_trial(trial_id):
    record = _trial_record()
    if not record or record["id"] != trial_id or record["phase"] != "pending":
        return _error("没有匹配的待确认发布", trial=_trial_view(record))
    if time.time() < record["deadline"]:
        try:
            for path in (SCRIPT, RUNTIME):
                _require_hash(path, record["new_hashes"][path.name])
            rows = parse_exits(SCRIPT.read_text(encoding="utf-8-sig"))
            _check_trial_live(rows)
            if independent_runtime._recorded_pid() != record["new_pid"]:
                raise _PoolFailure("试发布核心已更换")
            for path in (SCRIPT, RUNTIME):
                _require_hash(path, record["new_hashes"][path.name])
        except _PoolBusy as exc:
            return _error(str(exc), trial=_finish_trial(record, "conflict", "文件已变化，未确认，已保留回滚副本"))
        except (OSError, RuntimeError, ValueError) as exc:
            return _error("未确认保留：" + _shown(exc), trial=_trial_view(record))
        if time.time() < record["deadline"]:
            return _ok(trial=_finish_trial(record, "confirmed", "已确认保留本次发布"))
    rolled = _rollback_trial_locked(record)
    return _error("试发布已超时：" + rolled["trial"]["message"], trial=rolled["trial"])


@_locked
def resume_trial_guard():
    """Do not boot an unconfirmed candidate after a reboot or a lost guard."""
    record = _trial_record()
    if not record or not _trial_active(record):
        return _ok(trial=_trial_view(record))
    if record["phase"] == "pending" and time.time() < record["deadline"]:
        import psutil
        try:
            watcher = psutil.Process(record["watcher_pid"])
            if (watcher.cmdline()[-3:] == [str(Path(__file__).with_name("rollback_watch.py")), "--trial", record["id"]]
                    and independent_runtime._recorded_pid() == record["new_pid"]):
                return _ok(trial=_trial_view(record))
        except (psutil.Error, OSError):
            pass
    return _rollback_trial_locked(record)


def _file_hash(path):
    try:
        return hashlib.sha256(Path(path).read_bytes()).hexdigest()
    except FileNotFoundError:
        return "absent"


def draft_revision():
    fields = (_file_hash(DRAFT), _file_hash(SCRIPT), str(_first_port()))
    return hashlib.sha256(":".join(fields).encode("ascii")).hexdigest()


def _check_revision(expected):
    if expected is not None and expected != draft_revision():
        raise _PoolBusy("池子已被其他窗口修改, 请刷新状态后重试")


def _require_hash(path, expected):
    if _file_hash(path) != expected:
        raise _PoolBusy("文件在操作期间被修改: " + Path(path).name)


def _atomic_json(path, value):
    path = Path(path)
    path.parent.mkdir(parents=True, exist_ok=True)
    fd, tmp = tempfile.mkstemp(prefix=".%s." % path.name, suffix=".tmp",
                                dir=str(path.parent), text=True)
    try:
        with os.fdopen(fd, "w", encoding="utf-8", newline="\n") as fh:
            json.dump(value, fh, ensure_ascii=True, indent=1, sort_keys=True)
            fh.write("\n")
        os.replace(tmp, path)
    finally:
        try:
            os.unlink(tmp)
        except OSError:
            pass


def _atomic_text(path, text):
    path = Path(path)
    path.parent.mkdir(parents=True, exist_ok=True)
    fd, tmp = tempfile.mkstemp(prefix=".%s." % path.name, suffix=".tmp",
                                dir=str(path.parent), text=True)
    try:
        with os.fdopen(fd, "w", encoding="utf-8", newline="\n") as fh:
            fh.write(text)
        os.replace(tmp, path)
    finally:
        try:
            os.unlink(tmp)
        except OSError:
            pass


def _legacy_builder():
    spec = importlib.util.spec_from_file_location("exitboard_pool_builder",
                                                   str(BUILDER_PATH))
    if spec is None or spec.loader is None:
        raise RuntimeError("无法加载池构建器")
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


def _builder():
    module = _legacy_builder()
    # Import-time builder code still owns algorithms; these paths are private.
    for name, value in {
        "VERGE": str(VERGE), "PROFILES": str(PROFILES),
        "REGISTRY": str(independent_runtime.REGISTRY), "RUNTIME": str(RUNTIME),
        "WORK": str(POOL_DIR), "MEASURED": str(POOL_DIR / "measured.json"),
        "EGRESS": str(POOL_DIR / "egress.json")}.items():
        setattr(module, name, value)
    return module


# Members per exit. build-pool.py emits the pool, so it owns the shape and this
# reads it rather than keeping a second copy that drifts: a UI still believing
# in four slots would silently truncate a five-member exit. Reading at import
# keeps the old lifetime -- ExitBoard spawns a fresh process per command -- and
# a builder that cannot load leaves the previous default in place instead of
# taking the whole window down.
try:
    DEPTH = int(getattr(_builder(), "DEPTH", 4))
except Exception:
    DEPTH = 4



def _inventory(reserve=False):
    """Read one independent subscription/registry snapshot."""
    builder = _builder()
    with builder.registry_lock():
        data = builder.sync_inventory(write=False)
        if not isinstance(data, dict):
            raise RuntimeError("池构建器返回格式无效")
        registry = data.get("registry") or {}
        if "nodes" not in registry:
            registry = {"airports": registry.get("airports", {}),
                        "nodes": registry.get("nodes", registry),
                        "sources": registry.get("sources", [])}
        data["registry"] = registry
        if reserve:
            builder._write_registry(registry)
    return builder, data


def _load_draft():
    if not DRAFT.exists():
        return None
    try:
        with DRAFT.open("r", encoding="utf-8") as fh:
            value = json.load(fh)
    except Exception as exc:
        return {"version": 1, "exits": [], "error":
                "草稿读取失败: " + clean(type(exc).__name__)}
    if not isinstance(value, dict):
        return {"version": 1, "exits": [], "error": "草稿格式无效"}
    return value


def _live_exits():
    if not SCRIPT.exists():
        return [[] for _ in range(EXIT_COUNT)]
    return [row[3] for row in parse_exits(SCRIPT.read_text(encoding="utf-8-sig"))]


def _exit_limit():
    return MAX_NEW_EXITS if VERGE.name.casefold() == "exitboard-new" else EXIT_COUNT


def _saved_count():
    saved = _load_draft()
    exits = saved.get("exits") if saved else None
    return len(exits) if isinstance(exits, list) else len(_live_exits())


def _shape_exits(exits):
    if not isinstance(exits, list) or not EXIT_COUNT <= len(exits) <= _exit_limit():
        return None, ["出口组数超出本实例范围（%d–%d）" % (EXIT_COUNT, _exit_limit())]
    errors = []
    out = []
    for index, row in enumerate(exits, 1):
        exit_name = "出口%d" % index
        if not isinstance(row, list):
            errors.append("%s必须是标签数组" % exit_name)
            out.append([])
            continue
        if len(row) > DEPTH:
            errors.append("%s最多%d个槽位" % (exit_name, DEPTH))
        clean_row = []
        for label in row:
            if not isinstance(label, str) or not LABEL_RE.fullmatch(label):
                errors.append("%s包含无效标签" % exit_name)
            else:
                clean_row.append(label)
        out.append(clean_row[:DEPTH])
    return out, errors


def _source_sets(inventory):
    registry = inventory.get("registry") or {}
    airports = inventory.get("airports") or {}
    live = set()
    for airport, rows in airports.items():
        if isinstance(rows, dict):
            live.update((str(airport), str(key)) for key in rows)
    nodes = registry.get("nodes") or {}
    return live, nodes


def _airport_names(inventory):
    registry = inventory.get("registry") or {}
    names = {str(key): clean(value) for key, value in
             (registry.get("airports") or {}).items()}
    for source in inventory.get("sources") or []:
        if isinstance(source, dict):
            key, name = str(source.get("key") or ""), clean(source.get("name"))
            if key and name:
                names[key] = name
    return names


def _member_detail(label, row, airport_names):
    if not isinstance(row, dict):
        return "节点标签%s" % clean(label)
    airport_key = clean(row.get("airport"))
    airport = airport_names.get(airport_key) or airport_key or "未知机场"
    node = _display(row.get("name")) or "未知节点"
    return "机场 %s / 节点 %s（标签 %s）" % (airport, node, clean(label))


def _rotation_info(inventory):
    """Only exact names within one source identity can link rotated endpoints."""
    live, nodes = _source_sets(inventory)
    unavailable = {str(row.get("key")) for row in
                   list(inventory.get("sources") or []) + list(inventory.get("source_errors") or [])
                   if isinstance(row, dict) and (row.get("error") or row.get("override_error"))}
    current_names = {}
    for label, row in nodes.items():
        if isinstance(row, dict) and (row.get("airport"), row.get("key")) in live:
            name = clean(row.get("name"))
            if name:
                current_names.setdefault((row["airport"], name), []).append(label)
    replacements, statuses = {}, {}
    for label, row in nodes.items():
        if not isinstance(row, dict):
            continue
        airport = row.get("airport")
        if (airport, row.get("key")) in live:
            statuses[label] = "当前连接配置仍在订阅中"
        elif airport in unavailable:
            statuses[label] = "机场订阅或节点覆写读取失败，状态未知；未自动替换"
        elif airport not in inventory.get("airports", {}):
            statuses[label] = "所属机场当前未载入，无法确认节点；未自动替换"
        else:
            matches = current_names.get((airport, clean(row.get("name"))), [])
            if len(matches) == 1:
                replacements[label] = matches[0]
                statuses[label] = "连接参数已更新，当前同名节点为%s；旧配置不再发布" % clean(matches[0])
            elif matches:
                statuses[label] = "同机场有多个同名新配置，无法唯一匹配；未自动替换"
            else:
                statuses[label] = "当前订阅未找到此端点或同名节点；可能已删除或改名"
    return replacements, statuses


def _reconcile(exits, inventory):
    shaped, errors = _shape_exits(exits)
    if shaped is None or errors:
        return exits, [], errors
    replacements, _statuses = _rotation_info(inventory)
    names = _airport_names(inventory)
    nodes = inventory["registry"]["nodes"]
    migrations = []
    for index, row in enumerate(shaped):
        targets = [replacements.get(label, label) for label in row]
        counts = {}
        for target in targets:
            counts[target] = counts.get(target, 0) + 1
        for slot, label in enumerate(row):
            target = targets[slot]
            if target == label:
                continue
            if counts[target] > 1:
                errors.append("出口%d 第%d位：%s 更新为 %s 会产生重复成员，未自动替换" %
                              (index + 1, slot + 1, _member_detail(label, nodes.get(label), names),
                               _member_detail(target, nodes.get(target), names)))
                continue
            row[slot] = target
            old = nodes[label]
            migrations.append({"exit": index + 1, "old": label, "new": target,
                               "name": clean(old.get("name")),
                               "airport": names.get(old["airport"], clean(old["airport"]))})
    return shaped, migrations, errors


def _draft_document(draft, exits, live, migrations=()):
    """Keep user metadata and pending notices, not obsolete/applied replacements."""
    document: dict = dict(draft) if isinstance(draft, dict) and not draft.get("error") else {"version": 1}
    document["exits"] = exits
    notices = document.get("draft_updates", [])
    notices = notices if isinstance(notices, list) else []
    pending, seen = [], set()
    for row in notices + list(migrations):
        if not isinstance(row, dict) or not all(key in row for key in ("exit", "old", "new")):
            continue
        index = row["exit"] - 1
        key = (index, row["old"], row["new"])
        if (0 <= index < len(exits) and row["new"] in exits[index]
                and not (index < len(live) and row["new"] in live[index]) and key not in seen):
            pending.append(row)
            seen.add(key)
    if pending:
        document["draft_updates"] = pending
    else:
        document.pop("draft_updates", None)
    return document


def _notice_text(draft):
    return ["出口%d: %s / %s %s -> %s，连接参数已更新，待检测/待应用" %
            (row["exit"], row["airport"], row["name"], row["old"], row["new"])
            for row in (draft or {}).get("draft_updates", [])]


def _draft_error(draft):
    if not isinstance(draft, dict):
        return ""
    _shaped, errors = _shape_exits(draft.get("exits"))
    return clean(draft.get("error")) or "、".join(errors)


def _snapshot(*, reconcile=True):
    """Reconcile under the pool lock; reserve label identities before saving them."""
    revision = draft_revision()
    builder, inventory = _inventory()
    draft, live = _load_draft(), _live_exits()
    exits = draft.get("exits") if isinstance(draft, dict) else live
    corrupt = _draft_error(draft)
    if corrupt:
        _check_revision(revision)
        return builder, inventory, draft, live, live, revision
    if not reconcile:
        _check_revision(revision)
        return builder, inventory, draft, exits, live, revision
    proposed, migrations, _errors = _reconcile(exits, inventory)
    if migrations:
        _check_revision(revision)
        builder, inventory = _inventory(reserve=True)
        proposed, migrations, _errors = _reconcile(exits, inventory)
    document = _draft_document(draft, proposed, live, migrations)
    _check_revision(revision)
    if migrations or (draft is not None and document != draft):
        _atomic_json(DRAFT, document)
        draft = document
        revision = draft_revision()
    return builder, inventory, draft, proposed, live, revision


def validate_draft(exits=None, inventory=None):
    """Validate a draft without writing any file.

    Errors are only what would break generation or the running config: a
    malformed draft, an empty exit, a label the registry does not know, an
    endpoint the subscription dropped, or an exit where no member has ever
    answered. Those block emit and apply.

    Warnings are kept to the one question the owner asks of a draft: which
    slots leave from the same egress IP. Reuse is allowed, so it is reported
    once per IP with every slot listed, never as a block. Members without a
    measured IP are named because the duplicate check cannot see them.
    """
    errors = []
    warnings = []
    if inventory is None:
        try:
            _builder_module, inventory = _inventory()
        except Exception as exc:
            return _error("无法读取动态机场清单: " + type(exc).__name__)
    if exits is None:
        draft = _load_draft()
        exits = draft.get("exits") if isinstance(draft, dict) else None
        if exits is None:
            exits = _live_exits()
    shaped, shape_errors = _shape_exits(exits)
    errors.extend(shape_errors)
    if shaped is None:
        return {"ok": False, "errors": errors, "warnings": warnings}
    live_keys, nodes = _source_sets(inventory)
    airport_names = _airport_names(inventory)
    _replacements, statuses = _rotation_info(inventory)
    _proposed, _migrations, conflicts = _reconcile(shaped, inventory)
    errors.extend(conflicts)
    by_ip = {}
    unmeasured = {}
    for group_index, labels in enumerate(shaped, 1):
        exit_name = "出口%d" % group_index
        usable = 0
        current = 0
        pending = False
        current_members = []
        seen = set()
        if not labels:
            errors.append("%s没有成员,至少要留1个" % exit_name)
        for slot, label in enumerate(labels, 1):
            # Reuse across exits is allowed; twice inside one group is not.
            if label in seen:
                errors.append("%s 第%d位：%s 在同一出口重复出现" %
                              (exit_name, slot,
                               _member_detail(label, nodes.get(label), airport_names)))
                continue
            seen.add(label)
            row = nodes.get(label)
            if not isinstance(row, dict):
                errors.append("%s 第%d位：节点标签%s不在当前登记表中" %
                              (exit_name, slot, clean(label)))
                continue
            key = (str(row.get("airport") or ""), str(row.get("key") or ""))
            if key not in live_keys:
                errors.append("%s 第%d位：%s：%s" %
                              (exit_name, slot, _member_detail(label, row, airport_names),
                               statuses.get(label, "当前订阅无此端点")))
                continue
            current += 1
            current_members.append(_member_detail(label, row, airport_names))
            ip = str(row.get("egress") or "").strip()
            if ip:
                by_ip.setdefault(ip, []).append("%s 第%d位：%s" %
                                                (exit_name, slot,
                                                 _member_detail(label, row, airport_names)))
            else:
                unmeasured.setdefault(label, []).append("%s 第%d位" % (exit_name, slot))
            answered = row.get("ok")
            median = row.get("median")
            if not row.get("measured_at") and answered is None and median is None:
                pending = True
            elif (isinstance(answered, int) and answered > 0
                  and isinstance(median, int) and median > 0):
                usable += 1
        if current and not usable:
            location = "%s：%s" % (exit_name, "、".join(current_members))
            reason = ("新配置尚未检测，生成候选将自动补测" if pending else
                      "最近实测没有可用成员，请重新检测")
            errors.append("%s：%s" % (location, reason))
    for ip, where in by_ip.items():
        if len(where) > 1:
            warnings.append("出口IP %s 被%d个槽位共用: %s" %
                            (clean(ip), len(where), "、".join(where)))
    if unmeasured:
        details = ["%s（%s）" %
                   (_member_detail(label, nodes.get(label), airport_names), "、".join(slots))
                   for label, slots in unmeasured.items()]
        warnings.append("这些成员当前没有可用的出口IP记录, 查不了是否重复: " + "、".join(details))
    errors = list(dict.fromkeys(errors))
    return {"ok": not errors, "errors": errors, "warnings": warnings,
            "exits": shaped}


def _node_view(registry, inventory):
    """Rows the manager page needs: identity, measurement, and current standing.

    stale means the label still exists but its endpoint definition is gone from
    the live subscription, which is exactly the silent case where a member stays
    in the config and answers no handshake.
    """
    live_keys, nodes = _source_sets(inventory)
    _replacements, statuses = _rotation_info(inventory)
    names = {}
    for source in inventory.get("sources") or []:
        if isinstance(source, dict):
            names[str(source.get("key"))] = clean(source.get("name"))
    out = {}
    for label, row in nodes.items():
        if not isinstance(row, dict):
            continue
        airport = str(row.get("airport") or "")
        present = (airport, str(row.get("key") or "")) in live_keys
        quality = row.get("quality") if isinstance(row.get("quality"), dict) else {}
        out[clean(label)] = {
            "label": clean(label),
            "airport": clean(airport),
            "key": clean(row.get("key")),
            "airport_name": names.get(airport, clean(airport)),
            "name": clean(row.get("name")),
            # Country, so a whole region can be tested and compared at once.
            # Airport says who sells it; region says where it leaves from, and
            # only the second one decides whether an exit suits an account.
            "region": _region(row.get("name")),
            # The escapes clean() leaves are unreadable in a fixed-width table
            # cell, and three of the airports decorate every node with flags.
            # Same treatment as board.py display_name(): drop the escapes and
            # keep the part a human actually reads.
            "display": _display(row.get("name")),
            "server": clean(row.get("server")),
            "median": row.get("median"),
            "worst": row.get("max"),
            "ok": row.get("ok"),
            "egress": clean(row.get("egress")),
            "egress_at": clean(row.get("egress_at")),
            "egress_error": clean(row.get("egress_error")),
            "egress_skipped_at": clean(row.get("egress_skipped_at")),
            "egress_source": clean(row.get("egress_source")),
            **_last_success(row),
            **{field: clean(row.get(field)) for field in CHECK_FIELDS},
            "measured_at": clean(row.get("measured_at")),
            # Lightweight display samples never replace the three-sample admission proof.
            "latency_ms": row.get("latency_ms"),
            "latency_at": clean(row.get("latency_at")),
            "latency_error": clean(row.get("latency_error")),
            "unified_delay": row.get("unified_delay") is True,
            "present": present,
            # A vanished endpoint is the stale one; absent labels are simply gone.
            "stale": not present,
            "status_text": statuses.get(label, ""),
            "quality_score": quality.get("score"),
            "quality_grade": clean(quality.get("grade")),
            "quality_status": clean(quality.get("status")),
        }
    return out


def _groups():
    if not SCRIPT.exists():
        return [{"group": "exit-%02d" % (i+1), "display": "出口%d" % (i+1),
                 "account": "account-%02d" % (i+1), "port": _first_port()+i,
                 "now": ""} for i in range(EXIT_COUNT)]
    # Live selection per exit group, so the manage page can highlight which
    # member the core is actually serving right now. A control-plane failure
    # must not blank the rest of the state, hence the empty map fallback.
    now = {}
    try:
        _status, data = _pipe_request("GET", "/proxies")
        proxies = data.get("proxies") if isinstance(data, dict) else {}
        for name, row in (proxies.items() if isinstance(proxies, dict) else []):
            if isinstance(row, dict) and row.get("now"):
                now[name] = clean(row.get("now"))
    except Exception:
        now = {}
    return [{"group": group, "display": "出口%d" % int(group.split("-")[1]),
             "account": clean(account), "port": port, "now": now.get(group, "")}
            for group, account, port, _members in parse_exits(SCRIPT.read_text(encoding="utf-8-sig"))]


def _desktop_live_rows(*, legacy=None):
    """Published rows and confirmed choices, independent of draft reconciliation."""
    if legacy is None:  # Desktop follows Apply; logon verifies both instances.
        legacy = not independent_runtime._home
    script, runtime, request = ((LEGACY_SCRIPT, LEGACY_RUNTIME, legacy_request) if legacy
                                else (SCRIPT, RUNTIME, core_request))
    try:
        rows = parse_exits(script.read_text(encoding="utf-8-sig"))
    except (OSError, ValueError):
        return [], {}
    try:
        if not rows:
            return rows, {}
        cfg = yaml.safe_load(runtime.read_bytes())
        listeners = cfg.get("listeners")
        if not isinstance(listeners, list):
            return rows, {}
        bindings = {}
        for listener in listeners:
            if isinstance(listener, dict) and type(port := listener.get("port")) is int:
                bindings[port] = None if port in bindings else listener.get("proxy")
        eligible = [row for row in rows if bindings.get(row[2]) == row[0]]
        if not eligible:
            return rows, {}
        owned = _desktop_listener_ports(cfg, legacy=legacy)
        active = [row for row in eligible if row[2] in owned]
        if not active:
            return rows, {}
        status, data = request("GET", "/proxies", timeout=2)
        proxies = data.get("proxies")
        if status != 200 or not isinstance(proxies, dict):
            return rows, {}
    except Exception:
        # An unavailable controller, malformed configuration or denied process
        # lookup must clear the marks, not prevent editing or try another core.
        return rows, {}

    selected = {}
    for group, _account, port, members in active:
        entry = proxies.get(group)
        if not isinstance(entry, dict) or entry.get("alive") is False:
            continue
        kind = str(entry.get("type") or "").replace("-", "").casefold()
        now = entry.get("now")
        if (kind == "urltest" and entry.get("all", entry.get("proxies")) == members
                and isinstance(now, str) and LABEL_RE.fullmatch(now) and now in members):
            selected[group, port] = now
    return rows, selected


def live_groups():
    """Poll published selections and trial state; never writes or probes."""
    rows, selected = _desktop_live_rows()
    result = _ok(groups=[{"group": group, "port": port, "now": selected.get((group, port), "")}
                         for group, _account, port, _members in rows])
    if independent_runtime._home:
        result["trial"] = _safe_trial_view()
    return result


def _draft_group(index, first_port):
    return {"group": "exit-%02d" % (index + 1), "display": "出口%d" % (index + 1),
            "account": "account-%02d" % (index + 1), "port": first_port + index, "now": ""}


def _desktop_groups(count, first_port):
    rows, selected = _desktop_live_rows()
    groups = {group: {"group": group, "display": "出口%d" % int(group.split("-")[1]),
                      "account": clean(account), "port": port, "now": selected.get((group, port), "")}
              for group, account, port, _members in rows}
    for i in range(count):
        if "exit-%02d" % (i + 1) not in groups:
            row = _draft_group(i, first_port)
            groups[row["group"]] = row
    return sorted(groups.values(), key=lambda row: int(row["group"].split("-")[1]))


@_locked
def state(*, desktop=False, reconcile=True):
    try:
        trial = _safe_trial_view()
        _builder, inventory, draft, draft_exits, live, revision = _snapshot(
            reconcile=reconcile and trial["phase"] not in _TRIAL_ACTIVE)
        if draft_exits is None:
            return _error("草稿结构无效，请刷新后检查草稿",
                          has_published=SCRIPT.is_file(), trial=trial)
        registry = inventory.get("registry") or {}
        draft_error = _draft_error(draft)
        # The web manager still targets its private workspace. Desktop selection
        # is an overlay: it doesn't change live, draft, inventory or revision.
        first_port = _first_port()
        if desktop:
            groups = _desktop_groups(len(draft_exits), first_port)
        else:
            groups = _groups()
            groups.extend(_draft_group(i, first_port) for i in range(len(groups), len(draft_exits)))
        result = _ok(sources=_clean_value(inventory.get("sources", [])),
                   source_errors=_clean_value(inventory.get("source_errors", [])),
                   new_sources=_clean_value(inventory.get("new_sources", [])),
                   gone_sources=_clean_value(inventory.get("gone_sources", [])),
                   new_nodes=[clean(x) for x in inventory.get("new", [])],
                   gone_nodes=[clean(x) for x in inventory.get("gone", [])],
                   revision=revision,
                   depth=DEPTH,
                   exit_count=len(draft_exits), exit_limit=_exit_limit(),
                   live=live if SCRIPT.exists() or _exit_limit() == EXIT_COUNT else [],
                   draft=draft_exits,
                   draft_saved=isinstance(draft, dict),
                   has_published=SCRIPT.is_file(), trial=trial,
                   draft_error=draft_error,
                   draft_updates=_notice_text(draft) if not draft_error else [],
                   groups=groups,
                   nodes=_node_view(registry, inventory),
                   validation=validate_draft(draft_exits, inventory))
        _check_revision(revision)
        if draft_error:
            result["validation"] = _error(draft_error)
        return result
    except _PoolBusy:
        raise
    except Exception as exc:
        return _error("读取池状态失败: " + type(exc).__name__)


def sync_inventory():
    try:
        builder = _builder()
        data = builder.sync_inventory(write=True)
        if not isinstance(data, dict):
            return _ok(inventory=data)
        safe = {key: value for key, value in data.items()
                if key not in ("airports", "registry")}
        return _ok(**_clean_value(safe))
    except Exception as exc:
        return _error("登记机场和节点失败: " + type(exc).__name__)


@_serialized
def save_draft(exits, expected_revision=None):
    """Store the draft. Saving succeeds even when the draft is not applyable.

    The two questions are separate: `ok` answers "was it written", `validation`
    answers "may it be applied". Collapsing them made a saved draft read as a
    failed save whenever any member still lacked a measured exit IP.
    """
    _check_revision(expected_revision)
    revision = draft_revision()
    shaped, errors = _shape_exits(exits)
    if errors or shaped is None:
        return {"ok": False, "errors": errors, "warnings": []}
    if len(shaped) != _saved_count():
        return _error("草稿组数已改变，请刷新；增加端口请使用新增出口")
    try:
        _builder_module, inventory = _inventory()
        document = _draft_document(_load_draft(), shaped, _live_exits())
        _check_revision(revision)
        _atomic_json(DRAFT, document)
    except _PoolBusy:
        raise
    except Exception as exc:
        return _error("保存草稿失败: " + type(exc).__name__)
    return _ok(saved=True, exits=shaped, validation=validate_draft(shaped, inventory),
               draft_updates=_notice_text(document), revision=draft_revision())


@_serialized
def reset_draft(expected_revision=None):
    """Discard the draft and fall back to the live table."""
    _check_revision(expected_revision)
    try:
        if DRAFT.exists():
            DRAFT.unlink()
    except Exception as exc:
        return _error("删除草稿失败: " + type(exc).__name__)
    live = _live_exits()
    return _ok(saved=False, exits=live, validation=validate_draft(live))


def _needs_admission(row):
    """True when this node has no proof it can carry traffic yet.

    Only two facts matter for admission: did it answer at all, and which IP does
    it leave from. The exit IP is the anti-correlation constraint, so a node
    without one has to be measured before it can join.
    """
    if not isinstance(row, dict):
        return True
    answered = row.get("ok")
    median = row.get("median")
    if not str(row.get("egress") or "").strip():
        return True
    return not (isinstance(answered, int) and answered > 0
                and isinstance(median, int) and median > 0)


@_serialized
def exit_add(expected_revision=None, *, desktop=False):
    """Reserve one more draft group. Never start, publish or rebind a runtime here."""
    if _exit_limit() == EXIT_COUNT:
        return _error("仅新版支持新增出口")
    if not expected_revision:
        return _error("请先刷新草稿版本")
    _check_revision(expected_revision)
    try:
        stored, live = _load_draft(), _live_exits()
        exits, errors = _shape_exits(stored.get("exits") if stored is not None else live)
        if errors or exits is None:
            return _error("现有草稿无效，请先处理草稿")
        if len(exits) >= _exit_limit():
            return _error("最多支持 %d 个出口" % _exit_limit())
        port = _first_port() + len(exits)
        endpoint, _ = independent_runtime.controller_endpoint()
        if port > 65535 or not endpoint or port == int(endpoint.rsplit(":", 1)[1]):
            return _error("新端口超出范围或与控制器冲突")
        _check_listener_ports([(None, None, port, [])])
        _check_revision(expected_revision)
        _atomic_json(DRAFT, _draft_document(stored, exits + [[]], live))
        return state(desktop=desktop)
    except (_PoolFailure, OSError, ValueError, RuntimeError) as exc:
        return _error("无法新增出口：" + _shown(exc))

@_serialized
def edit_draft(exits, labels, target, position=None, expected_nodes=None,
               progress=None, expected_revision=None, source=None, *, desktop=False):
    """Put `labels` into exit `target`, measuring whatever is missing first.

    This is the one path every add, drag and swap uses, so the answer to "may
    this node join" is decided in one place. Anything without a measured exit IP
    is probed here rather than sent back as a chore; a refusal leaves the stored
    draft exactly as it was, so a rejected drop can never half-apply.

    As with save_draft, incomplete exits remain editable. Whole-pool validation
    is returned in state() for display and only blocks generation or application.
    """
    _check_revision(expected_revision)
    revision = draft_revision()
    if type(target) is not int or not isinstance(exits, list) or not 0 <= target < len(exits):
        return _error("目标出口无效")
    if not isinstance(labels, list) or not labels:
        return _error("至少选择1个节点")
    if len(labels) > DEPTH:
        return _error("一次最多加入%d个节点" % DEPTH)
    if not all(isinstance(x, str) and LABEL_RE.fullmatch(x) for x in labels):
        return _error("节点标签格式无效")
    if len(set(labels)) != len(labels):
        return _error("节点标签不能重复")
    base, shape_errors = _shape_exits(exits)
    if shape_errors or base is None:
        return {"ok": False, "errors": shape_errors, "warnings": []}
    stored = _load_draft()
    stored_exits = stored.get("exits") if isinstance(stored, dict) else None
    if stored_exits is None:
        stored_exits = _live_exits()
    stored_shaped, _stored_errors = _shape_exits(stored_exits)
    if stored_shaped is not None and stored_shaped != base:
        return _error("池子已被其他窗口改过, 请先刷新状态再加入")
    try:
        _builder_module, inventory = _inventory()
    except Exception as exc:
        return _error("无法读取动态机场清单: " + type(exc).__name__)
    nodes = (inventory.get("registry") or {}).get("nodes") or {}
    try:
        _resolve_test_nodes(inventory, labels, expected_nodes)
    except _TestFailure as exc:
        return _error(str(exc))
    pending = [label for label in labels if _needs_admission(nodes.get(label))]
    warnings = []
    if pending:
        probe = test_nodes(pending, quality=True, progress=progress,
                           expected_nodes=expected_nodes)
        if not probe.get("ok"):
            probe.setdefault("errors", []).append("补测未完成, 池子未改动")
            return probe
        warnings.extend(probe.get("warnings") or [])
        try:
            _builder_module, inventory = _inventory()
        except Exception as exc:
            return _error("补测后重新读取登记表失败: " + type(exc).__name__)
        nodes = (inventory.get("registry") or {}).get("nodes") or {}
        try:
            _resolve_test_nodes(inventory, labels, expected_nodes)
        except _TestFailure as exc:
            return _error(str(exc))
    unusable = [label for label in labels if _needs_admission(nodes.get(label))]
    if unusable:
        return _error("这些节点补测后仍不可用, 池子未改动: " + ", ".join(
            clean(x) for x in unusable), warnings=warnings)
    if source is not None and (type(source) is not int or not 0 <= source < len(base)):
        return _error("来源出口无效")
    proposed = [list(row) for row in base]
    row = proposed[target]
    # One cursor walks the target row: a node is inserted while the row has
    # room and replaces the slot under the cursor once it is full. The cursor
    # only moves forward, so a multi-node drop can never land on a slot it
    # filled itself; past the last slot the whole drop is refused unchanged.
    if isinstance(position, int) and position >= 0:
        cursor = min(position, len(row))
    else:
        cursor = len(row) if len(row) < DEPTH else DEPTH - 1
    messages = []
    for label in labels:
        origin = source if source is not None and label in proposed[source] else -1
        if source is not None and origin < 0:
            return _error("来源出口不再含该节点, 请刷新")
        if label in row:
            messages.append("%s 已在出口%d" % (clean(label), target + 1))
            continue
        if len(row) < DEPTH:
            if origin >= 0:
                proposed[origin].remove(label)
            row.insert(cursor, label)
            messages.append("出口%d 第%d位 加入 %s" %
                            (target + 1, cursor + 1, clean(label)))
        elif cursor < DEPTH:
            displaced = row[cursor]
            row[cursor] = label
            if origin >= 0:
                # Swap only the explicitly dragged source, never an arbitrary pool.
                if displaced in proposed[origin]:
                    return _error("互换会在来源出口产生重复节点")
                proposed[origin][proposed[origin].index(label)] = displaced
                messages.append("出口%d 第%d位 %s 与 %s 互换" %
                                (target + 1, cursor + 1, clean(displaced), clean(label)))
            else:
                messages.append("出口%d 第%d位 %s 换成 %s" %
                                (target + 1, cursor + 1, clean(displaced), clean(label)))
        else:
            return _error("出口%d已满, 这次拖入的节点放不下; 拖到要替换的那一行上, 池子未改动"
                          % (target + 1))
        cursor += 1
    _check_revision(revision)
    try:
        _atomic_json(DRAFT, _draft_document(stored, proposed, _live_exits()))
    except Exception as exc:
        return _error("保存草稿失败: " + type(exc).__name__)
    fresh = state(desktop=desktop)
    if not fresh.get("ok"):
        return fresh
    fresh["messages"] = messages
    fresh["warnings"] = warnings + (fresh.get("warnings") or [])
    return fresh


def _candidate_rows(exits, registry):
    rows = []
    for labels in exits:
        group = []
        for label in labels:
            row = (registry.get("nodes") or {}).get(label) or {}
            median = int(row.get("median") or 0)
            maximum = int(row.get("max") or median or 0)
            group.append((median, maximum, label))
        rows.append(group)
    return rows


@_serialized
def refresh_pool(progress=None, force=False, *, desktop=False):
    """Refresh pool member measurements; force rechecks every current member."""
    try:
        _builder_module, inventory, draft, exits, _live, revision = _snapshot()
    except _PoolBusy:
        raise
    except Exception as exc:
        return _error("无法读取动态机场清单: " + type(exc).__name__)
    if _draft_error(draft):
        return _error(_draft_error(draft))
    shaped, _errors = _shape_exits(exits)
    if shaped is None:
        return _error("草稿格式无效")
    nodes = (inventory.get("registry") or {}).get("nodes") or {}
    pending = sorted({label for row in shaped for label in row
                      if label in nodes and (force or _needs_admission(nodes.get(label)))})
    if not pending:
        fresh = state(desktop=desktop)
        if fresh.get("ok"):
            fresh["messages"] = ["池内成员都有实测, 无需补测"]
        return fresh
    probe = test_nodes(pending, quality=True, progress=progress)
    if not probe.get("ok"):
        probe.setdefault("errors", []).append("补测未完成, 池子未改动")
        return probe
    _check_revision(revision)
    fresh = state(desktop=desktop)
    if fresh.get("ok"):
        fresh["messages"] = ["已补测: " + ", ".join(clean(x) for x in pending)]
        fresh["warnings"] = (probe.get("warnings") or []) + (fresh.get("warnings") or [])
    return fresh


@_serialized
def emit_candidate(progress=None, expected_revision=None):
    """Validate a generated candidate and return metadata, never a file path."""
    return _emit_candidate(progress, expected_revision)


def _emit_candidate(progress=None, expected_revision=None, apply=False, apply_target=None, trial_seconds=None):
    _check_revision(expected_revision)
    revision = draft_revision()
    target = None
    try:
        builder, inventory, draft, exits, _live, revision = _snapshot()
        if _draft_error(draft):
            return _error(_draft_error(draft))
        if exits is None:
            return _error("草稿结构无效，未生成候选")
        # New endpoint identities keep their own proof; generating never applies.
        nodes = (inventory.get("registry") or {}).get("nodes") or {}
        shaped, _shape_errors = _shape_exits(exits)
        pending = []
        if shaped is not None:
            for row in shaped:
                for label in row:
                    if label in nodes and _needs_admission(nodes.get(label)):
                        pending.append(label)
        prepared = []
        if pending:
            probe = test_nodes(sorted(set(pending)), quality=True,
                               progress=progress)
            if not probe.get("ok"):
                probe.setdefault("errors", []).append("补测未完成, 未生成候选")
                return probe
            prepared = sorted(set(pending))
            builder, inventory = _inventory()
            # Same admission rule as edit_draft: a member without a measured exit
            # IP cannot be checked against the other exits, so it must not ship.
            nodes = (inventory.get("registry") or {}).get("nodes") or {}
            blind = [label for label in prepared
                     if not str((nodes.get(label) or {}).get("egress") or "").strip()]
            if blind:
                return _error("这些成员补测后仍没有出口IP, 未生成候选: " + ", ".join(
                    clean(x) for x in blind))
        check = validate_draft(exits, inventory)
        if not check.get("ok"):
            if prepared:
                check.setdefault("messages", []).append(
                    "已自动补测: " + ", ".join(clean(x) for x in prepared))
            return check
        POOL_DIR.mkdir(parents=True, exist_ok=True)
        _check_revision(revision)
        fd, name = tempfile.mkstemp(prefix="Script.", suffix=".js", dir=str(POOL_DIR))
        os.close(fd)
        target = Path(name)
        try:
            text = builder.emit(inventory["registry"]["nodes"], inventory["airports"],
                                _candidate_rows(exits, inventory["registry"]), str(target),
                                sources=inventory.get("sources"), first_port=_first_port(), expected_count=len(exits))
            # The builder owns the script logic. This assertion prevents an old
            # fallback candidate from reaching apply when the builder is stale.
            required = ("type: 'url-test'", "var HEALTH_INTERVAL = 60",
                        "lazy: false", "tolerance: 150", "gstatic.com/generate_204")
            missing = [token for token in required if token not in text]
            if missing:
                raise _PoolFailure("候选脚本不是约定的url-test策略")
            _check_revision(revision)
            if apply:
                apply_fn = apply_target or (apply_script if independent_runtime._home else apply_legacy_script)
                kwargs = {"progress": progress, "expected_revision": revision,
                          "expected_candidate": _file_hash(target)}
                if independent_runtime._home and trial_seconds is not None:
                    kwargs["trial_seconds"] = trial_seconds
                return apply_fn(target, **kwargs)
            return _ok(bytes=target.stat().st_size, validation=check,
                       sha256=_file_hash(target))
        finally:
            # Candidates contain credentials; success and failure both remove them.
            target.unlink(missing_ok=True)
    except _PoolBusy:
        raise
    except Exception as exc:
        return _error("生成候选脚本失败: " + _shown(exc))


def _parse_candidate(path):
    text = Path(path).read_text(encoding="utf-8-sig")
    try:
        return text, parse_pool(text), parse_exits(text)
    except json.JSONDecodeError:
        raise _PoolFailure("候选POOL节点定义不是有效JSON") from None
    except ValueError as exc:
        # pool_format's own errors contain fixed descriptions, not node values.
        raise _PoolFailure(str(exc)) from None


def _validate_candidate_exits(rows):
    try:
        count = len(rows)
        if not EXIT_COUNT <= count <= _exit_limit() or count != _saved_count():
            raise ValueError("候选出口数量与草稿不符")
        validate_exits(rows, DEPTH, count)
        if _first_port() + count - 1 > 65535:
            raise ValueError("出口端口超出可用范围")
        for index, (group, account, port, members) in enumerate(rows):
            if (account != "account-%02d" % (index + 1) or port != _first_port() + index
                    or any(not LABEL_RE.fullmatch(name) for name in members)):
                raise ValueError("候选监听器不符合已配置的本地端口")
    except ValueError as exc:
        raise _PoolFailure(str(exc)) from None


def _runtime_scratch(candidate):
    base = yaml.load(RUNTIME.read_text(encoding="utf-8"), Loader=ConfigLoader)
    endpoint = base.get("external-controller")
    if not independent_runtime.is_loopback_endpoint(endpoint) or not base.get("secret"):
        raise _PoolFailure("独立控制端配置无效")
    cfg = {"external-controller": endpoint, "secret": base["secret"],
           "mode": "rule", "rules": ["MATCH,REJECT"], "allow-lan": False,
           "bind-address": "127.0.0.1", "ipv6": False}
    # Hostname resolution is copied once into the private runtime during explicit
    # import. Never consult Verge or inherit its DNS listener/geosite policy here.
    dns = base.get("dns")
    if isinstance(dns, dict) and dns.get("enable"):
        cfg["dns"] = dict(dns)
    # A subscription hostname can resolve to several addresses; one black-holed
    # address must not consume an application's entire connect timeout.
    cfg["tcp-concurrent"] = True
    _text, pool, rows = _parse_candidate(candidate)
    _validate_candidate_exits(rows)
    names = {node["name"] for node in pool}
    cfg["proxies"] = pool
    groups, listeners = {}, {}
    for group, account, port, members in rows:
        if not all(member in names for member in members):
            raise _PoolFailure("候选组 %s 含未加载节点" % group)
        groups[group] = {"name": group, "type": "url-test", "proxies": members,
                         "url": DELAY_URL, "interval": 60, "lazy": False,
                         "tolerance": 150}
        listeners[account] = {"name": account, "type": "http",
                              "listen": "127.0.0.1", "port": port,
                              "proxy": group}
    cfg["proxy-groups"] = list(groups.values())
    cfg["listeners"] = list(listeners.values())
    fd, path = tempfile.mkstemp(prefix="runtime-candidate-", suffix=".yaml",
                                 dir=str(POOL_DIR), text=True)
    os.close(fd)
    try:
        with open(path, "w", encoding="utf-8", newline="\n") as fh:
            yaml.safe_dump(cfg, fh, allow_unicode=True, sort_keys=False,
                           default_flow_style=False, width=10 ** 6)
    except Exception:
        try:
            os.unlink(path)
        except OSError:
            pass
        raise
    return Path(path)

def core_request(method, path, body=None, timeout=8):
    return independent_runtime.request_json(method, path, body, timeout)


def legacy_request(method, path, body=None, timeout=8):
    # These three read-only views are the observer's route/owner evidence.
    if method == "GET" and path in ("/configs", "/proxies", "/connections") and body is None:
        pass
    elif (method == "PUT" and path == "/configs?force=true" and
          body == {"path": str(LEGACY_RUNTIME)}):
        pass
    else:
        raise ValueError("旧核心只允许出口回读和已确认配置重载")
    return legacy_control.request_json(method, path, body, timeout, LEGACY_RUNTIME)


def _pipe_request(method, path, body=None, timeout=8):
    return core_request(method, path, body, timeout)


def _first_port():
    settings = VERGE / "settings.json"
    port = (json.loads(settings.read_bytes())["first_port"] if settings.exists()
            else independent_runtime.DEFAULT_FIRST_PORT)
    if type(port) is not int or not 1 <= port <= 65536 - EXIT_COUNT:
        raise _PoolFailure("起始端口无效")
    return port


def _check_listener_ports(rows, *, active=False):
    owned = independent_runtime.listening_ports()
    for _, _, port, _ in rows:
        if port in owned:
            continue
        if active:
            raise _PoolFailure("独立核心未持有出口端口 %d，不能确认应用成功" % port)
        with socket.socket() as probe:
            if os.name == "nt":
                probe.setsockopt(socket.SOL_SOCKET, socket.SO_EXCLUSIVEADDRUSE, 1)
            try:
                probe.bind(("127.0.0.1", port))
            except OSError:
                raise _PoolFailure("本机端口 %d 已占用或不可绑定，未接管；请保留旧核心并选择空闲端口" % port) from None


@_serialized
def initialize_backend(first_port=None, import_verge=False):
    """Explicit local-only setup. Never advertise old listeners as ours."""
    if first_port is None:
        first_port = independent_runtime.DEFAULT_FIRST_PORT
    if type(first_port) is not int or not 1 <= first_port <= 65536 - EXIT_COUNT or type(import_verge) is not bool:
        return _error("起始端口或迁移选项无效")
    try:
        independent_runtime.ensure_core()
        independent_runtime.ensure_runtime()
        endpoint, _ = independent_runtime.controller_endpoint()
        if int(endpoint.rsplit(":", 1)[1]) in range(first_port, first_port + EXIT_COUNT):
            return _error("出口端口与控制端口冲突")
        result = {}
        legacy_dns_seeded = False
        if import_verge:
            result = independent_runtime.bootstrap_from_verge(LEGACY_VERGE)
            if not result.get("skipped") and not result.get("imported"):
                return _error("没有可迁移的订阅缓存", warnings=result.get("errors", []))
            builder = _builder()
            with builder.registry_lock():
                old_registry = ROOT / "any" / "pool-registry.json"
                saved = json.loads(old_registry.read_bytes()) if old_registry.is_file() else {}
                if saved and not independent_runtime.REGISTRY.exists():
                    _atomic_json(independent_runtime.REGISTRY, saved)
                own_nodes = builder.load_registry()["nodes"]
            if not DRAFT.exists() and not SCRIPT.exists():
                old_draft = ROOT / "exitboard" / "pool-draft.json"
                old_script = LEGACY_VERGE / "profiles" / "Script.js"
                if old_draft.exists():
                    draft = json.loads(old_draft.read_bytes())
                elif old_script.exists():
                    draft = {"exits": [r[3] for r in parse_exits(old_script.read_text(encoding="utf-8-sig"))]}
                else:
                    draft = {"exits": [[] for _ in range(EXIT_COUNT)]}
                if _shape_exits(draft.get("exits"))[1]:
                    return _error("旧草稿格式无效；未迁移草稿")
                legacy_nodes = saved.get("nodes", {})
                labels = {label for group in draft["exits"] for label in group}
                if all(legacy_nodes.get(label, {}).get("key") and
                       all(legacy_nodes[label].get(k) == own_nodes.get(label, {}).get(k)
                           for k in ("airport", "key")) for label in labels):
                    _atomic_json(DRAFT, draft)
                else:
                    result.setdefault("errors", []).append("旧标签与独立登记表不一致，仅导入订阅，不猜测草稿绑定")
            # Preserve only the DNS resolvers needed for proxy-server hostname
            # resolution. No local stub listener, rules, hosts map, TUN or OS routing.
            runtime = yaml.load(RUNTIME.read_bytes(), Loader=ConfigLoader) or {}
            source_dns = (yaml.load(LEGACY_RUNTIME.read_bytes(), Loader=ConfigLoader) or {}).get("dns") or {}
            if not (runtime.get("dns") or {}).get("enable") and source_dns.get("enable"):
                private_dns = {key: source_dns[key] for key in
                               ("default-nameserver", "proxy-server-nameserver", "nameserver",
                                "fallback", "prefer-h3") if key in source_dns}
                private_dns.update({"enable": True, "listen": None, "ipv6": False,
                                    "enhanced-mode": "redir-host", "use-hosts": True,
                                    "use-system-hosts": False})
                runtime["dns"] = private_dns
                _atomic_text(RUNTIME, yaml.safe_dump(runtime, allow_unicode=True, sort_keys=False))
                legacy_dns_seeded = True
        elif not independent_runtime.PROFILES_INDEX.exists():
            _atomic_json(independent_runtime.PROFILES_INDEX, {"items": [], "sources": []})
        _atomic_json(VERGE / "settings.json", {"first_port": first_port})
        return _ok(first_port=first_port, migration=result,
                   private_dns_seeded=legacy_dns_seeded)
    except (OSError, ValueError, RuntimeError) as exc:
        return _error("初始化独立后台失败: " + _shown(exc))


@_serialized
def ensure_backend():
    if not RUNTIME.exists():
        return _error("请先初始化独立后台")
    rows = parse_exits(SCRIPT.read_text(encoding="utf-8-sig")) if SCRIPT.exists() else []
    started = False
    try:
        _check_listener_ports(rows)
        result = independent_runtime.ensure_started()
        started = result.get("started")
        _check_listener_ports(rows, active=True)
        return result
    except (OSError, RuntimeError, ValueError) as exc:
        if started:
            independent_runtime.stop()
        return _error("启动独立后台失败: " + _shown(exc))


@_serialized
def stop_backend():
    return independent_runtime.stop()


def list_subscriptions():
    return _ok(sources=independent_runtime.list_sources())


@_serialized
def add_subscription(name, url):
    try:
        row = independent_runtime.add_subscription(name, url)
        return _ok(source=row, sources=independent_runtime.list_sources())
    except independent_runtime._SubscriptionError as exc:
        return _error(str(exc))
    except Exception as exc:
        return _error("添加订阅失败: " + _shown(exc))


@_serialized
def refresh_subscription(source_id):
    try:
        row = independent_runtime.refresh_subscription(source_id)
        return _ok(source=row, sources=independent_runtime.list_sources())
    except independent_runtime._SubscriptionError as exc:
        return _error(str(exc))
    except Exception as exc:
        return _error("刷新订阅失败: " + _shown(exc))


@_serialized
def rename_subscription(source_id, name):
    if not independent_runtime._home:
        return _error("仅新版支持重命名订阅")
    try:
        row, uid = independent_runtime.rename_subscription(source_id, name)
    except independent_runtime._SubscriptionError as exc:
        return _error(str(exc))
    except Exception as exc:
        return _error("无法保存订阅名称：" + _shown(exc))
    # The overview also reads persisted names. Update only an existing
    # registration, without allocating labels or overwriting probe results.
    warning = ""
    if independent_runtime.REGISTRY.exists():
        try:
            builder = _builder()
            with builder.registry_lock():
                registry = builder.load_registry()
                source = registry["sources"].get(uid)
                if source is not None:
                    source["name"] = registry["airports"][source["key"]] = row["name"]
                    builder._write_registry(registry)
        except (OSError, ValueError, RuntimeError):
            warning = "概览名称未同步，请在出口编排中点击「同步登记」。"
    return _ok(source=row, sources=independent_runtime.list_sources(), warning=warning)


def _check_subscription_unused(uid):
    # No state()/reconciliation: a refused delete must never rewrite the draft.
    draft, live = _load_draft(), _live_exits()
    if _draft_error(draft) or _shape_exits(live)[1]:
        raise _PoolFailure("无法核对草稿或已发布出口，请先检查出口编排。")
    saved = draft["exits"] if draft is not None else []
    if not any(saved) and not any(live):
        return
    _, inventory = _inventory()
    registry = inventory["registry"]
    owners = {s["key"]: s["uid"] for s in inventory["sources"]}
    def used_by(scope, exits):
        used = []
        for index, labels in enumerate(exits, 1):
            for label in labels:
                airport = registry["nodes"].get(label, {}).get("airport")
                if airport not in owners:
                    raise _PoolFailure("无法确认%s出口%d的节点来源，请先检查出口编排。" % (scope, index))
                if owners[airport] == uid:
                    used.append(str(index))
                    break
        return scope + "出口" + "、".join(used) if used else ""

    drafted, published = used_by("草稿", saved), used_by("已发布", live)
    if drafted or published:
        blocked = "、".join(filter(None, (drafted, published)))
        action = "请先替换或移除相关节点，再重新发布。" if published else "请先在草稿中替换或移除相关节点。"
        raise _PoolFailure(blocked + "仍在使用此订阅。" + action)


@_serialized
def delete_subscription(source_id, confirm: object = False):
    if not independent_runtime._home:
        return _error("仅新版支持删除订阅")
    if confirm is not True:
        return _error("请先确认删除订阅")
    try:
        warning = independent_runtime.delete_subscription(source_id, check_unused=_check_subscription_unused)
        return _ok(sources=independent_runtime.list_sources(), warning=warning)
    except (independent_runtime._SubscriptionError, _PoolFailure) as exc:
        return _error(str(exc))
    except Exception as exc:
        return _error("无法核对出口引用或保存订阅目录：" + _shown(exc))


def _readback(expected_rows=None):
    _status, data = _pipe_request("GET", "/proxies")
    proxies = data.get("proxies") if isinstance(data, dict) else {}
    out = []
    expected = {row[0]: row[3] for row in expected_rows} if expected_rows is not None else None
    for index in range(1, (len(expected) if expected is not None else len(_live_exits())) + 1):
        name = "exit-%02d" % index
        shown = "出口%d" % index
        row = proxies.get(name) if isinstance(proxies, dict) else None
        if not isinstance(row, dict):
            raise _PoolFailure("回读缺少%s" % shown)
        members = row.get("all") or row.get("proxies") or []
        if not 1 <= len(members) <= DEPTH or row.get("type") != "URLTest":
            raise _PoolFailure("回读%s策略或槽位不符" % shown)
        if expected is not None and list(members) != expected.get(name):
            raise _PoolFailure("回读%s成员与候选不符" % shown)
        out.append({"name": name, "display": shown, "type": row.get("type"),
                    "now": clean(row.get("now")), "all": [clean(x) for x in members]})
    return out


def _replace_across_volumes(source, target, expected=None):
    target = Path(target)
    target.parent.mkdir(parents=True, exist_ok=True)
    fd, name = tempfile.mkstemp(prefix="." + target.name + ".", suffix=".staged", dir=str(target.parent))
    os.close(fd)
    staged = Path(name)
    try:
        shutil.copy2(source, staged)
        if expected is not None:
            _require_hash(target, expected)
        os.replace(staged, target)
    finally:
        staged.unlink(missing_ok=True)


def _reload(path):
    try:
        started = independent_runtime.ensure_started()
    except independent_runtime._ControllerHTTPError as exc:
        raise _CoreReloadFailure("独立核心健康检查失败 (HTTP %d)，候选未送出" % exc.status,
                                 may_have_applied=False) from None
    except Exception as exc:
        raise _CoreReloadFailure("独立核心未就绪，候选未送出 (%s)" % type(exc).__name__,
                                 may_have_applied=False) from None
    if started.get("started"):
        return
    try:
        _pipe_request("PUT", "/configs?force=true", {"path": str(path)})
    except independent_runtime._ControllerHTTPError as exc:
        raise _CoreReloadFailure("独立核心拒绝配置重载 (HTTP %d)" % exc.status,
                                 may_have_applied=False) from None
    except Exception as exc:
        # A lost or malformed success response can happen after mihomo loaded
        # the file. The caller must treat this as an ambiguous live state.
        raise _CoreReloadFailure("独立核心重载结果未确认 (%s)" % type(exc).__name__,
                                 may_have_applied=True) from None


def _core_t_detail(tested, secrets):
    """Filtered tail of a failed core -t run, with every credential masked.

    The core echoes the config fragment it choked on; `secrets` holds every
    credential string in the candidate, so none of them can leave this module.
    """
    text = (tested.stdout or "") + "\n" + (tested.stderr or "")
    lines = [line for line in text.splitlines()
             if re.search(r"level=(?:error|fatal)|failed|error|invalid|parse|"
                          r"unmarshal|not found|panic", line, re.IGNORECASE)]
    tail = "\n".join((lines or text.splitlines())[-12:])
    return clean(_redact(tail, secrets))[:1200]


@_serialized
def apply_script(source, progress=None, expected_revision=None, expected_candidate=None, trial_seconds=None):
    """Validate and apply a private snapshot; rollback only our own replacements."""
    work = None
    runtime_scratch = None
    installed = {}
    backups = {}
    keep_backups = False
    secrets = []
    previous_rows = []
    reload_outcome = "not-requested"
    trial = watcher = None
    try:
        _check_revision(expected_revision)
        if trial_seconds is not None and not RUNTIME.is_file():
            raise _PoolFailure("旧运行配置缺失，无法保护试发布")
        independent_runtime.ensure_layout()
        independent_runtime.ensure_core()
        independent_runtime.ensure_runtime()
        revision = draft_revision()
        initial = {path: _file_hash(path) for path in (SCRIPT, RUNTIME)}
        if initial[SCRIPT] != "absent":
            try:
                previous_rows = parse_exits(SCRIPT.read_text(encoding="utf-8-sig"))
            except Exception:
                raise _PoolFailure("无法核对当前已发布配置，停止应用候选") from None
            _require_hash(SCRIPT, initial[SCRIPT])
        POOL_DIR.mkdir(parents=True, exist_ok=True)
        work = Path(tempfile.mkdtemp(prefix="apply-", dir=str(POOL_DIR)))
        candidate = work / "Script.js"
        blob = Path(source).read_bytes()
        if expected_candidate is not None and hashlib.sha256(blob).hexdigest() != expected_candidate:
            raise _PoolBusy("候选已改变, 请重新生成")
        candidate.write_bytes(blob)
        _text, pool, rows = _parse_candidate(candidate)
        _validate_candidate_exits(rows)
        # The private runtime is built directly from the candidate. It never
        # invokes Verge's validator or executes a Verge script/profile.
        secrets = _secret_values(pool) + _secret_values(
            yaml.load(RUNTIME.read_text(encoding="utf-8"), Loader=ConfigLoader) or {})
        runtime_scratch = _runtime_scratch(candidate)
        tested = subprocess.run([str(CORE), "-d", str(VERGE), "-f", str(runtime_scratch), "-t"],
                                cwd=str(POOL_DIR), capture_output=True, text=True, encoding="utf-8",
                                errors="replace", timeout=60,
                                creationflags=subprocess.CREATE_NO_WINDOW if os.name == "nt" else 0)
        if tested.returncode:
            detail = _core_t_detail(tested, secrets)
            return _error("运行时配置检查失败: 核心 -t 退出码 %d" % tested.returncode,
                          messages=[detail] if detail else [])
        _check_revision(revision)
        _check_listener_ports(rows)
        for path, expected in initial.items():
            _require_hash(path, expected)
            if expected != "absent":
                backup = work / (path.name + ".bak")
                shutil.copy2(path, backup)
                _require_hash(backup, expected)
                backups[path] = backup
        sources = {SCRIPT: candidate, RUNTIME: runtime_scratch}
        hashes = {path: _file_hash(source) for path, source in sources.items()}
        if trial_seconds is not None:
            if not previous_rows:
                raise _PoolFailure("没有可回退的旧出口，不能试发布")
            validate_exits(previous_rows, DEPTH, len(previous_rows))
            _check_trial_live(previous_rows)
            trial, watcher = _prepare_trial(trial_seconds, backups, initial, hashes)
        for target, source_path in sources.items():
            _replace_across_volumes(source_path, target, expected=initial[target])
            installed[target] = hashes[target]
        for path, expected in installed.items():
            _require_hash(path, expected)
        if trial is not None:
            # A clean, guarded restart does not depend on the old controller
            # accepting PUT /configs. Only the verified private PID can stop.
            if not watcher or watcher.poll() is not None or independent_runtime._recorded_pid() != trial["old_pid"]:
                raise _PoolFailure("保护进程退出或原核心已变化，未切换")
            independent_runtime.stop()
            independent_runtime.ensure_started()
            trial["new_pid"] = independent_runtime._recorded_pid()
            groups = _check_trial_live(rows)
        else:
            reload_outcome = "unknown"
            try:
                _reload(RUNTIME)
            except _CoreReloadFailure as exc:
                reload_outcome = "unknown" if exc.may_have_applied else "not-applied"
                raise
            groups = _readback(rows)
            _check_listener_ports(rows, active=True)
        for path, expected in installed.items():
            _require_hash(path, expected)
        result = _ok(groups=groups, path=str(SCRIPT), revision=draft_revision())
        if trial is not None:
            if not watcher or watcher.poll() is not None:
                raise _PoolFailure("保护进程已退出，拒绝保留试发布")
            trial.update(phase="pending", deadline=time.time() + trial["seconds"], message="待确认保留")
            _write_trial(trial)
            result["trial"] = _trial_view(trial)
        return result
    except Exception as exc:
        if trial is not None:
            rolled = _rollback_trial_locked(trial)
            result = _error("试发布失败：" + _shown(exc), trial=rolled["trial"])
            result["errors"].append(rolled["trial"]["message"])
            return result
        conflicts = []
        # An external edit is not ours to undo. Keep its file and our backup.
        for target, expected in installed.items():
            try:
                if target in backups:
                    _replace_across_volumes(backups[target], target, expected=expected)
                else:
                    _require_hash(target, expected)
                    target.unlink()
            except Exception:
                conflicts.append(target.name)
        if RUNTIME in installed and not conflicts and reload_outcome != "not-requested":
            if reload_outcome == "not-applied":
                try:
                    if previous_rows:
                        _readback(previous_rows)
                        _check_listener_ports(previous_rows, active=True)
                except Exception as rollback_exc:
                    conflicts.append("核心旧配置未能确认: " + _shown(rollback_exc))
            else:
                try:
                    _reload(RUNTIME)
                    if previous_rows:
                        _readback(previous_rows)
                        _check_listener_ports(previous_rows, active=True)
                except Exception as rollback_exc:
                    conflicts.append("核心回载未确认: " + _shown(rollback_exc))
        result = _error("应用候选失败: " + _shown(exc))
        if conflicts:
            keep_backups = True
            result["errors"].append("回滚未完成: " + ", ".join(conflicts))
            result["errors"].append("本次备份保留在: " + clean(str(work)))
        return result
    finally:
        if runtime_scratch:
            Path(runtime_scratch).unlink(missing_ok=True)
        if work and not keep_backups:
            for path in work.iterdir():
                path.unlink()
            work.rmdir()


def _loopback_listeners(process):
    import psutil

    return {(c.laddr.ip, c.laddr.port) for c in process.net_connections(kind="tcp")
            if c.status == psutil.CONN_LISTEN and c.laddr.ip in ("127.0.0.1", "::1")}


def _legacy_listener_owners(*, exact_runtime=False):
    import psutil

    core = str(LEGACY_CORE).replace("/", "\\").casefold()
    runtime = str(LEGACY_RUNTIME).replace("/", "\\").casefold()
    for process in psutil.process_iter(["exe", "cmdline"]):
        try:
            exe = str(process.info.get("exe") or "").replace("\\\\?\\", "").replace("/", "\\").casefold()
            if exe != core:
                continue
            args = [str(x).replace("/", "\\").casefold() for x in process.info.get("cmdline") or []]
            if exact_runtime:
                args = [arg.replace("\\\\?\\", "") for arg in args]
                matches = any(arg == runtime and i > 0 and args[i - 1] in ("-f", "--f")
                              or arg in ("-f=" + runtime, "--f=" + runtime)
                              for i, arg in enumerate(args))
            else:
                matches = runtime in " ".join(args)  # Preserve the apply preflight's existing check.
            if not matches:
                continue
            listeners = _loopback_listeners(process)
        except (psutil.AccessDenied, psutil.NoSuchProcess, psutil.ZombieProcess):
            continue
        yield process.pid, listeners


def _legacy_core_owns_rows(rows):
    expected = {port for _, _, port, _ in rows}
    return any(expected <= {port for _host, port in listeners}
               for _pid, listeners in _legacy_listener_owners())


def _pipe_server_pid(pipe):
    # Only open a local pipe, at identification level, and send nothing until
    # its server PID is known to be the Verge core that owns the exit ports.
    if os.name != "nt" or not re.fullmatch(r"\\\\\.\\pipe\\[A-Za-z0-9_.-]+", pipe, re.I):
        return None
    import ctypes
    from ctypes import wintypes as wt

    api = ctypes.WinDLL("kernel32", use_last_error=True)
    api.CreateFileW.argtypes = (wt.LPCWSTR, wt.DWORD, wt.DWORD, wt.LPVOID,
                                wt.DWORD, wt.DWORD, wt.HANDLE)
    api.CreateFileW.restype = wt.HANDLE
    api.GetNamedPipeServerProcessId.argtypes = (wt.HANDLE, ctypes.POINTER(wt.ULONG))
    api.CloseHandle.argtypes = (wt.HANDLE,)
    # GENERIC_READ | GENERIC_WRITE, OPEN_EXISTING, and identification-level SQOS.
    handle = api.CreateFileW(pipe, 0xC0000000, 0, None, 3, 0x110000, None)
    if handle in (None, wt.HANDLE(-1).value):
        return None
    try:
        pid = wt.ULONG()
        return pid.value if api.GetNamedPipeServerProcessId(handle, ctypes.byref(pid)) else None
    finally:
        api.CloseHandle(handle)


def _desktop_listener_ports(cfg, *, legacy):
    """Require the controller and each exit socket to belong to the same core."""
    endpoint = cfg.get("external-controller")
    if legacy:
        endpoint = str(endpoint or "").strip()  # Same precedence as legacy_request.
    control = None
    if endpoint or not legacy:
        if not independent_runtime.is_loopback_endpoint(endpoint):
            return set()
        host, port = endpoint.rsplit(":", 1)
        if host.lower() == "localhost" and not legacy:
            host = "127.0.0.1"  # The private transport pins localhost to IPv4.
        # Legacy HTTP doesn't pin localhost: require a numeric loopback address.
        control = (str(ipaddress.ip_address(host.strip("[]"))), int(port))
    if legacy:
        if control is None:
            pipe = str(cfg.get("external-controller-pipe") or legacy_control.PIPE_FALLBACK).strip()
            pid = _pipe_server_pid(pipe)
            if not pid:
                return set()
            owners = [listeners for owner, listeners in _legacy_listener_owners(exact_runtime=True)
                      if owner == pid]
        else:
            owners = [listeners for _owner, listeners in _legacy_listener_owners(exact_runtime=True)
                      if control in listeners]
        if len(owners) != 1:
            return set()
        listeners = owners[0]
    else:
        import psutil

        pid = independent_runtime._recorded_pid()
        if not pid or not independent_runtime._owned_process(pid):
            return set()
        listeners = _loopback_listeners(psutil.Process(pid))
        if control not in listeners:
            return set()
    return {port for host, port in listeners if host == "127.0.0.1" and (host, port) != control}


def _legacy_scratch(candidate, output):
    path = LEGACY_SCRIPTS / "apply-runtime.py"
    spec = importlib.util.spec_from_file_location("exitboard_legacy_apply_runtime", path)
    if spec is None or spec.loader is None:
        raise _PoolFailure("无法载入 Clash 运行配置构建器")
    module = importlib.util.module_from_spec(spec)
    script_dir = str(LEGACY_SCRIPTS)
    sys.path.insert(0, script_dir)
    try:
        spec.loader.exec_module(module)
    finally:
        sys.path.remove(script_dir)
    return module.render_runtime(str(LEGACY_RUNTIME), str(candidate), str(output))


def _validate_legacy_candidate(candidate, secrets_to_redact):
    validator = LEGACY_SCRIPTS / "validate.py"
    try:
        result = subprocess.run([sys.executable, str(validator), str(candidate)],
                                cwd=str(ROOT), capture_output=True, text=True,
                                encoding="utf-8", errors="replace", timeout=300,
                                creationflags=subprocess.CREATE_NO_WINDOW if os.name == "nt" else 0)
    except subprocess.TimeoutExpired:
        raise _PoolFailure("Clash 逐订阅配置校验超时") from None
    if result.returncode:
        detail = (result.stdout or "") + "\n" + (result.stderr or "")
        detail = clean(_redact(detail.strip(), secrets_to_redact))[:1600]
        raise _PoolFailure("Clash 逐订阅配置校验失败" + (":\n" + detail if detail else ""))


def _legacy_readback(rows):
    _status, data = legacy_request("GET", "/proxies")
    proxies = data.get("proxies") if isinstance(data, dict) else None
    out = []
    for index, (group, _account, _port, wanted) in enumerate(rows, 1):
        row = proxies.get(group) if isinstance(proxies, dict) else None
        shown = "出口%d" % index
        if not isinstance(row, dict):
            raise _PoolFailure("Clash 回读缺少%s" % shown)
        members = row.get("all") or row.get("proxies") or []
        kind = str(row.get("type") or "").replace("-", "").casefold()
        if kind != "urltest" or list(members) != list(wanted):
            raise _PoolFailure("Clash 回读%s策略或成员与候选不符" % shown)
        out.append({"name": group, "display": shown, "type": row.get("type"),
                    "now": clean(row.get("now")), "all": [clean(x) for x in members]})
    return out


def _reload_legacy():
    legacy_request("PUT", "/configs?force=true", {"path": str(LEGACY_RUNTIME)}, timeout=30)


@_serialized
def apply_legacy_script(source, progress=None, expected_revision=None, expected_candidate=None):
    """Validate, patch and reload only the user's existing Clash Verge pool."""
    work = None
    scratch = None
    installed = {}
    backups = {}
    keep_backups = False
    secrets_to_redact = []
    try:
        _check_revision(expected_revision)
        revision = draft_revision()
        initial = {path: _file_hash(path) for path in (LEGACY_SCRIPT, LEGACY_RUNTIME)}
        if "absent" in initial.values():
            raise _PoolFailure("Clash Verge 当前出口脚本或运行配置不存在")
        POOL_DIR.mkdir(parents=True, exist_ok=True)
        work = Path(tempfile.mkdtemp(prefix="apply-clash-", dir=str(POOL_DIR)))
        candidate = work / "Script.js"
        blob = Path(source).read_bytes()
        if expected_candidate is not None and hashlib.sha256(blob).hexdigest() != expected_candidate:
            raise _PoolBusy("候选已改变, 请重新生成")
        candidate.write_bytes(blob)
        _text, pool, rows = _parse_candidate(candidate)
        _validate_candidate_exits(rows)
        if {port for _, _, port, _ in rows} != set(range(_first_port(), _first_port() + EXIT_COUNT)):
            raise _PoolFailure("候选端口与旧出口端口段不符")
        if not _legacy_core_owns_rows(rows):
            raise _PoolFailure("Clash Verge 核心未持有全部旧出口端口；为避免抢占其他程序，未应用")
        base = yaml.load(LEGACY_RUNTIME.read_text(encoding="utf-8-sig"), Loader=ConfigLoader) or {}
        secrets_to_redact = _secret_values(pool) + _secret_values(base)
        _validate_legacy_candidate(candidate, secrets_to_redact)
        _check_revision(revision)
        scratch = work / "clash-verge.yaml"
        cfg, runtime_rows, report = _legacy_scratch(candidate, scratch)
        if runtime_rows != rows or len(report) != EXIT_COUNT:
            raise _PoolFailure("Clash 运行配置行与候选不一致")
        for key in ("mixed-port", "port", "socks-port", "redir-port", "tproxy-port",
                    "tun", "dns", "external-controller", "external-controller-pipe", "secret", "listeners"):
            if cfg.get(key) != base.get(key):
                raise _PoolFailure("Clash 原有网络入口或控制端设置发生变化: " + key)
        tested = subprocess.run([str(LEGACY_CORE), "-d", str(LEGACY_VERGE), "-f", str(scratch), "-t"],
                                cwd=str(work), capture_output=True, text=True, encoding="utf-8",
                                errors="replace", timeout=60,
                                creationflags=subprocess.CREATE_NO_WINDOW if os.name == "nt" else 0)
        if tested.returncode:
            detail = _core_t_detail(tested, secrets_to_redact)
            raise _PoolFailure("Clash 运行配置检查失败: 核心 -t 退出码 %d%s" %
                               (tested.returncode, "\n" + detail if detail else ""))
        _check_revision(revision)
        backups = {path: work / (path.name + ".bak") for path in initial}
        for path, expected in initial.items():
            _require_hash(path, expected)
            shutil.copy2(path, backups[path])
            _require_hash(backups[path], expected)
        for staged, target in ((candidate, LEGACY_SCRIPT), (scratch, LEGACY_RUNTIME)):
            digest = _file_hash(staged)
            _replace_across_volumes(staged, target, expected=initial[target])
            installed[target] = digest
        for target, expected in installed.items():
            _require_hash(target, expected)
        _reload_legacy()
        groups = _legacy_readback(rows)
        for target, expected in installed.items():
            _require_hash(target, expected)
        return _ok(groups=groups, path=str(LEGACY_SCRIPT), revision=draft_revision())
    except Exception as exc:
        conflicts = []
        for target, expected in installed.items():
            try:
                if target in backups:
                    _replace_across_volumes(backups[target], target, expected=expected)
                else:
                    _require_hash(target, expected)
                    target.unlink()
            except Exception:
                conflicts.append(target.name)
        if installed and not conflicts:
            try:
                _reload_legacy()
            except Exception:
                conflicts.append("Clash 回载")
        result = _error("应用到 Clash 失败: " + _shown(exc))
        if conflicts:
            keep_backups = True
            result["errors"].append("回滚未完成: " + ", ".join(conflicts))
            result["errors"].append("本次备份保留在: " + clean(str(work)))
        return result
    finally:
        if work and not keep_backups:
            for path in work.iterdir():
                path.unlink(missing_ok=True)
            work.rmdir()


@_serialized
def apply_candidate(confirm, progress=None, expected_revision=None, trial_seconds=None):
    if confirm is not True:
        target = "独立后台" if independent_runtime._home else "Clash"
        return _error("请先确认应用到" + target)
    _check_revision(expected_revision)
    if not independent_runtime._home:
        if trial_seconds is not None:
            return _error("旧版 Clash 不支持定时试发布")
        return _emit_candidate(progress=progress, expected_revision=expected_revision,
                               apply=True, apply_target=apply_legacy_script)
    if trial_seconds is not None and (type(trial_seconds) is not int or not 30 <= trial_seconds <= 1800):
        return _error("自动回滚时限须为 30–1800 秒", trial=_safe_trial_view())
    return _emit_candidate(progress=progress, expected_revision=expected_revision,
                           apply=True, apply_target=apply_script, trial_seconds=trial_seconds)


class _TestFailure(RuntimeError):
    """An actionable message assembled here, never from a proxy definition."""



def _test_error_detail(exc):
    if isinstance(exc, _TestFailure):
        return str(exc)
    if isinstance(exc, urllib.error.HTTPError):
        return "临时检测核心返回HTTP %d" % exc.code
    if isinstance(exc, urllib.error.URLError):
        return _test_error_detail(exc.reason)
    if isinstance(exc, TimeoutError):
        return "临时检测核心请求超时"
    if isinstance(exc, ConnectionRefusedError):
        return "无法连接临时检测核心"
    if isinstance(exc, ConnectionError):
        return "与临时检测核心的连接中断"
    if isinstance(exc, FileNotFoundError):
        return "所需本地文件不存在, 请检查核心程序和订阅文件"
    if isinstance(exc, PermissionError):
        return "本地文件或端口访问被拒绝"
    if isinstance(exc, yaml.YAMLError):
        return "检测配置或订阅文件不是有效YAML"
    if isinstance(exc, json.JSONDecodeError):
        return "节点登记表或检测核心返回了无效JSON"
    if isinstance(exc, OSError):
        return "本地系统操作失败 (code %s)" % (exc.winerror if hasattr(exc, "winerror")
                                               else exc.errno)
    if isinstance(exc, ValueError):
        return "节点目录格式无效, 请检查机场来源和标签登记"
    return "检测内部错误 (%s)" % type(exc).__name__


TEST_PORT_BASE = 28090
TEST_PORT_PAIRS = 100


def _free_pair(skip=()):
    """Find a free (mixed, controller) pair for one isolated test core.

    The probe sockets are closed before the core starts, so another window can
    pick the same pair in that gap. Starting the scan at a pid-derived offset
    keeps two concurrent tests on different pairs; _start_test_core also
    detects a pair lost anyway and retries once on a fresh pair.
    """
    offset = os.getpid() % TEST_PORT_PAIRS
    for step in range(TEST_PORT_PAIRS):
        port = TEST_PORT_BASE + 2 * ((offset + step) % TEST_PORT_PAIRS)
        if port in skip:
            continue
        sockets = []
        try:
            for item in (port, port + 1):
                sock = socket.socket()
                sockets.append(sock)
                sock.bind(("127.0.0.1", item))
            return port, sockets
        except OSError:
            for sock in sockets:
                sock.close()
    raise _TestFailure("没有可用的临时检测端口")


def _controller_opener(secret):
    """Direct (no system proxy) opener that authenticates to our own test core."""
    opener = urllib.request.build_opener(urllib.request.ProxyHandler({}))
    opener.addheaders = [("Authorization", "Bearer %s" % secret)]
    return opener


def _start_test_core():
    """Start one isolated core on a free port pair; retry once on a lost race.

    The free pair is probed with sockets that must be closed before the core can
    bind, so a concurrent test in another window may grab the same pair. Each
    run therefore gets a random controller secret: a core that is not ours
    answers 401 instead of accepting our proxies, and we move to another pair.
    """
    independent_runtime.ensure_core()
    POOL_DIR.mkdir(parents=True, exist_ok=True)
    tried = set()
    for attempt in range(2):
        mixed, sockets = _free_pair(tried)
        tried.add(mixed)
        secret = secrets.token_hex(16)
        bootstrap = {
            "mixed-port": mixed, "bind-address": "127.0.0.1", "allow-lan": False,
            "mode": "rule", "log-level": "silent",
            "tcp-concurrent": True,
            "external-controller": "127.0.0.1:%d" % (mixed + 1),
            "secret": secret,
            "rules": ["MATCH,REJECT"],
        }
        config = base64.b64encode(yaml.safe_dump(bootstrap).encode("utf-8")).decode("ascii")
        for sock in sockets:
            sock.close()
        # Only the short, credential-free bootstrap goes through Windows argv;
        # the per-run secret guards a loopback test core, not an account.
        process = subprocess.Popen([os.fspath(CORE), "-d", os.fspath(POOL_DIR),
                                    "-config", config], cwd=str(POOL_DIR),
                                   stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL,
                                   creationflags=subprocess.CREATE_NO_WINDOW if os.name == "nt" else 0)
        del config
        opener = _controller_opener(secret)
        lost = False
        deadline = time.monotonic() + 15
        try:
            while time.monotonic() < deadline:
                try:
                    with opener.open("http://127.0.0.1:%d/version" % (mixed + 1), timeout=1):
                        break
                except urllib.error.HTTPError as exc:
                    if exc.code == 401:
                        lost = True     # another window's core owns this pair
                        break
                    time.sleep(0.2)
                except Exception:
                    if process.poll() is not None:
                        lost = True     # most likely the pair was taken meanwhile
                        break
                    time.sleep(0.2)
            else:
                raise _TestFailure("临时检测核心启动超过15秒, 未能连接控制端口")
        except BaseException:
            _stop_process(process)
            raise
        if not lost:
            return process, mixed, bootstrap, opener
        _stop_process(process)
    raise _TestFailure("临时检测核心端口被占用或提前退出 (已换端口重试)")


def _stop_process(process):
    try:
        process.terminate()
        process.wait(timeout=5)
    except Exception:
        try:
            process.kill()
            process.wait(timeout=5)
        except Exception:
            pass


def _delay(opener, controller, label, *, fast=False):
    timeout_ms = FAST_DELAY_TIMEOUT_MS if fast else 5000
    query = urllib.parse.urlencode({"url": FAST_DELAY_URL if fast else DELAY_URL, "timeout": timeout_ms})
    target = ("http://127.0.0.1:%d/proxies/%s/delay?%s" %
              (controller, urllib.parse.quote(label, safe=""), query))
    try:
        with opener.open(target, timeout=timeout_ms / 1000 + 5 if fast else 9) as resp:
            value = json.loads(resp.read(4096).decode("utf-8", "replace"))
            delay = value.get("delay") if isinstance(value, dict) else None
            if isinstance(delay, (int, float)) and not isinstance(delay, bool) and delay > 0:
                return int(delay), ""
            return None, "延迟接口没有返回有效样本"
    except urllib.error.HTTPError as exc:
        if exc.code == 504:
            return None, "节点连接超时"
        return None, "节点连接测试失败 (HTTP %d)" % exc.code
    except OSError as exc:
        return None, _test_error_detail(exc)


def _query_egress(port):
    """Query each source once through this node's CONNECT proxy, never directly."""
    context = ssl.create_default_context()
    errors = []
    blocked = False
    for source, host in EGRESS_SOURCES:
        connection = http.client.HTTPSConnection("127.0.0.1", port,
                                                  timeout=EGRESS_TIMEOUT, context=context)
        try:
            connection.set_tunnel(host, 443)
            connection.request("GET", "/", headers={"User-Agent": "exitboard/1",
                                                     "Accept": "text/plain", "Connection": "close"})
            response = connection.getresponse()
            body = response.read(EGRESS_BODY_LIMIT + 1)
            lowered = body.lower()
            html = ("text/html" in response.getheader("Content-Type", "").lower() or
                    b"<html" in lowered or b"<!doctype html" in lowered)
            if response.status == 403 and html and b"ruleid" in lowered:
                reason = "HTTP 403（RuleID访问拦截，已停止本批检测）"
                blocked = True
            elif not 200 <= response.status < 300:
                reason = "HTTP %d" % response.status
            elif len(body) > EGRESS_BODY_LIMIT:
                reason = "响应过长"
            else:
                try:
                    text = body.decode("ascii").strip()
                    if "%" in text:
                        raise ValueError
                    address = ipaddress.ip_address(text)
                except ValueError:
                    reason = "响应不是有效IP地址"
                else:
                    if (not address.is_global or address.is_multicast or address.is_reserved or
                            (address.version == 6 and address.is_site_local)):
                        reason = "响应不是公网IP地址"
                    else:
                        return {"egress": str(address), "egress_source": source, "egress_error": ""}, False
        except TimeoutError:
            reason = "请求超时"
        except ssl.SSLCertVerificationError:
            reason = "TLS证书校验失败"
        except ssl.SSLError:
            reason = "TLS连接失败"
        except (OSError, http.client.HTTPException):
            reason = "连接或响应异常"
        finally:
            connection.close()
        errors.append(source + ": " + reason)
        if blocked:
            break
    return {"egress": "", "egress_source": "",
            "egress_error": "出口IP查询失败（" + "；".join(errors) + "）"}, blocked


def _proxy_get(port, url, agent="exitboard/1"):
    handler = urllib.request.ProxyHandler({"http": "http://127.0.0.1:%d" % port,
                                           "https": "http://127.0.0.1:%d" % port})
    opener = urllib.request.build_opener(handler)
    request = urllib.request.Request(url, headers={"User-Agent": agent})
    try:
        with opener.open(request, timeout=12) as resp:
            headers = {str(k).lower(): str(v) for k, v in resp.headers.items()}
            body = resp.read(8192).decode("utf-8", "replace")
            return int(resp.status), headers, body
    except urllib.error.HTTPError as exc:
        headers = {str(k).lower(): str(v) for k, v in exc.headers.items()}
        try:
            body = exc.read(8192).decode("utf-8", "replace")
        except Exception:
            body = ""
        return int(exc.code), headers, body
    except Exception:
        return 0, {}, ""

def _select_node(opener, controller, label):
    target = "http://127.0.0.1:%d/proxies/measure" % controller
    request = urllib.request.Request(target, method="PUT",
                                     data=json.dumps({"name": label}).encode("utf-8"),
                                     headers={"Content-Type": "application/json"})
    with opener.open(request, timeout=4) as response:
        response.read(256)


def _quality_one(port):
    """Score one exit the way Sub2API does: reachability, not authorization."""
    results = {}
    warn = fail = challenge = 0
    for name, url, allowed in QUALITY_TARGETS:
        status, headers, body = _proxy_get(port, url, QUALITY_UA)
        lowered = body.lower()
        marker = (headers.get("cf-mitigated", "").lower() == "challenge" or
                  "cf-chl-" in lowered or "challenge-platform" in lowered)
        if status in (403, 503) and marker:
            challenge += 1
            level = "challenge"
        elif status in allowed:
            level = "pass"
        elif status == 429:
            warn += 1
            level = "warn"
        else:
            fail += 1
            level = "fail"
        results[name] = {"status": status, "level": level}
    score = max(0, 100 - 10 * warn - 22 * fail - 30 * challenge)
    grade = ("A" if score >= 90 else "B" if score >= 75 else
             "C" if score >= 60 else "D" if score >= 40 else "F")
    return results, score, grade


def _probe_batch(opener, controller, selected, labels, rounds, workers, on_sample=None,
                 *, on_start=None, on_error=None):
    """Delay-probe every label `rounds` times, sharded by server address.

    `workers` is a measured choice, never a guess. Two facts decide it:

    1. Two probes against the SAME server must never overlap. On 2026-08-31
       twelve parallel probes into one airport reported five live Taiwan nodes
       as 0/3 dead while production traffic was leaving through one of them, so
       that entire batch of numbers was void (memory\\decisions.md #judgement).
       Sharding by server address preserves the serial behaviour per endpoint.
    2. Sharding alone is not enough, because every probe still crosses the one
       isolated core. Measured 2026-09-15: at 4+ shards the core itself inflates
       latency (Y09 616ms -> 1785ms, past the 1500ms admission line) and drops a
       sample (P42 3/3 -> 2/3). So the caller picks its own limit by purpose:
       aliveness tolerates the drift, an admission median does not.
    """
    host_of = {}
    for item in selected:
        name = item.get("name")
        if name in labels:
            host_of[name] = str(item.get("server") or name)
    shards = {}
    for label in labels:
        shards.setdefault(host_of.get(label, label), []).append(label)
    out = {label: {"samples": [], "errors": []} for label in labels}
    lock = threading.Lock()

    def run_shard(members):
        # One server's nodes, strictly one probe at a time.
        for index in range(rounds):
            for label in members:
                if on_start and index == 0:
                    with lock:
                        on_start(label)
                try:
                    delay, error = _delay(opener, controller, label)
                except Exception as exc:
                    if on_error:
                        with lock:
                            on_error(label, exc)
                    raise
                with lock:
                    out[label]["samples"].append(delay)
                    if error:
                        out[label]["errors"].append("第%d发: %s" % (index + 1, error))
                if index == rounds - 1 and on_sample:
                    with lock:
                        on_sample(label)
            if index < rounds - 1 and len(members) == 1:
                time.sleep(SAME_SERVER_WAIT)

    limit = max(1, min(workers, len(shards)))
    with concurrent.futures.ThreadPoolExecutor(max_workers=limit) as pool:
        for error in [f.exception() for f in
                      [pool.submit(run_shard, m) for m in shards.values()]]:
            if error is not None:
                raise error
    return out


def _resolve_test_nodes(inventory, labels, expected_nodes=None):
    """Resolve the same read-only directory as state and pin the selected identity."""
    if expected_nodes is not None and not isinstance(expected_nodes, dict):
        raise _TestFailure("expected_nodes必须为节点身份对象")
    nodes = inventory["registry"]["nodes"]
    selected = []
    for label in labels:
        row = nodes.get(label)
        if not isinstance(row, dict):
            raise _TestFailure("节点%s不在当前目录中, 请刷新列表" % clean(label))
        if expected_nodes is not None:
            expected = expected_nodes.get(label)
            if (not isinstance(expected, dict) or
                    not all(isinstance(expected.get(key), str) and expected[key]
                            for key in ("airport", "key"))):
                raise _TestFailure("节点%s缺少完整的目录身份, 请刷新列表" % clean(label))
            if any(expected[key] != row.get(key) for key in ("airport", "key")):
                raise _TestFailure("节点%s的端点已变化, 请刷新列表后重试" % clean(label))
        proxy = inventory["airports"].get(row["airport"], {}).get(row["key"])
        if not isinstance(proxy, dict):
            raise _TestFailure("节点%s已不在当前订阅中, 请刷新列表" % clean(label))
        item = dict(proxy)
        item["name"] = label
        selected.append(item)
    return selected


def _evidence_time(value):
    try:
        return datetime.datetime.fromisoformat(str(value or "")).timestamp()
    except (ValueError, OverflowError, OSError):
        return float("-inf")


def _last_success(row):
    """Read the display cache, including pre-cache rows. Never promote a failed attempt's timestamp."""
    current = row.get("egress")
    at = row.get("egress_at") if not row.get("egress_error") else None
    if current and (not row.get("last_success_ip") or
                    _evidence_time(at) > _evidence_time(row.get("last_success_at"))):
        return {"last_success_ip": clean(current), "last_success_at": clean(at),
                "last_success_source": clean(row.get("egress_source")) if not row.get("egress_error") else ""}
    return {field: clean(row.get(field)) for field in LAST_SUCCESS_FIELDS}


def _known_delay(row):
    """Same sample as the desktop's latency column. A recent miss is not its older success."""
    light = row.get("latency_at")
    formal = row.get("measured_at")
    at = _evidence_time(light)
    latest = light and (not formal or (at != float("-inf") and at >= _evidence_time(formal)))
    value = row.get("latency_ms" if latest else "median")
    return value if type(value) is int and value > 0 else float("inf")


def _test_identity(label, row):
    return {"label": clean(label), "airport": clean(row["airport"]), "key": clean(row["key"])}


def _measurement_snapshot(label, row):
    # Allowlist: a registry row also carries the private endpoint's name and server.
    snapshot: dict = _test_identity(label, row)
    snapshot.update({key: row.get(key) for key in ("latency_ms", "ok", "median", "max")})
    snapshot.update({key: clean(row.get(key)) for key in
                     ("latency_at", "latency_error", "measured_at") + EGRESS_FIELDS + CHECK_FIELDS})
    snapshot.update(_last_success(row))
    if row.get("unified_delay") is True:
        snapshot["unified_delay"] = True
    if isinstance(row.get("quality"), dict):
        snapshot["quality_grade"] = clean(row["quality"].get("grade"))
    return snapshot


def _save_test_result(builder, label, identity, measured, stamp_field="measured_at"):
    """Merge evidence clocks atomically and return (primary_saved, safe_snapshot).

    Display latency, admission (including its optional quality), the joint check
    and an actual IP attempt have independent start times. A slow result may win
    one group and lose another. Skips never replace an actual attempt; only one
    at least as recent as the skip clears it. Equal-time evidence never replaces
    its group, and no timestamps are inferred for legacy IP-only records.
    """
    with builder.registry_lock():
        registry = builder.load_registry()
        row = registry["nodes"].get(label)
        if (not isinstance(row, dict) or
                any(row.get(key) != identity[key] for key in ("airport", "key"))):
            raise _TestFailure("节点%s登记已变化, 本次结果未保存, 请刷新列表" % clean(label))
        primary_saved = _evidence_time(measured.get(stamp_field)) > _evidence_time(row.get(stamp_field))
        changed = primary_saved
        if primary_saved:
            fields = (("latency_ms", "latency_at", "latency_error") if stamp_field == "latency_at"
                      else ("ok", "median", "max", "measured_at", "quality"))
            row.update({key: measured[key] for key in fields if key in measured})
            if stamp_field == "latency_at":
                row["unified_delay"] = measured.get("unified_delay") is True
        attempted_at = _evidence_time(measured.get("egress_at"))
        # A late success can improve the display history after a newer failure,
        # but can never restore current admission proof or displace a newer success.
        if "egress_at" in measured:
            previous = _last_success(row)
            if measured.get("egress") and attempted_at > _evidence_time(previous["last_success_at"]):
                row.update(last_success_ip=measured["egress"], last_success_at=measured["egress_at"],
                           last_success_source=measured.get("egress_source", ""))
                changed = True
            elif not measured.get("egress") and row.get("egress") and attempted_at > _evidence_time(row.get("egress_at")):
                row.update(previous)  # Preserve a legacy success before clearing the actual-attempt fields.
        if attempted_at > _evidence_time(row.get("egress_at")):
            row.update({key: measured.get(key, "") for key in EGRESS_FIELDS if key != "egress_skipped_at"})
            if attempted_at >= _evidence_time(row.get("egress_skipped_at")):
                row["egress_skipped_at"] = ""
            changed = True
        skipped_at = _evidence_time(measured.get("egress_skipped_at"))
        if skipped_at > max(_evidence_time(row.get("egress_at")),
                            _evidence_time(row.get("egress_skipped_at"))):
            row["egress_skipped_at"] = measured["egress_skipped_at"]
            changed = True
        if _evidence_time(measured.get("check_at")) > _evidence_time(row.get("check_at")):
            row.update({key: measured[key] for key in CHECK_FIELDS})
            changed = True
        if changed:
            builder._write_registry(registry)
        return primary_saved, _measurement_snapshot(label, row)


def _measure_node_egress(opener, mixed, label, answered, measured):
    if not answered:
        measured["egress_skipped_at"] = datetime.datetime.now(datetime.timezone.utc).isoformat()
        measured.update(check_status="connection_failed",
                        check_error=measured.get("latency_error") or "连接测速无应答，未查询出口IP")
        return False
    _select_node(opener, mixed + 1, label)
    # Selection is a core operation, not an IP attempt. Stamp before the request
    # so a slow response cannot overwrite a later attempt from another process.
    attempted_at = datetime.datetime.now(datetime.timezone.utc).isoformat()
    observation, blocked = _query_egress(mixed)
    measured.update(observation, egress_at=attempted_at)
    if observation["egress"]:
        measured.update(check_status="ok", check_error="")
    else:
        measured.update(check_status="ip_failed", check_error=observation["egress_error"])
    return blocked


def test_nodes(labels, quality=False, progress=None, expected_nodes=None, *, latency_only=False,
               with_ip=False, event=None, fast=False, ip_only=False):
    """Measure nodes; opt-in events report starts and committed UI snapshots, never configs."""
    if fast and (not latency_only or with_ip or quality):
        return _error("快速测速只测延迟")
    if ip_only and (not latency_only or not with_ip or quality):
        return _error("补查 IP 需要本轮测速记录")
    if not isinstance(labels, list) or len(labels) > 200:
        return _error("一次最多检测200个节点")
    if not labels:
        return _error("至少选择1个节点")
    if not all(isinstance(label, str) and LABEL_RE.fullmatch(label) for label in labels):
        return _error("节点标签格式无效")
    if len(set(labels)) != len(labels):
        return _error("节点标签不能重复")
    process = None
    results = []
    warnings = []
    want_ip = with_ip or quality
    stage = "读取节点目录"
    try:
        builder = _builder()
        with builder.registry_lock():
            inventory = builder.sync_inventory(write=False)
            selected = _resolve_test_nodes(inventory, labels, expected_nodes)
            nodes = inventory["registry"]["nodes"]
            if ip_only:
                # The first pass pins both the endpoint and the exact sample to follow up.
                if not isinstance(expected_nodes, dict):
                    raise _TestFailure("补查 IP 需要本轮测速记录")
                for label in labels:
                    stamp = expected_nodes[label].get("latency_at")
                    if not stamp or stamp != nodes[label].get("latency_at") or nodes[label].get("unified_delay") is not True:
                        raise _TestFailure("节点%s延迟记录已变化，请重新刷新" % clean(label))
            if want_ip:
                labels = sorted(labels, key=lambda label: (_known_delay(nodes[label]), label))
            # Reserve the directory's short labels before another test can assign
            # them. This is metadata only: no draft, pool or running core changes.
            builder._write_registry(inventory["registry"])
        stage = "启动临时检测核心"
        process, mixed, bootstrap, opener = _start_test_core()
        stage = "载入临时检测配置"
        payload = dict(bootstrap)
        if fast:
            payload.update({"unified-delay": True, "ipv6": True})
        payload.update(proxies=selected,
                       **{"proxy-groups": [{"name": "measure", "type": "select",
                                            "proxies": labels}], "rules": ["MATCH,measure"]})
        request = urllib.request.Request(
            "http://127.0.0.1:%d/configs?force=true" % (mixed + 1), method="PUT",
            data=json.dumps({"payload": yaml.safe_dump(payload, allow_unicode=True,
                                                       sort_keys=False)}).encode("utf-8"),
            headers={"Content-Type": "application/json"})
        # The isolated core accepts YAML in memory; no proxy secret enters var
        # or argv, and even a 200-node batch stays below the Windows argv limit.
        with opener.open(request, timeout=15) as response:
            response.read(256)
        del request, payload

        event_lock = threading.Lock()

        def notify(phase, node):
            if event is not None:
                try:
                    with event_lock:
                        event({"phase": phase, "node": node})
                except Exception:
                    # The registry, not a desktop pipe, owns the result.
                    pass

        def running(label):
            if event is not None:
                notify("running", _test_identity(label, nodes[label]))

        def commit(label, measured, details=None):
            stamp = "latency_at" if latency_only else "measured_at"
            saved, snapshot = _save_test_result(builder, label, nodes[label], measured, stamp)
            if fast:
                results.append(snapshot)
            elif want_ip:
                result = snapshot.copy()
                if details:
                    result.update(details)
                # Only expose a quality detail built by this probe and actually accepted.
                if saved and "quality" in measured:
                    result["quality"] = measured["quality"]
                results.append(result)
            elif latency_only and saved:
                results.append({key: snapshot[key] for key in
                                ("label", "airport", "key", "latency_ms", "latency_at", "latency_error")})
            elif not latency_only:
                results.append({"label": clean(label), **details,
                                **{key: measured[key] for key in ("ok", "median", "max")}})
            notify("result", snapshot)
            if stamp in measured and not saved:
                warning = "已有更新延迟, 本次延迟未覆盖" if latency_only else "已有更新结果, 本次成绩未覆盖登记表"
                warnings.append("节点%s%s" % (clean(label), warning))

        total = len(labels)
        done = 0

        def report(label):
            if not progress:
                return
            try:
                with event_lock:
                    progress(done, total, clean(label))
            except Exception:
                pass

        if fast:
            # Verge Rev 2.5.10 services/delay.ts: stagger per-proxy requests,
            # not /group/delay. Only the collector commits results. This timing
            # must never feed the serial admission or quality checks below.
            stage = "并发测延迟"

            def fast_delay(label):
                if label != labels[0]:
                    time.sleep(secrets.randbelow(200) / 1000)
                started_at = datetime.datetime.now(datetime.timezone.utc).isoformat()
                running(label)
                try:
                    delay, error = _delay(opener, mixed + 1, label, fast=True)
                except (ValueError, http.client.HTTPException) as exc:
                    delay, error = None, _test_error_detail(exc)
                return label, {"latency_ms": delay, "latency_at": started_at,
                               "latency_error": clean(error), "unified_delay": True}

            with concurrent.futures.ThreadPoolExecutor(max_workers=FAST_DELAY_WORKERS) as executor:
                futures = [executor.submit(fast_delay, label) for label in labels]
                try:
                    for future in concurrent.futures.as_completed(futures):
                        label, sample = future.result()
                        commit(label, sample)
                        done += 1
                        report(label)
                except Exception:
                    for future in futures:
                        future.cancel()
                    raise
            return _ok(results=results, warnings=warnings)

        if latency_only:
            # IP selection is shared by the temporary core and must stay serial.
            for label in labels:
                stage = "刷新节点%s延迟" % clean(label)
                started_at = nodes[label]["latency_at"] if ip_only else datetime.datetime.now(datetime.timezone.utc).isoformat()
                running(label)
                measured: dict = {"check_at": started_at} if want_ip else {}
                egress_blocked = False
                try:
                    if ip_only:
                        delay = nodes[label].get("latency_ms")
                        measured["latency_error"] = nodes[label].get("latency_error", "")
                    else:
                        delay, error = _delay(opener, mixed + 1, label)
                        measured.update(latency_ms=delay, latency_at=started_at, latency_error=clean(error))
                    if want_ip:
                        stage = "查询节点%s出口IP" % clean(label)
                        egress_blocked = _measure_node_egress(
                            opener, mixed, label, type(delay) is int and delay > 0, measured)
                except Exception as exc:
                    if want_ip:
                        measured.update(check_status="error", check_error=_test_error_detail(exc))
                    raise
                finally:
                    # An internal failure is not a missing delay sample or an IP attempt.
                    if measured:
                        commit(label, measured)
                done += 1
                report(label)
                if egress_blocked:
                    return _error("出口IP查询遇到RuleID访问拦截，本批检测已停止",
                                  results=results, warnings=warnings)
            return _ok(results=results, warnings=warnings)

        check_starts = {}

        def begin_check(label):
            if want_ip:
                check_starts[label] = datetime.datetime.now(datetime.timezone.utc).isoformat()
            running(label)

        def probe_error(label, exc):
            # A worker failed on this label; do not attribute it to every shard.
            detail = _test_error_detail(exc)
            commit(label, {"check_at": check_starts[label], "check_status": "error", "check_error": detail},
                   {"samples": [], "errors": [detail]})

        # Phase 1: aliveness only, concurrent across servers. Most of the
        # inventory is dead and a dead node costs a 9s timeout, which is where a
        # full sweep spent most of its hour. A node that ANSWERS while sharing the
        # core is alive for certain, so load can only ever cause a false miss.
        stage = "筛查节点"
        measured_at = datetime.datetime.now(datetime.timezone.utc).isoformat()
        screen = _probe_batch(opener, mixed + 1, selected, labels, SCREEN_SAMPLES, SCREEN_WORKERS,
                              on_start=begin_check if want_ip or event is not None else None,
                              on_error=probe_error if want_ip else None)

        def answered_any(row):
            return any(type(v) is int and v > 0 for v in row["samples"])

        alive = [label for label in labels if answered_any(screen[label])]
        missed = [label for label in labels if label not in set(alive)]

        # Phase 2: every miss gets a serial second chance before it is called
        # dead. This is the retry rule, and it is why concurrent screening is
        # safe: a shared core can lose a probe, so one loss is not a verdict.
        recovered = []
        if missed:
            stage = "复核无应答节点"
            confirm = _probe_batch(opener, mixed + 1, selected, missed, CONFIRM_SAMPLES,
                                   TIMING_WORKERS, on_error=probe_error if want_ip else None)
            recovered = [label for label in missed if answered_any(confirm[label])]
            alive = [label for label in labels
                     if label in set(alive) or label in set(recovered)]
        dead = [label for label in labels if label not in set(alive)]
        if dead:
            report("确认%d个节点无应答" % len(dead))

        # Timing is the long phase, so it reports which node is being measured.
        # It does NOT advance the counter: a node counts as done once, after its
        # quality check and registry write below, or the total overshoots.
        def tick(label):
            report(label)

        # Phase 3: the numbers an admission rests on. Strictly serial, and the
        # screening samples are DISCARDED rather than mixed in: they were measured
        # under concurrency, which drifted medians 40% on average and pushed one
        # node over the 1500ms gate. Timing is only ever a serial measurement.
        stage = "测速存活节点"
        timing = (_probe_batch(opener, mixed + 1, selected, alive, SAMPLES, TIMING_WORKERS,
                               on_sample=tick, on_error=probe_error if want_ip else None)
                  if alive else {})

        positives = {label: [v for v in row["samples"] if type(v) is int and v > 0]
                     for label, row in timing.items()}
        medians = {label: int(statistics.median(values)) for label, values in positives.items() if values}
        if want_ip:
            # All the serial samples for this batch are now in. Use the fresh
            # medians for the actual IP requests; keep the enqueue order on ties.
            labels = sorted(labels, key=lambda label: medians.get(label, float("inf")))
        for label in labels:
            stage = "汇总节点%s" % clean(label)
            running(label)
            # A dead node reports the probes that settled it, never a stray
            # concurrent sample standing in for a measurement.
            source = timing.get(label)
            if source is None:
                samples = [None] * (SCREEN_SAMPLES + CONFIRM_SAMPLES)
                sample_errors = list(screen[label]["errors"])
            else:
                samples = list(source["samples"])
                sample_errors = list(source["errors"])
            answered = positives.get(label, ())
            measured = {
                "ok": len(answered),
                "median": medians.get(label),
                "max": max(answered) if answered else None,
                "measured_at": measured_at,
            }
            if want_ip:
                measured["check_at"] = check_starts[label]
            details = {"samples": samples, "errors": sample_errors}
            egress_blocked = False
            # IP needs any positive timing sample; costly quality still needs
            # all three. Both use the same selected node and stay serial.
            try:
                if want_ip:
                    stage = "查询节点%s出口IP" % clean(label)
                    egress_blocked = _measure_node_egress(opener, mixed, label, answered, measured)
                if quality and len(answered) == SAMPLES and not egress_blocked:
                    stage = "检测节点%s质量" % clean(label)
                    quality_result, score, grade = _quality_one(mixed)
                    measured["quality"] = {"score": score, "grade": grade, "targets": quality_result}
            except Exception as exc:
                if want_ip:
                    measured.update(check_status="error", check_error=_test_error_detail(exc))
                raise
            finally:
                commit(label, measured, details)
            done += 1
            report(label)
            if egress_blocked:
                return _error("出口IP查询遇到RuleID访问拦截，本批检测已停止", results=results, warnings=warnings)
        return _ok(results=results, warnings=warnings)
    except Exception as exc:
        return _error(stage + "失败: " + _test_error_detail(exc), results=results, warnings=warnings)
    finally:
        if process is not None:
            _stop_process(process)
