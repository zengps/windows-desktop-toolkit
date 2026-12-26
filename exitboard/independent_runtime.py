"""ExitBoard's private mihomo instance and local subscription cache.

Nothing is started, imported, fetched or written at module import. Only the
cached proxy data and source URLs belong in the private catalog; controller
secrets, subscription contents and transport exceptions are never UI results.
"""
from __future__ import annotations

import base64
import binascii
from contextlib import contextmanager
from datetime import datetime, timezone
import http.client
import ipaddress
import json
import math
import os
from pathlib import Path, PureWindowsPath
import re
import secrets
import shutil
import signal
import subprocess
import sys
import tempfile
import time
import urllib.error
import urllib.parse
import urllib.request

import yaml

ROOT = Path(__file__).resolve().parent.parent
_home = os.environ.get("EXITBOARD_HOME")
DATA = (Path(_home) if _home else Path(os.environ.get("LOCALAPPDATA") or Path.home()) / "ExitBoard").resolve()
PROFILES = DATA / "profiles"
PROFILES_INDEX = DATA / "profiles.yaml"
RUNTIME = DATA / "runtime.yaml"
POOL_SCRIPT = DATA / "pool.js"
REGISTRY = DATA / "pool-registry.json"
CORE = (DATA if _home or os.name != "nt" else Path("D:/APP/ExitBoard")) / "mihomo.exe"
VERGE_CORE = Path("D:/APP/Clash Verge/verge-mihomo.exe")
CONTROLLER = "127.0.0.1:19090" if not _home else "127.0.0.1:19091"
if _home:
    # Parallel instances must never share the controller or pool ports.
    # The GUI initializes the new instance with first_port=38081.
    DEFAULT_FIRST_PORT = 38081
else:
    DEFAULT_FIRST_PORT = 18081
_MAX_BODY = 32 * 1024 * 1024
# Same-process start/stop must reap its child as well as release the TCP ports.
_children = {}


def ensure_layout():
    DATA.mkdir(mode=0o700, parents=True, exist_ok=True)
    PROFILES.mkdir(mode=0o700, exist_ok=True)


@contextmanager
def _lock(name):
    """Serialize one kind of mutation across desktop and web processes."""
    ensure_layout()
    with (DATA / ("." + name + ".lock")).open("a+b") as handle:
        handle.seek(0)
        if os.name == "nt":
            import msvcrt
            try:
                msvcrt.locking(handle.fileno(), msvcrt.LK_LOCK, 1)
            except OSError:
                raise RuntimeError("另一窗口正在操作独立核心或订阅，请稍后重试") from None
        else:
            import fcntl
            fcntl.flock(handle, fcntl.LOCK_EX)
        yield  # Closing the handle releases the OS lock, including on failure.


@contextmanager
def _stage(destination):
    fd, name = tempfile.mkstemp(prefix="." + destination.name + ".", suffix=".tmp",
                                dir=destination.parent)
    os.close(fd)
    path = Path(name)
    try:
        yield path
    finally:
        path.unlink(missing_ok=True)


def _publish_new(staged, destination):
    """Atomic create-if-absent, even if another first launch won the race."""
    try:
        if os.name == "nt":
            os.rename(staged, destination)  # Windows rename never replaces.
        else:
            os.link(staged, destination)
    except FileExistsError:
        if not destination.is_file():
            raise


def _write(path, data, *, new=False):
    with _stage(path) as staged:
        with staged.open("wb") as handle:
            handle.write(data)
            handle.flush()
            os.fsync(handle.fileno())
        if new:
            _publish_new(staged, path)
        else:
            os.replace(staged, path)


def _yaml_bytes(document):
    return yaml.safe_dump(document, allow_unicode=True, sort_keys=False).encode("utf-8")


def ensure_core():
    ensure_layout()
    if not CORE.is_file():
        if not VERGE_CORE.is_file():
            raise FileNotFoundError("找不到独立 mihomo.exe，也找不到 Clash Verge 的 verge-mihomo.exe")
        CORE.parent.mkdir(parents=True, exist_ok=True)
        with _stage(CORE) as staged:
            shutil.copy2(VERGE_CORE, staged)
            _publish_new(staged, CORE)
    return CORE


def ensure_runtime():
    ensure_layout()
    if not RUNTIME.is_file():
        _write(RUNTIME, _yaml_bytes({
            "bind-address": "127.0.0.1", "allow-lan": False, "ipv6": False,
            "external-controller": CONTROLLER, "secret": secrets.token_hex(32),
            "mode": "rule", "proxies": [], "proxy-groups": [], "listeners": [],
            "rules": ["MATCH,REJECT"],
        }), new=True)
    return RUNTIME


def is_loopback_endpoint(endpoint):
    if not isinstance(endpoint, str):
        return False
    match = re.fullmatch(r"(\[[0-9A-Fa-f:.]+\]|[A-Za-z0-9.]+):([0-9]{1,5})", endpoint)
    if not match or not 1 <= int(match[2]) <= 65535:
        return False
    if match[1].lower() == "localhost":
        return True
    try:
        address = ipaddress.ip_address(match[1].strip("[]"))
        return address.is_loopback and (address.version == 6) == match[1].startswith("[")
    except ValueError:
        return False


def _load_yaml(raw, message):
    try:
        return yaml.safe_load(raw)
    except (yaml.YAMLError, ValueError, OverflowError, RecursionError):
        raise ValueError(message) from None  # Parser errors can quote credentials.


def controller_endpoint():
    cfg = _load_yaml(RUNTIME.read_bytes(), "独立 runtime.yaml 不是有效 YAML")
    endpoint = cfg.get("external-controller") if isinstance(cfg, dict) else None
    if not is_loopback_endpoint(endpoint):
        raise ValueError("独立控制端必须是 loopback 地址和 1..65535 端口")
    secret = cfg.get("secret")
    if not isinstance(secret, str) or not re.fullmatch(r"[!-~]+", secret):
        raise ValueError("独立 runtime.yaml 缺少有效的控制端 secret")
    return endpoint, secret


class _ControllerHTTPError(RuntimeError):
    """A local controller rejected a request; keep only its numeric status."""

    def __init__(self, status):
        self.status = int(status)
        super().__init__("独立控制端 HTTP %d" % self.status)


class _NoRedirect(urllib.request.HTTPRedirectHandler):
    def redirect_request(self, req, fp, code, msg, headers, newurl):
        return None


def _direct(handler):
    return urllib.request.build_opener(urllib.request.ProxyHandler({}), handler)


def _bounded_read(stream):
    raw = stream.read(_MAX_BODY + 1)
    if len(raw) > _MAX_BODY:
        raise ValueError("数据超过 32 MiB 上限")
    return raw


def _controller_request(endpoint, secret, method, path, body, timeout):
    if not is_loopback_endpoint(endpoint):
        raise ValueError("拒绝非 loopback 控制端")
    if (not isinstance(path, str) or not path.startswith("/") or path.startswith("//")
            or re.search(r"[\x00-\x20\x7f\\#]", path)
            or not isinstance(method, str) or not re.fullmatch(r"[A-Z]+", method)
            or not math.isfinite(timeout) or timeout <= 0):
        raise ValueError("无效的独立控制端请求")
    if endpoint.lower().startswith("localhost:"):
        endpoint = "127.0.0.1:" + endpoint.rsplit(":", 1)[1]
    req = urllib.request.Request(
        "http://" + endpoint + path, method=method,
        data=json.dumps(body, ensure_ascii=True).encode("ascii") if body is not None else None,
        headers={"Authorization": "Bearer " + secret, "Content-Type": "application/json"})
    try:
        with _direct(_NoRedirect()).open(req, timeout=timeout) as response:
            status = response.status
            if not 200 <= status < 300:
                raise _ControllerHTTPError(status)
            raw = _bounded_read(response)
    except urllib.error.HTTPError as exc:
        status = exc.code
        exc.close()
        raise _ControllerHTTPError(status) from None
    except (OSError, http.client.HTTPException):
        raise ConnectionError("无法连接独立 mihomo 控制端") from None
    try:
        data = json.loads(raw) if raw else {}
    except (ValueError, UnicodeError, RecursionError):
        raise ValueError("独立控制端未返回有效 JSON") from None
    if not isinstance(data, dict):
        raise ValueError("独立控制端未返回 JSON 对象")
    return status, data


def request_json(method, path, body=None, timeout=8):
    """Use only the private loopback controller; never fall back to Verge."""
    endpoint, secret = controller_endpoint()
    if int(endpoint.rsplit(":", 1)[1]) not in listening_ports():
        raise ConnectionError("独立核心未运行或未持有控制端口")
    return _controller_request(endpoint, secret, method, path, body, timeout)


def _ready(endpoint, secret, timeout=1):
    try:
        _, version = _controller_request(endpoint, secret, "GET", "/version", None, timeout)
    except ConnectionError:
        return False
    if not version.get("version"):
        raise RuntimeError("独立控制端端口上的服务不是可识别的 mihomo 核心")
    return True


def _recorded_pid():
    try:
        with (DATA / "mihomo.pid").open("rb") as handle:
            if os.name == "nt":
                # A previous boot's PID can now belong to a protected system
                # process. Never open it or let access denial block startup.
                import psutil
                if os.fstat(handle.fileno()).st_mtime < psutil.boot_time():
                    return None
            raw = handle.read()
    except FileNotFoundError:
        return None
    if not re.fullmatch(rb"[1-9][0-9]{0,9}\n?", raw) or not 1 < int(raw) < 2**31:
        raise RuntimeError("独立核心的 PID 记录无效；未操作任何进程")
    return int(raw)


def _windows_process(pid, terminate):
    # Query and (optionally) terminate through the SAME handle. A stale PID
    # must not kill Verge or another process which reused that number.
    import ctypes
    from ctypes import wintypes as wt
    api = ctypes.WinDLL("kernel32", use_last_error=True)
    api.OpenProcess.argtypes = (wt.DWORD, wt.BOOL, wt.DWORD)
    api.OpenProcess.restype = wt.HANDLE
    api.CloseHandle.argtypes = (wt.HANDLE,)
    api.QueryFullProcessImageNameW.argtypes = (wt.HANDLE, wt.DWORD, wt.LPWSTR,
                                              ctypes.POINTER(wt.DWORD))
    api.WaitForSingleObject.argtypes = (wt.HANDLE, wt.DWORD)
    api.TerminateProcess.argtypes = (wt.HANDLE, wt.UINT)
    handle = api.OpenProcess(0x1000 | 0x100000 | int(terminate), False, pid)
    if not handle:
        if ctypes.get_last_error() == 87:  # ERROR_INVALID_PARAMETER: PID gone
            return False
        raise RuntimeError("无法核对记录的独立核心进程，未终止进程")
    try:
        if api.WaitForSingleObject(handle, 0) == 0:
            return False
        buf = ctypes.create_unicode_buffer(32768)
        size = wt.DWORD(len(buf))
        if not api.QueryFullProcessImageNameW(handle, 0, buf, ctypes.byref(size)):
            raise RuntimeError("无法核对记录进程的可执行文件，未终止进程")
        if Path(buf.value).resolve() != CORE.resolve():
            return False
        import psutil
        try:
            if psutil.Process(pid).cmdline()[1:] != _core_argv()[1:]:
                return False
        except psutil.NoSuchProcess:
            return False
        if terminate:
            if not api.TerminateProcess(handle, 0) or api.WaitForSingleObject(handle, 5000) != 0:
                raise RuntimeError("独立核心未能停止，已保留 PID 记录")
        return True
    finally:
        api.CloseHandle(handle)


def _core_argv():
    return [str(CORE), "-d", str(DATA), "-f", str(RUNTIME)]


def _posix_matches(pid):
    if sys.platform.startswith("linux"):
        try:
            args = (Path("/proc") / str(pid) / "cmdline").read_bytes().rstrip(b"\0").split(b"\0")
        except (FileNotFoundError, ProcessLookupError):
            return False
        expected = [os.fsencode(arg) for arg in _core_argv()]
        return args[-len(expected):] == expected  # also permits a shebang interpreter
    proc = subprocess.run(["ps", "-ww", "-p", str(pid), "-o", "command="],
                          capture_output=True, timeout=3)
    return proc.returncode == 0 and proc.stdout.strip() == os.fsencode(" ".join(_core_argv()))


def _owned_process(pid, *, terminate=False):
    if os.name == "nt":
        return _windows_process(pid, terminate)
    fd = None
    try:
        if hasattr(os, "pidfd_open") and hasattr(signal, "pidfd_send_signal"):
            fd = os.pidfd_open(pid)
        if not _posix_matches(pid):
            return False
        if terminate:
            if fd is not None:
                import select
                signal.pidfd_send_signal(fd, signal.SIGTERM)
                if not select.select([fd], [], [], 5)[0]:
                    raise RuntimeError("独立核心未能停止，已保留 PID 记录")
            else:
                os.kill(pid, signal.SIGTERM)
                deadline = time.monotonic() + 5
                while _posix_matches(pid):
                    if time.monotonic() >= deadline:
                        raise RuntimeError("独立核心未能停止，已保留 PID 记录")
                    time.sleep(0.1)
        return True
    except ProcessLookupError:
        return False
    finally:
        if fd is not None:
            os.close(fd)


def listening_ports():
    """Actual loopback TCP listeners belonging to the recorded private process."""
    import psutil
    pid = _recorded_pid()
    if not pid or not _owned_process(pid):
        return set()
    try:
        return {conn.laddr.port for conn in psutil.Process(pid).net_connections(kind="tcp")
                if conn.status == psutil.CONN_LISTEN and conn.laddr.ip in ("127.0.0.1", "::1")}
    except psutil.NoSuchProcess:
        return set()


def ensure_started():
    with _lock("lifecycle"):
        ensure_core()
        ensure_runtime()
        endpoint, secret = controller_endpoint()
        pid = _recorded_pid()
        if pid and _owned_process(pid):
            if int(endpoint.rsplit(":", 1)[1]) in listening_ports() and _ready(endpoint, secret):
                return {"ok": True, "running": True, "started": False}
            raise RuntimeError("记录的独立核心仍在运行，但控制端未就绪；请先检查或显式停止独立核心")
        import socket
        host, port = endpoint.rsplit(":", 1)
        with socket.socket(socket.AF_INET6 if ":" in host else socket.AF_INET) as probe:
            if os.name == "nt":
                probe.setsockopt(socket.SOL_SOCKET, socket.SO_EXCLUSIVEADDRUSE, 1)
            try:
                probe.bind((host.strip("[]"), int(port)))
            except OSError:
                raise RuntimeError("独立控制端口被占用；未启动或操作其他进程") from None
        flags = subprocess.CREATE_NEW_PROCESS_GROUP | subprocess.DETACHED_PROCESS if os.name == "nt" else 0
        process = subprocess.Popen(_core_argv(), cwd=DATA, stdin=subprocess.DEVNULL,
                                   stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL,
                                   creationflags=flags, start_new_session=os.name != "nt")
        pidfile = DATA / "mihomo.pid"
        try:
            _write(pidfile, (str(process.pid) + "\n").encode("ascii"))
            deadline = time.monotonic() + 15
            while (left := deadline - time.monotonic()) > 0:
                if process.poll() is not None:
                    raise RuntimeError("独立 mihomo 提前退出（%d），请检查 runtime.yaml 和端口占用" % process.returncode)
                if int(port) in listening_ports() and _ready(endpoint, secret, min(1, left)) and process.poll() is None:
                    _children[process.pid] = process
                    return {"ok": True, "running": True, "started": True, "pid": process.pid}
                time.sleep(min(0.15, max(0, deadline - time.monotonic())))
            raise RuntimeError("独立 mihomo 在 15 秒内未就绪，请检查 runtime.yaml 和控制端口占用")
        except BaseException:
            if process.poll() is None:
                process.terminate()
                try:
                    process.wait(timeout=3)
                except subprocess.TimeoutExpired:
                    process.kill()
                    process.wait(timeout=3)
            if _recorded_pid() == process.pid:
                pidfile.unlink(missing_ok=True)
            raise


def stop():
    """No process discovery or kill-by-name. A stale/missing record is harmless."""
    with _lock("lifecycle"):
        pid = _recorded_pid()
        stopped = bool(pid and _owned_process(pid, terminate=True))
        child = _children.pop(pid, None)
        if child is not None and stopped:
            child.wait(timeout=5)
        (DATA / "mihomo.pid").unlink(missing_ok=True)
        return {"ok": True, "stopped": stopped}


def _catalog_doc(path, optional):
    try:
        with path.open("rb") as handle:
            raw = _bounded_read(handle)
    except FileNotFoundError:
        if optional:
            return {"items": [], "sources": []}
        raise ValueError("找不到来源目录文件") from None
    return _load_yaml(raw, "profiles.yaml 格式无效")


def _catalog_rows(doc, key):
    if not isinstance(doc, dict) or not isinstance(doc.get(key), list):
        raise ValueError("来源目录缺少有效的 %s 列表" % key)
    return doc[key]


def _catalog(path, key, *, optional=True):
    return _catalog_rows(_catalog_doc(path, optional), key)


def _source_rows(rows):
    if any(not isinstance(row, dict) or not _valid_id(row.get("id")) for row in rows):
        raise ValueError("订阅目录含无效的来源记录")
    return rows


def _sources():
    return _source_rows(_catalog(PROFILES_INDEX, "sources"))


def _save_catalog(items, sources):
    _write(PROFILES_INDEX, _yaml_bytes({"items": items, "sources": sources}))


def _valid_id(value):
    return isinstance(value, str) and re.fullmatch(r"[A-Za-z0-9_-]{1,128}", value) is not None


def _public(row, remote):
    name = row.get("name")
    if not isinstance(name, str) or "://" in name or name == remote.get("url"):
        name = "订阅"
    try:
        host = urllib.parse.urlsplit(remote.get("url") or "").hostname or ""
    except ValueError:
        host = ""
    return {"id": row["id"], "name": " ".join(name.split()), "host": host,
            "enabled": row["enabled"], "node_count": row["node_count"],
            "updated": row["updated"], "error": row["error"],
            **{key: row.get(key) for key in ("used_bytes", "total_bytes", "expire")}}


def list_sources():
    # Read one atomic catalog snapshot. Listing cached cards must not wait
    # on an HTTP refresh, contact a provider, or create a new profile dir.
    doc = _catalog_doc(PROFILES_INDEX, True)
    remotes = {it["uid"]: it for it in _catalog_rows(doc, "items")
               if isinstance(it, dict) and _valid_id(it.get("uid"))}
    return [_public(row, remotes.get(row["uid"], {}))
            for row in _source_rows(_catalog_rows(doc, "sources"))]


def _stamp():
    return datetime.now(timezone.utc).isoformat(timespec="seconds")


def _quota(info):
    """Subscription-Userinfo or the equivalent local Verge extra; public numbers only."""
    if isinstance(info, str):
        fields = [part.partition("=") for part in info.split(";")]
        info = {k.strip().lower(): v.strip() for k, eq, v in fields if eq}
    def number(key):
        value = info.get(key) if isinstance(info, dict) else None
        if type(value) is int or (isinstance(value, str) and re.fullmatch(r"[0-9]{1,18}", value)):
            value = int(value)
            return value if 0 <= value <= 2**53 - 1 else None
        return None
    upload, download = number("upload"), number("download")
    used = upload + download if upload is not None and download is not None else None
    expiry = number("expire")
    return {"used_bytes": used, "total_bytes": number("total") or None,
            "expire": expiry if expiry and expiry <= 253402300799 else None}


def _source_row(source_id, remote, count):
    return {"id": source_id, "uid": remote["uid"], "name": remote.get("name") or "订阅",
            "enabled": True, "node_count": count,
            "updated": _stamp(), "error": ""}


def _safe_component(name):
    # Treat both path syntaxes as paths even when importing on POSIX. In
    # particular, a Windows drive-relative path or NTFS alternate stream is not
    # a basename. Device names can be special even WITH an extension.
    return (isinstance(name, str) and 0 < len(name) <= 240 and name not in (".", "..")
            and name[-1] not in " ." and not re.search(r'[\x00-\x1f\x7f/\\:*?"<>|]', name)
            and not re.fullmatch(r"(?i:CON|PRN|AUX|NUL|CONIN\$|CONOUT\$|(?:COM|LPT)[1-9¹²³])",
                                 name.partition(".")[0].rstrip()))


def _cache_path(base, field):
    if not isinstance(field, str):
        raise ValueError("订阅缓存未指定文件")
    relative = PureWindowsPath(field)
    if relative.anchor or not relative.parts or not all(_safe_component(p) for p in relative.parts):
        raise ValueError("订阅缓存路径无效")
    path = base.joinpath(*relative.parts).resolve(strict=True)
    if not path.is_relative_to(base) or not path.is_file():
        raise ValueError("订阅缓存不在 profiles 目录内")
    return path


def _fresh_filename(preferred, used):
    filename = preferred
    while (not _safe_component(filename) or not filename.lower().endswith((".yaml", ".yml"))
           or filename.casefold() in used or os.path.lexists(PROFILES / filename)):
        filename = secrets.token_hex(16) + ".yaml"
    used.add(filename.casefold())
    return filename


def _proxy_count(document):
    proxies = document.get("proxies") if isinstance(document, dict) else None
    if not isinstance(proxies, list) or not proxies:
        return 0
    if any(not isinstance(node, dict) or not all(isinstance(node.get(k), str) and node[k].strip()
           for k in ("name", "server", "type")) for node in proxies):
        return 0
    return len(proxies)


def _copy_override(base, option, overrides, copied, used):
    ref = option.pop("proxies", None)
    if not isinstance(ref, str) or not ref:
        return
    field = overrides.get(ref, ref if ref.lower().endswith((".yaml", ".yml")) else ref + ".yaml")
    path = _cache_path(base, field)
    if path not in copied:
        with path.open("rb") as handle:
            raw = _bounded_read(handle)
        doc = _load_yaml(raw, "节点覆盖文件不是有效 YAML")
        if not isinstance(doc, dict) or not doc.keys() <= {"prepend", "append", "delete"}:
            raise ValueError("节点覆盖文件格式无效")
        # The pool builder opens option.proxies + '.yaml', not the file field
        # of an item in the original Verge index.
        filename = _fresh_filename(PureWindowsPath(ref).stem + ".yaml", used)
        _write(PROFILES / filename, raw)
        copied[path] = Path(filename).stem
    option["proxies"] = copied[path]


def _bootstrap(verge_root, only_missing):
    marker = DATA / "bootstrap.done"
    summary = {"ok": True, "skipped": False, "imported": 0, "overrides": 0, "errors": []}

    def done():
        return marker.exists() or (only_missing and PROFILES_INDEX.exists())

    if done():
        return {**summary, "skipped": True}
    with _lock("sources"):
        if done():
            return {**summary, "skipped": True}
        root = Path(verge_root).resolve()
        base = (root / "profiles").resolve()
        try:
            if not base.is_relative_to(root):
                raise ValueError("无效 profiles 目录")
            items = _catalog(_cache_path(root, "profiles.yaml"), "items", optional=False)
        except (OSError, ValueError, RuntimeError):
            items = []
            summary["errors"].append("无法读取 Clash Verge 的 profiles.yaml 或缓存目录")
        overrides = {it["uid"]: it.get("file") for it in items if isinstance(it, dict)
                     and it.get("type") == "proxies" and isinstance(it.get("uid"), str)}
        remotes = _catalog(PROFILES_INDEX, "items")
        sources = _sources()
        uids = {it["uid"] for it in remotes if isinstance(it, dict) and isinstance(it.get("uid"), str)}
        used = {p.name.casefold() for p in PROFILES.iterdir()}
        copied = {}
        for number, item in enumerate(items, 1):
            if not isinstance(item, dict) or item.get("type") != "remote":
                continue
            uid = item.get("uid")
            if not _valid_id(uid) or uid in uids:
                summary["errors"].append("第 %d 项的远程订阅 UID 缺失或重复" % number)
                continue
            try:
                path = _cache_path(base, item.get("file"))
                with path.open("rb") as handle:
                    raw = _bounded_read(handle)
                count = _proxy_count(_load_yaml(raw, "订阅 YAML 无效"))
                if not count:
                    raise ValueError("订阅无 proxies")
            except (OSError, ValueError, RuntimeError):
                summary["errors"].append("第 %d 项的订阅缓存缺失、路径不安全或无有效 proxies" % number)
                continue
            remote = {k: item[k] for k in ("uid", "type", "name", "url") if isinstance(item.get(k), str)}
            if "://" in remote.get("name", "") or remote.get("name") == remote.get("url"):
                remote["name"] = "订阅"
            if isinstance(item.get("option"), dict):
                option = remote["option"] = dict(item["option"])
                try:
                    _copy_override(base, option, overrides, copied, used)
                except (OSError, ValueError, RuntimeError):
                    summary["errors"].append("第 %d 项的节点覆盖文件不可用，已只导入订阅缓存" % number)
            remote["file"] = _fresh_filename(path.name, used)
            _write(PROFILES / remote["file"], raw)
            remotes.append(remote)
            sources.append({**_source_row(secrets.token_hex(16), remote, count), **_quota(item.get("extra"))})
            uids.add(uid)
            summary["imported"] += 1
        summary["overrides"] = len(copied)
        _save_catalog(remotes, sources)
        _write(marker, b"1\n")
        return summary


def bootstrap_from_verge(verge_root):
    """One local-cache import. Do not follow subscription URLs or run scripts."""
    return _bootstrap(verge_root, False)


def ensure_bootstrap(verge_root):
    return _bootstrap(verge_root, True)


class _SubscriptionError(ValueError):
    """Only fixed, public-safe reasons, including on refresh failures."""


def _web_url(url):
    if isinstance(url, str) and not re.search(r"[\x00-\x20\x7f\\]", url):
        try:
            parsed = urllib.parse.urlsplit(url)
            if parsed.scheme in ("https", "http") and parsed.hostname and parsed.port != 0:
                return url
        except ValueError:
            pass
    raise _SubscriptionError("订阅地址必须是有效的 HTTP(S) URL")


class _WebRedirect(urllib.request.HTTPRedirectHandler):
    def redirect_request(self, req, fp, code, msg, headers, newurl):
        _web_url(newurl)
        if req.type == "https" and urllib.parse.urlsplit(newurl).scheme != "https":
            raise _SubscriptionError("拒绝不安全的订阅重定向")
        return super().redirect_request(req, fp, code, msg, headers, newurl)


def _fetch(url):
    url = _web_url(url)
    try:
        req = urllib.request.Request(url, headers={"User-Agent": "clash.meta", "Accept": "text/yaml, */*"})
        with _direct(_WebRedirect()).open(req, timeout=15) as response:
            if not 200 <= response.status < 300:
                raise _SubscriptionError("获取订阅失败：HTTP %d" % response.status)
            raw = _bounded_read(response)
            quota = _quota(response.headers.get("Subscription-Userinfo"))
    except urllib.error.HTTPError as exc:
        exc.close()
        raise _SubscriptionError("获取订阅失败：HTTP %d" % exc.code) from None
    except _SubscriptionError:
        raise
    except (OSError, ValueError, http.client.HTTPException):
        raise _SubscriptionError("获取订阅失败，请检查直连网络、订阅地址及 32 MiB 大小上限") from None

    reason = "订阅必须是含非空 proxies 列表的 Clash/Mihomo YAML，或其 Base64 编码；不支持 URI 列表"
    try:
        count = _proxy_count(_load_yaml(raw, reason))
        if count:
            return raw, count, quota
    except ValueError:
        pass
    try:
        encoded = b"".join(raw.removeprefix(b"\xef\xbb\xbf").split())
        decoded = base64.b64decode(encoded + b"=" * (-len(encoded) % 4), altchars=b"-_", validate=True)
        count = _proxy_count(_load_yaml(decoded, reason))
        if count:
            return decoded, count, quota
    except (ValueError, binascii.Error):
        pass
    raise _SubscriptionError(reason)


def _subscription_name(name):
    if not isinstance(name, str) or not name.strip():
        raise _SubscriptionError("请输入订阅名称")
    if len(name) > 100 or "://" in name or re.search(r"[\x00-\x1f\x7f]", name):
        raise _SubscriptionError("订阅名称最多 100 字，不能包含链接或控制字符")
    return " ".join(name.split())


def add_subscription(name, url, source_id=None):
    url = _web_url(url)
    if name is None or isinstance(name, str) and not name.strip():
        name = urllib.parse.urlsplit(url).hostname
    name = _subscription_name(name)
    source_id = secrets.token_hex(16) if source_id is None else source_id
    if not _valid_id(source_id):
        raise ValueError("无效的订阅 ID")
    with _lock("sources"):
        rows = _sources()
        items = _catalog(PROFILES_INDEX, "items")
        if any(row["id"] == source_id for row in rows) or any(
                isinstance(it, dict) and it.get("uid") == source_id for it in items):
            raise ValueError("订阅 ID 已存在，请使用刷新操作")
        if any(isinstance(it, dict) and it.get("url") == url for it in items):
            raise _SubscriptionError("此链接已导入，请刷新已有订阅")
        raw, count, quota = _fetch(url)
        filename = _fresh_filename(source_id + ".yaml", {p.name.casefold() for p in PROFILES.iterdir()})
        remote = {"uid": source_id, "type": "remote", "name": name, "url": url, "file": filename}
        row = {**_source_row(source_id, remote, count), **quota}
        _write(PROFILES / filename, raw)
        items.append(remote)
        rows.append(row)
        try:
            _save_catalog(items, rows)
        except BaseException:
            (PROFILES / filename).unlink(missing_ok=True)
            raise
        return _public(row, remote)


def _subscription_entry(source_id):
    # Call under the sources lock. Imported subscriptions have a different
    # public id and builder uid; neither the display name nor the host is unique.
    doc = _catalog_doc(PROFILES_INDEX, True)
    items = _catalog_rows(doc, "items")
    rows = _source_rows(_catalog_rows(doc, "sources"))
    found = [r for r in rows if r["id"] == source_id]
    if not found:
        raise _SubscriptionError("找不到此订阅，请重读列表")
    uid = found[0].get("uid")
    matches = [it for it in items if isinstance(it, dict) and it.get("uid") == uid]
    if (len(found) != 1 or not _valid_id(uid) or sum(r.get("uid") == uid for r in rows) != 1
            or len(matches) != 1 or matches[0].get("type") != "remote"
            or not _safe_component(matches[0].get("file"))):
        raise _SubscriptionError("订阅登记不完整或重复，未修改任何文件")
    return items, rows, found[0], matches[0]


def rename_subscription(source_id, name):
    name = _subscription_name(name)
    with _lock("sources"):
        items, rows, row, remote = _subscription_entry(source_id)
        row["name"] = remote["name"] = name
        _save_catalog(items, rows)
        return _public(row, remote), remote["uid"]


def _cache_referenced(items, filename):
    for item in items:
        if not isinstance(item, dict):
            continue
        option = item.get("option")
        override = option.get("proxies") if isinstance(option, dict) else None
        if (str(item.get("file", "")).casefold() == filename.casefold()
                or (override and (str(override) + ".yaml").casefold() == filename.casefold())):
            return True
    return False


def delete_subscription(source_id, *, check_unused):
    with _lock("sources"):
        items, rows, row, remote = _subscription_entry(source_id)
        check_unused(remote["uid"])
        items.remove(remote)
        rows.remove(row)
        # Never unlink before the atomic index replacement. Overrides can
        # contain hand-written nodes and aren't owned by a downloaded cache.
        _save_catalog(items, rows)
        filename = remote["file"]
        if not _cache_referenced(items, filename):
            path = PROFILES / filename
            try:
                if (path.suffix.lower() not in (".yaml", ".yml") or path.is_symlink()
                        or path.resolve().parent != PROFILES):
                    return "缓存路径异常，未清理本地文件。"
                path.unlink(missing_ok=True)
            except OSError:
                return "本地缓存文件未能清理。"
        return ""


def refresh_subscription(source_id):
    with _lock("sources"):
        items, rows, row, remote = _subscription_entry(source_id)
        try:
            raw, count, quota = _fetch(remote.get("url"))
        except _SubscriptionError as exc:
            row["error"] = str(exc)
            _save_catalog(items, rows)
            raise
        old_path = PROFILES / remote["file"]
        filename = _fresh_filename(source_id + ".yaml", {p.name.casefold() for p in PROFILES.iterdir()})
        _write(PROFILES / filename, raw)
        remote["file"] = filename
        row.update(updated=_stamp(), node_count=count, error="", **quota)
        try:
            _save_catalog(items, rows)
        except BaseException:
            (PROFILES / filename).unlink(missing_ok=True)
            raise
        if not _cache_referenced(items, old_path.name):
            old_path.unlink(missing_ok=True)
        return _public(row, remote)
