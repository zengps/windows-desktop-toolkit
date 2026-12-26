#!/usr/bin/env python3
"""exitboard -- console and manager for the per-account exit ports.

WHAT IT IS
----------
One screen that joins the 18081-18090 port table across everything that
consumes it, so a mismatch is visible instead of being discovered when an
account gets banned. It answers "who is sitting on which exit right now, and
does every consumer agree" without anyone having to query four systems by hand.

WHAT IT IS NOT
--------------
It never toggles an account and never touches a gateway database: turning an
account on or off stays a manual owner action (see .omp\\RULES.md). The overview
at / is still strictly read-only.

THE MANAGER AT /manage
----------------------
Pool editing lives on its own page. Drag and drop only edits a draft file; the
exit groups and the running core change on one explicit route, and only after
the candidate passes every subscription's config check. See pool_manager.py.

DESKTOP CONFIRMATION AND LATENCY
--------------------------------
The desktop shortcut runs bin/ExitBoard.exe (build with build.cmd). Applying a
saved draft requires one OK/Cancel dialog, not a typed word; both desktop and
web send JSON confirm=true. Validation, revision checks and rollback still run.

The new desktop's fast-latency command measures the filtered nodes through
an isolated core, without querying IPs. Scheduled and manual joint refreshes
get delays first, then check IPs serially using the same node identities and
sample timestamps. Legacy refresh still pairs each delay with its IP.

latency_ms/latency_at/latency_error are display-only observations, separate from
the full admission measurement (median/ok/measured_at). The newer observation
is displayed; failures and unmeasured rows are explicit, with dates in tooltips.
Only changed rows update, preserving selection and scroll position. A missing
response is not a dead-node verdict and never silently removes a pool member.

SOURCES (all read-only)
-----------------------
  intent      private pool.js EXITS table       the declared pairing
  pool        private pool.js POOL block        the node definitions it carries
  registry    private pool-registry.json         label -> endpoint, observations
  core        private mihomo controller         live groups + selection
  loaded      private runtime.yaml listeners    what the private core loaded
  sockets     private loopback listeners         is the private port really open
  Magpie      ~/.config/magpie/providers.json    provider -> proxy port
  AxonHub     axonhub.db channels.settings.proxy channel -> proxy url
  fpbrowser   config\\*.json, profiles\\*\\account.json account -> proxy_ref

Secrets are never read into the report: no api_key, no token, no password,
header, or full upstream URL is selected, and no credential value is rendered.
Account names come from third parties, so they pass through clean(), which
escapes invisible characters.


CURRENT EXIT OBSERVATIONS
-------------------------
The desktop and web auto-refresh use egress_status.py's cross-process cache.
One finite worker probes one trusted target serially, with a 120-second TTL.
Route changes invalidate observations. Only timeouts and disconnects allow
another automatic probe after two failures, on a refresh after capped backoff.
Manual measurement can retry. Rule routing is explicitly target-scoped, never
evidence of a model endpoint's route. collect(probe=False) never probes.
The overview command accepts auto_probe=false for read-only offline collection.
For rule mode, only a live connection matching inbound/source port and probe
host supplies the observed node chain. Missing evidence stays unknown.

USAGE
    python board.py                  text report, exit 0 clean / 1 findings
    python board.py --probe          same, plus measure every port's exit IP
    python board.py --serve          local web view on 127.0.0.1:18899
    python board.py --serve --open   also open it in the default browser
    python board.py --serve --port N same, on another port (18899 already busy)

The server binds loopback only, so it carries no authentication: the mutating
routes are reachable by anything running as this user, which is the same trust
level as editing the files by hand. Cross-origin POSTs are refused so a page in
the browser cannot drive them. Nothing served is secret (ports, names, node
labels), and no credential value is ever rendered.
"""
from __future__ import annotations

import argparse
import errno
import hashlib
import http.server
import urllib.parse
import json
import re
import sqlite3
import sys
import threading
import time
import unicodedata
import webbrowser
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
import pool_manager       # noqa: E402  (same directory, after sys.path)
import egress_status

# Overview requests use the private backend only; no legacy Verge fallback.
pm = pool_manager

for _stream in (sys.stdout, sys.stderr):
    try:
        _stream.reconfigure(encoding="utf-8", errors="replace")
    except (AttributeError, ValueError):
        pass

HOST = "127.0.0.1"
PORT = 18899

# The shared main inbound accepts many accounts by design. Direct providers
# do not use a local inbound at all.
MAIN_PORT = 7897

RUNTIME = pm.RUNTIME
SCRIPT_JS = pm.SCRIPT
NEW_INSTANCE = pm.independent_runtime.DATA.name.casefold() == "exitboard-new"

# Stable label -> airport for the pooled nodes. Written by
# any\scripts\build-pool.py; the labels in the EXITS table are meaningless
# without it.
POOL_REGISTRY = pool_manager.independent_runtime.REGISTRY

MAGPIE_PROVIDERS = Path.home() / ".config" / "magpie" / "providers.json"
AXON_DB = Path(r"D:\APP\axonhub\data\axonhub.db")
FPB = Path(r"E:\OMP\签到\fpbrowser")

# Only the private backend is a service dependency of this overview.
SERVICES: list[tuple[str, int, str]] = []

# clean() shows invisible characters (controls, format and bidi marks, line
# separators) as [U+XXXX]; everything else passes through unchanged.
HIDDEN = {"Cc", "Cf", "Cs", "Zl", "Zp"}

# Exit observations and probe policy live in egress_status.py.

# mihomo's /proxies mixes policy groups and individual nodes in one map; only
# these types are groups.
GROUP_TYPES = ("Selector", "Fallback", "URLTest", "LoadBalance", "Relay")


def clean(s: str) -> str:
    return "".join(c if (c in "\t\n\r" or unicodedata.category(c) not in HIDDEN)
                   else "[U+%04X]" % ord(c) for c in str(s or ""))


def port_open(port: int, timeout: float = 0.35) -> bool:
    """Whether the private backend process owns this loopback listener."""
    try:
        return port in pm.independent_runtime.listening_ports()
    except (OSError, RuntimeError, ValueError):
        return False


# ---------------------------------------------------------------- intent

def exit_display(index: int) -> str:
    """The name a person reads for exit N. The machine key stays exit-NN.

    Clash group names, listener names and the readback in pool_manager.py all
    key off exit-NN; only what is shown changes. Numbered by position in the
    EXITS table, which is also the port order.
    """
    return "出口%d" % index


def group_display(group: str) -> str:
    """Human name for a group name, for ports that are not in EXITS.

    A port can be loaded from a listener without a row in the table; its group
    is still one of the exit groups, so it gets the same reading.
    """
    hit = re.match(r"^exit-0*(\d+)$", group or "")
    return exit_display(int(hit.group(1))) if hit else (group or "")


def read_exits():
    try:
        rows = pm.parse_exits(SCRIPT_JS.read_text(encoding="utf-8-sig"))
        return [{"group": group, "display": exit_display(int(group.split("-")[1])),
                 "account": clean(account), "port": port, "nodes": members}
                for group, account, port, members in rows], ""
    except (OSError, ValueError):
        return [], "无法读取 private pool.js 的 EXITS 表"


def read_pool() -> tuple[dict, str]:
    """Read the private pool.js node inventory and independent registry."""
    pool = {"airports": {}, "nodes": {}, "pooled": [], "stale": []}
    if POOL_REGISTRY.exists():
        try:
            reg = json.loads(POOL_REGISTRY.read_text(encoding="utf-8"))
        except Exception as exc:
            return pool, "读池子登记表失败：" + clean(str(exc))[:120]
        pool["airports"] = {str(k): clean(v)
                            for k, v in (reg.get("airports") or {}).items()}
        pool["nodes"] = reg.get("nodes") or {}
    if not SCRIPT_JS.exists():
        return pool, ""
    text = SCRIPT_JS.read_text(encoding="utf-8", errors="replace")
    try:
        pooled = {node["name"]: endpoint_hash(node) for node in pm.parse_pool(text)}
    except ValueError:
        return pool, "private pool.js 的 POOL 表格式无效"
    pool["pooled"] = sorted(pooled)
    if not pooled:
        return pool, ""
    live, err = live_endpoints()
    if err:
        return pool, err
    pool["stale"] = sorted(l for l, h in pooled.items() if h not in live)
    return pool, ""


def live_endpoints() -> tuple[set[str], str]:
    """Endpoint hashes of every node the builder sees, overrides merged.

    sync_inventory(write=False) through pool_manager: reads the private source
    catalog and cached profiles, and writes nothing.
    """
    try:
        _builder, inventory = pool_manager._inventory()
    except Exception as exc:
        return set(), "读订阅节点清单失败：" + clean(type(exc).__name__)
    return ({endpoint_hash(node)
             for rows in (inventory.get("airports") or {}).values()
             if isinstance(rows, dict)
             for node in rows.values() if isinstance(node, dict)}, "")


def pool_view(pool: dict, exits: list[dict]) -> dict:
    """Decode the pool for reading: slots, inventory, and outage exposure.

    Labels alone say nothing, and the interesting facts are relations: which
    endpoint sits in which slot, how many independent exits an airport can
    actually supply (its nodes often share one address), and what a whole airport
    going down would cost each account.
    """
    nodes = pool["nodes"]
    used = {}
    for spec in exits:
        for pos, label in enumerate(spec["nodes"], start=1):
            used.setdefault(label, []).append((spec["port"], pos, spec.get("display", "")))

    inventory = []
    for label in sorted(nodes):
        row = nodes[label]
        air = str(row.get("airport", ""))
        positions = used.get(label, [])
        slot = positions[0] if positions else None
        inventory.append({
            "label": label,
            "airport": air,
            "airport_name": pool["airports"].get(air, air),
            "name": display_name(row.get("name")),
            "server": str(row.get("server") or ""),
            "median": row.get("median"),
            "ok": row.get("ok"),
            "worst": row.get("max"),
            "egress": str(row.get("egress") or ""),
            "measured_at": str(row.get("measured_at") or ""),
            "positions": [{"port": p, "position": pos, "exit": shown} for p, pos, shown in positions],
            "port": slot[0] if slot else 0,
            "position": slot[1] if slot else 0,
            # The exit this endpoint serves, named the way a person reads it.
            "exit": slot[2] if slot else "",
            "stale": label in pool["stale"],
        })

    per_air = {}
    for item in inventory:
        acc = per_air.setdefault(item["airport"], {
            "airport": item["airport"], "name": item["airport_name"],
            "label": item["label"][0], "endpoints": 0, "alive": 0,
            "ips": set(), "used": 0})
        acc["endpoints"] += 1
        if item["ok"] == 3:
            acc["alive"] += 1
            if item["egress"]:
                acc["ips"].add(item["egress"])
        if item["port"]:
            acc["used"] += 1
    airports = []
    for acc in sorted(per_air.values(), key=lambda a: a["label"]):
        acc["exits"] = len(acc.pop("ips"))
        airports.append(acc)

    # What one airport going down costs: a url-test group keeps working while
    # any member is up, so the number that matters per exit is how many
    # members survive.
    outage = []
    for acc in airports:
        left = []
        for spec in exits:
            keep = [l for l in spec["nodes"]
                    if str(nodes.get(l, {}).get("airport", "")) != acc["airport"]]
            left.append((spec["port"], len(keep), len(spec["nodes"])))
        worst = min([n for _, n, _ in left] or [0])
        outage.append({"airport": acc["airport"], "name": acc["name"],
                       "worst": worst,
                       "offline": [p for p, n, _ in left if n == 0],
                       "hit": [p for p, n, full in left if n < full]})

    slots = [dict(item, **position) for item in inventory for position in item["positions"]]
    slots.sort(key=lambda i: (i["port"], i["position"]))
    return {
        "airports": airports,
        "outage": outage,
        "slots": slots,
        "inventory": inventory,
        "summary": {
            "endpoints": len(inventory),
            "alive": sum(1 for i in inventory if i["ok"] == 3),
            "exits": len({i["egress"] for i in inventory
                          if i["ok"] == 3 and i["egress"]}),
            "used": len(slots),
            "used_ips": len({i["egress"] for i in slots if i["egress"]}),
            "stale": len(pool["stale"]),
            "measured_at": max([i["measured_at"] for i in inventory] or [""]),
        },
    }


def endpoint_hash(node: dict) -> str:
    """Identity of a node: its whole definition minus the display name.

    Same rule as any\\scripts\\build-pool.py, so the two agree on what counts as
    the same endpoint. server:port would not do: three of the four airports put
    many nodes on one host and separate them by uuid / SNI / path.
    """
    body = {k: v for k, v in node.items() if k != "name"}
    blob = json.dumps(body, ensure_ascii=True, sort_keys=True)
    return hashlib.sha1(blob.encode("utf-8")).hexdigest()[:16]


def display_name(name: str) -> str:
    """Node name fit to read: the [U+XXXX] markers clean() leaves are noise here.

    Older registry entries hold the airports' flag and symbol decorations as
    [U+XXXX] escapes; dropping the markers leaves the part a human reads.
    """
    out = re.sub(r"(?:\[U\+[0-9A-F]{4,6}\])+", "", clean(name))
    return re.sub(r"\s{2,}", " ", out).strip(" -|")







def read_loaded_listeners() -> dict[int, dict]:
    """Private runtime listeners, but only when the private core owns them."""
    try:
        owned = pm.independent_runtime.listening_ports()
    except (OSError, RuntimeError, ValueError):
        return {}
    if not owned or not RUNTIME.exists():
        return {}
    out: dict[int, dict] = {}
    try:
        import yaml
        data = yaml.safe_load(RUNTIME.read_text(encoding="utf-8",
                                                errors="replace")) or {}
    except Exception:
        return out
    for item in (data.get("listeners") or []):
        if (isinstance(item, dict) and isinstance(item.get("port"), int)
                and item["port"] in owned):
            out[item["port"]] = {"name": str(item.get("name") or ""),
                                 "proxy": str(item.get("proxy") or ""),
                                 "listen": str(item.get("listen") or ""),
                                 "type": str(item.get("type") or "")}
    return out
# ---------------------------------------------------------------- live core

def _runtime_control():
    return pm.independent_runtime.controller_endpoint()


def core_get(path, timeout=6):
    """Read the private core controller; status never starts a process."""
    return pm.core_request("GET", path, timeout=timeout)[1]


def read_core() -> tuple[dict, str]:
    """Live selection state, keyed by group and node name.

    A url-test group's own history stays empty: the health checks stamp the
    members, per test URL (`extra`). So a group's delay is the last check of
    the member it is serving, read for the group's own test URL, which is the
    number url-test itself compares. Node entries keep their health per URL
    too, for group_members().
    """
    try:
        proxies = core_get("/proxies").get("proxies", {})
    except Exception as exc:
        return {}, "读核心失败：" + clean(str(exc))[:160]
    out = {}
    for name, entry in proxies.items():
        out[name] = {
            "type": entry.get("type", ""),
            "now": entry.get("now") or "",
            "all": list(entry.get("all") or []),
            "test_url": str(entry.get("testUrl") or ""),
            "alive": bool(entry.get("alive", True)),
            "delay": _last_delay(entry.get("history")),
            "checks": {str(url): (bool(state.get("alive", True)),
                                  _last_delay(state.get("history")))
                       for url, state in (entry.get("extra") or {}).items()
                       if isinstance(state, dict)},
        }
    # Only entries without `now` (the nodes) are read here, and only entries
    # with one are rewritten, so the order of this loop cannot matter.
    for name, entry in out.items():
        if entry["now"]:
            entry["delay"] = _served_delay(out, name)
    return out, ""


def _last_delay(history) -> int:
    last = history[-1] if isinstance(history, list) and history else None
    delay = last.get("delay") if isinstance(last, dict) else 0
    return delay if isinstance(delay, int) and delay > 0 else 0


def _health(entry: dict, url: str) -> tuple[bool, int]:
    """(alive, last delay) of one entry as the health check on `url` saw it.

    The top-level pair is whichever URL tested last (a manual delay test
    included), so the group's own URL wins when the core has it.
    """
    return entry["checks"].get(url) or (entry["alive"], entry["delay"])


def _served_delay(core: dict, group: str) -> int:
    """Delay of the node a group is serving now, following nested groups."""
    url, name, seen = core[group]["test_url"], group, set()
    while core.get(name, {}).get("now") and name not in seen:
        seen.add(name)
        name = core[name]["now"]
    entry = core.get(name)
    if entry is None or entry["now"]:   # member missing, or a selection loop
        return 0
    return _health(entry, url)[1]


def group_members(core: dict, group: str) -> list[dict]:
    """Each member of a policy group as that group's health check sees it.

    A member the reply does not carry is unknown (None), not dead.
    """
    live = core.get(group) or {}
    rows = []
    for label in live.get("all") or []:
        entry = core.get(label)
        alive, delay = _health(entry, live["test_url"]) if entry else (None, 0)
        rows.append({"label": label, "alive": alive, "delay": delay})
    return rows


# ---------------------------------------------------------------- consumers

def _magpie_port(proxy: object) -> int | None:
    """Zero means explicit direct; never join a remote proxy by port alone."""
    if not isinstance(proxy, str):
        return None
    if proxy == "direct":
        return 0
    try:
        parsed = urllib.parse.urlsplit(proxy)
        if (parsed.scheme in ("http", "https") and
                parsed.hostname in ("127.0.0.1", "localhost", "::1")):
            return parsed.port or None
    except ValueError:
        return None
    return None


def read_magpie() -> tuple[list[dict], str]:
    """Project local assignments only. Never forward the raw provider or URL."""
    try:
        data = json.loads(MAGPIE_PROVIDERS.read_text(encoding="utf-8-sig"))
    except OSError:
        return [], "无法读取 Magpie 的 providers.json"
    except (ValueError, RecursionError):
        return [], "Magpie 的 providers.json 格式无效"
    providers = data.get("providers") if isinstance(data, dict) else None
    if not isinstance(providers, list):
        return [], "Magpie 配置缺少 providers 列表"

    rows = []
    for item in providers:
        if not isinstance(item, dict):
            continue
        pid, name = item.get("id"), item.get("name")
        off = item.get("off", False)
        port = _magpie_port(item.get("proxy"))
        if (port is None or not isinstance(off, bool) or not isinstance(pid, str)
                or not re.fullmatch(r"[\w.-]+", pid) or pid.lower().startswith("sk-")):
            continue
        # Do not stringify structured settings or display URLs or credentials
        # accidentally pasted into a label. The stable ID is sufficient then.
        if not isinstance(name, str) or re.search(r"[:\r\n\t]|\b(?:bearer\s|sk-)", name, re.I):
            name = ""
        rows.append({"id": pid, "name": clean(name).strip() or pid,
                     "enabled": not off, "port": port})
    skipped = len(providers) - len(rows)
    return rows, ("Magpie 有 %d 条配置无效或不是本机代理，未计入出口。" % skipped
                  if skipped else "")


def read_axonhub() -> tuple[list[dict], str]:
    """AxonHub channels and the proxy url each one is pinned to.

    Live rows are deleted_at = 0 here, not NULL: filtering on NULL returns
    nothing and reads as "no channels configured".
    """
    if not AXON_DB.exists():
        return [], "AxonHub 库不存在：" + str(AXON_DB)
    rows = []
    try:
        conn = sqlite3.connect("file:%s?mode=ro" % AXON_DB.as_posix(),
                               uri=True, timeout=5)
        try:
            cur = conn.execute(
                "SELECT id, name, status, settings FROM channels "
                "WHERE deleted_at = 0 ORDER BY id")
            for cid, name, status, settings in cur.fetchall():
                url = ""
                if settings:
                    try:
                        blob = settings.decode("utf-8", "replace") if isinstance(
                            settings, (bytes, bytearray)) else str(settings)
                        proxy = (json.loads(blob) or {}).get("proxy") or {}
                        url = str(proxy.get("url") or "")
                    except ValueError:
                        url = ""
                try:
                    parsed = urllib.parse.urlsplit(url)
                    port = parsed.port or 0
                    host = parsed.hostname or ""
                    if ":" in host:
                        host = "[" + host + "]"
                    url = (parsed.scheme + "://" + host + (":" + str(port) if port else "")) if host else ""
                except ValueError:
                    url, port = "", 0
                rows.append({"id": cid, "name": clean(name).strip(),
                             "status": status, "url": url, "port": port})
        finally:
            conn.close()
    except Exception as exc:
        return [], "读 AxonHub 失败：" + clean(str(exc))[:160]
    return rows, ""


def read_fpbrowser() -> tuple[list[dict], list[str], str]:
    """fpbrowser accounts and their proxy_ref, plus its own declared table."""
    notes: list[str] = []
    cfg = FPB / "config"
    if not cfg.exists():
        return [], notes, "fpbrowser 目录不存在：" + str(FPB)
    try:
        proxies = json.loads((cfg / "proxies.json").read_text(
            encoding="utf-8")).get("proxies", {})
    except Exception as exc:
        return [], notes, "读 fpbrowser 代理表失败：" + clean(str(exc))[:120]
    ref_port: dict[str, int] = {}
    for ref, entry in proxies.items():
        hit = re.search(r":(\d+)\s*$", str((entry or {}).get("server") or ""))
        if hit:
            ref_port[ref] = int(hit.group(1))
    rows = []
    try:
        ids = json.loads((cfg / "accounts.json").read_text(
            encoding="utf-8")).get("accounts", [])
    except Exception:
        ids = []
    for acct_id in ids:
        meta_path = FPB / "profiles" / str(acct_id) / "account.json"
        ref, display = "", ""
        if meta_path.exists():
            try:
                meta = json.loads(meta_path.read_text(encoding="utf-8"))
                ref = str(meta.get("proxy_ref") or "")
                display = clean(meta.get("display_name") or "").strip()
            except Exception:
                pass
        rows.append({"id": clean(str(acct_id)), "display": display,
                     "ref": ref, "port": ref_port.get(ref, 0)})

    return rows, notes, ""


# ---------------------------------------------------------------- exit ip

def measure_many(ports: list[int]) -> tuple[dict[int, tuple[str, str]], list[int]]:
    """Measure exit IPs and name the ports this call could not measure.

    probe_statuses() never starts a second measurement: when another worker
    holds the shared lock it returns the previous view, which either looks like
    a finished measurement or like a fresh failure. So the returned statuses
    alone cannot tell "skipped" from "measured"; the cache record's
    attempted_at is compared with the moment this call started. A route that
    cannot be measured at all (status "unknown") is not a lock skip and is
    never reported as one.
    """
    proxies = {port: "http://%s:%d" % (HOST, port) for port in ports}
    start = time.time()
    statuses = egress_status.probe_statuses(list(proxies.values()))
    attempted = _attempted_at(list(proxies.values()))
    found, skipped = {}, []
    for port, proxy in proxies.items():
        status = statuses[proxy]
        found[port] = (status["ip"], status["error"])
        if status.get("status") == "unknown":
            continue
        if attempted is not None and attempted.get(proxy, 0.0) < start:
            skipped.append(port)
    return found, skipped


def _attempted_at(proxies: list[str]) -> dict[str, float] | None:
    """When each route was last attempted, from the shared observation cache.

    A failed probe leaves measured_at at 0, so the status view cannot say
    whether this call tried; the cache record it writes can. Read-only. None
    means the cache could not be read, and then nothing is called skipped
    rather than guessing.
    """
    try:
        cache = egress_status._read_cache()
        key = egress_status._key
        out = {}
        for proxy in proxies:
            record = cache.get(key(proxy)) or {}
            try:
                out[proxy] = float(record.get("attempted_at") or 0.0)
            except (TypeError, ValueError):
                out[proxy] = 0.0
        return out
    except Exception:
        return None


# ---------------------------------------------------------------- snapshot

def collect(probe: bool = False) -> dict:
    exits, exits_err = read_exits()
    pool, pool_err = read_pool()
    loaded = read_loaded_listeners()
    core, core_err = read_core()
    magpie, magpie_err = read_magpie()
    axon, axon_err = read_axonhub()
    fpb, fpb_notes, fpb_err = read_fpbrowser()

    declared_ports = {e["port"] for e in exits}
    instance_ports = declared_ports | set(loaded)
    if NEW_INSTANCE:
        # Consumer configs are shared with the old installation. Join them
        # to our exits; a consumer alone is not a listener on this instance.
        magpie = [r for r in magpie if r["port"] in instance_ports]
        axon = [r for r in axon if r["port"] in instance_ports]
        fpb = [r for r in fpb if r["port"] in instance_ports]
    else:
        instance_ports.update(r["port"] for consumers in (magpie, axon, fpb)
                              for r in consumers if r["port"])

    rows = []
    for port in sorted(instance_ports):
        spec = next((e for e in exits if e["port"] == port), None)
        group = (spec or {}).get("group") or (loaded.get(port, {}).get("proxy")
                                             or "")
        live = core.get(group, {}) if group else {}
        members = live.get("all") or (spec or {}).get("nodes") or []
        now = live.get("now") or ""
        rows.append({
            "shared": port == MAIN_PORT,
            "port": port,
            "group": group,
            # What a person reads for this exit. The group name stays for
            # joining against the core, the config and pool_manager.py.
            "display": (spec or {}).get("display") or group_display(group),
            "account": (spec or {}).get("account", ""),
            "declared": spec is not None,
            "loaded": port in loaded,
            "listening": port_open(port),
            "nodes": list((spec or {}).get("nodes") or []),
            "members": list(members),
            "now": now,
            "position": (members.index(now) + 1) if now in members else 0,
            # The delay comes from the member being served; a url-test group's
            # own history stays empty (read_core folds that in).
            "delay": live.get("delay", 0),
            # Per-member health from the same reply: "which slot it is on"
            # says nothing under url-test, "is that member alive" does.
            "members_live": group_members(core, group) if group else [],
            "magpie": [r for r in magpie if r["port"] == port],
            "axon": [r for r in axon if r["port"] == port],
            "fpb": [r for r in fpb if r["port"] == port],
            "exit_ip": "",
            "exit_err": "",
            # When the measurement was taken. A url-test group can switch
            # members at any time, so a measured IP is only true for the
            # moment it ran and the page must say how old it is.
            "exit_at": 0.0,
        })

    attach_egress(rows, probe=probe)

    snap = {
        "at": time.time(),
        "probed": any(row["exit_ip"] for row in rows),
        "rows": rows,
        "exits": exits,
        "pool": pool_view(pool, exits),
        # Only policy groups, not every node entry: /proxies returns both, and
        # counting nodes made this read "103 组" when the core has 42.
        "core_groups": sum(1 for v in core.values() if v["type"] in GROUP_TYPES),
        "services": [{"name": n, "port": p, "note": note, "up": port_open(p)}
                     for n, p, note in SERVICES],
        "magpie_all": magpie,
        "axon_all": axon,
        "fpb_all": fpb,
        "errors": [e for e in (exits_err, core_err, magpie_err, axon_err,
                               fpb_err, pool_err) if e],
        "notes": list(fpb_notes),
    }
    snap["findings"] = audit(snap)
    return snap


def attach_egress(rows: list[dict], probe: bool = False) -> None:
    proxies = ["http://%s:%d" % (HOST, row["port"]) for row in rows]
    statuses = egress_status.egress_statuses(proxies, probe=probe)
    for row, proxy in zip(rows, proxies):
        status = statuses[proxy]
        # No observation (or an expired one) is not a failed network request.
        probe_error = status["error"] if status["status"] in ("error", "stopped") else ""
        row.update(egress=status, exit_ip=status["ip"], exit_err=probe_error,
                   exit_at=status["measured_at"])


def audit(snap: dict) -> list[dict]:
    """Everything worth acting on. Ordered worst first.

    A board that only displays makes the reader do the correlating. These are
    the specific shapes that have actually cost something before.
    """
    out: list[dict] = []

    def add(level: str, text: str) -> None:
        out.append({"level": level, "text": text})

    for err in snap["errors"]:
        add("bad", err)


    pool = snap["pool"]
    stale = [i["label"] for i in pool["inventory"] if i["stale"]]
    if stale:
        add("warn", "池子里 %s 的节点定义已经不在任何订阅里了（机场换了凭据或下架）。"
                    "这些成员在配置里还占着位，但连不通，url-test 会不声不响跳过去。"
                    "重新生成：python any\\scripts\\build-pool.py --emit --keep-current"
            % "、".join(stale))

    known = {i["label"] for i in pool["inventory"]}
    unknown = sorted({n for spec in snap["exits"] for n in spec["nodes"]
                      if re.match(r"^[A-Z]\d{2,}$", n) and n not in known})
    if unknown:
        add("bad", "EXITS 用了 %s，但池子登记表里没有这些标签。"
                   "手改过表就会这样，成员会在建配置时被过滤掉、端口少一层。"
            % "、".join(unknown))

    stamp = pool["summary"]["measured_at"]
    if pool["slots"] and stamp:
        try:
            # Registry stamps are ISO datetimes (older rows: bare dates); the
            # date part is enough for a day count.
            age = (time.time() - time.mktime(time.strptime(stamp[:10], "%Y-%m-%d")))
            days = int(age // 86400)
        except ValueError:
            days = 0
        if days > 14:
            add("info", "池子的实测数字是 %s 的，已经 %d 天。节点快慢会漂，"
                        "据它重排前先在管理页重新检测所选节点。"
                % (stamp, days))

    for row in pool["outage"]:
        if row["offline"]:
            # Reminder, not a defect: the owner knowingly runs single-airport
            # exits (7-10 all sit on D63), so this must never veto the board.
            add("info", "%s 整家挂掉会让 %s 这些端口一个成员都不剩，那些号直接离线。"
                        "这是当前有意选的布局；想加冗余再重新生成。"
                % (row["name"], "、".join(str(p) for p in row["offline"])))

    # Any member in use that has no measured exit IP: under url-test every
    # slot can become the serving one, so this is not a "backup" property.
    thin = sorted({i["label"] for i in pool["slots"] if not i["egress"]})
    if thin:
        add("info", "在用的 %s 还没有历史出口 IP，撞不撞别人现在看不出来。"
                    "共享出口 IP 是允许的，想看清楚再跑 "
                    "any\\scripts\\probe-exit-ip.py --alive --run。"
            % "、".join(thin))

    node_use: dict[str, list[str]] = {}
    for spec in snap["exits"]:
        for pos, node in enumerate(spec["nodes"], start=1):
            node_use.setdefault(node, []).append(
                "%s#%d" % (spec.get("display") or spec["group"], pos))
    for node, where in sorted(node_use.items()):
        if len(where) > 1:
            add("info", "节点 %s 用于多个出口（%s），符合允许共享节点的配置。"
                % (node, "、".join(where)))

    for row in snap["rows"]:
        port, group = row["port"], row["group"]
        # Findings are read by a person: name the exit, not the group key.
        shown = row["display"] or group
        # Many consumers sharing 7897 is expected, not an assignment conflict.
        if row["shared"]:
            continue

        if row["declared"] and not row["listening"]:
            add("bad", "%d 声明了但没在监听。%s 现在出不去，"
                       "多半是当前订阅缺 %s 这些节点。"
                % (port, row["account"] or "这个号",
                   " / ".join(row["nodes"]) or "配套"))
        if row["listening"] and not row["declared"]:
            add("warn", "%d 在独立核心监听却不在 pool.js 的 EXITS 表里，来历不明的入站端口。" % port)
        if row["declared"] and not row["loaded"]:
            add("info", "%d 在草稿中但尚未由独立核心载入；需显式应用候选。" % port)
        if group and not row["members"]:
            add("bad", "%s 一个成员都没有。核心启动时会直接报 "
                       "`use` or `proxies` missing。" % shown)
        # url-test picks the fastest living member, so "position N" never means
        # "the faster members are down": the slot a healthy group serves from
        # just wins on latency. Member liveness from the same /proxies reply
        # is the only verdict here -- every member down is bad, a down member
        # next to living ones is a note, a member the reply lacks is unknown.
        down = [m["label"] for m in row["members_live"] if m["alive"] is False]
        known = [m for m in row["members_live"] if m["alive"] is not None]

        if group and row["members"] and not row["members_live"]:
            # No verdict from the core for this group (the reply lacks it, or
            # cannot be read at all): say so instead of inventing one. A group
            # with no members at all is the bad finding just above.
            add("info", "%s 在核心的 /proxies 里读不到成员列表，这次判不出成员死活。"
                % shown)
        elif down and known and len(down) == len(known):
            add("bad", "%s 一个成员都不通（%s）。这个出口现在出不去。"
                % (shown, "、".join(down)))
        elif down:
            add("info", "%s 的 %s 这次健康检查没通，组里还有其他成员可用时 "
                        "url-test 会自己挑，先留意。"
                % (shown, "、".join(down)))

        names = {r["name"] for r in row["magpie"] if r["enabled"]}
        names.update(r["name"] for r in row["axon"] if r["status"] == "enabled")
        if len(names) > 1:
            add("bad", "%d 上同时有多个启用中的消费方：%s。同一个出口挂着不同的号，"
                       "站方看它们同源。"
                % (port, "、".join(sorted(names))))

        if row["exit_err"]:
            add("warn", "%d 探出口失败：%s" % (port, row["exit_err"]))

    if snap["probed"]:
        seen: dict[str, list[int]] = {}
        for row in snap["rows"]:
            if row["exit_ip"]:
                seen.setdefault(row["exit_ip"], []).append(row["port"])
        for ip, ports in sorted(seen.items()):
            if len(ports) < 2:
                continue
            own = [p for p in ports if p != MAIN_PORT]
            # Two per-account exits on one IP breaks the design outright: those
            # accounts are same-origin no matter how different their headers
            # and fingerprints are. A per-account exit colliding with the
            # shared main port is a different fault -- that account is
            # currently indistinguishable from the whole shared pool, usually
            # because its group fell back onto whatever 主代理 is using.
            if len(own) > 1:
                add("info", "这些端口实测使用同一个出口 IP：%s。当前配置允许共享出口。"
                    % "、".join(str(p) for p in own))
            if MAIN_PORT in ports and own:
                add("warn", "%s 实测出口和共享主入口 %d 撞在同一个 IP。"
                            "这些号现在和共享池里所有账号看起来同源，"
                            "多半是它的组掉到了主代理正在用的那个节点上。"
                    % ("、".join(str(p) for p in own), MAIN_PORT))

    for svc in snap["services"]:
        if not svc["up"]:
            level = "bad" if svc["port"] in (7897, 18318, 18995) else "info"
            add(level, "%s (%d) 不在监听。%s" % (svc["name"], svc["port"],
                                                svc["note"]))

    for note in snap["notes"]:
        add("warn", note)

    rank = {"bad": 0, "warn": 1, "info": 2}
    out.sort(key=lambda f: rank.get(f["level"], 3))
    return out


# ---------------------------------------------------------------- text out

def render_text(snap: dict) -> str:
    lines: list[str] = []
    stamp = time.strftime("%Y-%m-%d %H:%M:%S", time.localtime(snap["at"]))
    lines.append("出口台面  %s" % stamp)
    lines.append("=" * 78)

    counts = {"bad": 0, "warn": 0, "info": 0}
    for f in snap["findings"]:
        counts[f["level"]] = counts.get(f["level"], 0) + 1
    if snap["findings"]:
        lines.append("")
        lines.append("要看的 %d 条（严重 %d / 注意 %d / 提示 %d）"
                     % (len(snap["findings"]), counts.get("bad", 0),
                        counts.get("warn", 0), counts.get("info", 0)))
        tag = {"bad": "[严重]", "warn": "[注意]", "info": "[提示]"}
        for f in snap["findings"]:
            lines.append("  %s %s" % (tag.get(f["level"], "[?]"), f["text"]))
    else:
        lines.append("")
        lines.append("没有要看的：端口、出口、三个消费方的绑定彼此一致。")

    def magpie_names(records) -> str:
        return "、".join(r["name"] + ("" if r["enabled"] else "(停)") for r in records)

    lines.append("")
    lines.append("端口")
    lines.append("-" * 78)
    head = "%-6s %-8s %-11s %-6s %-22s %s" % (
        "端口", "出口", "当前节点", "监听", "Magpie", "AxonHub / 指纹浏览器")
    lines.append(head)
    for row in snap["rows"]:
        now = row["now"] or "-"
        # Slot number, not fallback depth: url-test picks the fastest living
        # member, so being 2nd in the list says nothing about health.
        if row["delay"]:
            now += " %dms" % row["delay"]
        if row["position"]:
            now += "(第%d位)" % row["position"]
        others = []
        for r in row["axon"]:
            others.append("%s%s" % (r["name"],
                                    "" if r["status"] == "enabled" else "(停)"))
        for r in row["fpb"]:
            others.append(r["id"])
        lines.append("%-6d %-8s %-11s %-6s %-22s %s" % (
            row["port"], row["display"] or row["group"] or "-", now,
            "是" if row["listening"] else "否",
            magpie_names(row["magpie"]) or "-", "、".join(others) or "-"))
        lines.append("%-6s %s" % ("", row.get("egress", {}).get("text", "当前出口未知")))

    direct = magpie_names(r for r in snap["magpie_all"] if not r["port"])
    if direct:
        lines.append("Magpie 直连（不占用出口端口）：" + direct)

    pool = snap["pool"]
    if pool["slots"]:
        s = pool["summary"]
        lines.append("")
        lines.append("池子")
        lines.append("-" * 78)
        lines.append("  %d 个端点 / %d 个三发全通 / %d 个历史独立出口 IP；"
                     "在用 %d 个槽位、%d 个历史不同出口。历史实测于 %s"
                     % (s["endpoints"], s["alive"], s["exits"], s["used"],
                        s["used_ips"], s["measured_at"] or "未记录"))
        lines.append("  %-6s %-9s %6s %6s %6s %6s  %s"
                     % ("标签", "机场", "端点", "活", "独立IP", "在用", "最快三个"))
        for acc in pool["airports"]:
            best = sorted((i["median"], i["label"]) for i in pool["inventory"]
                          if i["airport"] == acc["airport"] and i["ok"] == 3
                          and i["median"])[:3]
            lines.append("  %-6s %-9s %6d %6d %6d %6d  %s"
                         % (acc["label"], acc["name"], acc["endpoints"],
                            acc["alive"], acc["exits"], acc["used"],
                            "  ".join("%s %dms" % (l, m) for m, l in best) or "-"))
        for row in pool["outage"]:
            lines.append("  %s 整家挂掉：每个出口最少还剩 %d 个成员%s"
                         % (row["name"], row["worst"],
                            "，%d 个端口受影响" % len(row["hit"])
                            if row["hit"] else "，没有端口受影响"))

    lines.append("")
    lines.append("服务")
    lines.append("-" * 78)
    for svc in snap["services"]:
        lines.append("  %-18s %-6d %-4s %s" % (
            svc["name"], svc["port"], "在" if svc["up"] else "停", svc["note"]))

    lines.append("")
    lines.append("核心报了 %d 个策略组；%s"
                 % (snap["core_groups"],
                    "出口 IP 已实测" if snap["probed"]
                    else "出口 IP 未实测（--probe 才测）"))
    return "\n".join(lines)


# ---------------------------------------------------------------- web out

PAGE = """<!doctype html>
<html lang="zh-CN"><head><meta charset="utf-8">
<title>出口台面</title>
<meta name="viewport" content="width=device-width,initial-scale=1">
<style>
:root{--bg:#14161a;--card:#1c1f25;--line:#2b3038;--fg:#dde1e6;--dim:#8b939e;
--bad:#ff6b6b;--warn:#ffb454;--ok:#5ac47d;--info:#6aa9ff}
*{box-sizing:border-box}
body{margin:0;background:var(--bg);color:var(--fg);
font:14px/1.55 "Microsoft YaHei",Consolas,system-ui,sans-serif}
header{display:flex;align-items:baseline;gap:14px;flex-wrap:wrap;
padding:14px 18px;border-bottom:1px solid var(--line);position:sticky;top:0;
background:var(--bg);z-index:5}
h1{margin:0;font-size:17px;font-weight:600}
.sub{color:var(--dim);font-size:12px}
.grow{flex:1}
button{background:#252932;color:var(--fg);border:1px solid var(--line);
border-radius:5px;padding:5px 11px;font:inherit;font-size:12px;cursor:pointer}
button:hover{border-color:#3d4451;background:#2c313b}
button:disabled{opacity:.5;cursor:default}
main{padding:16px 18px 40px;max-width:1500px}
section{margin-bottom:22px}
h2{font-size:13px;font-weight:600;color:var(--dim);margin:0 0 8px;
text-transform:none;letter-spacing:.3px}
.card{background:var(--card);border:1px solid var(--line);border-radius:8px;
overflow:hidden}
table{width:100%;border-collapse:collapse}
th,td{text-align:left;padding:7px 10px;border-bottom:1px solid var(--line);
vertical-align:top}
th{color:var(--dim);font-weight:600;font-size:12px;white-space:nowrap}
tr:last-child td{border-bottom:none}
td.num{font-variant-numeric:tabular-nums;white-space:nowrap}
.f{display:flex;gap:9px;padding:8px 11px;border-bottom:1px solid var(--line)}
.f:last-child{border-bottom:none}
.tag{flex:0 0 auto;font-size:11px;padding:1px 7px;border-radius:4px;
height:19px;line-height:17px;border:1px solid}
.bad .tag{color:var(--bad);border-color:var(--bad)}
.warn .tag{color:var(--warn);border-color:var(--warn)}
.info .tag{color:var(--info);border-color:var(--info)}
.pill{display:inline-block;font-size:11px;padding:0 6px;border-radius:3px;
background:#252932;color:var(--dim);margin-right:4px;white-space:nowrap}
.off{color:var(--dim);text-decoration:line-through}
.yes{color:var(--ok)}.no{color:var(--bad)}
.clean{padding:11px;color:var(--ok)}
.ip{color:var(--ok);font-variant-numeric:tabular-nums}
.err{color:var(--warn)}
.dim{color:var(--dim)}
td.cand{white-space:nowrap}
details summary{cursor:pointer;color:var(--dim);font-size:12px;
list-style-position:inside}
.ro{color:var(--dim);font-size:12px;padding:0 18px 26px;max-width:1500px}
.bar{display:flex;gap:10px;align-items:center;padding:8px 11px;
border-bottom:1px solid var(--line);flex-wrap:wrap}
.bar input[type=search]{background:#252932;color:var(--fg);font:inherit;
font-size:12px;border:1px solid var(--line);border-radius:5px;padding:4px 9px;
min-width:240px}
.chk{color:var(--dim);font-size:12px;display:flex;align-items:center;gap:4px}
th.s{cursor:pointer}th.s:hover{color:var(--fg)}
.sum{display:flex;gap:18px;flex-wrap:wrap;padding:10px 11px;
border-bottom:1px solid var(--line)}
.sum b{font-weight:600;font-variant-numeric:tabular-nums}
.sum span{color:var(--dim);font-size:12px}
.used{color:var(--ok)}
.stale{color:var(--bad)}
</style></head><body>
<header>
  <h1>出口台面</h1>
  <span class="sub" id="stamp">读取中</span>
  <span class="sub" id="probe"></span>
  <span class="grow"></span>
  <span class="sub" id="auto"></span>
  <button id="refresh">刷新</button>
  <button id="probeall">实测全部出口</button>
</header>
<main>
  <section><h2>要看的</h2><div class="card" id="findings"></div></section>
  <section><h2>端口</h2><div class="card"><table id="ports"></table></div>
    <details id="direct" hidden><summary></summary><div></div></details>
  </section>
  <section>
    <h2>池子</h2>
    <div class="card" id="poolsum"></div>
  </section>
  <section>
    <h2>在用的槽位</h2>
    <div class="card"><table id="slots"></table></div>
  </section>
  <section>
    <h2>池子里的全部端点</h2>
    <div class="card">
      <div class="bar">
        <input id="q" type="search" placeholder="过滤：标签 / 机场 / 节点名 / 出口 IP">
        <label class="chk"><input type="checkbox" id="onlyok"> 只看三发全通</label>
        <label class="chk"><input type="checkbox" id="onlyused"> 只看在用</label>
        <span class="grow"></span>
        <span class="dim" id="qn"></span>
      </div>
      <table id="inv"></table>
    </div>
  </section>
  <section><h2>服务</h2><div class="card"><table id="svc"></table></div></section>
</main>
<p class="ro">只读：这个页面没有任何写操作，不能开关账号、不能切节点、不能重载核心，
关掉它也不影响翻墙。出口 IP 只在按下按钮时才实测，不会自动打。</p>
<script>
var esc = function(s){ return String(s == null ? "" : s)
  .replace(/&/g,"&amp;").replace(/</g,"&lt;").replace(/>/g,"&gt;"); };

function findings(list){
  var box = document.getElementById("findings");
  if(!list.length){ box.className = "card";
    box.innerHTML = '<div class="clean">没有要看的：端口、出口、'
      + '三个消费方的绑定彼此一致。</div>'; return; }
  var name = {bad:"严重", warn:"注意", info:"提示"};
  box.innerHTML = list.map(function(f){
    return '<div class="f ' + f.level + '"><span class="tag">'
      + name[f.level] + '</span><span>' + esc(f.text) + '</span></div>';
  }).join("");
}

function consumers(row){
  var out = [];
  row.magpie.forEach(function(r){
    out.push('<span class="pill' + (r.enabled ? '' : ' off') + '">Magpie '
      + esc(r.name) + '</span>'); });
  row.axon.forEach(function(r){
    out.push('<span class="pill' + (r.status === "enabled" ? '' : ' off')
      + '">AX ' + esc(r.name) + '</span>'); });
  row.fpb.forEach(function(r){
    out.push('<span class="pill">FP ' + esc(r.id) + '</span>'); });
  if(!out.length){ return '<span class="dim">-</span>'; }
  // The shared main port carries ~100 consumers by design. Listed flat they
  // bury the ten per-account rows this board exists for, so they stay folded.
  if(out.length > 12){
    return '<details><summary>' + out.length + ' 个共享这个出口</summary><div>'
      + out.join("") + '</div></details>';
  }
  return out.join("");
}

function ago(sec){
  if(sec < 60){ return Math.max(1, Math.round(sec)) + " 秒前"; }
  if(sec < 3600){ return Math.round(sec / 60) + " 分钟前"; }
  return Math.round(sec / 3600) + " 小时前";
}

function exitCell(r, at){
  var e = r.egress || {};
  var label = e.text || (r.exit_ip ? "IP " + r.exit_ip : "当前出口未知");
  if(e.status){
    label += ' <span class="dim" title="' + esc((e.error || "")) + '">'
      + esc(e.status) + '</span>';
  }
  return label + ' <button data-port="' + r.port + '" class="pr">重测</button>';
}

// ---- pool ----------------------------------------------------------------
// Labels are ours and mean nothing on their own, so every pool view decodes
// them to airport + the airport's own node name.
var POOL = null, SORT = {key:"median", dir:1};

function poolSummary(p){
  var s = p.summary, box = document.getElementById("poolsum");
  if(!p.inventory.length){
    box.innerHTML = '<div class="clean dim">还没有池子登记表。'
      + '跑 any\\scripts\\build-pool.py --report 生成。</div>'; return;
  }
  var sum = '<div class="sum">'
    + '<div><b>' + s.endpoints + '</b> <span>个端点</span></div>'
    + '<div><b>' + s.alive + '</b> <span>三发全通</span></div>'
    + '<div><b>' + s.exits + '</b> <span>个历史独立出口 IP</span></div>'
    + '<div><b>' + s.used + '</b> <span>个槽位在用</span></div>'
    + '<div><b>' + s.used_ips + '</b> <span>个在用节点历史IP</span></div>'
    + '<div><span>历史实测于 ' + esc(s.measured_at || "未记录") + '</span></div>'
    + '</div>';
  var head = '<tr><th>标签</th><th>机场</th><th>端点</th><th>三发全通</th>'
    + '<th>历史独立出口 IP</th><th>在用</th><th>整家挂掉时</th></tr>';
  var byAir = {};
  p.outage.forEach(function(o){ byAir[o.airport] = o; });
  var body = p.airports.map(function(a){
    var o = byAir[a.airport] || {worst:0, offline:[], hit:[]};
    var risk = o.offline.length
      ? '<span class="no">' + o.offline.join("、") + ' 会离线</span>'
      : '<span class="yes">每个出口还剩 ' + o.worst + ' 个成员</span>'
        + '<span class="dim">，' + (o.hit.length ? o.hit.length + ' 个端口受影响'
          : "没有端口受影响") + '</span>';
    return '<tr><td class="pill">' + esc(a.label) + '</td><td>'
      + esc(a.name) + '</td><td class="num">' + a.endpoints
      + '</td><td class="num">' + a.alive + '</td><td class="num">' + a.exits
      + '</td><td class="num used">' + a.used + '</td><td>' + risk
      + '</td></tr>';
  }).join("");
  box.innerHTML = sum + '<table>' + head + body + '</table>';
}

function slots(p){
  var head = '<tr><th>出口</th><th>端口</th><th>位</th><th>标签</th><th>机场</th>'
    + '<th>机场给的名字</th><th>中位数</th><th>最差样本</th><th>历史出口 IP</th></tr>';
  document.getElementById("slots").innerHTML = head + p.slots.map(function(i){
    var pos = '<span class="dim">第' + i.position + '位</span>';
    return '<tr><td>' + esc(i.exit || "-") + '</td><td class="num">'
      + i.port + '</td><td>' + pos
      + '</td><td class="pill' + (i.stale ? ' stale' : '') + '">'
      + esc(i.label) + '</td><td>' + esc(i.airport_name)
      + '</td><td class="dim">' + esc(i.name) + '</td><td class="num">'
      + (i.median ? i.median + 'ms' : '<span class="no">测成死的</span>')
      + '</td><td class="num dim">' + (i.worst ? i.worst + 'ms' : '-')
      + '</td><td class="num">' + (i.egress
        ? '<span class="ip">历史IP ' + esc(i.egress) + '</span>'
        : '<span class="err">未测</span>') + '</td></tr>';
  }).join("");
}

function inventory(){
  if(!POOL){ return; }
  var q = document.getElementById("q").value.trim().toLowerCase();
  var onlyok = document.getElementById("onlyok").checked;
  var onlyused = document.getElementById("onlyused").checked;
  var rows = POOL.inventory.filter(function(i){
    if(onlyok && i.ok !== 3){ return false; }
    if(onlyused && !i.port){ return false; }
    if(!q){ return true; }
    return (i.label + " " + i.airport_name + " " + i.name + " " + i.egress
      + " " + i.server).toLowerCase().indexOf(q) >= 0;
  });
  rows.sort(function(a, b){
    var k = SORT.key, x = a[k], y = b[k];
    if(x === null || x === undefined || x === ""){ x = k === "median" ? 1e9 : ""; }
    if(y === null || y === undefined || y === ""){ y = k === "median" ? 1e9 : ""; }
    if(x < y){ return -SORT.dir; }
    if(x > y){ return SORT.dir; }
    return a.label < b.label ? -1 : 1;
  });
  document.getElementById("qn").textContent = rows.length + " / "
    + POOL.inventory.length;
  var cols = [["label","标签"],["airport_name","机场"],["name","机场给的名字"],
    ["median","中位数"],["worst","最差"],["ok","通"],["egress","历史出口 IP"],
    ["port","在用"]];
  var head = "<tr>" + cols.map(function(c){
    var mark = SORT.key === c[0] ? (SORT.dir > 0 ? " ^" : " v") : "";
    return '<th class="s" data-k="' + c[0] + '">' + c[1] + mark + '</th>';
  }).join("") + "</tr>";
  document.getElementById("inv").innerHTML = head + rows.map(function(i){
    return '<tr><td class="pill' + (i.stale ? ' stale' : '') + '">'
      + esc(i.label) + '</td><td>' + esc(i.airport_name)
      + '</td><td class="dim">' + esc(i.name) + '</td><td class="num">'
      + (i.median ? i.median + 'ms' : '<span class="no">死</span>')
      + '</td><td class="num dim">' + (i.worst ? i.worst + 'ms' : '-')
      + '</td><td class="num ' + (i.ok === 3 ? "yes" : "no") + '">' + i.ok
      + '/3</td><td class="num">' + (i.egress
        ? '<span class="ip">历史IP ' + esc(i.egress) + '</span>'
        : '<span class="dim">未测</span>')
      + '</td><td class="num used">' + (i.positions.length ? i.positions.map(function(s){
        return s.port + " 第" + s.position + "位";
      }).join(" / ") : '<span class="dim">-</span>') + '</td></tr>';
  }).join("");
  Array.prototype.forEach.call(document.querySelectorAll("#inv th.s"),
    function(th){ th.addEventListener("click", function(){
      var k = th.dataset.k;
      SORT.dir = SORT.key === k ? -SORT.dir : (k === "median" ? 1 : 1);
      SORT.key = k; inventory(); }); });
}

function ports(rows, at){
  var head = "<tr><th>端口</th><th>出口</th><th>当前节点</th>"
    + "<th>候选</th><th>监听</th><th>消费方</th><th>实测出口</th></tr>";
  document.getElementById("ports").innerHTML = head + rows.map(function(r){
    var now = r.now ? esc(r.now) : '<span class="dim">-</span>';
    if(r.delay){ now += ' <span class="dim">' + r.delay + 'ms</span>'; }
    if(r.position){ now += ' <span class="pill">第' + r.position + '位'
      + '</span>'; }
    var ip = exitCell(r, at);
    return '<tr><td class="num">' + r.port + '</td><td>'
      + (esc(r.display) || '<span class="dim">-</span>') + '</td><td>' + now
      + '</td><td class="dim cand">' + esc((r.members || []).join(" -> "))
      + '</td><td class="' + (r.listening ? "yes" : "no") + '">'
      + (r.listening ? "是" : "否") + '</td><td>' + consumers(r)
      + '</td><td class="num">' + ip + '</td></tr>';
  }).join("");
  Array.prototype.forEach.call(document.querySelectorAll("button.pr"),
    function(b){ b.addEventListener("click", function(){
      b.disabled = true; b.textContent = "...";
      fetch("/api/probe", {method:"POST", headers:{"Content-Type":"application/json"},
        body:JSON.stringify({port:Number(b.dataset.port)})}).then(probed)
        .then(function(){ b.disabled = false; b.textContent = "测"; })
        .catch(function(){ b.disabled = false; b.textContent = "测"; }); }); });
}

function services(list){
  document.getElementById("svc").innerHTML =
    "<tr><th>服务</th><th>端口</th><th>状态</th><th>说明</th></tr>"
    + list.map(function(s){
      return '<tr><td>' + esc(s.name) + '</td><td class="num">' + s.port
        + '</td><td class="' + (s.up ? "yes" : "no") + '">'
        + (s.up ? "在" : "停") + '</td><td class="dim">' + esc(s.note)
        + '</td></tr>'; }).join("");
}

function load(){
  return fetch("/api/state").then(function(r){ return r.json();
  }).then(function(s){
    document.getElementById("stamp").textContent = s.stamp + "  核心 "
      + s.core_groups + " 组" + (s.probed ? "  出口已实测" : "");
    findings(s.findings); ports(s.rows, s.at); services(s.services);
    var direct = s.magpie_all.filter(function(r){ return r.port === 0; });
    var box = document.getElementById("direct");
    box.hidden = !direct.length;
    box.querySelector("summary").textContent = 'Magpie 直连 ' + direct.length + ' 个（不占用出口端口）';
    box.querySelector("div").textContent = direct.map(function(r){
      return r.name + (r.enabled ? '' : '（停用）'); }).join('、');
    POOL = s.pool; poolSummary(POOL); slots(POOL); inventory();
  }).catch(function(e){
    document.getElementById("stamp").textContent = "读取失败: " + e; });
}

document.getElementById("refresh").addEventListener("click", load);
document.getElementById("probeall").addEventListener("click", function(){
  var b = this; b.disabled = true; b.textContent = "实测中";
  fetch("/api/probe", {method:"POST", headers:{"Content-Type":"application/json"},
    body:JSON.stringify({port:"all"})}).then(probed)
    .then(function(){ b.disabled = false; b.textContent = "实测全部出口"; })
    .catch(function(){ b.disabled = false; b.textContent = "实测全部出口"; });
});

// A probe is skipped, never queued, when another measurement holds the shared
// lock: saying "done" there would report the previous numbers as fresh.
function probed(r){
  return r.json().then(function(a){
    // Nothing measured because nothing was listening: an empty answer must
    // not leave the previous "skipped" notice standing.
    var note = document.getElementById("probe");
    note.textContent = (a && a.probed && a.probed.length === 0)
      ? "没有在监听的端口可测"
      : (a && a.skipped && a.skipped.length)
      ? "另一个检测正在进行，端口 " + a.skipped.join("、")
        + " 这次没有测，稍后再测" : "";
    return load();
  });
}

["q", "onlyok", "onlyused"].forEach(function(id){
  document.getElementById(id).addEventListener("input", inventory);
});

var secs = 0;
setInterval(function(){
  secs += 1;
  document.getElementById("auto").textContent = "自动刷新 " + (30 - secs % 30)
    + "s";
  if(secs % 30 === 0){ load(); }
}, 1000);
load();
</script></body></html>
"""


class Cache:
    """One snapshot shared by every request, refreshed at most every 8s.

    Each collect() reads local consumer settings and the running core. Share
    the result across tabs to avoid repeating those reads on every poll.
    """

    TTL = 8.0

    def __init__(self) -> None:
        self.lock = threading.Lock()
        self.snap: dict | None = None
        self.at = 0.0

    def get(self, force: bool = False) -> dict:
        with self.lock:
            if force or not self.snap or time.time() - self.at > self.TTL:
                # The new manager reads observations; only POST /api/probe
                # should measure them. Keep the original board's policy.
                self.snap = collect(probe=not NEW_INSTANCE)
                self.at = time.time()
            return self.snap

    def probe(self, ports: list[int]) -> list[int]:
        """Measure, refresh the snapshot, and return the ports left unmeasured."""
        _found, skipped = measure_many(ports)
        self.get(force=True)
        return skipped

    def invalidate(self) -> None:
        """Drop the snapshot after a write, so the next read shows the change."""
        with self.lock:
            self.snap, self.at = None, 0.0


CACHE = Cache()


class Handler(http.server.BaseHTTPRequestHandler):
    server_version = "exitboard"
    protocol_version = "HTTP/1.1"

    def log_message(self, fmt, *args):  # keep the console quiet
        pass

    def _send(self, body: bytes, ctype: str, code: int = 200) -> None:
        self.send_response(code)
        self.send_header("Content-Type", ctype)
        self.send_header("Content-Length", str(len(body)))
        self.send_header("Cache-Control", "no-store")
        self.end_headers()
        self.wfile.write(body)

    def _json(self, payload: dict, code: int = 200) -> None:
        body = json.dumps(payload, ensure_ascii=False).encode("utf-8")
        self._send(body, "application/json; charset=utf-8", code)

    def _local_request(self):
        port = self.server.server_address[1]
        allowed = {"127.0.0.1:%d" % port, "localhost:%d" % port}
        host = self.headers.get("Host", "").lower()
        origin = self.headers.get("Origin")
        if host not in allowed or (origin and origin != "http://" + host):
            self.close_connection = True
            self._json({"ok": False, "errors": ["跨站请求被拒绝"]}, 403)
            return False
        return True

    def do_GET(self):  # noqa: N802
        if not self._local_request():
            return
        path = self.path.split("?")[0]
        query = self.path.split("?", 1)[1] if "?" in self.path else ""
        if path == "/":
            self._send(PAGE.encode("utf-8"), "text/html; charset=utf-8")
            return
        # The manager is the control surface: pools, drag and drop, probes and
        # the explicit apply. Kept as a file so the read-only overview above
        # stays exactly what it was.
        if path == "/manage":
            filename = "manager-new.html" if NEW_INSTANCE else "manager.html"
            page = Path(__file__).resolve().parent / filename
            try:
                self._send(page.read_bytes(), "text/html; charset=utf-8")
            except OSError:
                self._send(("管理页缺失：" + filename).encode("utf-8"),
                           "text/plain; charset=utf-8", 500)
            return
        if path == "/api/state":
            snap = CACHE.get()
            payload = dict(snap)
            payload["stamp"] = time.strftime("%H:%M:%S",
                                            time.localtime(snap["at"]))
            self._json(payload)
            return
        if path == "/api/sources":
            self._json(pool_manager.list_subscriptions())
            return
        if path == "/api/manage/state":
            self._json(pool_manager.state())
            return
        if path == "/api/manage/trial-status":
            self._json(pool_manager.trial_status())
            return
        if path == "/api/probe":
            self._json({"ok": False, "errors": ["探测须使用 POST"]}, 405)
            return
        self._send(b"not found", "text/plain; charset=utf-8", 404)

    def do_POST(self):  # noqa: N802
        """Mutating routes. Every one of them is an explicit user action.

        Reading the body before answering matters on keep-alive: a 4xx with an
        unread body desynchronizes the connection and the next request reads
        JSON as a request line.
        """
        if not self._local_request():
            return
        path = self.path.split("?")[0]
        try:
            length = int(self.headers.get("Content-Length") or 0)
            if not 0 <= length <= 1 << 20 or self.headers.get("Transfer-Encoding"):
                raise ValueError()
        except ValueError:
            self.close_connection = True
            self._json({"ok": False, "errors": ["请求体长度无效"]}, 413)
            return
        self.connection.settimeout(15)
        raw = self.rfile.read(length) if length else b""
        if len(raw) != length:
            self.close_connection = True
            self._json({"ok": False, "errors": ["请求体不完整"]}, 400)
            return
        try:
            body = json.loads(raw.decode("utf-8")) if raw else {}
        except (ValueError, UnicodeError):
            self._json({"ok": False, "errors": ["请求体不是合法 JSON"]}, 400)
            return
        if not isinstance(body, dict):
            self._json({"ok": False, "errors": ["请求体必须是对象"]}, 400)
            return
        if path == "/api/probe":
            snap = CACHE.get()
            available = {row["port"] for row in snap["rows"] if row["listening"]}
            want = body.get("port")
            if want == "all":
                ports = sorted(available)
            elif type(want) is int and want in available:
                ports = [want]
            else:
                self._json({"ok": False, "errors": ["只能探测当前监听的出口端口"]}, 400)
                return
            skipped = CACHE.probe(ports)
            self._json({"ok": True, "probed": ports, "skipped": sorted(skipped)})
            return
        routes = {
            "/api/manage/exit-add": lambda: pool_manager.exit_add(
                expected_revision=body.get("expected_revision")),
            "/api/manage/sync": lambda: pool_manager.sync_inventory(),
            "/api/manage/draft": lambda: pool_manager.save_draft(
                body.get("exits"), expected_revision=body.get("expected_revision")),
            "/api/manage/reset": lambda: pool_manager.reset_draft(expected_revision=body.get("expected_revision")),
            "/api/manage/test": lambda: pool_manager.test_nodes(
                body.get("labels"), bool(body.get("quality")),
                expected_nodes=body.get("expected_nodes")),
            "/api/manage/edit": lambda: pool_manager.edit_draft(
                body.get("exits"), body.get("labels"), body.get("target"),
                position=body.get("position"),
                expected_nodes=body.get("expected_nodes"), expected_revision=body.get("expected_revision"), source=body.get("source")),
            "/api/manage/refresh-pool": lambda: pool_manager.refresh_pool(force=bool(body.get("force"))),
            "/api/manage/emit": lambda: pool_manager.emit_candidate(expected_revision=body.get("expected_revision")),
            "/api/manage/apply": lambda: pool_manager.apply_candidate(
                body.get("confirm"), expected_revision=body.get("expected_revision"),
                trial_seconds=body.get("trial_seconds")),
            "/api/manage/trial-confirm": lambda: pool_manager.confirm_trial(body.get("trial_id")),
            "/api/manage/trial-rollback": lambda: pool_manager.rollback_trial(body.get("trial_id")),
            "/api/backend/init": lambda: pool_manager.initialize_backend(
                first_port=body.get("first_port"),
                import_verge=body.get("import_verge", False)),
            "/api/backend/start": lambda: {"ok": True, **pool_manager.ensure_backend()},
            "/api/backend/stop": lambda: pool_manager.stop_backend(),
            "/api/sources": lambda: pool_manager.list_subscriptions(),
            "/api/sources/add": lambda: pool_manager.add_subscription(
                body.get("name"), body.get("url")),
            "/api/sources/refresh": lambda: pool_manager.refresh_subscription(body.get("id")),
        }
        action = routes.get(path)
        if action is None:
            self._send(b"not found", "text/plain; charset=utf-8", 404)
            return
        try:
            result = action()
        except Exception as exc:      # never leak a traceback to the page
            result = {"ok": False,
                      "errors": ["操作失败：" + clean(type(exc).__name__)]}
        # Anything that can change the pool invalidates the overview snapshot.
        if path != "/api/manage/test":
            CACHE.invalidate()
        self._json(result, 200 if result.get("ok") else 400)


class Board(http.server.ThreadingHTTPServer):
    """The local server.

    allow_reuse_address off: Windows lets a second process bind a port that is
    already LISTENING when it is on, which produces two boards and two caches.

    A browser closing a tab resets the connection mid-request, and the default
    handler answers that with a full traceback on stderr. It is not an error --
    nothing was lost, the page is gone -- but printed once per closed tab it
    buries real failures, and a supervisor reading that stream calls the process
    failed while it is still serving. So resets are swallowed and everything
    else still gets the traceback.
    """

    allow_reuse_address = False
    daemon_threads = True

    def handle_error(self, request, client_address):
        exc = sys.exc_info()[1]
        if isinstance(exc, (ConnectionResetError, ConnectionAbortedError,
                            BrokenPipeError, TimeoutError)):
            return
        super().handle_error(request, client_address)


def serve(open_page: bool, port: int = PORT) -> int:
    """Start the local web view. Why the server behaves the way it does: Board."""
    url = "http://%s:%d/%s" % (HOST, port, "manage" if NEW_INSTANCE else "")
    try:
        srv = Board((HOST, port), Handler)
    except OSError as exc:
        if exc.errno == errno.EADDRINUSE:
            print("已经有一个在跑：" + url)
            if open_page:
                webbrowser.open(url)
            return 0
        print("绑不上 %d，也没人在监听它" % port)
        return 2
    print("出口台面 " + url + "  （Ctrl+C 退出）")
    if open_page:
        threading.Timer(0.4, lambda: webbrowser.open(url)).start()
    try:
        srv.serve_forever()
    except KeyboardInterrupt:
        print("退出")
    finally:
        srv.server_close()
    return 0




def run_command(name: str, payload: dict) -> dict:
    """One request, one JSON answer on stdout. The desktop window's transport.

    The native window needs the same operations the page has, without binding a
    port or opening a browser. Mutations share the web functions, while the
    desktop state and lightweight selection poll read its own published target.
    """
    if name == "overview":
        snap = collect(probe=payload.get("auto_probe", True) is not False)
        snap["stamp"] = time.strftime("%H:%M:%S", time.localtime(snap["at"]))
        return {"ok": True, "overview": snap}
    if name == "probe":
        want = payload.get("port")
        snap = collect(probe=False)
        if want == "all":
            ports = [r["port"] for r in snap["rows"] if r["listening"]]
        elif type(want) is int and any(row["port"] == want and row["listening"] for row in snap["rows"]):
            ports = [want]
        else:
            return {"ok": False, "errors": ["port 必须是端口号或 all"]}
        found, skipped = measure_many(ports)
        return {"ok": True,
                "measured": {str(p): {"ip": v[0], "error": v[1]}
                             for p, v in found.items()},
                # Ports another measurement was holding the lock for: their
                # numbers are the previous observation, not this call's.
                "skipped": sorted(skipped)}
    node_event = _stderr_node_event if payload.get("stream_events") is True else None
    handlers = {
        "backend-init": lambda: pool_manager.initialize_backend(
            first_port=payload.get("first_port"),
            import_verge=payload.get("import_verge", False)),
        "backend-start": lambda: {"ok": True, **pool_manager.ensure_backend()},
        "backend-stop": lambda: pool_manager.stop_backend(),
        "sources": lambda: pool_manager.list_subscriptions(),
        "source-add": lambda: pool_manager.add_subscription(
            payload.get("name"), payload.get("url")),
        "source-refresh": lambda: pool_manager.refresh_subscription(payload.get("id")),
        "source-rename": lambda: pool_manager.rename_subscription(payload.get("id"), payload.get("name")),
        "source-delete": lambda: pool_manager.delete_subscription(payload.get("id"), payload.get("confirm")),
        "state": lambda: pool_manager.state(desktop=True, reconcile=payload.get("reconcile") is not False),
        "live-groups": pool_manager.live_groups,
        "sync": lambda: pool_manager.sync_inventory(),
        "exit-add": lambda: pool_manager.exit_add(expected_revision=payload.get("expected_revision"), desktop=True),
        "draft": lambda: pool_manager.save_draft(payload.get("exits"), expected_revision=payload.get("expected_revision")),
        "reset": lambda: pool_manager.reset_draft(expected_revision=payload.get("expected_revision")),
        "test": lambda: pool_manager.test_nodes(
            payload.get("labels"), bool(payload.get("quality")),
            progress=_stderr_progress, event=node_event,
            expected_nodes=payload.get("expected_nodes"), with_ip=payload.get("with_ip") is True),
        "latency": lambda: pool_manager.test_nodes(
            payload.get("labels"), progress=_stderr_progress, event=node_event,
            expected_nodes=payload.get("expected_nodes"), latency_only=True,
            with_ip=payload.get("with_ip") is True),
        "fast-latency": lambda: pool_manager.test_nodes(
            payload.get("labels"), progress=_stderr_progress, event=node_event,
            expected_nodes=payload.get("expected_nodes"), latency_only=True, fast=True),
        "refresh-ip": lambda: pool_manager.test_nodes(
            payload.get("labels"), progress=_stderr_progress, event=node_event,
            expected_nodes=payload.get("expected_nodes"), latency_only=True, with_ip=True, ip_only=True),
        "edit": lambda: pool_manager.edit_draft(
            payload.get("exits"), payload.get("labels"), payload.get("target"),
            position=payload.get("position"), expected_nodes=payload.get("expected_nodes"),
            progress=_stderr_progress, expected_revision=payload.get("expected_revision"),
            source=payload.get("source"), desktop=True),
        "emit": lambda: pool_manager.emit_candidate(progress=_stderr_progress, expected_revision=payload.get("expected_revision")),
        "refresh-pool": lambda: pool_manager.refresh_pool(
            progress=_stderr_progress, force=bool(payload.get("force")), desktop=True),
        "apply": lambda: pool_manager.apply_candidate(payload.get("confirm"),
                                                         progress=_stderr_progress, expected_revision=payload.get("expected_revision"),
                                                         trial_seconds=payload.get("trial_seconds")),
        "trial-status": pool_manager.trial_status,
        "trial-confirm": lambda: pool_manager.confirm_trial(payload.get("trial_id")),
        "trial-rollback": lambda: pool_manager.rollback_trial(payload.get("trial_id")),
    }
    handler = handlers.get(name)
    if handler is None:
        return {"ok": False, "errors": ["未知命令：" + clean(name)]}
    result = handler()
    return result


def _stderr_node_event(event: dict) -> None:
    sys.stderr.write("NODE_EVENT " + json.dumps(event, ensure_ascii=False) + "\n")
    sys.stderr.flush()


def _stderr_progress(done: int, total: int, label: str) -> None:
    """Progress goes to stderr so stdout stays a single JSON document."""
    sys.stderr.write("PROGRESS %d/%d %s\n" % (done, total, clean(label)))
    sys.stderr.flush()


def main() -> int:
    ap = argparse.ArgumentParser(
        description="出口台面：把 18081-18090 的绑定关系摊在一页上。")
    ap.add_argument("--serve", action="store_true", help="起本地网页")
    ap.add_argument("--open", action="store_true", help="连带打开浏览器")
    ap.add_argument("--port", type=int, default=PORT,
                    help="换个端口起（默认 18899；台面已经开着时用它看新版）")
    ap.add_argument("--probe", action="store_true",
                    help="实测每个端口的真实出口 IP（会发外网请求）")
    ap.add_argument("--json", action="store_true", help="输出 JSON")
    ap.add_argument("--command", metavar="NAME",
                    help="执行一条命令并输出 JSON，供桌面窗口调用："
                         "overview / probe / state / live-groups / sync / exit-add / draft / reset / "
                         "test / latency / fast-latency / refresh-ip / edit / refresh-pool / emit / apply / "
                         "backend-init / backend-start / backend-stop / sources / source-add / source-refresh / "
                         "source-rename / source-delete / trial-status / trial-confirm / trial-rollback")

    ap.add_argument("--payload", metavar="JSON", default="",
                    help="命令参数（JSON 对象；留空表示 {}）；"
                         "写 - 表示从标准输入读")
    args = ap.parse_args()

    if args.command:
        raw = args.payload
        if raw == "-":
            # Read bytes, not text. A .NET caller's stdin writer flushes the
            # console encoding preamble ahead of the JSON, and Python decodes
            # stdin with the locale codec, where those 3 bytes never become
            # \ufeff -- so stripping the character cannot work. utf-8-sig
            # consumes the BOM when it is there and is plain UTF-8 when it
            # is not.
            raw = sys.stdin.buffer.read().decode("utf-8-sig", "replace")
        try:
            payload = json.loads(raw) if raw.strip() else {}
        except ValueError:
            payload = None
        if not isinstance(payload, dict):
            result = {"ok": False, "errors": ["payload 必须是 JSON 对象"]}
        else:
            try:
                result = run_command(args.command, payload)
            except Exception as exc:      # a crash must still be readable JSON
                result = {"ok": False,
                          "errors": ["命令失败：" + clean(type(exc).__name__)]}
        # The optional logon entry uses pythonw, which has no console handles.
        if sys.stdout is not None:
            sys.stdout.write(json.dumps(result, ensure_ascii=False))
            sys.stdout.flush()
        return 0 if result.get("ok") else 1

    if args.serve:
        return serve(args.open, args.port)

    snap = collect(probe=args.probe)
    if args.json:
        print(json.dumps(snap, ensure_ascii=False, indent=2))
    else:
        print(render_text(snap))
    return 1 if any(f["level"] == "bad" for f in snap["findings"]) else 0


if __name__ == "__main__":
    sys.exit(main())
