# Validate the EXITS table against every subscription the way Verge builds it:
#   subscription YAML -> Merge.yaml dict-merge -> real Script.js -> core -t
# The subscription list is discovered from profiles.yaml on every run, so a new
# airport is covered by the next validation and a deleted one stops being
# validated without editing this file.
# Read-only against production: nothing is written back into the Verge profile dir.
import hashlib
import json
import os
import re
import subprocess
import sys
import unicodedata

import yaml
from yaml_config import ConfigLoader

VERGE = os.path.expandvars(
    r"%APPDATA%\io.github.clash-verge-rev.clash-verge-rev")
PROFILES = os.path.join(VERGE, "profiles")
PROFILES_INDEX = os.path.join(VERGE, "profiles.yaml")
# Which script to validate: the live one by default, a candidate when given.
SCRIPT = (sys.argv[1] if len(sys.argv) > 1
          else os.path.join(PROFILES, "Script.js"))
MERGE = os.path.join(PROFILES, "Merge.yaml")
CORE = r"D:\APP\Clash Verge\verge-mihomo.exe"
HERE = os.path.dirname(os.path.abspath(__file__))          # any\scripts\clash
ROOT = os.path.dirname(os.path.dirname(os.path.dirname(HERE)))
WORK = os.path.join(ROOT, "var", "validate")               # scratch, stays in var
EXPECT_EXITS = 10
# Exits carry 1..DEPTH members: a manual edit may leave an exit with fewer
# backups, and that is a warning in the board, not a reason to refuse the whole
# apply. The upper bound belongs to the builder that emits the table, so read it
# from there -- a second copy here would refuse a pool the builder just produced.
MIN_DEPTH = 1


def _max_depth():
    import importlib.util
    path = os.path.join(os.path.dirname(os.path.dirname(
        os.path.abspath(__file__))), "build-pool.py")
    try:
        spec = importlib.util.spec_from_file_location("clash_depth_source", path)
        module = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(module)
        return int(module.DEPTH)
    except Exception:
        return 4


MAX_DEPTH = _max_depth()

# Subscription display names are external content: invisible characters,
# tabs and newlines included, are escaped so nothing rides along unseen.
HIDDEN = {"Cc", "Cf", "Cs", "Zl", "Zp"}


def clean(s):
    return "".join(c if unicodedata.category(c) not in HIDDEN
                   else "[U+%04X]" % ord(c) for c in s)


def deep_merge_dicts(base, patch):
    # Verge merges maps deeply; list values replace wholesale. Merge.yaml is
    # supposed to carry dict keys only, so lists here would be a red flag.
    for k, v in patch.items():
        if isinstance(v, dict) and isinstance(base.get(k), dict):
            deep_merge_dicts(base[k], v)
        else:
            base[k] = v
    return base


def load(path):
    with open(path, "r", encoding="utf-8") as f:
        return yaml.load(f, Loader=ConfigLoader)


def remote_sources():
    # Every remote item in the profile index, in index order. Nothing is
    # dropped here: a remote whose file is gone or unreadable is reported as a
    # failure below, not as a subscription that quietly stopped existing.
    index = load(PROFILES_INDEX) or {}
    items = index.get("items") or []
    out = []
    for item in items:
        if not isinstance(item, dict) or item.get("type") != "remote":
            continue
        uid = str(item.get("uid") or "")
        name = clean(str(item.get("name") or "?"))
        safe_uid = re.sub(r"[^A-Za-z0-9_-]", "_", uid)[:40] or "remote"
        digest = hashlib.sha256(uid.encode("utf-8")).hexdigest()[:12]
        stem = "%s-%s" % (safe_uid, digest)
        out.append({
            "uid": uid,
            "label": "%s (%s)" % (name, clean(uid)),
            "stem": stem,
            "file": os.path.join(PROFILES, str(item.get("file") or "")),
        })
    return out


def node_proxies(cfg):
    # A node source has a proxies list whose entries carry name and server.
    if not isinstance(cfg, dict) or not isinstance(cfg.get("proxies"), list):
        return None
    return [p for p in cfg["proxies"]
            if isinstance(p, dict) and p.get("name") and p.get("server")]


def build(src):
    # subscription YAML -> Merge.yaml -> Script.js -> core -t for one source.
    cfg = load(src["file"])
    nodes = node_proxies(cfg)
    if nodes is None:
        return ["no usable proxies list"], None, None
    if not nodes:
        # The subscription itself ships no usable node. That says nothing about
        # the exit table being validated, so it is reported and skipped rather
        # than failing the run: one empty airport used to block every apply.
        return None, "empty", None
    deep_merge_dicts(cfg, load(MERGE) or {})
    os.makedirs(WORK, exist_ok=True)
    raw = os.path.join(WORK, src["stem"] + ".in.json")
    with open(raw, "w", encoding="utf-8") as f:
        json.dump(cfg, f, ensure_ascii=False)
    out = os.path.join(WORK, src["stem"] + ".out.json")
    r = subprocess.run(
        ["bun", os.path.join(HERE, "run-script.js"), SCRIPT, raw, out,
         src["uid"]],
        capture_output=True, text=True, encoding="utf-8", errors="replace",
        creationflags=subprocess.CREATE_NO_WINDOW if os.name == "nt" else 0)
    if r.returncode != 0:
        return ["script failed: %s" % clean(r.stderr.strip())[:300]], None, None
    info = json.loads(r.stdout.strip().splitlines()[-1])
    with open(out, "r", encoding="utf-8") as f:
        built = json.load(f)
    ypath = os.path.join(WORK, src["stem"] + ".built.yaml")
    with open(ypath, "w", encoding="utf-8") as f:
        yaml.safe_dump(built, f, allow_unicode=True, sort_keys=False)
    t = subprocess.run([CORE, "-d", VERGE, "-f", ypath, "-t"],
                       capture_output=True, text=True,
                       encoding="utf-8", errors="replace",
                       creationflags=subprocess.CREATE_NO_WINDOW if os.name == "nt" else 0)
    depths = sorted(set(info["depths"]))
    problems = []
    if t.returncode != 0:
        err = "\n".join(l for l in (t.stdout + t.stderr).splitlines()
                        if "level=error" in l or "failed" in l)
        problems.append("core -t rc=%d %s" % (t.returncode,
                                              clean(err.strip())[:600]))
    if info["exitGroups"] != EXPECT_EXITS:
        problems.append("exit groups %d, want %d"
                        % (info["exitGroups"], EXPECT_EXITS))
    if info["listeners"] != EXPECT_EXITS:
        problems.append("listeners %d, want %d"
                        % (info["listeners"], EXPECT_EXITS))
    bad_depth = [d for d in depths if not MIN_DEPTH <= d <= MAX_DEPTH]
    if bad_depth:
        problems.append("group depths %s, want every group between %d and %d"
                        % (depths, MIN_DEPTH, MAX_DEPTH))
    return problems, info, t.returncode


def main():
    try:
        merge = load(MERGE) or {}
        sources = remote_sources()
    except (yaml.YAMLError, ValueError, OSError) as e:
        print("FAIL cannot read validation inputs: %s"
              % clean("%s: %s" % (type(e).__name__, e))[:200])
        return 1
    merge_lists = [k for k, v in merge.items() if isinstance(v, list)]
    print("Merge.yaml top-level list keys (must be empty): %s" % merge_lists)
    print("remote subscriptions in profiles.yaml: %d" % len(sources))
    failures = 0
    validated = 0
    skipped = 0
    for src in sources:
        label = src["label"]
        if not os.path.isfile(src["file"]):
            print("%-24s FAIL profile YAML not found" % label)
            failures += 1
            continue
        try:
            problems, info, rc = build(src)
        except (yaml.YAMLError, ValueError, KeyError, OSError) as e:
            print("%-24s FAIL unreadable: %s"
                  % (label, clean("%s: %s" % (type(e).__name__, e))[:200]))
            failures += 1
            continue
        if info == "empty":
            # An airport with no nodes of its own cannot say anything about the
            # exit table, so it is skipped instead of failing the apply.
            print("%-24s SKIP subscription ships no usable node" % label)
            skipped += 1
            continue
        if info is None:
            print("%-24s FAIL %s" % (label, problems[0]))
            failures += 1
            continue
        validated += 1
        print("%-24s rc=%d groups=%d exits=%d listeners=%d depths=%s %s" % (
            label, rc, info["totalGroups"], info["exitGroups"], info["listeners"],
            sorted(set(info["depths"])), "OK" if not problems else "FAIL"))
        if problems:
            failures += 1
            for p in problems:
                print("    %s" % p)
            for g, m in info["members"].items():
                print("    %s -> %s" % (g, m))
    if not validated:
        print("FAIL no remote subscription with usable nodes in profiles.yaml")
        failures += 1
    print("\nvalidated: %d   skipped: %d   FAILURES: %d"
          % (validated, skipped, failures))
    return 1 if failures else 0


if __name__ == "__main__":
    sys.exit(main())
