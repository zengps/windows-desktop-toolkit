"""Restore only ExitBoard-New at sign-in. Check both backends on demand."""
import argparse
from datetime import datetime
import json
import os
from pathlib import Path
import sys
import time

import psutil
import yaml

# Match the new desktop before pool_manager binds its per-process paths. The
# legacy half always uses the separate, explicit Clash Verge paths.
if __name__ == "__main__":
    os.environ.pop("EXITBOARD_INSTANCE", None)
    os.environ["EXITBOARD_HOME"] = str(Path(os.environ["LOCALAPPDATA"]) / "ExitBoard-New")

if __package__:
    from . import pool_manager as pm
else:
    import pool_manager as pm


def check(*, legacy):
    rows, selected = pm._desktop_live_rows(legacy=legacy)
    if not pm.EXIT_COUNT <= len(rows) <= (pm.EXIT_COUNT if legacy else pm.MAX_NEW_EXITS):
        return {"state": "no-valid-publication"}
    pm.validate_exits(rows, pm.DEPTH, len(rows))
    waiting = [port for group, _, port, _ in rows if (group, port) not in selected]
    return {"state": "waiting" if waiting else "ready", "ports": [r[2] for r in rows],
            "pending": waiting}


def start_private():
    # Use the same lock as Apply across pair validation and backend-start.
    # A draft may already have different members or more exits than this pair.
    with pm._operation():
        if not pm.independent_runtime._home:
            raise ValueError("Not a private instance")
        if pm._trial_active(pm._trial_record()):
            raise pm._PoolBusy("Timed publication trial is still active")
        _, nodes, rows = pm._parse_candidate(pm.SCRIPT)
        pm.validate_exits(rows, pm.DEPTH, len(rows))
        cfg = yaml.safe_load(pm.RUNTIME.read_bytes())
        if (not pm.EXIT_COUNT <= len(rows) <= pm.MAX_NEW_EXITS or not isinstance(cfg, dict)
                or cfg.get("allow-lan") is not False or cfg.get("tun")
                or not nodes or cfg.get("proxies") != nodes
                or any(port in range(18081, 18081 + pm.EXIT_COUNT) for _, _, port, _ in rows)):
            raise ValueError("Invalid private publication")
        listeners = cfg.get("listeners") or []
        groups = cfg.get("proxy-groups") or []
        if (not isinstance(listeners, list) or not isinstance(groups, list)
                or not len(listeners) == len(groups) == len(rows)):
            raise ValueError("Incomplete private publication")
        for (name, account, port, members), listener, group in zip(rows, listeners, groups):
            if (listener != {"name": account, "type": "http", "listen": "127.0.0.1",
                             "port": port, "proxy": name}
                    or not isinstance(group, dict) or group.get("name") != name
                    or group.get("type") != "url-test" or group.get("proxies") != members):
                raise ValueError("Mismatched private publication")
        if not pm.ensure_backend()["ok"]:
            raise RuntimeError("Private backend not ready")


def restore(*, logon, report, timeout=180):
    deadline = time.monotonic() + timeout
    results = {}
    # Do not even wait on the legacy ports at sign-in. They belong to Clash
    # Verge, which the user starts separately if needed.
    pending = {"new": False}
    if not logon:
        pending["legacy"] = True
    while pending:
        for name, legacy in list(pending.items()):
            try:
                if logon and pm._trial_active(pm._trial_record()):
                    guard = pm.resume_trial_guard()
                    if not guard["ok"]:
                        raise pm._PoolBusy("Private recovery not ready")
                result = check(legacy=legacy)
                if logon and result["state"] == "waiting":
                    start_private()
            except (ValueError, yaml.YAMLError, pm._PoolFailure):
                # Do not log parser text, node fields, control secrets or URLs.
                result = {"state": "invalid-publication"}
            except (OSError, RuntimeError, psutil.Error) as exc:
                result = {"state": "start-pending", "reason": type(exc).__name__}
            if result != results.get(name):
                report(name, result)
                results[name] = result
            if not logon or result["state"] in ("ready", "invalid-publication"):
                del pending[name]
        if pending:
            remaining = deadline - time.monotonic()
            if remaining <= 0:
                for name in pending:
                    report(name, {**results[name], "state": "timeout"})
                break
            time.sleep(min(3, remaining))
    return all(item["state"] == "ready" for item in results.values())


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    mode = parser.add_mutually_exclusive_group(required=True)
    mode.add_argument("--logon", action="store_true", help="Restore the private ExitBoard-New backend only")
    mode.add_argument("--check", action="store_true", help="Report both backends without starting either")
    args = parser.parse_args()

    def report(name, result):
        line = json.dumps({"time": datetime.now().astimezone().isoformat(timespec="seconds"),
                           "target": name, **result})
        if args.logon:
            path = pm.VERGE / "var" / "restore.jsonl"
            try:
                path.parent.mkdir(parents=True, exist_ok=True)
                with path.open("a", encoding="utf-8") as log:
                    print(line, file=log)
            except OSError:
                # A full log volume must not prevent either backend starting.
                if sys.stderr:
                    print("Unable to write restore log", file=sys.stderr)
        if sys.stdout:
            print(line, flush=True)

    return 0 if restore(logon=args.logon, report=report) else 1


if __name__ == "__main__":
    raise SystemExit(main())
