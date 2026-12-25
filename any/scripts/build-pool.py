"""Build the cross-airport exit pool for Clash Verge's global chain script.

Shape, and why this one
-----------------------
The exit groups must list explicit member names: a group that hands filtering to
the core (`use` + `filter`) silently degrades to DIRECT when the filter matches
nothing, which leaks the real IP through an open port. Measured 2026-08-31.

But a group cannot name a node supplied by a `proxy-provider` either -- the core
rejects the config with "proxy group[N]: <name> not found" (measured 2026-09-01).
So the only shape that keeps explicit names is to carry the chosen node
definitions inside the script and append them to `config.proxies`.

Consequence: the node credentials are copied out of the subscription files, so
they go stale when an airport rotates an endpoint. That is why this file exists:
regenerating is one command, and `--report` says which endpoints moved.

Stable labels
-------------
Subscriptions may decorate node names, include banners, or reorder their lists.
Each endpoint therefore gets a stable label recorded in any\\pool-registry.json,
keyed by airport UID and the whole proxy definition except its display name.
Newly discovered airports receive an
unused A-Z prefix. Source prefixes and endpoint labels are never recycled,
including after a subscription disappears. Discovery alone changes no files.

Usage
  python build-pool.py --report              # inventory, registry drift, measured quality
  python build-pool.py --sync                # explicitly commit source and endpoint labels
  python build-pool.py --emit                # write var\\pool\\Script.new.js (never touches Verge)
  python build-pool.py --emit --out <path>
Measurements are stored against endpoint identities in any\\pool-registry.json.
Use probe-pool.py <labels> --quality --run or ExitBoard; legacy measured.json is read-only input.
"""
import argparse
import copy
from contextlib import contextmanager
from datetime import datetime
import hashlib
import io
import ipaddress
import json
import os
import re
import sys
import tempfile
import unicodedata

import yaml

VERGE = os.path.expandvars(
    r"%APPDATA%\io.github.clash-verge-rev.clash-verge-rev")
PROFILES = os.path.join(VERGE, "profiles")
PROJECT = os.path.abspath(os.path.join(os.path.dirname(__file__), ".."))
REGISTRY = os.path.join(PROJECT, "pool-registry.json")
WORK = os.path.join(os.path.dirname(PROJECT), "var", "pool")
MEASURED = os.path.join(WORK, "measured.json")
EGRESS = os.path.join(WORK, "egress.json")
RUNTIME = os.path.join(VERGE, "clash-verge.yaml")

# Legacy identities are reservations, not an inventory. Current subscriptions
# and their display names always come from Clash Verge's profiles.yaml.
LEGACY_SOURCES = {}  # 公开版不预置本机订阅身份

EXIT_COUNT = 10
# Members per exit. The real ceiling is the number of DISTINCT egress IPs
# divided by EXIT_COUNT, because candidates() uses each address once: nodes
# sharing an address are not extra backups, they are the same exit twice.
DEPTH = 8
# Fresh automatic selection prefers consistently fast nodes. Manual drafts are
# emitted in their supplied order without applying these ranking thresholds.
MAX_MEDIAN_MS = 1500
MAX_SAMPLE_MS = 4000
# clean() shows invisible characters (controls, format and bidi marks, line
# separators) as [U+XXXX]; everything else passes through unchanged.
HIDDEN = {"Cc", "Cf", "Cs", "Zl", "Zp"}


def clean(s):
    return "".join(c if (c in "\t\n\r" or unicodedata.category(c) not in HIDDEN)
                   else "[U+%04X]" % ord(c) for c in str(s or ""))


def load_yaml(path):
    with open(path, "r", encoding="utf-8") as f:
        return yaml.safe_load(f)


def endpoint_key(air, proxy):
    """Identity of a node = its whole definition minus the display name.

    Not server:port -- three of the four airports put many nodes on one host and
    port and separate them by uuid / SNI / ws path, so server:port merges nodes
    that are really distinct. A rotated credential is a different endpoint on
    purpose: it gets a new label instead of quietly inheriting the old one.
    """
    body = {k: v for k, v in proxy.items() if k != "name"}
    blob = json.dumps(body, ensure_ascii=True, sort_keys=True)
    return "%s|%s" % (air, hashlib.sha1(blob.encode("utf-8")).hexdigest()[:16])


def _source_prefixes(nodes, sources, airports=()):
    """Reserve historical prefixes before allocating any new airport identity."""
    prefixes, owners = {}, {}

    def reserve(air, prefix):
        if not isinstance(air, str) or not air:
            raise ValueError("Registry airport key must be a nonempty string")
        if not isinstance(prefix, str) or not re.fullmatch(r"[A-Z]", prefix):
            raise ValueError("Airport %s has an invalid A-Z prefix" % clean(air))
        if (air in prefixes and prefixes[air] != prefix
                or prefix in owners and owners[prefix] != air):
            raise ValueError("Airport prefix collision for %s (%s)"
                             % (clean(air), prefix))
        prefixes[air], owners[prefix] = prefix, air

    for air, prefix in LEGACY_SOURCES.values():
        reserve(air, prefix)
    for source in sources.values() if isinstance(sources, dict) else sources:
        reserve(source["key"], source["prefix"])
    for label, row in nodes.items():
        match = re.fullmatch(r"([A-Z])([0-9]{2,})", label)
        if not match or int(match[2]) < 1:
            raise ValueError("Invalid stable node label: %s" % clean(label))
        reserve(row["airport"], match[1])
    free = iter(c for c in "ABCDEFGHIJKLMNOPQRSTUVWXYZ" if c not in owners)
    for air in sorted(set(airports) - set(prefixes)):
        prefix = next(free, None)
        if prefix is None:
            raise ValueError("No free A-Z airport prefix; historical prefixes "
                             "are never reused")
        reserve(air, prefix)
    return prefixes


def _migrate_registry(data):
    """Normalize old schemas in memory without discovering or writing files."""
    if not isinstance(data, dict):
        raise ValueError("Pool registry must be an object")
    if "nodes" not in data:
        data = {"airports": {}, "nodes": data}
    names = data.setdefault("airports", {})
    nodes = data["nodes"]
    sources = data.setdefault("sources", {})
    if not all(isinstance(value, dict) for value in (names, nodes, sources)):
        raise ValueError("Pool registry airports, nodes and sources must be objects")
    for row in nodes.values():
        if (not isinstance(row, dict) or not isinstance(row.get("airport"), str)
                or not isinstance(row.get("key"), str)):
            raise ValueError("Pool registry contains an invalid endpoint row")
    for key in names:
        names[key] = clean(names[key])
    key_to_uid = {}
    for uid, source in sources.items():
        if not isinstance(source, dict):
            raise ValueError("Pool registry contains an invalid source row")
        key = LEGACY_SOURCES.get(uid, (uid, None))[0]
        if source.get("uid") != uid or source.get("key") != key:
            raise ValueError("Source UID/key mismatch: %s" % clean(uid))
        if key in key_to_uid:
            raise ValueError("Duplicate source key: %s" % clean(key))
        if not isinstance(source.get("file", ""), str):
            raise ValueError("Source file must be a string: %s" % clean(uid))
        key_to_uid[key] = uid
        sources[uid] = {
            "uid": uid, "key": key, "prefix": source.get("prefix"),
            "name": clean(source.get("name") or names.get(key) or key),
            "file": source.get("file", ""),
            "present": bool(source.get("present", False)),
            "node_count": source.get("node_count", 0),
        }
        names.setdefault(key, sources[uid]["name"])
    keys = set(names) | {row["airport"] for row in nodes.values()}
    prefixes = _source_prefixes(nodes, sources, keys)
    legacy_uids = {air: uid for uid, (air, _) in LEGACY_SOURCES.items()}
    for key in sorted(keys - set(key_to_uid)):
        uid = legacy_uids.get(key, key)
        if uid in sources:
            raise ValueError("Source UID collision: %s" % clean(uid))
        sources[uid] = {
            "uid": uid, "key": key, "prefix": prefixes[key],
            "name": clean(names.get(key) or key),
            "file": uid + ".yaml" if uid in LEGACY_SOURCES else "",
            "present": False, "node_count": 0,
        }
        names.setdefault(key, sources[uid]["name"])
    return data


def load_registry():
    """Read the full airports/nodes/sources schema; legacy data migrates in memory."""
    if not os.path.exists(REGISTRY):
        data = {"airports": {}, "nodes": {}, "sources": {}}
    else:
        with open(REGISTRY, "r", encoding="utf-8") as f:
            data = json.load(f)
    return _migrate_registry(data)


def _read_subscriptions():
    """Read only remote profile files; never copy subscription URLs into metadata."""
    try:
        index = load_yaml(os.path.join(VERGE, "profiles.yaml"))
    except (OSError, UnicodeError, yaml.YAMLError):
        raise ValueError("Cannot read Clash Verge profiles.yaml") from None
    if not isinstance(index, dict) or not isinstance(index.get("items"), list):
        raise ValueError("Clash Verge profiles.yaml must contain an items list")
    current, unavailable, airports, seen = {}, {}, {}, set()
    for item in index["items"]:
        if not isinstance(item, dict) or item.get("type") != "remote":
            continue
        uid = item.get("uid")
        if not isinstance(uid, str) or not uid.strip():
            raise ValueError("A remote profile has no valid UID")
        if uid in seen:
            raise ValueError("Duplicate remote profile UID: %s" % clean(uid))
        seen.add(uid)
        key = LEGACY_SOURCES.get(uid, (uid, None))[0]
        filename = item.get("file")
        source = {"uid": uid, "key": key,
                  "name": clean(item.get("name") or key),
                  "file": filename if isinstance(filename, str) else "",
                  "present": False, "node_count": 0}
        cfg = None
        if not isinstance(filename, str) or not filename.strip():
            source["error"] = "missing_file_field"
        else:
            try:
                cfg = load_yaml(os.path.join(PROFILES, filename))
            except FileNotFoundError:
                source["error"] = "missing_file"
            except (OSError, UnicodeError):
                source["error"] = "unreadable_file"
            except yaml.YAMLError:
                source["error"] = "invalid_yaml"
        proxies = cfg.get("proxies") if isinstance(cfg, dict) else None
        if "error" not in source:
            proxies = _apply_proxies_override(
                proxies if isinstance(proxies, list) else [], item.get("option"), source)
        rows = {}
        for proxy in proxies if isinstance(proxies, list) else []:
            if (isinstance(proxy, dict)
                    and isinstance(proxy.get("server"), str) and proxy["server"].strip()
                    and isinstance(proxy.get("name"), str) and proxy["name"].strip()):
                rows[endpoint_key(key, proxy)] = proxy
        if not rows:
            source.setdefault("error", "no_valid_proxies")
            unavailable[uid] = source
            continue
        if key in airports:
            raise ValueError("Remote profile key collision: %s" % clean(key))
        source.update(present=True, node_count=len(rows))
        current[uid], airports[key] = source, rows
    return current, unavailable, airports


def _apply_proxies_override(proxies, option, source):
    """Merge the profile's own proxies override exactly as Clash Verge does.

    Each remote profile names a `proxies` override item (option.proxies) whose
    file holds prepend / append / delete. Self-built nodes live there, not in
    the downloaded subscription, so reading only the subscription body made them
    invisible here while the running core already had them. Deleted names must
    also drop out, or the pool could pin a node the core no longer defines.
    """
    uid = option.get("proxies") if isinstance(option, dict) else None
    if not isinstance(uid, str) or not uid.strip():
        return list(proxies)
    try:
        extra = load_yaml(os.path.join(PROFILES, uid + ".yaml"))
    except FileNotFoundError:
        return list(proxies)
    except (OSError, UnicodeError, yaml.YAMLError):
        source["override_error"] = "unreadable_proxies_override"
        return list(proxies)
    if not isinstance(extra, dict):
        return list(proxies)

    def listed(name):
        value = extra.get(name)
        return value if isinstance(value, list) else []

    removed = {x for x in listed("delete") if isinstance(x, str)}
    merged = [p for p in listed("prepend") if isinstance(p, dict)]
    merged += [p for p in proxies
               if not (isinstance(p, dict) and p.get("name") in removed)]
    merged += [p for p in listed("append") if isinstance(p, dict)]
    return merged


def _refresh_sources(stored):
    current, unavailable, airports = _read_subscriptions()
    sources = stored["sources"]
    known = set(sources)
    key_to_uid = {source["key"]: uid for uid, source in sources.items()}
    prefixes = _source_prefixes(stored["nodes"], sources, airports)
    for uid, source in sources.items():
        source.update(present=False, node_count=0)
        source.pop("error", None)
        if uid in unavailable:
            source.update(unavailable[uid])
            stored["airports"][source["key"]] = source["name"]
    for uid, source in current.items():
        if key_to_uid.get(source["key"], uid) != uid:
            raise ValueError("Remote profile key is already reserved: %s"
                             % clean(source["key"]))
        source["prefix"] = prefixes[source["key"]]
        sources[uid] = source
        stored["airports"][source["key"]] = source["name"]
    rows = [dict(source) for source in sorted(sources.values(),
                                            key=lambda s: s["prefix"])]
    return {"airports": airports, "sources": rows,
            "new_sources": [s for s in rows if s["uid"] not in known],
            "gone_sources": [s for s in rows if not s["present"]],
            "source_errors": list(unavailable.values())}


def discover_sources():
    """Present remote subscriptions with valid endpoints and stable prefixes."""
    snapshot = _refresh_sources(load_registry())
    return [source for source in snapshot["sources"] if source["present"]]


def read_airports():
    """airport key -> {endpoint key: proxy dict}, in subscription order."""
    return _refresh_sources(load_registry())["airports"]


def airport_names():
    """Present airport key -> cleaned display name from Clash Verge's index."""
    return {source["key"]: source["name"] for source in discover_sources()}


def sync_registry(airports, registry, sources=None):
    """Give endpoints stable labels; keep vanished rows and return (nodes, new, gone)."""
    if sources is None:
        sources = load_registry()["sources"]
    prefixes = _source_prefixes(registry, sources, airports)
    next_number, by_key = {}, {}
    for label, row in registry.items():
        air = row["airport"]
        next_number[air] = max(next_number.get(air, 1), int(label[1:]) + 1)
        identity = (air, row["key"])
        if identity in by_key:
            raise ValueError("Endpoint has multiple labels: %s" % clean(label))
        by_key[identity] = label
    new, seen = [], set()
    for air, rows in airports.items():
        for key, proxy in rows.items():
            identity = (air, key)
            seen.add(identity)
            if identity in by_key:
                registry[by_key[identity]]["name"] = clean(proxy["name"])
                continue
            number = next_number.get(air, 1)
            next_number[air] = number + 1
            label = "%s%02d" % (prefixes[air], number)
            registry[label] = {"airport": air, "key": key,
                               "server": proxy.get("server"),
                               "port": proxy.get("port"),
                               "type": proxy.get("type"),
                               "name": clean(proxy["name"])}
            by_key[identity] = label
            new.append(label)
    gone = [label for label, row in registry.items()
            if (row["airport"], row["key"]) not in seen]
    return registry, new, gone


def _inventory(stored):
    snapshot = _refresh_sources(stored)
    _, new, gone = sync_registry(snapshot["airports"], stored["nodes"],
                                 snapshot["sources"])
    snapshot.update(registry=stored, new=new, gone=gone)
    return snapshot


def source_status(registry_data=None):
    """Read-only source and endpoint drift, without exposing proxy credentials."""
    stored = (load_registry() if registry_data is None
              else _migrate_registry(copy.deepcopy(registry_data)))
    snapshot = _inventory(stored)
    return {key: snapshot[key] for key in
            ("sources", "new", "gone", "new_sources", "gone_sources", "source_errors")}


@contextmanager
def registry_lock():
    """Serialize read/merge/write across desktop, HTTP and builder processes."""
    directory = os.path.dirname(os.path.abspath(REGISTRY))
    os.makedirs(directory, exist_ok=True)
    with open(os.path.join(directory, ".pool-registry.lock"), "a+b") as lock:
        lock.seek(0)
        if os.name == "nt":
            import msvcrt
            msvcrt.locking(lock.fileno(), msvcrt.LK_LOCK, 1)
        else:
            import fcntl
            fcntl.flock(lock, fcntl.LOCK_EX)
        try:
            yield
        finally:
            if os.name == "nt":
                lock.seek(0)
                msvcrt.locking(lock.fileno(), msvcrt.LK_UNLCK, 1)
            else:
                fcntl.flock(lock, fcntl.LOCK_UN)


def _write_registry(stored):
    directory = os.path.dirname(os.path.abspath(REGISTRY))
    os.makedirs(directory, exist_ok=True)
    fd, temporary = tempfile.mkstemp(prefix=".pool-registry-", suffix=".tmp",
                                     dir=directory)
    try:
        with os.fdopen(fd, "w", encoding="utf-8", newline="\n") as f:
            json.dump(stored, f, ensure_ascii=True, indent=1, sort_keys=True)
            f.flush()
            os.fsync(f.fileno())
        os.replace(temporary, REGISTRY)
    finally:
        if os.path.exists(temporary):
            os.unlink(temporary)


def sync_inventory(write=False):
    """Synchronize labels in memory; only write=True commits the full registry."""
    if not write:
        return _inventory(load_registry())
    with registry_lock():
        snapshot = _inventory(load_registry())
        _write_registry(snapshot["registry"])
    return snapshot


def _recorded_after(row, field, timestamp):
    try:
        return datetime.fromisoformat(str(row.get(field) or "")).timestamp() >= timestamp
    except (ValueError, OverflowError, OSError):
        return False


def load_measured(registry=None):
    """Merge raw probes with registry results, preserving newer management checks."""
    out, raw_time = {}, 0
    if os.path.exists(MEASURED):
        with open(MEASURED, "r", encoding="utf-8") as f:
            out = json.load(f)
        raw_time = os.path.getmtime(MEASURED)
    for label, row in (registry or {}).items():
        if label in out and not _recorded_after(row, "measured_at", raw_time):
            continue
        if "median" in row or row.get("measured_at"):
            out[label] = {"median": row.get("median"), "ok": row.get("ok", 0),
                          "max": row.get("max")}
    return out


def load_egress(registry=None):
    """Merge measured IPs without resurrecting a newer failed management check."""
    raw, raw_time = {}, 0
    if os.path.exists(EGRESS):
        with open(EGRESS, "r", encoding="utf-8") as f:
            raw = json.load(f)
        raw_time = os.path.getmtime(EGRESS)
    out = {label: ip for label, ip in raw.items()
           if ip and not str(ip).startswith("FAIL")}
    for label, row in (registry or {}).items():
        if label in raw and not _recorded_after(row, "egress_at", raw_time):
            continue
        if row.get("egress"):
            out[label] = row["egress"]
        else:
            out.pop(label, None)
    return out


def candidates(registry, airports, measured, egress, samples=3, only=None):
    """Eligible endpoints per airport, fastest first.

    Eligible means: still in its subscription, answered every probe, and has a
    measured egress IP no faster node already occupies. That last rule is the
    point of the pool -- one airport answers from four addresses across thirteen
    live nodes, so picking by node name alone would put several accounts behind
    one IP while every name looked different.

    A node the four-site reachability probe has graded D or F is out too: two
    major AI edges refusing that address is not "a slow backup", it is an exit
    the account sites would see a flagged IP from. Ungraded nodes stay in --
    most of the pool has never been quality-probed, and that is not a verdict.
    """
    keep = set(only) if only else set(airports)
    out = {air: [] for air in airports if air in keep}
    seen_ip = set()
    rows = []
    for label, row in registry.items():
        m = measured.get(label)
        if not m or m.get("ok") != samples or not m.get("median"):
            continue
        if not 0 < m["median"] <= MAX_MEDIAN_MS or (m.get("max") or 0) > MAX_SAMPLE_MS:
            continue
        if row["airport"] not in keep:
            continue
        if ((row.get("quality") or {}).get("grade") or "").upper() in ("D", "F"):
            continue
        if row["key"] not in airports.get(row["airport"], {}):
            continue
        ip = egress.get(label)
        if not isinstance(ip, str):
            continue
        try:
            ip = str(ipaddress.ip_address(ip))
        except ValueError:
            continue
        rows.append((m["median"], m.get("max") or m["median"], label, ip))
    for median, mx, label, ip in sorted(rows):
        if ip in seen_ip:
            continue
        seen_ip.add(ip)
        out[registry[label]["airport"]].append((median, mx, label))
    return out


sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from clash import pipe as core_control
from clash.pool_format import parse_exits


def live_pins(registry):
    """Preserve each numbered exit's primary and actual selected member."""
    names = {label: label for label in registry}
    for label, row in registry.items():
        names.setdefault(row["name"], label)
    text = io.open(os.path.join(PROFILES, "Script.js"), encoding="utf-8").read()
    rows = parse_exits(text)
    if {row[0] for row in rows} != {"exit-%02d" % i for i in range(1, EXIT_COUNT + 1)}:
        raise ValueError("Cannot preserve current exits: incomplete table")
    selected = live_selection()
    pins = []
    for group, _account, _port, members in rows:
        now = selected.get(group)
        if not members or not now:
            raise ValueError("Cannot preserve current exit: " + group)
        current = []
        for name in [members[0], now]:
            if name not in names:
                raise ValueError("Cannot map current member for " + group)
            if names[name] not in current:
                current.append(names[name])
        pins.append(current)
    return pins


def controller_pipe():
    return core_control.runtime_control(RUNTIME)[1]


def live_selection():
    """Failure must abort --keep-current instead of silently dropping pins."""
    _status, body = core_control.request_json("GET", "/proxies", runtime=RUNTIME)
    data = body.get("proxies")
    if not isinstance(data, dict):
        raise ValueError("Controller proxies response is incomplete")
    return {key: value.get("now") or "" for key, value in data.items()
            if key.startswith("exit-") and isinstance(value, dict)}


def assign(cands, pins=None):
    """Fill each exit with distinct candidates, up to ``DEPTH`` members.

    A temporary subscription outage can leave fewer than ``EXIT_COUNT * DEPTH``
    eligible nodes.  Keep every exit independently usable and distribute the
    available candidates evenly instead of reusing a dead node across exits.
    """
    pins = list(pins or [])
    if len(pins) > EXIT_COUNT or any(len(row) > DEPTH for row in pins):
        raise ValueError("Pinned exits exceed the fixed pool shape")
    pins.extend([] for _ in range(EXIT_COUNT - len(pins)))
    by_label = {c[2]: c for air in cands for c in cands[air]}
    if len(by_label) != sum(len(rows) for rows in cands.values()):
        raise ValueError("Candidate node labels are not globally unique")
    air_of = {c[2]: air for air in cands for c in cands[air]}
    exits = [[] for _ in range(EXIT_COUNT)]
    taken = set()
    for i, labels in enumerate(pins):
        for label in labels:
            if label in taken:
                raise ValueError("Pinned node is used more than once: %s" % label)
            if label not in by_label:
                raise ValueError("Pinned node is unavailable or fails measurement/IP "
                                 "checks: %s" % label)
            exits[i].append(by_label[label])
            taken.add(label)
    pool = sorted(c for air in cands for c in cands[air] if c[2] not in taken)

    def take(row):
        have = {air_of[c[2]] for c in row}
        pick = next((c for c in pool if air_of[c[2]] not in have), None)
        if pick is None and pool:
            pick = pool[0]
        if pick is None:
            return False
        pool.remove(pick)
        row.append(pick)
        return True

    # Never emit an exit without a member.  The next loop adds backups until
    # the pool or the fixed per-exit ceiling is exhausted.
    for row in exits:
        if not row and not take(row):
            raise ValueError("Not enough eligible nodes for %d exits" % EXIT_COUNT)
    while pool:
        eligible = [(len(row), index, row) for index, row in enumerate(exits)
                    if len(row) < DEPTH]
        if not eligible:
            break
        row = min(eligible, key=lambda item: (item[0], item[1]))[2]
        if not take(row):
            break

    for i, row in enumerate(exits):
        exits[i] = row[:len(pins[i])] + sorted(row[len(pins[i]):])
    return exits


def emit(registry, airports, exits, out_path, sources=None, first_port=18081, expected_count=EXIT_COUNT):
    if len(exits) != expected_count or any(not 1 <= len(row) <= DEPTH for row in exits):
        raise ValueError("A candidate must contain exactly %d exits with 1..%d members each"
                         % (expected_count, DEPTH))
    # 2026-09-24: uniform exits are allowed on purpose (owner runs every exit on
    # the same node set), so a reused node label is no longer rejected here.
    if sources is None:
        sources = load_registry()["sources"]
    prefixes = _source_prefixes(registry, sources, airports)
    by_label = {}
    for label, row in registry.items():
        proxy = airports.get(row["airport"], {}).get(row["key"])
        if proxy:
            by_label[label] = proxy
    pool = []
    seen = set()
    for row in exits:
        for _median, _max, label in row:
            if label not in by_label:
                raise ValueError("Candidate node is no longer available: %s" % label)
            if label in seen:
                continue
            seen.add(label)
            node = dict(by_label[label])
            node["name"] = label
            pool.append((label, node))
    pool.sort(key=lambda kv: kv[0])

    lines = [
        "// Global chain script for Clash Verge. Runs for every profile, after Merge.yaml.",
        "//",
        "// GENERATED by any\\scripts\\build-pool.py -- edit that, not this file.",
        "//",
        "// Why the per-account exits live here instead of in Merge.yaml:",
        "// Merge.yaml is a deep merge for maps but a whole-block REPLACE for lists.",
        "// A `proxy-groups` list written there wipes the subscription's own groups,",
        "// so every rule naming them dies with \"proxy [X] not found\". A script",
        "// appends to the existing list instead, so both survive.",
        "//",
        "// POOL carries chosen nodes from the discovered airports and appends the",
        "// ones the active profile does not already define, so each exit retains",
        "// its explicit members whichever subscription is selected.",
        "//",
        "// Labels (stable source prefix + number) belong to this pool; the mapping",
        "// lives in any\\pool-registry.json. Never hand-edit a member name here:",
        "// regenerate, so the label and the credentials move together.",
        "//",
        "// Members retain the supplied order; url-test selects within each exit.",
        "// Each exit has its own explicit members, including its failover backups.",
        "",
        "var POOL = [",
    ]
    for label, node in pool:
        reg = registry[label]
        lines.append("  %s, // %s" % (json.dumps(node, ensure_ascii=True,
                                                 sort_keys=False),
                                      prefixes[reg["airport"]]))
    lines.append("];")
    lines.append("")
    lines.append("var EXITS = [")
    lines.append("  // group      listener       port  members, supplied order"
                 "                      // median ms")
    for i, row in enumerate(exits, 1):
        members = [c[2] for c in row]
        meds = " ".join("%4d" % c[0] for c in row)
        airs = "/".join(prefixes[registry[c[2]]["airport"]] for c in row)
        lines.append("  ['exit-%02d', 'account-%02d', %d, %-34s]%s // %s  %s"
                     % (i, i, first_port + i - 1, json.dumps(members).replace('"', "'"),
                        "," if i < expected_count else " ", meds, airs))
    lines.append("];")
    lines.append("")
    lines.append(LOGIC)
    text = "\n".join(lines)
    os.makedirs(os.path.dirname(os.path.abspath(out_path)), exist_ok=True)
    with open(out_path, "w", encoding="utf-8", newline="\n") as f:
        f.write(text)
    return text


LOGIC = r"""var HEALTH_URL = 'http://www.gstatic.com/generate_204';
var HEALTH_INTERVAL = 60;

function isArray(value) {
  return Object.prototype.toString.call(value) === '[object Array]';
}

function main(config, profileName) {
  if (!config || typeof config !== 'object') {
    return config;
  }

  // mihomo 1.19 removed this key and only logs an error for it.
  if (config['global-client-fingerprint'] !== undefined) {
    delete config['global-client-fingerprint'];
  }

  // POOL labels and EXITS names belong to this script. Rebuild those entries
  // on each run; keep unrelated subscription nodes, groups and listeners.
  var ownedNodes = Object.create(null), ownedGroups = Object.create(null);
  var ownedListeners = Object.create(null);
  for (var p = 0; p < POOL.length; p++) ownedNodes[POOL[p].name] = true;
  for (var e = 0; e < EXITS.length; e++) {
    ownedGroups[EXITS[e][0]] = true;
    ownedListeners[EXITS[e][1]] = true;
  }
  var proxies = [], nodes = Object.create(null);
  var previous = isArray(config['proxies']) ? config['proxies'] : [];
  for (var i = 0; i < previous.length; i++) {
    var proxy = previous[i];
    var name = typeof proxy === 'string' ? proxy : proxy && proxy.name;
    if (!ownedNodes[name]) proxies.push(proxy);
  }
  proxies = proxies.concat(POOL);
  for (var i = 0; i < proxies.length; i++) {
    var proxy = proxies[i];
    var name = typeof proxy === 'string' ? proxy : proxy && proxy.name;
    if (name) nodes[name] = true;
  }
  config['proxies'] = proxies;
  var groups = [], listeners = [];
  var previousGroups = isArray(config['proxy-groups']) ? config['proxy-groups'] : [];
  for (var g = 0; g < previousGroups.length; g++) {
    if (!previousGroups[g] || !ownedGroups[previousGroups[g].name]) groups.push(previousGroups[g]);
  }
  var previousListeners = isArray(config['listeners']) ? config['listeners'] : [];
  for (var l = 0; l < previousListeners.length; l++) {
    var listener = previousListeners[l];
    if (!listener || (!ownedListeners[listener.name] && !ownedGroups[listener.proxy])) listeners.push(listener);
  }

  for (var n = 0; n < EXITS.length; n++) {
    var group = EXITS[n][0];
    var account = EXITS[n][1];
    var port = EXITS[n][2];
    var wanted = EXITS[n][3];

    var members = [], memberSeen = Object.create(null);
    for (var m = 0; m < wanted.length; m++) {
      if (!nodes[wanted[m]] || memberSeen[wanted[m]]) throw new Error('Invalid exit member: ' + group);
      members.push(wanted[m]);
      memberSeen[wanted[m]] = true;
    }
    if (!members.length) throw new Error('Empty exit: ' + group);

    // url-test switches away from an alive but slow member. Tolerance avoids
    // flapping on small latency changes; lazy=false also tests idle pools.
    groups.push({
      name: group,
      type: 'url-test',
      proxies: members,
      url: HEALTH_URL,
      interval: HEALTH_INTERVAL,
      lazy: false,
      tolerance: 150
    });
    listeners.push({
      name: account,
      type: 'http',
      listen: '127.0.0.1',
      port: port,
      proxy: group
    });
  }

  config['proxy-groups'] = groups;
  if (listeners.length > 0) {
    config['listeners'] = listeners;
  } else if (config['listeners'] !== undefined) {
    delete config['listeners'];
  }

  return config;
}
"""


def write_scratch(registry, airports, path):
    """Config for a throwaway core that only measures: every endpoint under its
    registry label, one select group, no listeners on any real port."""
    proxies = []
    for label in sorted(registry):
        row = registry[label]
        proxy = airports.get(row["airport"], {}).get(row["key"])
        if proxy is None:
            continue
        node = dict(proxy)
        node["name"] = label
        proxies.append(node)
    cfg = {"mixed-port": 27890, "mode": "rule", "log-level": "silent",
           "external-controller": "127.0.0.1:27891", "proxies": proxies,
           "proxy-groups": [{"name": "measure", "type": "select",
                             "proxies": [p["name"] for p in proxies]}],
           "rules": ["MATCH,measure"]}
    os.makedirs(os.path.dirname(os.path.abspath(path)), exist_ok=True)
    with open(path, "w", encoding="utf-8") as f:
        yaml.safe_dump(cfg, f, allow_unicode=True, sort_keys=False)
    return len(proxies)


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--report", action="store_true", help="read-only inventory report")
    ap.add_argument("--sync", action="store_true",
                    help="atomically commit source identities and endpoint labels")
    ap.add_argument("--emit", action="store_true")
    ap.add_argument("--scratch", metavar="PATH", nargs="?",
                    const=os.path.join(WORK, "measure-all.yaml"),
                    help="write the measurement config and exit")
    ap.add_argument("--keep-current", action="store_true",
                    help="pin current members; refuse pins that fail safety checks")
    ap.add_argument("--only", nargs="+", metavar="AIRPORT",
                    help="only these present airport keys or display names")
    ap.add_argument("--out", default=os.path.join(WORK, "Script.new.js"))
    args = ap.parse_args()
    if args.report and (args.sync or args.emit or args.scratch):
        ap.error("--report is read-only; do not combine it with --sync, --emit or --scratch")

    try:
        snapshot = sync_inventory(write=args.sync)
    except (OSError, ValueError) as exc:
        ap.error(clean(exc))
    airports, stored = snapshot["airports"], snapshot["registry"]
    registry, sources = stored["nodes"], snapshot["sources"]
    new, gone = snapshot["new"], snapshot["gone"]
    present = {source["key"]: source for source in sources if source["present"]}
    only = None
    if args.only:
        only = []
        for value in args.only:
            if value in present:
                key = value
            else:
                matches = [key for key, source in present.items()
                           if source["name"] == clean(value)]
                if len(matches) > 1:
                    ap.error("Airport name is ambiguous: %s; use one of %s"
                             % (clean(value), ", ".join(clean(key) for key in matches)))
                if not matches:
                    ap.error("Unknown or unavailable airport: %s; present sources: %s"
                             % (clean(value), ", ".join("%s (%s)" % (s["name"], clean(k))
                                                       for k, s in present.items())))
                key = matches[0]
            if key not in only:
                only.append(key)
    if args.sync:
        print("synced %s" % REGISTRY)
    if args.scratch:
        n = write_scratch(registry, airports, args.scratch)
        print("wrote %s  (%d endpoints)" % (args.scratch, n))
        return 0
    measured = load_measured(registry)
    egress = load_egress(registry)
    # Legacy probe files identify labels, not endpoint hashes. Uncommitted new
    # labels cannot inherit old or manually supplied label-only measurements.
    for label in new:
        measured.pop(label, None)
        egress.pop(label, None)
    cands = candidates(registry, airports, measured, egress, only=only)

    print("airport  prefix  state  nodes  answered 3/3  own exit IP  fastest three")
    for source in sources:
        air = source["key"]
        rows = cands.get(air, [])
        endpoints = airports.get(air, {})
        live = sum(1 for label, row in registry.items()
                   if row["airport"] == air and row["key"] in endpoints
                   and (measured.get(label) or {}).get("ok") == 3)
        best = "  ".join("%s %dms" % (c[2], c[0]) for c in rows[:3])
        state = "present" if source["present"] else "gone"
        print("%s (%s)  %s  %s  %d  %d  %d  %s"
              % (source["name"], clean(air), source["prefix"], state,
                 len(endpoints), live, len(rows),
                 best or ("-" if air in cands else "(unavailable or excluded)")))
    for field, title in (("new_sources", "new sources"), ("gone_sources", "gone sources")):
        if snapshot[field]:
            print("  %s: %s" % (title, ", ".join("%s (%s)" % (s["name"], clean(s["key"]))
                                                for s in snapshot[field])))
    for source in snapshot["source_errors"]:
        print("  unavailable: %s (%s): %s"
              % (source["name"], clean(source["key"]), source["error"]))
    print("\nregistry: %d labels, %d new, %d gone" % (len(registry), len(new), len(gone)))
    if new:
        print("  new : %s" % " ".join(sorted(new)))
    if gone:
        print("  gone: %s  (endpoint no longer in a present subscription)"
              % " ".join(sorted(gone)))
    if not args.sync and (new or snapshot["new_sources"]):
        print("  preview only: --sync retains the new source and endpoint labels")

    if not args.emit:
        return 0
    available = sum(len(v) for v in cands.values())
    if available < EXIT_COUNT:
        print("\nnot enough measured nodes for at least %d exits -- run "
              "any\\scripts\\probe-pool.py <labels> --quality --run" % EXIT_COUNT)
        return 1
    if available < EXIT_COUNT * DEPTH:
        print("\nwarning: only %d distinct eligible nodes; emitting variable-depth "
              "exits (target maximum %d)" % (available, DEPTH))
    try:
        pins = live_pins(registry) if args.keep_current else None
        if pins:
            print("\npinned from the live table: %s"
                  % "  ".join("exit-%02d %s" % (i + 1, "+".join(p))
                              for i, p in enumerate(pins) if p))
        exits = assign(cands, pins)
        text = emit(registry, airports, exits, args.out, sources=sources)
    except (OSError, ValueError) as exc:
        print("\nrefused candidate: %s" % clean(exc))
        return 1
    print("\nwrote %s  (%d bytes)" % (args.out, len(text)))
    prefixes = {source["key"]: source["prefix"] for source in sources}
    for i, row in enumerate(exits, 1):
        cells = ["%s %s %dms %s" % (c[2], prefixes[registry[c[2]]["airport"]],
                                   c[0], egress[c[2]]) for c in row]
        print("  exit-%02d  %s" % (i, "  ".join(cells)))
    return 0


if __name__ == "__main__":
    sys.exit(main())
