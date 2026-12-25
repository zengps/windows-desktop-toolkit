#!/usr/bin/env python3
"""Shared, target-scoped exit observations. No routing or account mutations.

Readers never trust an IP after TTL or a route fingerprint change. Automatic
refresh starts a finite worker, not a service; all processes share one probe
lock and JSON cache. Only explicit probe_statuses may retry a stopped route.
Bare bridge health host:port authorities use HTTP and the same cache identity.
"""
from __future__ import annotations

import hashlib
import base64
import http.client
import ipaddress
import json
import os
from pathlib import Path
import re
import subprocess
import sys
import threading
import time
import urllib.parse
from contextlib import contextmanager

if __package__:
    from . import pool_manager as pm
else:
    import pool_manager as pm

TTL = 120.0
TIMEOUT = 4.0
TARGET = "http://icanhazip.com"
CACHE = (pm.independent_runtime.DATA / "var" / "egress-status.json"
         if pm.independent_runtime._home else
         Path(__file__).resolve().parent / "var" / "egress-status.json")
_MUTEX = threading.Lock()
_DISPLAY_CODE = re.compile(r"\[U\+[0-9A-Fa-f]{4,6}\]")


def display_label(value: object, fallback: str = "未知") -> str:
    """Render a clean airport/node label without escaped emoji code points."""
    text = _DISPLAY_CODE.sub("", str(value or ""))
    text = re.sub(r"\s{2,}", " ", text).strip()
    return text or fallback


@contextmanager
def _lock():
    if not _MUTEX.acquire(False):
        yield False
        return
    try:
        CACHE.parent.mkdir(parents=True, exist_ok=True)
        with CACHE.with_suffix(".lock").open("a+b") as handle:
            handle.seek(0)
            try:
                if os.name == "nt":
                    import msvcrt
                    msvcrt.locking(handle.fileno(), msvcrt.LK_NBLCK, 1)
                else:
                    import fcntl
                    fcntl.flock(handle, fcntl.LOCK_EX | fcntl.LOCK_NB)
            except OSError:
                yield False
                return
            try:
                yield True
            finally:
                handle.seek(0)
                if os.name == "nt":
                    msvcrt.locking(handle.fileno(), msvcrt.LK_UNLCK, 1)
                else:
                    fcntl.flock(handle, fcntl.LOCK_UN)
    finally:
        _MUTEX.release()


def _read_cache():
    try:
        data = json.loads(CACHE.read_text(encoding="utf-8"))
        return data if isinstance(data, dict) else {}
    except (OSError, ValueError):
        return {}


def _digest(value):
    return hashlib.sha256(json.dumps(value, sort_keys=True, default=str).encode()).hexdigest()


def _cores():
    """Select only this desktop's core; unscoped bridge workers can inspect both."""
    if pm.independent_runtime._home:
        return ((pm.RUNTIME, pm.core_request, pm._builder),)
    if os.environ.get("EXITBOARD_INSTANCE") == "legacy":
        return ((pm.LEGACY_RUNTIME, pm.legacy_request, pm._legacy_builder),)
    return ((pm.RUNTIME, pm.core_request, pm._builder),
            (pm.LEGACY_RUNTIME, pm.legacy_request, pm._legacy_builder))


def _snapshot():
    """Read each core and registry locally; never refresh subscriptions."""
    import yaml
    cores, names = [], []
    for path, request, builder_factory in _cores():
        try:
            raw = Path(path).read_bytes()
            runtime = yaml.safe_load(raw) or {}
            config = request("GET", "/configs", timeout=2)[1]
            proxies = request("GET", "/proxies", timeout=2)[1]["proxies"]
        except Exception:
            continue
        cores.append((runtime, config, proxies, hashlib.sha256(raw).hexdigest(), request))
        core_names = {}
        try:
            registry = builder_factory().load_registry()
            airports = registry.get("airports") or {}
            sources = registry.get("sources") or {}
            if isinstance(sources, dict):
                source_names = {row.get("key"): row.get("name")
                                for row in sources.values() if isinstance(row, dict)}
            else:
                source_names = {row.get("key"): row.get("name")
                                for row in sources if isinstance(row, dict)}
            for label, row in (registry.get("nodes") or {}).items():
                if isinstance(row, dict):
                    airport = row.get("airport") or ""
                    core_names[label] = (airports.get(airport)
                                         or source_names.get(airport) or airport,
                                         row.get("name") or label)
        except Exception:
            pass  # Unknown is preferable to stale registry attribution.
        names.append(core_names)
    if not cores:
        raise RuntimeError("no readable core")
    return cores, tuple(names)


def _owner(cores, port):
    """Return the unique core declaring this inbound, or fail closed."""
    owners = []
    for index, core in enumerate(cores):
        runtime, config, _proxies, _revision = core[:4]
        listeners = runtime.get("listeners") or []
        listener_match = any(isinstance(row, dict) and row.get("port") == port
                             for row in listeners)
        core_ports = (config.get(key, runtime.get(key))
                      for key in ("mixed-port", "port", "socks-port"))
        if listener_match or port in core_ports:
            owners.append((index, core))
    return owners[0] if len(owners) == 1 else None


def _canonical(proxy):
    if not proxy or proxy.lower() in ("direct", "none"):
        return ""
    if "://" not in proxy:
        # Bridge health uses bare host:port. Accept an authority only, never
        # credentials, whitespace, paths, query strings or a partial URL.
        label = r"[A-Za-z0-9](?:[A-Za-z0-9-]{0,61}[A-Za-z0-9])?"
        host = r"(?:\[[0-9A-Fa-f:.]+\]|" + label + r"(?:\." + label + r")*)"
        if not re.fullmatch(host + r":[0-9]{1,5}", proxy):
            return proxy
        candidate = "http://" + proxy
        try:
            port = urllib.parse.urlsplit(candidate).port
            if not port or not 1 <= port <= 65535:
                return proxy
        except ValueError:
            return proxy
        proxy = candidate
    try:
        parsed = urllib.parse.urlsplit(proxy)
        if parsed.hostname and parsed.hostname.lower() in (
                "localhost", "127.0.0.1", "::1", "host.docker.internal"):
            # One cache entry per local inbound, regardless of consumer spelling.
            if parsed.port and not parsed.username and not parsed.password:
                return "%s://127.0.0.1:%d" % (parsed.scheme.lower(), parsed.port)
    except ValueError:
        pass
    return proxy


def _key(proxy):
    return _digest(_canonical(proxy))


def _route(proxy, snapshot):
    result = {"airport": "未知机场", "node": "未知节点", "chain": [],
              "target": TARGET, "error": "", "mode": "unknown", "eligible": False}
    if not proxy or proxy.lower() in ("direct", "none"):
        result.update(airport="直连", node="系统直连", mode="direct", eligible=True)
        result["fingerprint"] = _digest(["direct", TARGET])
        return result
    try:
        parsed = urllib.parse.urlsplit(proxy)
        port = parsed.port
        if parsed.scheme not in ("http", "https") or not parsed.hostname or not port:
            raise ValueError()
    except ValueError:
        result["error"] = "代理地址无法识别"
        result["fingerprint"] = _digest(proxy)
        return result
    if parsed.hostname.lower() not in ("localhost", "127.0.0.1", "::1", "host.docker.internal"):
        result.update(node="远程代理（路由未知）", error="远程代理未提供核心路由证据")
        result["fingerprint"] = _digest(proxy)
        return result
    if snapshot is None:
        result["error"] = "当前核心不可读"
        result["fingerprint"] = "unavailable"
        return result
    cores, names = snapshot
    owner = _owner(cores, port)
    if owner is None:
        result["error"] = "未找到当前核心入站"
        result["fingerprint"] = _digest([proxy, [c[3] for c in cores], "unknown-inbound"])
        return result
    core_index, core = owner
    runtime, config, proxies, revision = core[:4]
    listener = next((x for x in runtime.get("listeners", []) if x.get("port") == port), None)
    start = listener.get("proxy") if listener else None
    mode = str(config.get("mode", "unknown")).lower()
    if not start:
        if mode == "global":
            start = "GLOBAL"
        elif mode == "direct":
            start = "DIRECT"
        elif mode == "rule":
            result.update(node="规则分流（节点随目标）", mode="rule", eligible=True)
        else:
            result["error"] = "核心模式未知"
    chain = []
    while start:
        if start in chain:
            result["error"] = "核心选择链循环"
            break
        chain.append(start)
        if start == "DIRECT":
            result.update(airport="直连", node="DIRECT", eligible=True, mode="direct")
            break
        entry = proxies.get(start)
        if not isinstance(entry, dict):
            result["error"] = "当前节点不在核心中"
            break
        kind = str(entry.get("type", "")).lower()
        if kind in ("loadbalance", "relay"):
            result.update(node=pm.clean(start) + "（多节点）", eligible=True, mode="multi")
            break
        if entry.get("now"):
            start = entry["now"]
            continue
        if entry.get("all") or kind in ("reject", "rejectdrop"):
            result["error"] = "未确定可用终端节点"
            break
        core_names = names[core_index] if core_index < len(names) else {}
        airport, node = core_names.get(start, ("未知机场", start))
        result.update(airport=pm.clean(airport), node=pm.clean(node), mode="fixed", eligible=True)
        break
    result["chain"] = [pm.clean(x) for x in chain]
    # Rule/load-balance may depend on any group; include all current selections.
    selection = {k: (v.get("now"), v.get("all"), v.get("type"))
                 for k, v in proxies.items()
                 if result["mode"] in ("rule", "multi") or k in chain}
    result["fingerprint"] = _digest([proxy, revision, mode, chain, selection])
    return result


def _routes(proxies):
    try:
        snapshot = _snapshot()
    except Exception:
        snapshot = None
    result = {}
    for proxy in dict.fromkeys(proxies):
        try:
            result[proxy] = _route(_canonical(proxy), snapshot)
        except (KeyError, TypeError, ValueError, AttributeError):
            result[proxy] = _route(_canonical(proxy), None)
    return result


def _cached_status(record, now):
    """Same-route status blocking automatic measurement, or None when due."""
    failures = record.get("failures", 0)
    if failures >= 2 and record.get("transient") is not True:
        return "stopped"
    age = now - record.get("attempted_at", 0)
    if failures:
        return "error" if age < TTL * min(failures, 4) else None
    if 0 <= age < TTL:
        return "ok" if record.get("ip") else "error"
    return None


def _view(route, record, now):
    result = {k: v for k, v in route.items() if k != "eligible"}
    same = record.get("fingerprint") == route["fingerprint"]
    result.update(ip="", measured_at=0.0, status="unknown")
    if route["eligible"]:
        status = _cached_status(record, now) if same else None
        if status == "stopped":
            result.update(status=status, error="连续两次失败，自动测量已停止；可手动重测")
        elif status == "ok":
            result.update(ip=record["ip"], measured_at=record["measured_at"], status=status)
            if route["mode"] in ("rule", "multi") and record.get("observation"):
                result.update(record["observation"])
        elif status == "error":
            result.update(status=status, error="探测失败，冷却中")
        else:
            result.update(status="expired" if same and record else "unmeasured",
                          error="测量已过期" if same and record else "尚无当前路由测量")
    result["limitation"] = ("仅探测目标，不代表模型目标"
                            if route["mode"] in ("rule", "multi")
                            else "目标限定观测")
    result["airport"] = display_label(result.get("airport"), "未知机场")
    result["node"] = display_label(result.get("node"), "未知节点")
    result["text"] = "%s / %s / IP %s" % (
        result["airport"], result["node"], result["ip"] or "未知")
    return result


def _connection_chain(inbound_port, source_port, host):
    """Correlate only this probe's live socket; no rule/MATCH guesses."""
    try:
        cores, _names = _snapshot()
        owner = _owner(cores, inbound_port)
        if owner is None:
            return []
        request = owner[1][4]  # snapshot can omit an offline core
        data = request("GET", "/connections", timeout=2)[1]
    except Exception:
        return []
    matches = []
    for connection in data.get("connections", []):
        metadata = connection.get("metadata", {})
        if (str(metadata.get("inboundPort")) == str(inbound_port)
                and str(metadata.get("sourcePort")) == str(source_port)
                and str(metadata.get("host", "")).lower().rstrip(".") == host):
            matches.append(connection.get("chains") or [])
    return matches[0] if len(matches) == 1 else []


def _observation(chain, inbound_port):
    if not chain:
        return {}
    try:
        cores, names = _snapshot()
        owner = _owner(cores, inbound_port)
    except Exception:
        owner = None
        names = ()
    terminal = chain[0]
    core_names = names[owner[0]] if owner is not None and owner[0] < len(names) else {}
    airport, node = core_names.get(terminal, ("未知机场", terminal))
    if terminal == "DIRECT":
        airport, node = "直连", "DIRECT"
    return {"airport": pm.clean(airport), "node": pm.clean(node),
            "chain": [pm.clean(x) for x in chain],
            "route_scope": "探测目标连接实测链"}


def _measure(proxy):
    # One endpoint/request, bounded timeout, no redirect or environment fallback.
    proxy = _canonical(proxy)
    target = urllib.parse.urlsplit(TARGET)
    parsed = urllib.parse.urlsplit(proxy) if proxy else target
    cls = http.client.HTTPSConnection if parsed.scheme == "https" else http.client.HTTPConnection
    connection = cls(parsed.hostname, parsed.port, timeout=TIMEOUT)
    try:
        connection.connect()
        source_port = connection.sock.getsockname()[1]
        headers = {"Host": target.hostname, "Connection": "keep-alive"}
        if proxy and parsed.username:
            auth = "%s:%s" % (urllib.parse.unquote(parsed.username),
                               urllib.parse.unquote(parsed.password or ""))
            headers["Proxy-Authorization"] = "Basic " + base64.b64encode(auth.encode()).decode("ascii")
        connection.request("GET", TARGET if proxy else (target.path or "/"), headers=headers)
        response = connection.getresponse()
        try:
            chain = _connection_chain(parsed.port, source_port, target.hostname) if proxy else []
            if response.status != 200:
                raise ValueError("probe_http_status")
            ip = str(ipaddress.ip_address(response.read(128).decode("ascii").strip()))
            return ip, chain
        finally:
            response.close()
    finally:
        connection.close()


def _probe_locked(proxies, explicit=False):
    cache = _read_cache()
    for proxy in dict.fromkeys(_canonical(p) for p in proxies):
        route = _routes([proxy])[proxy]
        key = _key(proxy)  # Never persist proxy credentials.
        old = cache.get(key, {})
        same = old.get("fingerprint") == route["fingerprint"]
        now = time.time()
        if not route["eligible"] or (not explicit and same and _cached_status(old, now)):
            continue
        record = {"fingerprint": route["fingerprint"], "attempted_at": now,
                  "measured_at": 0, "ip": "", "error": "", "failures": 0}
        try:
            measured = _measure(proxy)
            ip, chain = measured if isinstance(measured, tuple) else (measured, [])
            after = _routes([proxy])[proxy]
            if after["fingerprint"] != route["fingerprint"]:
                raise RuntimeError("route_changed")
            record.update(ip=ip, measured_at=time.time())
            if route["mode"] in ("rule", "multi"):
                record["observation"] = _observation(chain, urllib.parse.urlsplit(proxy).port)
        except Exception as exc:
            # Only extend a streak known to consist entirely of transient failures.
            failures = old.get("failures", 0) if same and not explicit else 0
            transient = isinstance(exc, (TimeoutError, ConnectionResetError,
                                         ConnectionAbortedError, BrokenPipeError))
            record.update(error="探测失败", failures=failures + 1,
                          transient=transient and (not failures or old.get("transient") is True))
        cache[key] = record
        pm._atomic_json(CACHE, cache)


def _schedule(proxies):
    with _lock() as acquired:
        if not acquired:
            return
        marker = CACHE.with_suffix(".launch")
        try:
            if time.time() - marker.stat().st_mtime < 3:
                return
        except OSError:
            pass
        marker.touch()
        # Pipe payload rather than command line: authenticated proxy URLs are private.
        flags = subprocess.CREATE_NO_WINDOW if os.name == "nt" else 0
        child = subprocess.Popen([sys.executable, str(Path(__file__).resolve()), "--worker"],
                                 stdin=subprocess.PIPE, stdout=subprocess.DEVNULL,
                                 stderr=subprocess.DEVNULL, creationflags=flags)
        child.stdin.write(json.dumps(proxies).encode("utf-8"))
        child.stdin.close()


def egress_statuses(proxies: list[str], probe: bool = False) -> dict[str, dict]:
    routes = _routes(proxies)
    cache = _read_cache()
    now = time.time()
    result = {p: _view(r, cache.get(_key(p), {}), now) for p, r in routes.items()}
    pending = [p for p, r in routes.items() if r["eligible"] and result[p]["status"] in ("expired", "unmeasured")]
    if probe and pending:
        try:
            _schedule(pending)
            for p in pending:
                result[p]["status"] = "probing"
        except OSError:
            pass
    return result


def refresh_statuses(proxies: list[str]) -> dict[str, dict]:
    """Refresh on a bridge worker, respecting TTL, shared lock and failure stop.

    Unlike the manual probe, this never forces another attempt. Unlike the UI
    scheduler, it returns the completed observation rather than a pending view.
    """
    with _lock() as acquired:
        if acquired:
            _probe_locked(proxies)
    return egress_statuses(proxies)


def probe_statuses(proxies: list[str]) -> dict[str, dict]:
    """Explicit user request; busy workers are not interrupted or duplicated."""
    with _lock() as acquired:
        if acquired:
            _probe_locked(proxies, explicit=True)
    return egress_statuses(proxies)


if __name__ == "__main__" and sys.argv[1:] == ["--worker"]:
    requested = json.load(sys.stdin)
    # Parent releases dispatch lock just after writing stdin.
    for _ in range(20):
        with _lock() as acquired:
            if acquired:
                _probe_locked(requested)
                break
        time.sleep(0.1)
