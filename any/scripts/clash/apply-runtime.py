# Patch the exit groups inside Verge's already-generated runtime config, and
# inject the pool nodes the new Script.js carries.
#
# Why patch instead of regenerate: clash-verge.yaml is profile + Merge.yaml +
# Script.js PLUS Verge's own injected settings (tun, dns, mixed-port 7897,
# controller pipe). Regenerating from the profile alone would drop those and
# break the main tunnel. So only two things are touched: the POOL nodes are
# appended to `proxies` (skipping any name the profile already defines, exactly
# as the script does), and the 10 exit groups' member lists are replaced.
#
# Writes a scratch copy only. Nothing production changes here.
import io
import os

import yaml
from pool_format import parse_pool, parse_exits, merge_pool
from yaml_config import ConfigLoader

VERGE = os.path.expandvars(
    r"%APPDATA%\io.github.clash-verge-rev.clash-verge-rev")
RUNTIME = os.path.join(VERGE, "clash-verge.yaml")
SCRIPT = os.path.join(VERGE, "profiles", "Script.js")
HERE = os.path.dirname(os.path.abspath(__file__))          # any\scripts\clash
ROOT = os.path.dirname(os.path.dirname(os.path.dirname(HERE)))
SCRATCH = os.path.join(ROOT, "var", "validate", "clash-verge.patched.yaml")

def render_runtime(runtime, script, output):
    with io.open(script, encoding="utf-8-sig") as handle:
        text = handle.read()
    rows = parse_exits(text)
    if len(rows) != 10:
        raise ValueError("parsed %d rows, expected 10" % len(rows))
    for group, _account, _port, members in rows:
        if not members or len(members) != len(set(members)):
            raise ValueError(group + ": empty or duplicate members")
    with io.open(runtime, encoding="utf-8-sig") as handle:
        cfg = yaml.load(handle, Loader=ConfigLoader)
    if not isinstance(cfg, dict):
        raise ValueError("runtime config must be a mapping")
    proxies = merge_pool(cfg.get("proxies") or [], parse_pool(text))
    nodes = {p["name"] for p in proxies if isinstance(p, dict)}
    cfg["proxies"] = proxies
    groups = {g["name"]: g for g in cfg.get("proxy-groups") or [] if isinstance(g, dict)}
    listeners = {l["name"]: l for l in cfg.get("listeners") or [] if isinstance(l, dict)}
    report = []
    for group, account, port, wanted in rows:
        if any(member not in nodes for member in wanted):
            raise ValueError("%s: candidate member missing from runtime proxies" % group)
        if group not in groups:
            raise ValueError("%s: group missing from runtime config" % group)
        if account not in listeners:
            raise ValueError("%s: listener missing from runtime config" % account)
        if listeners[account].get("port") != port:
            raise ValueError("%s: listener port mismatch" % account)
        if listeners[account].get("proxy") != group:
            raise ValueError("%s: listener not pinned to %s" % (account, group))
        old = list(groups[group].get("proxies") or [])
        groups[group]["proxies"] = list(wanted)
        report.append((group, port, old, list(wanted)))

    output = os.fspath(output)
    os.makedirs(os.path.dirname(output), exist_ok=True)
    with io.open(output, "w", encoding="utf-8") as handle:
        yaml.safe_dump(cfg, handle, allow_unicode=True, sort_keys=False,
                       default_flow_style=False, width=10 ** 6)
    return cfg, rows, report


def exits_from_script():
    with io.open(SCRIPT, encoding="utf-8-sig") as handle:
        return parse_exits(handle.read())


def pool_from_script():
    with io.open(SCRIPT, encoding="utf-8-sig") as handle:
        return parse_pool(handle.read())


def main():
    cfg, rows, report = render_runtime(RUNTIME, SCRIPT, SCRATCH)
    for group, port, old, new in report:
        print("%s %d  %d -> %d  %s" % (
            group, port, len(old), len(new), ", ".join(new)))
    print("\nscratch: %s (%d bytes)" % (SCRATCH, os.path.getsize(SCRATCH)))
    print("mixed-port preserved:", cfg.get("mixed-port"))
    print("tun enable preserved:", (cfg.get("tun") or {}).get("enable"))
    print("controller pipe preserved:", bool(cfg.get("external-controller-pipe")))
    print("total groups:", len(cfg.get("proxy-groups") or []))
    print("total listeners:", len(cfg.get("listeners") or []))
if __name__ == "__main__":
    main()
