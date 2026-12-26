"""Offline pool regressions. All mutable paths and controller calls are fixtures."""
import contextlib
import importlib.util
import io
import itertools
import json
from pathlib import Path
import shutil
import socket
import subprocess
import sys
import tempfile
import threading
import unittest
from unittest import mock

import yaml
import pool_manager as pm
import board
from clash import pipe
from clash.pool_format import parse_pool, parse_exits
from clash.yaml_config import ConfigLoader


def script(members=None, server="new.invalid", *, first_port=18081):
    members = members or ["A01"]
    pool = [{"name": label, "type": "http", "server": server, "port": 8080,
             "password": "fixture//only", "ws-opts": {"path": "https://example.invalid/a"}}
            for label in sorted(set(members))]
    return "var POOL = [\n" + "\n".join(json.dumps(node) + ", // fixture" for node in pool) + "\n];\nvar EXITS = [\n" + "\n".join(
        "['exit-%02d', 'account-%02d', %d, %s], // fixture" % (n, n, first_port + n - 1, repr(members))
        for n in range(1, 11)) + "\n];\n"


class Formats(unittest.TestCase):
    def test_urls_and_comments_survive(self):
        value = parse_pool(script())[0]
        self.assertEqual(value["password"], "fixture//only")
        self.assertEqual(value["ws-opts"]["path"], "https://example.invalid/a")
        with self.assertRaises(ValueError):
            parse_pool(script().replace('"new.invalid"', 'broken'))

    def test_numbered_rows_and_duplicates(self):
        text = script()
        rows = parse_exits(text)
        self.assertEqual([row[0] for row in rows], ["exit-%02d" % n for n in range(1, 11)])
        with self.assertRaises(ValueError):
            parse_exits(text.replace("exit-02", "exit-01"))

    def test_http_frames(self):
        self.assertEqual(pipe.read_response(io.BytesIO(b"HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\n\r\n2;key=value\r\n{}\r\n0\r\n\r\n")), (200, b"{}"))
        for raw in (b"HTTP/1.1 200 OK\r\nContent-Length: 8\r\n\r\n{}",
                    b"HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\n\r\n8\r\n{}"):
            with self.subTest(raw=raw), self.assertRaises(Exception):
                pipe.read_response(io.BytesIO(raw))

    def test_invalid_json_and_non_success_are_errors(self):
        for reply in ((200, b"not-json"), (200, b"[]"), (500, b"{}")):
            with mock.patch.object(pipe, "request", return_value=reply), self.assertRaises((ValueError, RuntimeError)):
                pipe.request_json("GET", "/proxies")

    def test_pipe_timeout_terminates_child(self):
        # Exercise subprocess.run's real timeout/kill path without opening any pipe.
        real_run = subprocess.run
        def waiting_child(args, **kwargs):
            return real_run([sys.executable, "-c", "import time; time.sleep(30)"], **kwargs)
        with mock.patch.object(pipe, "runtime_control", return_value=("", "fixture-pipe", "fixture")), mock.patch.object(pipe.subprocess, "run", side_effect=waiting_child):
            with self.assertRaises(TimeoutError):
                pipe.request("GET", "/proxies", timeout=.1)

    def test_config_yaml_preserves_strings_and_boolean_types(self):
        source = """on: off
yes: no
strings: [on, OFF, yes, No, 'true', 'false']
booleans: [true, false, True, False, TRUE, FALSE]
"""
        cfg = yaml.load(source, Loader=ConfigLoader)
        self.assertEqual(cfg["on"], "off")
        self.assertEqual(cfg["yes"], "no")
        self.assertEqual(cfg["strings"], ["on", "OFF", "yes", "No", "true", "false"])
        for actual, expected in zip(cfg["booleans"], [True, False] * 3):
            self.assertIs(actual, expected)
        self.assertEqual(yaml.safe_load(yaml.safe_dump(cfg)), cfg)
        self.assertIs(yaml.safe_load("off"), False)


def sandbox_pool(stack, root):
    """Redirect both modules' path globals, including copies held by the builder."""
    stack.enter_context(mock.patch.dict(pm.os.environ, {"EXITBOARD_HOME": str(root)}))
    stack.enter_context(mock.patch.multiple(
        pm, ROOT=root, VERGE=root, PROFILES=root, SCRIPT=root / "Script.js",
        RUNTIME=root / "runtime.yaml", CORE=root / "mock-core.exe",
        LEGACY_VERGE=root / "absent-verge", LEGACY_RUNTIME=root / "absent-verge" / "runtime.yaml",
        LEGACY_SCRIPT=root / "absent-verge" / "profiles" / "Script.js",
        LEGACY_CORE=root / "absent-verge" / "core.exe",
        DRAFT=root / "draft.json", POOL_DIR=root / "pool"))
    stack.enter_context(mock.patch.multiple(
        pm.independent_runtime, _home=str(root), DATA=root, PROFILES=pm.PROFILES,
        POOL_SCRIPT=pm.SCRIPT, PROFILES_INDEX=root / "profiles.yaml", REGISTRY=root / "registry.json",
        RUNTIME=pm.RUNTIME, CORE=pm.CORE, VERGE_CORE=root / "absent-verge" / "core.exe",
        ensure_layout=mock.DEFAULT, ensure_core=mock.Mock(return_value=pm.CORE),
        ensure_runtime=mock.Mock(return_value=pm.RUNTIME)))
    # Both preflight and post-reload checks would inspect the host's real ports.
    stack.enter_context(mock.patch.object(pm, "_check_listener_ports", autospec=True))


class PoolFixture(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory(prefix="pool-audit-")
        self.root = Path(self.temp.name)
        self.stack = contextlib.ExitStack()
        sandbox_pool(self.stack, self.root)
        # The candidate below declares 18081–18090 even when the test runner
        # itself was launched by the parallel (38081–38090) desktop instance.
        (self.root / "settings.json").write_text(json.dumps({"first_port": 18081}), encoding="utf-8")
        pm.SCRIPT.write_text(script(server="old.invalid"), encoding="utf-8")
        runtime = {"external-controller": "127.0.0.1:19990", "secret": "fixture-only",
                   "mixed-port": 17897, "proxies": parse_pool(script(server="old.invalid")),
                   "proxy-groups": [{"name": row[0], "type": "url-test", "proxies": row[3]} for row in parse_exits(script())],
                   "listeners": [{"name": row[1], "port": row[2], "proxy": row[0]} for row in parse_exits(script())]}
        # Verge emits off without quotes; safe_dump would quote it and hide the bug.
        pm.RUNTIME.write_text(yaml.safe_dump(runtime) +
                              "find-process-mode: off\nallow-lan: false\ntun:\n  enable: true\n",
                              encoding="utf-8")
        self.source = self.root/"candidate.js"
        self.source.write_text(script(), encoding="utf-8")
        self.stack.enter_context(mock.patch.object(pm.subprocess, "run", return_value=subprocess.CompletedProcess([], 0, "", "")))
        self.reload = self.stack.enter_context(mock.patch.object(pm, "_reload"))
        self.stack.enter_context(mock.patch.object(pm, "_pipe_request", return_value=(200, {"proxies": {
            "exit-%02d" % n: {"type": "URLTest", "all": ["A01"], "now": "A01"} for n in range(1, 11)}})))

    def assert_independent_runtime(self, cfg):
        self.assertEqual(cfg["external-controller"], "127.0.0.1:19990")
        self.assertEqual(cfg["secret"], "fixture-only")
        self.assertIs(cfg["allow-lan"], False)
        self.assertEqual(cfg["rules"], ["MATCH,REJECT"])
        text = self.source.read_text(encoding="utf-8")
        rows = parse_exits(text)
        self.assertEqual(cfg["proxies"], parse_pool(text))
        self.assertCountEqual([(g["name"], g["type"], g["proxies"]) for g in cfg["proxy-groups"]],
                              [(group, "url-test", members) for group, _, _, members in rows])
        self.assertCountEqual([(l["name"], l["type"], l["listen"], l["port"], l["proxy"])
                               for l in cfg["listeners"]],
                              [(account, "http", "127.0.0.1", port, group) for group, account, port, _ in rows])
        for ingress in ("mixed-port", "port", "socks-port", "redir-port", "tproxy-port", "tun", "external-controller-pipe"):
            self.assertNotIn(ingress, cfg)

    def tearDown(self):
        self.stack.close()
        self.temp.cleanup()

    def row(self, label, airport="fixture", key=None, ok=3, median=100,
            egress="192.0.2.1", **extra):
        """A registry row as the pool builder publishes it."""
        row = {"airport": airport, "key": key or label, "name": label,
               "server": "fixture.invalid", "ok": ok, "median": median,
               "egress": egress, "quality": {}}
        row.update(extra)
        return row

    def inventory(self, rows, stale=()):
        """The read-only inventory _inventory() returns, built from real rows.

        Endpoints mirror the live subscription. A label in `stale` stays in the
        registry while its endpoint is gone, which is the dropped-subscription
        case an add must refuse.
        """
        nodes = {label: dict(row) for label, row in rows.items()}
        airports = {}
        for label, row in nodes.items():
            if label in stale:
                continue
            airports.setdefault(row["airport"], {})[str(row["key"])] = {
                "name": row.get("name", label), "server": row.get("server", "fixture.invalid"),
                "port": 8080, "password": "fixture//only"}
        source = [{"key": "fixture", "name": "Fixture"}]
        return {"registry": {"nodes": nodes, "airports": {"fixture": "Fixture"},
                             "sources": source},
                "airports": airports, "sources": source, "source_errors": [],
                "new_sources": [], "gone_sources": [], "new": [], "gone": []}

    def test_apply_builds_private_config_from_candidate_only(self):
        # An older runtime can contain nodes, groups and ingress not owned by
        # this candidate. The independent core must not inherit any of them.
        old = yaml.load(pm.RUNTIME.read_bytes(), Loader=ConfigLoader)
        old.update({"allow-lan": True, "rules": ["MATCH,DIRECT"], "external-controller-pipe": "fixture-pipe"})
        old["proxies"] += parse_pool(script(["OLD"], server="stale.invalid"))
        old["proxy-groups"].append({"name": "legacy", "type": "select", "proxies": ["OLD"]})
        old["listeners"].append({"name": "legacy-ingress", "type": "http", "listen": "0.0.0.0",
                                 "port": 17898, "proxy": "legacy"})
        pm.RUNTIME.write_text(yaml.safe_dump(old), encoding="utf-8")
        result = pm.apply_script(self.source)
        self.assertTrue(result["ok"], result)
        cfg = yaml.safe_load(pm.RUNTIME.read_text())
        self.assert_independent_runtime(cfg)
        self.assertEqual(self.reload.call_count, 1)
        self.assertEqual(list(pm.POOL_DIR.iterdir()), [])
        self.assertTrue(self.source.exists())

    def test_standalone_runtime_preserves_process_mode_and_booleans(self):
        path = Path(pipe.__file__).with_name("apply-runtime.py")
        spec = importlib.util.spec_from_file_location("apply_runtime_fixture", path)
        module = importlib.util.module_from_spec(spec)
        with mock.patch.object(sys, "path", [str(path.parent)] + sys.path):
            spec.loader.exec_module(module)
        scratch = self.root / "standalone.yaml"
        with mock.patch.multiple(module, SCRIPT=str(self.source),
                                 RUNTIME=str(pm.RUNTIME), SCRATCH=str(scratch)), \
                contextlib.redirect_stdout(io.StringIO()):
            module.main()
        cfg = yaml.safe_load(scratch.read_text(encoding="utf-8"))
        self.assertEqual(cfg["find-process-mode"], "off")
        self.assertIs(cfg["allow-lan"], False)
        self.assertIs(cfg["tun"]["enable"], True)
        self.assertEqual(cfg["proxies"][0]["server"], "new.invalid")

    def test_render_verge_runtime_preserves_verge_owned_settings(self):
        path = Path(pipe.__file__).with_name("apply-runtime.py")
        spec = importlib.util.spec_from_file_location("apply_runtime_render_fixture", path)
        module = importlib.util.module_from_spec(spec)
        with mock.patch.object(sys, "path", [str(path.parent)] + sys.path):
            spec.loader.exec_module(module)
        legacy = pm.LEGACY_VERGE
        legacy.mkdir(parents=True)
        runtime = legacy / "runtime.yaml"
        runtime.write_bytes(pm.RUNTIME.read_bytes())
        output = self.root / "scratch.yaml"
        cfg, rows, report = module.render_runtime(str(runtime), str(self.source), str(output))
        self.assertEqual([row[2] for row in rows], list(range(18081, 18091)))
        self.assertEqual(cfg["mixed-port"], 17897)
        self.assertIs(cfg["tun"]["enable"], True)
        self.assertEqual(cfg["proxy-groups"][0]["proxies"], ["A01"])
        self.assertEqual(len(report), 10)
        self.assertEqual(runtime.read_bytes(), pm.RUNTIME.read_bytes())
        self.assertEqual(yaml.safe_load(output.read_text())["mixed-port"], 17897)

    def test_apply_legacy_script_patches_only_verge_pool_and_reloads(self):
        legacy = pm.LEGACY_VERGE
        profiles = legacy / "profiles"
        profiles.mkdir(parents=True)
        pm.LEGACY_RUNTIME.write_bytes(pm.RUNTIME.read_bytes())
        pm.LEGACY_SCRIPT.write_text(script(server="old.invalid"), encoding="utf-8")
        before = pm.LEGACY_RUNTIME.read_bytes()
        replies = []
        def request(method, path, body=None, timeout=8):
            replies.append((method, path, body))
            if method == "GET":
                return 200, {"proxies": {
                    row[0]: {"type": "URLTest", "all": list(row[3]), "now": row[3][0]}
                    for row in parse_exits(self.source.read_text(encoding="utf-8"))}}
            return 200, {}
        with mock.patch.object(pm, "_legacy_core_owns_rows", return_value=True), \
                mock.patch.object(pm, "_validate_legacy_candidate"), \
                mock.patch.object(pm, "legacy_request", side_effect=request):
            result = pm.apply_legacy_script(self.source, expected_revision=pm.draft_revision())
        self.assertTrue(result["ok"], result)
        self.assertEqual(pm.LEGACY_SCRIPT.read_bytes(), self.source.read_bytes())
        applied = yaml.load(pm.LEGACY_RUNTIME.read_text(encoding="utf-8"), Loader=ConfigLoader)
        self.assertEqual(applied["mixed-port"], 17897)
        self.assertIs(applied["tun"]["enable"], True)
        self.assertNotEqual(before, pm.LEGACY_RUNTIME.read_bytes())
        self.assertEqual([row[0] for row in replies], ["PUT", "GET"])
        self.assertEqual(replies[0][1], "/configs?force=true")
        self.assertEqual(replies[0][2], {"path": str(pm.LEGACY_RUNTIME)})
        self.assertEqual(list(pm.POOL_DIR.iterdir()), [])

    def test_legacy_apply_refuses_when_verge_does_not_own_the_exit_ports(self):
        legacy = pm.LEGACY_VERGE
        (legacy / "profiles").mkdir(parents=True)
        pm.LEGACY_RUNTIME.write_bytes(pm.RUNTIME.read_bytes())
        pm.LEGACY_SCRIPT.write_text(script(server="old.invalid"), encoding="utf-8")
        before = pm.LEGACY_SCRIPT.read_bytes(), pm.LEGACY_RUNTIME.read_bytes()
        with mock.patch.object(pm, "_legacy_core_owns_rows", return_value=False), \
                mock.patch.object(pm, "legacy_request") as request:
            result = pm.apply_legacy_script(self.source, expected_revision=pm.draft_revision())
        self.assertFalse(result["ok"])
        self.assertIn("未应用", "\n".join(result["errors"]))
        self.assertEqual(before, (pm.LEGACY_SCRIPT.read_bytes(), pm.LEGACY_RUNTIME.read_bytes()))
        request.assert_not_called()

    def test_apply_candidate_routes_default_home_to_verge(self):
        with mock.patch.object(pm.independent_runtime, "_home", ""), \
                mock.patch.object(pm, "_emit_candidate", return_value={"ok": True}) as emit:
            self.assertTrue(pm.apply_candidate(True)["ok"])
        self.assertIs(emit.call_args.kwargs["apply_target"], pm.apply_legacy_script)

    def test_apply_candidate_routes_isolated_home_to_private_core(self):
        with mock.patch.object(pm.independent_runtime, "_home", "C:/fixture/ExitBoard-New"), \
                mock.patch.object(pm, "_emit_candidate", return_value={"ok": True}) as emit:
            self.assertTrue(pm.apply_candidate(True)["ok"])
        self.assertIs(emit.call_args.kwargs["apply_target"], pm.apply_script)

    def test_new_desktop_state_does_not_read_legacy_exit_data(self):
        with mock.patch.object(board, "NEW_INSTANCE", True), \
                mock.patch.object(pm, "state", return_value={"ok": True, "draft": [], "nodes": {}}), \
                mock.patch.object(board.egress_status, "egress_statuses",
                                  side_effect=AssertionError("unexpected old-pool observation")) as observe:
            result = board.run_command("state", {})
        self.assertTrue(result["ok"])
        self.assertNotIn("legacy_exit_ips", result)
        observe.assert_not_called()

    def test_subscription_validation_preserves_process_mode_and_booleans(self):
        path = Path(pipe.__file__).with_name("validate.py")
        spec = importlib.util.spec_from_file_location("validate_fixture", path)
        module = importlib.util.module_from_spec(spec)
        with mock.patch.object(sys, "path", [str(path.parent)] + sys.path):
            spec.loader.exec_module(module)
        cfg = module.load(pm.RUNTIME)
        self.assertEqual(cfg["find-process-mode"], "off")
        self.assertIs(cfg["allow-lan"], False)
        self.assertIs(cfg["tun"]["enable"], True)

    def test_apply_candidate_requires_boolean_true(self):
        before = (pm.SCRIPT.read_bytes(), pm.RUNTIME.read_bytes())
        with mock.patch.object(pm, "_emit_candidate", side_effect=lambda *a, **kw: pm.apply_script(self.source)):
            for confirm in (False, None, "APPLY", 1):
                with self.subTest(confirm=confirm):
                    result = pm.apply_candidate(confirm)
                    self.assertFalse(result["ok"], result)
                    self.assertEqual((pm.SCRIPT.read_bytes(), pm.RUNTIME.read_bytes()), before)
                    self.assertTrue(self.source.exists())
            result = pm.apply_candidate(True)
        self.assertTrue(result["ok"], result)
        self.assertEqual(parse_pool(pm.SCRIPT.read_text())[0]["server"], "new.invalid")
        cfg = yaml.safe_load(pm.RUNTIME.read_text())
        self.assert_independent_runtime(cfg)

    def test_emit_removes_credential_bearing_candidate(self):
        inventory = self.inventory({"A01": self.row("A01")})
        candidate = script() + "\n// type: 'url-test'; var HEALTH_INTERVAL = 60; lazy: false; tolerance: 150; gstatic.com/generate_204\n"
        def emit(_nodes, _airports, _exits, path, **kwargs):
            Path(path).write_bytes(candidate.encode("utf-8"))
            return candidate
        builder = mock.Mock()
        builder.emit.side_effect = emit
        with mock.patch.object(pm, "_inventory", return_value=(builder, inventory)):
            result = pm.emit_candidate()
        self.assertTrue(result["ok"], result)
        self.assertNotIn("path", result)
        self.assertEqual(result["bytes"], len(candidate.encode("utf-8")))
        self.assertEqual(result["sha256"], pm.hashlib.sha256(candidate.encode("utf-8")).hexdigest())
        self.assertEqual(list(pm.POOL_DIR.glob("Script.*.js")), [])
        builder.emit.assert_called_once()

    def test_rejected_reload_confirms_old_live_state_without_reloading_it_again(self):
        before = (pm.SCRIPT.read_bytes(), pm.RUNTIME.read_bytes())
        self.reload.side_effect = pm._CoreReloadFailure(
            "独立核心拒绝配置重载 (HTTP 503)", may_have_applied=False)
        result = pm.apply_script(self.source)
        self.assertFalse(result["ok"])
        self.assertIn("HTTP 503", "\n".join(result["errors"]))
        self.assertNotIn("回滚未完成", "\n".join(result["errors"]))
        self.assertEqual((pm.SCRIPT.read_bytes(), pm.RUNTIME.read_bytes()), before)
        self.assertEqual(self.reload.call_count, 1)
        self.assertEqual(list(pm.POOL_DIR.iterdir()), [])

    def test_uncertain_reload_keeps_backups_when_old_core_cannot_be_confirmed(self):
        before = (pm.SCRIPT.read_bytes(), pm.RUNTIME.read_bytes())
        self.reload.side_effect = [
            pm._CoreReloadFailure("独立核心重载结果未确认 (ConnectionError)", may_have_applied=True),
            pm._CoreReloadFailure("独立核心未就绪，候选未送出 (RuntimeError)", may_have_applied=False),
        ]
        result = pm.apply_script(self.source)
        errors = "\n".join(result["errors"])
        self.assertFalse(result["ok"])
        self.assertIn("核心回载未确认", errors)
        self.assertIn("独立核心未就绪", errors)
        self.assertEqual((pm.SCRIPT.read_bytes(), pm.RUNTIME.read_bytes()), before)
        self.assertEqual(self.reload.call_count, 2)
        self.assertTrue(list(pm.POOL_DIR.glob("apply-*/*.bak")))

    def test_readback_mismatch_reports_reason_and_rolls_back(self):
        before = (pm.SCRIPT.read_bytes(), pm.RUNTIME.read_bytes())
        with mock.patch.object(pm, "_pipe_request", return_value=(200, {"proxies": {
            "exit-%02d" % n: {"type": "URLTest", "all": ["Wrong"], "now": "Wrong"} for n in range(1, 11)}})):
            result = pm.apply_script(self.source)
        self.assertFalse(result["ok"])
        self.assertIn("回读出口1成员与候选不符", "\n".join(result["errors"]))
        self.assertNotIn("RuntimeError", "\n".join(result["errors"]))
        self.assertEqual((pm.SCRIPT.read_bytes(), pm.RUNTIME.read_bytes()), before)
        self.assertEqual(self.reload.call_count, 2)

    def test_external_change_is_not_rolled_back(self):
        def changed(_rows):
            pm.RUNTIME.write_text("external: newer\n", encoding="utf-8")
            raise RuntimeError("mismatch")
        with mock.patch.object(pm, "_readback", side_effect=changed):
            result = pm.apply_script(self.source)
        self.assertFalse(result["ok"])
        self.assertEqual(pm.RUNTIME.read_text(), "external: newer\n")
        self.assertTrue(list(pm.POOL_DIR.glob("apply-*/*.bak")))
        self.assertEqual(self.reload.call_count, 1)

    def test_validation_race_aborts_before_live_write(self):
        before = pm.RUNTIME.read_bytes()
        def change_during_validation(*args, **kwargs):
            pm.SCRIPT.write_text("external script", encoding="utf-8")
            return subprocess.CompletedProcess([], 0, "", "")
        with mock.patch.object(pm.subprocess, "run", side_effect=change_during_validation):
            result = pm.apply_script(self.source)
        self.assertFalse(result["ok"])
        self.assertEqual(pm.SCRIPT.read_text(), "external script")
        self.assertEqual(pm.RUNTIME.read_bytes(), before)
        self.reload.assert_not_called()

    def test_draft_revision_prevents_old_window_save(self):
        old = pm.draft_revision()
        pm.DRAFT.write_text('{"version":1,"exits":[]}', encoding="utf-8")
        original = pm.DRAFT.read_bytes()
        result = pm.save_draft([["A01"] for _ in range(10)], expected_revision=old)
        self.assertFalse(result["ok"])
        self.assertEqual(pm.DRAFT.read_bytes(), original)

    def test_lock_excludes_another_process(self):
        # The patched subprocess.run is bypassed here so the OS lock is tested.
        with pm._operation():
            code = "import pathlib,sys; sys.path.insert(0,sys.argv[1]); import pool_manager as p; p.DRAFT=pathlib.Path(sys.argv[2]); print(p.reset_draft())"
            proc = subprocess.Popen([sys.executable, "-X", "utf8", "-c", code, str(Path(pm.__file__).parent), str(pm.DRAFT)],
                                    stdout=subprocess.PIPE, stderr=subprocess.PIPE, text=True, encoding="utf-8")
            output, error = proc.communicate(timeout=10)
        self.assertEqual(proc.returncode, 0, error)
        self.assertIn("False", output)
        self.assertIn("其他窗口", output)

    def test_copy_to_another_pool_leaves_existing_members(self):
        exits = [["A01"] for _ in range(10)]
        exits[1] = ["B01"]
        pm._atomic_json(pm.DRAFT, {"version": 1, "exits": exits})
        inventory = self.inventory({"A01": self.row("A01"), "B01": self.row("B01")})
        with mock.patch.object(pm, "_inventory", return_value=(None, inventory)):
            result = pm.edit_draft(exits, ["A01"], 1)
        self.assertTrue(result["ok"], result)
        self.assertTrue(result["validation"]["ok"], result["validation"])
        saved = json.loads(pm.DRAFT.read_text())["exits"]
        self.assertEqual(saved[0], ["A01"])
        self.assertEqual(saved[1], ["B01", "A01"])

    def test_existing_target_member_is_not_duplicated(self):
        exits = [["A01"] for _ in range(10)]
        pm._atomic_json(pm.DRAFT, {"version": 1, "exits": exits})
        inventory = self.inventory({"A01": self.row("A01")})
        with mock.patch.object(pm, "_inventory", return_value=(None, inventory)):
            result = pm.edit_draft(exits, ["A01"], 5)
        self.assertTrue(result["ok"], result)
        self.assertEqual(json.loads(pm.DRAFT.read_text())["exits"], exits)

    def test_empty_draft_can_be_filled_one_exit_at_a_time(self):
        exits = [[] for _ in range(10)]
        pm._atomic_json(pm.DRAFT, {"version": 1, "exits": exits})
        inventory = self.inventory({"A01": self.row("A01"), "B01": self.row("B01")})
        with mock.patch.object(pm, "_inventory", return_value=(None, inventory)):
            for target, label in enumerate(("A01", "B01")):
                result = pm.edit_draft(exits, [label], target,
                                       expected_revision=pm.draft_revision())
                self.assertTrue(result["ok"], result)
                self.assertFalse(result["validation"]["ok"], result["validation"])
                exits[target] = [label]
                self.assertEqual(json.loads(pm.DRAFT.read_text())["exits"], exits)
                self.assertEqual(result["draft"], exits)


    def test_stale_member_elsewhere_does_not_block_a_healthy_join(self):
        exits = [["S01"]] + [["A01"] for _ in range(9)]
        pm._atomic_json(pm.DRAFT, {"version": 1, "exits": exits})
        inventory = self.inventory({"S01": self.row("S01"), "A01": self.row("A01"),
                                    "B01": self.row("B01")}, stale=("S01",))
        with mock.patch.object(pm, "_inventory", return_value=(None, inventory)):
            result = pm.edit_draft(exits, ["B01"], 1)
        self.assertTrue(result["ok"], result)
        self.assertFalse(result["validation"]["ok"], result["validation"])
        self.assertEqual(json.loads(pm.DRAFT.read_text())["exits"][1], ["A01", "B01"])

    def test_moving_the_last_member_can_empty_the_source(self):
        exits = [["A01"] for _ in range(10)]
        exits[5] = []
        pm._atomic_json(pm.DRAFT, {"version": 1, "exits": exits})
        inventory = self.inventory({"A01": self.row("A01")})
        with mock.patch.object(pm, "_inventory", return_value=(None, inventory)):
            result = pm.edit_draft(exits, ["A01"], 5, source=0)
        self.assertTrue(result["ok"], result)
        saved = json.loads(pm.DRAFT.read_text())["exits"]
        self.assertEqual(saved[0], [])
        self.assertEqual(saved[5], ["A01"])
        self.assertFalse(result["validation"]["ok"], result["validation"])

    def test_incomplete_draft_is_rejected_by_emit_and_apply(self):
        exits = [["A01"] for _ in range(10)]
        exits[2] = []
        pm._atomic_json(pm.DRAFT, {"version": 1, "exits": exits})
        inventory = self.inventory({"A01": self.row("A01")})
        before = (pm.SCRIPT.read_bytes(), pm.RUNTIME.read_bytes())
        with mock.patch.object(pm, "_inventory", return_value=(None, inventory)):
            emitted = pm.emit_candidate()
            applied = pm.apply_candidate(True)
        self.assertFalse(emitted["ok"], emitted)
        self.assertFalse(applied["ok"], applied)
        self.assertEqual((pm.SCRIPT.read_bytes(), pm.RUNTIME.read_bytes()), before)

    def test_missing_endpoint_is_rejected_without_expected_nodes(self):
        exits = [["A01"] for _ in range(10)]
        pm._atomic_json(pm.DRAFT, {"version": 1, "exits": exits})
        inventory = self.inventory({"A01": self.row("A01"), "B01": self.row("B01")},
                                   stale=("B01",))
        before = pm.DRAFT.read_bytes()
        with mock.patch.object(pm, "_inventory", return_value=(None, inventory)):
            for label in ("B01", "Z99"):
                with self.subTest(label=label):
                    result = pm.edit_draft(exits, [label], 1)
                    self.assertFalse(result["ok"], result)
                    self.assertEqual(pm.DRAFT.read_bytes(), before)

    def test_measured_node_still_requires_matching_identity(self):
        exits = [["A01"] for _ in range(10)]
        pm._atomic_json(pm.DRAFT, {"version": 1, "exits": exits})
        inventory = self.inventory({"A01": self.row("A01", airport="one", key="new")})
        before = pm.DRAFT.read_bytes()
        with mock.patch.object(pm, "_inventory", return_value=(None, inventory)):
            result = pm.edit_draft(exits, ["A01"], 2,
                                   expected_nodes={"A01": {"airport": "one", "key": "old"}})
        self.assertFalse(result["ok"], result)
        self.assertEqual(pm.DRAFT.read_bytes(), before)

    def test_admission_cannot_overwrite_a_newer_draft(self):
        exits = [["A01"] for _ in range(10)]
        pm._atomic_json(pm.DRAFT, {"version": 1, "exits": exits})
        inventory = self.inventory({"A01": self.row("A01", ok=0, median=0, egress="")})
        def probe(*args, **kwargs):
            inventory["registry"]["nodes"]["A01"].update(
                ok=3, median=100, egress="192.0.2.1")
            pm.DRAFT.write_text('{"newer":true}', encoding="utf-8")
            return {"ok": True}
        with mock.patch.object(pm, "_inventory", return_value=(None, inventory)), \
                mock.patch.object(pm, "test_nodes", side_effect=probe):
            result = pm.edit_draft(exits, ["A01"], 5)
        self.assertFalse(result["ok"])
        self.assertEqual(json.loads(pm.DRAFT.read_text()), {"newer": True})

    def test_multi_node_drop_never_overwrites_its_own_nodes(self):
        # Dropping several nodes onto the last free slot used to put every one
        # of them on that slot: only the last survived, yet the reply listed
        # each as placed. A drop now keeps all of its nodes or changes nothing.
        full = ["A%02d" % n for n in range(1, pm.DEPTH)]
        exits = [list(full)] + [["A01"] for _ in range(9)]
        pm._atomic_json(pm.DRAFT, {"version": 1, "exits": exits})
        inventory = self.inventory({label: self.row(label) for label in full + ["B01", "B02"]})
        before = pm.DRAFT.read_bytes()
        with mock.patch.object(pm, "_inventory", return_value=(None, inventory)):
            refused = pm.edit_draft(exits, ["B01", "B02"], 0)
            self.assertFalse(refused["ok"], refused)
            self.assertEqual(pm.DRAFT.read_bytes(), before)
            placed = pm.edit_draft(exits, ["B01", "B02"], 0, position=0)
        self.assertTrue(placed["ok"], placed)
        saved = json.loads(pm.DRAFT.read_text())["exits"][0]
        self.assertEqual(saved[:2], ["B01", "B02"])
        self.assertEqual(len(saved), pm.DEPTH)


class SubscriptionRotation(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory(prefix="pool-rotation-")
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name)
        self.stack = contextlib.ExitStack()
        self.addCleanup(self.stack.close)
        sandbox_pool(self.stack, self.root)
        self.builder = pm._builder()
        self.stack.enter_context(mock.patch.object(pm, "_builder", return_value=self.builder))
        self.stack.enter_context(mock.patch.object(pm, "_groups", return_value=[]))
        self.probe = self.stack.enter_context(mock.patch.object(pm, "test_nodes", side_effect=AssertionError("unexpected probe")))
        self.reload = self.stack.enter_context(mock.patch.object(pm, "_reload"))
        self.stack.enter_context(mock.patch.object(pm, "_pipe_request", side_effect=AssertionError("unexpected controller request")))
        self.old = {"name": "日本 IIJ", "type": "http", "server": "old.invalid", "port": 8080,
                    "sni": "old.invalid"}
        self.new = dict(self.old, server="new.invalid", port=8448, sni="new.invalid")
        self.proof = {"median": 100, "max": 120, "ok": 3, "egress": "192.0.2.1",
                      "egress_at": "2020-01-01T00:00:00+00:00", "egress_error": "",
                      "egress_skipped_at": "2020-01-02T00:00:00+00:00", "egress_source": "icanhazip"}
        self.builder._write_registry({"nodes": {"A01": {
            "airport": "fixture", "key": self.builder.endpoint_key("fixture", self.old),
            "name": self.old["name"], "server": self.old["server"], **self.proof}},
            "airports": {"fixture": "Fixture Airport"}})
        self.index: dict = {"items": [{"uid": "fixture", "type": "remote", "name": "Fixture Airport", "file": "nodes.yaml"}]}
        self.write_index()
        self.publish([self.new])
        pm.SCRIPT.write_text(script(), encoding="utf-8")
        pm.RUNTIME.write_text(yaml.safe_dump({"external-controller": "127.0.0.1:19990", "secret": "fixture-only",
            "proxies": parse_pool(script()),
            "listeners": [{"name": row[1], "port": row[2], "proxy": row[0]} for row in parse_exits(script())],
            "proxy-groups": [{"name": row[0], "type": "url-test", "proxies": row[3]} for row in parse_exits(script())]}), encoding="utf-8")
        pm._atomic_json(pm.DRAFT, {"version": 1, "exits": [["A01"] for _ in range(10)], "owner_note": "keep"})

    def write_index(self):
        (self.root / "profiles.yaml").write_text(yaml.safe_dump(self.index), encoding="utf-8")

    def publish(self, nodes):
        (self.root / "nodes.yaml").write_text(yaml.safe_dump({"proxies": nodes}, allow_unicode=True), encoding="utf-8")

    def assert_rotated(self):
        before = pm.SCRIPT.read_bytes(), pm.RUNTIME.read_bytes()
        result = board.run_command("state", {})
        self.assertTrue(result["ok"], result)
        self.assertEqual(result["draft"], [["A02"] for _ in range(10)])
        self.assertFalse(result["nodes"]["A01"]["present"])
        self.assertIn("连接参数已更新", result["nodes"]["A01"]["status_text"])
        self.assertTrue(result["nodes"]["A02"]["present"])
        self.assertIsNone(result["nodes"]["A02"]["median"])
        self.assertEqual(result["nodes"]["A02"]["egress"], "")
        self.assertEqual(result["nodes"]["A02"]["last_success_ip"], "")
        self.assertEqual(result["nodes"]["A01"]["last_success_ip"], self.proof["egress"])
        for field in ("egress_at", "egress_error", "egress_skipped_at", "egress_source"):
            self.assertEqual(result["nodes"]["A02"][field], "")
            self.assertEqual(result["nodes"]["A01"][field], self.proof[field])
        self.assertIn("尚未检测", " ".join(result["validation"]["errors"]))
        self.assertTrue(all("Fixture Airport" in line for line in result["draft_updates"]))
        self.assertEqual(before, (pm.SCRIPT.read_bytes(), pm.RUNTIME.read_bytes()))
        self.assertEqual(json.loads(pm.DRAFT.read_text())["owner_note"], "keep")
        self.probe.assert_not_called()
        self.reload.assert_not_called()
        return result

    def test_server_port_rotation_preserves_slots_and_does_not_probe(self):
        self.assert_rotated()

    def test_sni_only_rotation_preserves_identity_and_measurement_isolation(self):
        self.publish([dict(self.old, sni="rotated.invalid")])
        self.assert_rotated()

    def test_unchanged_endpoint_keeps_label_and_observations(self):
        self.publish([self.old])
        before = pm.DRAFT.read_bytes(), Path(self.builder.REGISTRY).read_bytes()
        result = pm.state()
        self.assertEqual(result["draft"], [["A01"] for _ in range(10)])
        self.assertTrue(result["validation"]["ok"], result)
        self.assertEqual(result["nodes"]["A01"]["median"], 100)
        for field in ("egress", "egress_at", "egress_error", "egress_skipped_at", "egress_source"):
            self.assertEqual(result["nodes"]["A01"][field], self.proof[field])
        self.assertEqual(before, (pm.DRAFT.read_bytes(), Path(self.builder.REGISTRY).read_bytes()))

    def test_ambiguous_or_renamed_nodes_are_not_guessed(self):
        for proxies, reason in [([self.new, dict(self.new, server="another.invalid")], "多个同名"),
                                ([dict(self.new, name="其他节点")], "未找到")]:
            with self.subTest(reason=reason):
                self.publish(proxies)
                before = pm.DRAFT.read_bytes()
                result = pm.state()
                self.assertEqual(result["draft"][0], ["A01"])
                self.assertFalse(result["validation"]["ok"])
                self.assertIn(reason, result["nodes"]["A01"]["status_text"])
                self.assertEqual(pm.DRAFT.read_bytes(), before)

    def test_stale_member_error_identifies_exit_airport_and_node(self):
        self.publish([dict(self.new, name="改名后的节点")])
        state = pm.state()
        self.assertFalse(state["validation"]["ok"])
        expected = "出口1 第1位：机场 Fixture Airport / 节点 日本 IIJ（标签 A01）"
        diagnostic = next(line for line in state["validation"]["errors"]
                          if line.startswith("出口1"))
        self.assertIn(expected, diagnostic)
        self.assertIn("当前订阅未找到", diagnostic)

        emitted = pm.emit_candidate()
        self.assertFalse(emitted["ok"])
        self.assertIn(expected, "\n".join(emitted["errors"]))


    def test_same_name_in_another_airport_does_not_match(self):
        self.index["items"][0]["uid"] = "other-airport"
        self.write_index()
        before = pm.DRAFT.read_bytes()
        result = pm.state()
        self.assertEqual(result["draft"][0], ["A01"])
        self.assertIn("机场当前未载入", result["nodes"]["A01"]["status_text"])
        self.assertEqual(pm.DRAFT.read_bytes(), before)

    def test_source_read_failure_and_partial_override_are_not_deletions(self):
        (self.root / "nodes.yaml").unlink()
        result = pm.state()
        self.assertIn("读取失败", result["nodes"]["A01"]["status_text"])
        self.assertEqual(result["draft"][0], ["A01"])
        self.publish([self.new])
        self.index["items"][0]["option"] = {"proxies": "override"}
        self.write_index()
        (self.root / "override.yaml").write_text("{broken", encoding="utf-8")
        result = pm.state()
        self.assertIn("读取失败", result["nodes"]["A01"]["status_text"])
        self.assertEqual(result["draft"][0], ["A01"])

    def test_duplicate_target_in_one_exit_blocks_only_that_exit(self):
        self.builder.sync_inventory(write=True)
        exits = [["A01", "A02"]] + [["A01"] for _ in range(9)]
        pm._atomic_json(pm.DRAFT, {"exits": exits})
        result = pm.state()
        self.assertEqual(result["draft"][0], ["A01", "A02"])
        self.assertEqual(result["draft"][1:], [["A02"] for _ in range(9)])
        self.assertIn("重复成员", " ".join(result["validation"]["errors"]))

    def test_two_old_members_cannot_collapse_to_one(self):
        registry = self.builder.load_registry()
        registry["nodes"]["A03"] = dict(registry["nodes"]["A01"], key="fixture|older")
        self.builder._write_registry(registry)
        pm._atomic_json(pm.DRAFT, {"exits": [["A01", "A03"]] + [["A01"] for _ in range(9)]})
        result = pm.state()
        self.assertEqual(result["draft"][0], ["A01", "A03"])
        self.assertEqual(result["draft"][1], ["A04"])
        self.assertIn("重复成员", " ".join(result["validation"]["errors"]))

    def test_notices_survive_refresh_save_and_clear_after_removal(self):
        first = self.assert_rotated()
        before = pm.DRAFT.read_bytes(), Path(self.builder.REGISTRY).read_bytes()
        again = pm.state()
        self.assertEqual(first["revision"], again["revision"])
        self.assertEqual(first["draft_updates"], again["draft_updates"])
        self.assertEqual(before, (pm.DRAFT.read_bytes(), Path(self.builder.REGISTRY).read_bytes()))
        saved = pm.save_draft(again["draft"], expected_revision=again["revision"])
        self.assertEqual(first["draft_updates"], saved["draft_updates"])
        exits = again["draft"]
        exits[0] = []
        removed = pm.save_draft(exits, expected_revision=saved["revision"])
        self.assertEqual(len(removed["draft_updates"]), 9)
        self.assertTrue(all(not x.startswith("出口1:") for x in removed["draft_updates"]))

    def test_absent_draft_uses_live_members_without_reloading(self):
        pm.DRAFT.unlink()
        result = self.assert_rotated_without_metadata()
        self.assertTrue(result["draft_saved"])

    def assert_rotated_without_metadata(self):
        result = pm.state()
        self.assertTrue(result["ok"], result)
        self.assertEqual(result["draft"], [["A02"] for _ in range(10)])
        self.assertEqual(parse_exits(pm.SCRIPT.read_text())[0][3], ["A01"])
        self.reload.assert_not_called()
        self.probe.assert_not_called()
        return result

    def test_corrupt_draft_is_never_overwritten_or_emitted(self):
        for text in ("{broken", '{"exits": [["A01"]]}'):
            with self.subTest(text=text):
                pm.DRAFT.write_text(text, encoding="utf-8")
                state = pm.state()
                self.assertTrue(state["draft_error"])
                self.assertFalse(state["validation"]["ok"])
                self.assertFalse(pm.emit_candidate()["ok"])
                self.assertEqual(pm.DRAFT.read_text(), text)
                self.probe.assert_not_called()

    def test_old_revision_and_concurrent_draft_change_are_rejected(self):
        revision = pm.draft_revision()
        state = pm.state()
        before = pm.DRAFT.read_bytes()
        self.assertFalse(pm.save_draft([["A01"] for _ in range(10)], expected_revision=revision)["ok"])
        self.assertEqual(pm.DRAFT.read_bytes(), before)
        self.assertNotEqual(state["revision"], revision)
        pm._atomic_json(pm.DRAFT, {"exits": [["A01"] for _ in range(10)]})
        inventory = pm._inventory
        def changed(*args, **kwargs):
            value = inventory(*args, **kwargs)
            pm.DRAFT.write_text('{"concurrent":true}', encoding="utf-8")
            return value
        with mock.patch.object(pm, "_inventory", side_effect=changed):
            result = pm.state()
        self.assertFalse(result["ok"], result)
        self.assertEqual(json.loads(pm.DRAFT.read_text()), {"concurrent": True})

    def test_emit_probes_new_identity_and_apply_still_requires_confirmation(self):
        self.assertFalse(pm.apply_candidate(False)["ok"])
        self.assertEqual(json.loads(pm.DRAFT.read_text())["exits"][0], ["A01"])
        emitted = []
        original_emit = self.builder.emit
        def capture(*args, **kwargs):
            text = original_emit(*args, **kwargs)
            emitted.extend(parse_pool(text))
            return text
        def measured(labels, **kwargs):
            self.assertEqual(labels, ["A02"])
            registry = self.builder.load_registry()
            self.assertNotIn("median", registry["nodes"]["A02"])
            registry["nodes"]["A02"].update(self.proof)
            self.builder._write_registry(registry)
            return {"ok": True}
        before = pm.SCRIPT.read_bytes(), pm.RUNTIME.read_bytes()
        with mock.patch.object(pm, "test_nodes", side_effect=measured), mock.patch.object(self.builder, "emit", side_effect=capture):
            result = pm.emit_candidate()
        self.assertTrue(result["ok"], result)
        self.assertEqual(emitted, [dict(self.new, name="A02")])
        self.assertEqual(before, (pm.SCRIPT.read_bytes(), pm.RUNTIME.read_bytes()))
        self.reload.assert_not_called()
        # The normal apply transaction is exercised with fixture core/validator replies.
        with mock.patch.object(pm.subprocess, "run", return_value=subprocess.CompletedProcess([], 0, "", "")), \
                mock.patch.object(pm, "_readback", return_value=[]):
            applied = pm.apply_candidate(True, expected_revision=pm.draft_revision())
        self.assertTrue(applied["ok"], applied)
        self.reload.assert_called_once()
        after = pm.state()
        self.assertEqual(after["draft_updates"], [])
        self.assertEqual(parse_pool(pm.SCRIPT.read_text()), [dict(self.new, name="A02")])

    def test_failed_new_measurement_blocks_generation_without_using_old_proof(self):
        with mock.patch.object(pm, "test_nodes", return_value={"ok": False, "errors": ["fixture failed"]}):
            result = pm.emit_candidate()
        self.assertFalse(result["ok"], result)
        self.assertEqual(parse_exits(pm.SCRIPT.read_text())[0][3], ["A01"])
        self.assertIsNone(pm.state()["nodes"]["A02"]["median"])
        self.reload.assert_not_called()


class Measurements(unittest.TestCase):
    def test_repeated_samples_rotate_labels(self):
        calls, finished, starts = [], [], []
        def delay(_opener, _controller, label):
            calls.append(label)
            return 10, ""
        selected = [{"name": x, "server": "same.invalid"} for x in ("A01", "A02")]
        with mock.patch.object(pm, "_delay", side_effect=delay):
            result = pm._probe_batch(
                None, None, selected, ["A01", "A02"], 3, 1, finished.append,
                on_start=lambda label: starts.append((label, list(calls))))
        self.assertEqual(calls, ["A01", "A02"] * 3)
        self.assertEqual(finished, ["A01", "A02"])
        self.assertEqual(starts, [("A01", []), ("A02", ["A01"])])
        self.assertEqual(result["A01"]["samples"], [10, 10, 10])

    def test_failed_bind_closes_socket(self):
        made = []
        def create():
            sock = mock.Mock()
            sock.bind.side_effect = OSError("occupied")
            made.append(sock)
            return sock
        with mock.patch.object(pm.socket, "socket", side_effect=create), mock.patch.object(pm, "TEST_PORT_PAIRS", 2):
            with self.assertRaises(pm._TestFailure):
                pm._free_pair()
        self.assertEqual(len(made), 2)
        for sock in made:
            sock.close.assert_called_once()

    def test_shared_slots_remain_visible(self):
        pool = {"nodes": {"A01": {"airport": "one", "name": "fixture", "ok": 3}},
                "airports": {"one": "Fixture"}, "stale": []}
        exits = [{"port": 18081+n, "nodes": ["A01"], "display": "Exit%d" % n} for n in range(10)]
        view = board.pool_view(pool, exits)
        self.assertEqual(view["summary"]["used"], 10)
        self.assertEqual(len(view["slots"]), 10)
        self.assertEqual(len(view["inventory"]), 1)


class EgressQueries(unittest.TestCase):
    @staticmethod
    def connection(status=200, body=b"8.8.8.8\n", content_type="text/plain"):
        connection = mock.Mock()
        response = connection.getresponse.return_value
        response.status = status
        response.read.side_effect = io.BytesIO(body).read
        response.getheader.return_value = content_type
        return connection

    def test_primary_success_does_not_contact_backup(self):
        for status, body, expected in ((200, b"8.8.8.8\n", "8.8.8.8"),
                                       (201, b" 2606:4700:4700:0:0:0:0:1111\n", "2606:4700:4700::1111")):
            with self.subTest(status=status, body=body):
                connection = self.connection(status, body)
                with mock.patch.object(pm.http.client, "HTTPSConnection", return_value=connection) as factory:
                    observation, blocked = pm._query_egress(28090)
                self.assertFalse(blocked)
                self.assertEqual(observation, {"egress": expected, "egress_source": "icanhazip", "egress_error": ""})
                factory.assert_called_once()
                connection.set_tunnel.assert_called_once_with("icanhazip.com", 443)
                connection.getresponse.return_value.read.assert_called_once_with(pm.EGRESS_BODY_LIMIT + 1)
                connection.close.assert_called_once()

    def test_primary_timeout_or_interception_uses_backup_once(self):
        for failure in (TimeoutError("fixture-secret"), pm.ssl.SSLCertVerificationError("fixture-secret"),
                        b"<html>intercepted fixture-secret 8.8.8.8</html>"):
            with self.subTest(failure=type(failure).__name__):
                primary = self.connection(body=failure if isinstance(failure, bytes) else b"")
                if isinstance(failure, Exception):
                    primary.request.side_effect = failure
                backup = self.connection(body=b"2606:4700:4700::1111\n")
                with mock.patch.object(pm.http.client, "HTTPSConnection", side_effect=[primary, backup]) as factory:
                    observation, blocked = pm._query_egress(28090)
                self.assertFalse(blocked)
                self.assertEqual(observation, {"egress": "2606:4700:4700::1111",
                                               "egress_source": "ipify", "egress_error": ""})
                self.assertEqual(factory.call_count, 2)
                backup.set_tunnel.assert_called_once_with("api64.ipify.org", 443)
                primary.close.assert_called_once()
                backup.close.assert_called_once()

    def test_new_queries_reject_nonpublic_invalid_and_oversized_responses(self):
        invalid = (
            b"", b"{\"ip\":\"8.8.8.8\"}", b"8.8.8.8\n8.8.4.4", b"999.0.0.1", b"\xff8.8.8.8",
            b"<html>8.8.8.8 fixture-secret</html>", b"8.8.8.8" + b" " * pm.EGRESS_BODY_LIMIT,
            b"10.0.0.1", b"127.0.0.1", b"169.254.1.1", b"100.64.0.1", b"0.0.0.0", b"224.0.0.1",
            b"240.0.0.1", b"192.0.2.1", b"198.51.100.1", b"203.0.113.1", b"2001:db8::1",
            b"::", b"::1", b"fc00::1", b"fe80::1", b"fec0::1", b"ff02::1", b"fe80::1%fixture-secret",
        )
        for body in invalid:
            with self.subTest(body=body):
                connections = [self.connection(body=body), self.connection(body=body)]
                with mock.patch.object(pm.http.client, "HTTPSConnection", side_effect=connections) as factory:
                    observation, blocked = pm._query_egress(28090)
                self.assertFalse(blocked)
                self.assertEqual(observation["egress"], "")
                self.assertEqual(observation["egress_source"], "")
                self.assertIn("ipify:", observation["egress_error"])
                self.assertIn("icanhazip:", observation["egress_error"])
                self.assertNotIn("fixture-secret", observation["egress_error"])
                self.assertEqual(factory.call_count, 2)
                if len(body) > pm.EGRESS_BODY_LIMIT:
                    self.assertIn("响应过长", observation["egress_error"])
                for connection in connections:
                    connection.getresponse.return_value.read.assert_called_once_with(pm.EGRESS_BODY_LIMIT + 1)
                    connection.close.assert_called_once()

    def test_non_success_http_is_not_followed_or_accepted(self):
        for status in (199, 301, 403, 503):
            with self.subTest(status=status):
                connections = [self.connection(status, b"8.8.8.8"), self.connection(status, b"8.8.4.4")]
                with mock.patch.object(pm.http.client, "HTTPSConnection", side_effect=connections) as factory:
                    observation, blocked = pm._query_egress(28090)
                self.assertFalse(blocked)
                self.assertEqual(observation["egress"], "")
                self.assertEqual(observation["egress_source"], "")
                self.assertIn("ipify: HTTP %d" % status, observation["egress_error"])
                self.assertIn("icanhazip: HTTP %d" % status, observation["egress_error"])
                self.assertEqual(factory.call_count, 2)
                for connection in connections:
                    connection.request.assert_called_once()

    def test_ruleid_block_stops_without_contacting_another_source(self):
        for use_backup in (False, True):
            with self.subTest(use_backup=use_backup):
                connection = self.connection(403, b"<html>RuleID fixture-secret</html>", "text/html")
                connections = [self.connection(503)] if use_backup else []
                connections.append(connection)
                with mock.patch.object(pm.http.client, "HTTPSConnection", side_effect=connections) as factory:
                    observation, blocked = pm._query_egress(28090)
                self.assertTrue(blocked)
                self.assertEqual(observation["egress"], "")
                self.assertIn(("ipify" if use_backup else "icanhazip") + ": HTTP 403", observation["egress_error"])
                if not use_backup:
                    self.assertNotIn("ipify", observation["egress_error"])
                self.assertNotIn("fixture-secret", observation["egress_error"])
                self.assertEqual(factory.call_count, 2 if use_backup else 1)
                connection.close.assert_called_once()

    def test_queries_use_verified_connect_tunnels_even_with_no_proxy(self):
        # Exercise real HTTPSConnection routing with fake sockets, not a real listener.
        context = pm.ssl.create_default_context()
        self.assertTrue(context.check_hostname)
        self.assertEqual(context.verify_mode, pm.ssl.CERT_REQUIRED)
        proxies = [mock.Mock(), mock.Mock()]
        tunnels = [mock.Mock(), mock.Mock()]
        for proxy in proxies:
            proxy.makefile.return_value = io.BytesIO(b"HTTP/1.0 200 Connection established\r\n\r\n")
        for tunnel, body in zip(tunnels, (b"<html>intercepted</html>", b"8.8.4.4\n")):
            tunnel.makefile.return_value = io.BytesIO(
                b"HTTP/1.1 200 OK\r\nContent-Type: text/plain\r\nContent-Length: " +
                str(len(body)).encode("ascii") + b"\r\n\r\n" + body)
        with mock.patch.dict(pm.os.environ, {"NO_PROXY": "*", "no_proxy": "*",
                                            "HTTPS_PROXY": "http://wrong.invalid:9999"}), \
                mock.patch.object(pm.socket, "create_connection", side_effect=proxies) as connect, \
                mock.patch.object(pm.ssl, "create_default_context", return_value=context), \
                mock.patch.object(context, "wrap_socket", side_effect=tunnels) as wrap, \
                mock.patch.object(pm.urllib.request, "build_opener", side_effect=AssertionError("urllib bypass")), \
                mock.patch.object(pm.urllib.request, "urlopen", side_effect=AssertionError("direct bypass")):
            observation, blocked = pm._query_egress(28120)
        self.assertFalse(blocked)
        self.assertEqual(observation, {"egress": "8.8.4.4", "egress_source": "ipify", "egress_error": ""})
        self.assertEqual(connect.call_count, 2)
        self.assertEqual(wrap.call_count, 2)
        for index, host in enumerate(("icanhazip.com", "api64.ipify.org")):
            self.assertEqual(connect.call_args_list[index].args[0], ("127.0.0.1", 28120))
            self.assertEqual(connect.call_args_list[index].args[1], pm.EGRESS_TIMEOUT)
            self.assertIs(wrap.call_args_list[index].args[0], proxies[index])
            self.assertEqual(wrap.call_args_list[index].kwargs["server_hostname"], host)
            self.assertTrue(proxies[index].sendall.call_args.args[0].startswith(
                ("CONNECT " + host + ":443 ").encode("ascii")))
            self.assertIn(("Host: " + host + "\r\n").encode("ascii"), tunnels[index].sendall.call_args.args[0])
            tunnels[index].close.assert_called_once()


class LatencyRefresh(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory(prefix="pool-latency-")
        self.addCleanup(temp.cleanup)
        root = Path(temp.name)
        stack = contextlib.ExitStack()
        self.addCleanup(stack.close)
        sandbox_pool(stack, root)
        self.builder = pm._builder()
        proxies = [{"name": label, "type": "http", "server": label.lower() + ".invalid",
                    "port": 8080} for label in ("A01", "A02")]
        (root / "profiles.yaml").write_text(yaml.safe_dump({"items": [
            {"uid": "fixture", "type": "remote", "name": "Fixture", "file": "nodes.yaml"}
        ]}), encoding="utf-8")
        (root / "nodes.yaml").write_text(yaml.safe_dump({"proxies": proxies}), encoding="utf-8")
        self.proof = {"median": 830, "ok": 3, "max": 910, "egress": "192.0.2.1",
                      "measured_at": "2020-01-01T00:00:00+00:00",
                      "egress_at": "2020-01-01T00:00:00+00:00",
                      "egress_error": "", "egress_skipped_at": "2020-01-02T00:00:00+00:00",
                      "egress_source": "icanhazip",
                      "quality": {"score": 90, "grade": "A", "targets": {"fixture": 200}},
                      "check_at": "2020-01-01T00:00:00+00:00", "check_status": "ok", "check_error": ""}
        nodes = {proxy["name"]: {
            "airport": "fixture", "key": self.builder.endpoint_key("fixture", proxy),
            "name": proxy["name"], **self.proof, "latency_ms": 120,
            "latency_at": "2020-01-01T00:00:00+00:00", "latency_error": ""
        } for proxy in proxies}
        self.builder._write_registry({"airports": {"fixture": "Fixture"}, "nodes": nodes})

    def assert_probe_snapshot(self, observed, saved, label, *, snapshot_only=False):
        text = ("airport", "key", "latency_at", "latency_error", "measured_at", "egress", "egress_at",
                "egress_error", "egress_source", "egress_skipped_at", "check_at", "check_status", "check_error")
        expected = {"label": label, **{key: saved.get(key, "") for key in text}}
        legacy = saved.get("egress", "")
        dated = bool(legacy and not saved.get("egress_error"))
        expected.update(last_success_ip=saved.get("last_success_ip", legacy),
                        last_success_at=saved.get("last_success_at", saved.get("egress_at", "") if dated else ""),
                        last_success_source=saved.get("last_success_source", saved.get("egress_source", "") if dated else ""))
        expected.update({key: saved.get(key) for key in ("latency_ms", "ok", "median", "max")})
        if isinstance(saved.get("quality"), dict) or "quality_grade" in observed:
            expected["quality_grade"] = (saved.get("quality") or {}).get("grade", "")
        # The lock snapshot is allowlisted, not a copy of the registry's private endpoint data.
        details = set() if snapshot_only else {"samples", "errors", "quality"}
        self.assertEqual({key: value for key, value in observed.items() if key not in details}, expected)
        if "quality" in observed:
            self.assertEqual(observed["quality"], saved["quality"])

    def assert_state_observation(self, saved, label="A01"):
        with mock.patch.object(pm, "_groups", return_value=[]):
            state = board.run_command("state", {})
        self.assertTrue(state["ok"], state)
        row = state["nodes"][label]
        for field in ("latency_ms", "latency_at", "latency_error", "median", "ok", "measured_at",
                      "egress", "egress_at", "egress_error", "egress_source", "egress_skipped_at",
                      "check_at", "check_status", "check_error"):
            self.assertEqual(row[field], saved[field], field)

    def probe_cli(self, command, payload, *, has_stderr=True):
        """Use the real command transport without spawning a process or touching a console."""
        argv = ["board.py", "--command", command, "--payload", json.dumps(payload)]
        stdout, stderr = io.StringIO(), io.StringIO() if has_stderr else None
        flushed = set()
        record_flush = (mock.patch.object(stderr, "flush", side_effect=lambda: flushed.add(stderr.tell()))
                        if has_stderr else contextlib.nullcontext())
        with mock.patch.object(sys, "argv", argv), contextlib.redirect_stdout(stdout), \
                contextlib.redirect_stderr(stderr), record_flush:
            status = board.main()
        result = json.loads(stdout.getvalue())  # Rejects progress, events, or a second JSON document.
        self.assertEqual(status, 0 if result["ok"] else 1)
        events, end = [], 0
        for line in (stderr.getvalue().splitlines(keepends=True) if has_stderr else []):
            end += len(line)
            if line.startswith("NODE_EVENT "):
                self.assertTrue(line.endswith("\n"), line)
                self.assertIn(end, flushed, "node event was not flushed as its own line")
                events.append(json.loads(line.removeprefix("NODE_EVENT ")))
            else:
                self.assertNotIn("NODE_EVENT", line)
        return result, events

    def test_fast_delay_streams_before_slow_peer_and_preserves_ip_and_admission(self):
        first_committed = threading.Event()
        events = []

        def delay(_opener, _controller, label, *, fast):
            if label == "A01":
                if not first_committed.wait(2):
                    raise AssertionError("a slow node blocked another node's result")
                return None, "节点连接超时"
            return 76, ""

        def receive(event):
            if event["phase"] == "result":
                label = event["node"]["label"]
                events.append((label, self.builder.load_registry()["nodes"][label]["latency_ms"]))
                first_committed.set()

        with self.probe_runtime() as (get, quality, select):
            pm._delay.side_effect = delay
            result = pm.test_nodes(["A01", "A02"], latency_only=True, fast=True, event=receive)
            self.assertTrue(result["ok"], result)
            self.assertEqual(events, [("A02", 76), ("A01", None)])
            self.assertIn("超时", result["results"][1]["latency_error"])
            get.assert_not_called()
            select.assert_not_called()
            quality.assert_not_called()
            for saved in self.builder.load_registry()["nodes"].values():
                self.assertEqual({key: saved[key] for key in self.proof}, self.proof)
                self.assertIs(saved["unified_delay"], True)

    def test_joint_refresh_reuses_only_matching_samples_skips_failure_and_stops_on_ruleid(self):
        with self.probe_runtime() as (get, quality, select):
            pm._delay.side_effect = lambda o, c, label, **kw: (None, "超时") if label == "A01" else (64, "")
            labels = ["A01", "A02"]
            result, events = self.probe_cli("fast-latency", {"labels": labels, "stream_events": True})
            self.assertTrue(result["ok"], result)
            self.assertCountEqual([e["node"]["label"] for e in events if e["phase"] == "result"], labels)
            get.assert_not_called()
            expected = {row["label"]: {k: row[k] for k in ("airport", "key", "latency_at")} for row in result["results"]}
            payload = {"labels": labels, "expected_nodes": expected}
            for field in ("latency_at", "key"):
                with mock.patch.dict(expected["A01"], {field: "stale"}):
                    self.assertFalse(board.run_command("refresh-ip", payload)["ok"])
            select.assert_not_called()
            result, _ = self.probe_cli("refresh-ip", payload)
            self.assertTrue(result["ok"], result)
            self.assertEqual([(r["label"], r["check_status"]) for r in result["results"]],
                             [("A02", "ok"), ("A01", "connection_failed")])
            self.assertEqual(result["results"][0]["latency_ms"], 64)
            self.assertEqual(result["results"][1]["last_success_ip"], self.proof["egress"])
            self.assertEqual(pm._delay.call_count, 2)
            select.assert_called_once()
            quality.assert_not_called()

        with self.probe_runtime(stamp="2022-01-01T00:00:00+00:00") as (get, _, select):
            result, _ = self.probe_cli("fast-latency", {"labels": labels})
            for row in result["results"]:
                expected[row["label"]]["latency_at"] = row["latency_at"]
            get.return_value = ({"egress": "", "egress_error": "HTTP 403 RuleID"}, True)
            result, _ = self.probe_cli("refresh-ip", payload)
            self.assertFalse(result["ok"])
            self.assertIn("RuleID", str(result["errors"]))
            self.assertEqual([r["label"] for r in result["results"]], ["A01"])
            select.assert_called_once()

    def test_fast_delay_timeout_and_malformed_reply_do_not_hide_other_nodes(self):
        def respond(request, timeout):
            if not isinstance(request, str):
                return io.BytesIO(b"{}")
            if "/A01/" in request:
                raise pm.urllib.error.HTTPError(request, 504, "timeout", pm.http.client.HTTPMessage(), None)
            return io.BytesIO(b"bad-json")

        opener = mock.Mock()
        opener.open.side_effect = respond
        with mock.patch.object(pm, "_start_test_core", return_value=(mock.Mock(), 28090, {}, opener)):
            result, _ = self.probe_cli("fast-latency", {"labels": ["A01", "A02"]})
        self.assertTrue(result["ok"], result)
        saved = self.builder.load_registry()["nodes"]
        self.assertIn("超时", saved["A01"]["latency_error"])
        self.assertIn("JSON", saved["A02"]["latency_error"])
        for row in saved.values():
            self.assertIsNone(row["latency_ms"])
            self.assertEqual(row["median"], self.proof["median"])

    def test_latency_success_and_failure_preserve_admission_proof(self):
        registry = self.builder.load_registry()
        registry["nodes"]["A01"].update(latency_ms=None, latency_error="previous failure")
        self.builder._write_registry(registry)
        opener = mock.Mock()
        # Config load, a valid delay, then an invalid delay from the isolated core.
        opener.open.side_effect = [io.BytesIO(b"{}"), io.BytesIO(b'{"delay":95}'),
                                   io.BytesIO(b'{"delay":0}')]
        events = []
        with mock.patch.object(pm, "_builder", return_value=self.builder), mock.patch.object(
                pm, "_start_test_core", return_value=(mock.Mock(), 28090, {}, opener)):
            result = pm.test_nodes(["A01", "A02"], latency_only=True, event=events.append)
        self.assertTrue(result["ok"], result)
        saved = self.builder.load_registry()["nodes"]
        for label in ("A01", "A02"):
            with self.subTest(label=label):
                self.assertEqual({key: saved[label][key] for key in self.proof}, self.proof)
                self.assertGreater(saved[label]["latency_at"], "2020-01-01T00:00:00+00:00")
        for row in result["results"]:
            self.assertEqual(set(row), {"label", "airport", "key", "latency_ms", "latency_at", "latency_error"})
        self.assertEqual(saved["A01"]["latency_ms"], 95)
        self.assertEqual(saved["A01"]["latency_error"], "")
        self.assertIsNone(saved["A02"]["latency_ms"])
        self.assertTrue(saved["A02"]["latency_error"])
        self.assertEqual([(item["phase"], item["node"]["label"]) for item in events],
                         [("running", "A01"), ("result", "A01"), ("running", "A02"), ("result", "A02")])
        for item in events:
            if item["phase"] == "result":
                label = item["node"]["label"]
                self.assert_probe_snapshot(item["node"], saved[label], label, snapshot_only=True)

    def test_pool_refresh_command_updates_cached_members_without_publishing(self):
        exits = [["A01", "A02"] for _ in range(10)]
        pm._atomic_json(pm.DRAFT, {"version": 1, "exits": exits})
        pm.SCRIPT.write_text(script(["A01", "A02"]), encoding="utf-8")
        pm.RUNTIME.write_text("fixture runtime unchanged", encoding="utf-8")
        before = [path.read_bytes() for path in (pm.DRAFT, pm.SCRIPT, pm.RUNTIME)]
        initial_registry = self.builder.load_registry()
        opener = mock.Mock()
        opener.open.side_effect = lambda *args, **kwargs: io.BytesIO(b"{}")
        statuses = {url: min(allowed) for _name, url, allowed in pm.QUALITY_TARGETS}
        with mock.patch.object(pm, "_builder", return_value=self.builder), \
                mock.patch.object(pm, "_groups", return_value=[]), \
                mock.patch.object(pm, "_reload") as reload, \
                mock.patch.object(pm, "_start_test_core", return_value=(mock.Mock(), 28090, {}, opener)) as start, \
                mock.patch.object(pm, "_delay", return_value=(95, "")), \
                mock.patch.object(pm, "SAME_SERVER_WAIT", 0), \
                mock.patch.object(pm, "_proxy_get", side_effect=lambda port, url, *args: (statuses[url], {}, "")), \
                mock.patch.object(pm, "_query_egress", return_value=(
                    {"egress": "8.8.8.8", "egress_source": "icanhazip", "egress_error": ""}, False)), \
                contextlib.redirect_stderr(io.StringIO()) as progress:
            skipped = board.run_command("refresh-pool", {})
            self.assertTrue(skipped["ok"], skipped)
            self.assertEqual(skipped["messages"], ["池内成员都有实测, 无需补测"])
            self.assertEqual(self.builder.load_registry(), initial_registry)
            start.assert_not_called()
            result = board.run_command("refresh-pool", {"force": True})
            self.assertTrue(result["ok"], result)
            self.assertEqual(result["messages"], ["已补测: A01, A02"])
            self.assertIn("PROGRESS 2/2 A02", progress.getvalue())
            saved = self.builder.load_registry()["nodes"]
            for label in ("A01", "A02"):
                self.assertEqual(result["nodes"][label]["median"], 95)
                self.assertEqual(result["nodes"][label]["egress"], "8.8.8.8")
                self.assertEqual(result["nodes"][label]["egress_source"], "icanhazip")
                self.assertEqual(saved[label]["median"], 95)
                self.assertEqual(saved[label]["ok"], 3)
                self.assertGreater(saved[label]["measured_at"], self.proof["measured_at"])
                self.assertEqual(saved[label]["quality"]["grade"], "A")
            self.assertEqual(result["draft"], exits)
            self.assertEqual(before, [path.read_bytes() for path in (pm.DRAFT, pm.SCRIPT, pm.RUNTIME)])
            reload.assert_not_called()
            # Exercise the other public caller with a real loopback HTTP request.
            import http.client
            server = board.Board(("127.0.0.1", 0), board.Handler)
            thread = threading.Thread(target=lambda: server.serve_forever(poll_interval=0.01), daemon=True)
            thread.start()
            conn = http.client.HTTPConnection("127.0.0.1", server.server_port, timeout=3)
            try:
                with mock.patch.object(pm, "_delay", return_value=(96, "")):
                    conn.request("POST", "/api/manage/refresh-pool", json.dumps({"force": True}),
                                 {"Content-Type": "application/json"})
                    reply = conn.getresponse()
                    via_http = json.loads(reply.read())
                self.assertEqual(reply.status, 200)
                self.assertEqual(via_http["messages"], ["已补测: A01, A02"])
                self.assertEqual([via_http["nodes"][label]["median"] for label in ("A01", "A02")], [96, 96])
                self.assertEqual(before, [path.read_bytes() for path in (pm.DRAFT, pm.SCRIPT, pm.RUNTIME)])
                reload.assert_not_called()
            finally:
                conn.close()
                server.shutdown()
                server.server_close()
                thread.join(3)

    def test_pool_refresh_failure_keeps_cached_measurements_and_running_pool(self):
        pm._atomic_json(pm.DRAFT, {"version": 1, "exits": [["A01"] for _ in range(10)]})
        pm.SCRIPT.write_text(script(), encoding="utf-8")
        pm.RUNTIME.write_text("fixture runtime unchanged", encoding="utf-8")
        before = [path.read_bytes() for path in (pm.DRAFT, pm.SCRIPT, pm.RUNTIME)]
        with mock.patch.object(pm, "_builder", return_value=self.builder), \
                mock.patch.object(pm, "_reload") as reload, \
                mock.patch.object(pm, "_start_test_core", side_effect=pm._TestFailure("fixture core unavailable")):
            result = board.run_command("refresh-pool", {"force": True})
        self.assertFalse(result["ok"], result)
        self.assertIn("fixture core unavailable", " ".join(result["errors"]))
        self.assertNotIn("messages", result)
        saved = self.builder.load_registry()["nodes"]
        self.assertEqual({key: saved["A01"][key] for key in self.proof}, self.proof)
        self.assertEqual(before, [path.read_bytes() for path in (pm.DRAFT, pm.SCRIPT, pm.RUNTIME)])
        reload.assert_not_called()

    def test_latency_result_cannot_follow_a_changed_identity(self):
        identity = self.builder.load_registry()["nodes"]["A01"]
        measured = {"latency_ms": 95, "latency_at": "2021-01-01T00:00:00+00:00",
                    "latency_error": ""}
        for field in ("airport", "key"):
            with self.subTest(field=field):
                row = dict(identity, **{field: "replacement"})
                self.builder._write_registry({"airports": {row["airport"]: "Fixture"},
                                              "nodes": {"A01": row}})
                before = Path(self.builder.REGISTRY).read_bytes()
                with self.assertRaises(pm._TestFailure):
                    pm._save_test_result(self.builder, "A01", identity, measured,
                                         stamp_field="latency_at")
                self.assertEqual(Path(self.builder.REGISTRY).read_bytes(), before)

    def test_latency_result_cannot_replace_newer_or_equal_observation(self):
        registry = self.builder.load_registry()
        row = registry["nodes"]["A01"]
        row.update(latency_ms=None, latency_at="2022-01-01T00:00:00+00:00",
                   latency_error="newer failure")
        self.builder._write_registry(registry)
        before = Path(self.builder.REGISTRY).read_bytes()
        for stamp in ("2021-01-01T00:00:00+00:00", "2022-01-01T00:00:00+00:00"):
            with self.subTest(stamp=stamp):
                saved, snapshot = pm._save_test_result(
                    self.builder, "A01", row,
                    {"latency_ms": 95, "latency_at": stamp, "latency_error": ""},
                    stamp_field="latency_at")
                self.assertFalse(saved)
                self.assert_probe_snapshot(snapshot, row, "A01", snapshot_only=True)
                self.assertEqual(Path(self.builder.REGISTRY).read_bytes(), before)

    @contextlib.contextmanager
    def probe_runtime(self, samples=(90, 100, 110), stamp="2021-01-01T00:00:00+00:00"):
        """Run the production result merge with only local, deterministic probe fixtures."""
        opener = mock.Mock()
        opener.open.side_effect = lambda *args, **kwargs: io.BytesIO(b"{}")
        instant = pm.datetime.datetime.fromisoformat(stamp)

        def batch(_opener, _controller, _selected, labels, rounds, _workers,
                  on_sample=None, *, on_start=None, on_error=None):
            out = {}
            for label in labels:
                if on_start:
                    on_start(label)
                out[label] = {"samples": list(samples) if rounds == pm.SAMPLES else [samples[0]], "errors": []}
                if on_sample:
                    on_sample(label)
            return out

        with mock.patch.object(pm, "_builder", return_value=self.builder), \
                mock.patch.object(pm, "_start_test_core", return_value=(mock.Mock(), 28090, {}, opener)), \
                mock.patch.object(pm, "_probe_batch", side_effect=batch), \
                mock.patch.object(pm, "_delay", return_value=(samples[0], "" if samples[0] else "fixture timeout")), \
                mock.patch.object(pm, "_select_node") as select, \
                mock.patch.object(pm, "_query_egress", return_value=(
                    {"egress": "8.8.8.8", "egress_source": "icanhazip", "egress_error": ""}, False)) as get, \
                mock.patch.object(pm, "_quality_one", return_value=({}, 90, "A")) as quality, \
                mock.patch.object(pm.datetime, "datetime", wraps=pm.datetime.datetime) as clock:
            clock.now.return_value = instant
            yield get, quality, select

    def test_node_view_keeps_ip_evidence_separate_from_connection_measurements(self):
        inventory = self.builder.sync_inventory(write=False)
        row = inventory["registry"]["nodes"]["A01"]
        identity = {key: row[key] for key in ("airport", "key", "name")}
        stamp = "2020-01-01T00:00:00+00:00"
        cases = (
            {},
            {"latency_ms": 95, "latency_at": stamp},
            {"ok": 3, "median": 95, "measured_at": stamp},
            {"ok": 0, "measured_at": stamp},
            {"egress": "192.0.2.1"},
            {"egress_at": stamp},
            {"egress_skipped_at": stamp},
            {"egress": "192.0.2.1", "egress_at": stamp, "egress_skipped_at": stamp},
            {"egress": "8.8.8.8", "egress_at": stamp, "egress_source": "ipify"},
            {"egress_at": stamp, "egress_error": "出口IP查询失败（请求异常）",
             "egress_skipped_at": stamp},
        )
        for evidence in cases:
            with self.subTest(evidence=evidence):
                row.clear()
                row.update(identity, **evidence)
                view = pm._node_view(inventory["registry"], inventory)["A01"]
                for field in ("egress", "egress_at", "egress_error", "egress_skipped_at", "egress_source",
                              "check_status", "check_error", "check_at"):
                    self.assertEqual(view[field], evidence.get(field, ""))

    def test_validation_missing_ip_does_not_claim_no_previous_query(self):
        inventory = self.builder.sync_inventory(write=False)
        inventory["registry"]["nodes"]["A01"].update(egress="", egress_error="请求失败")
        result = pm.validate_draft([["A01"] for _ in range(10)], inventory)
        self.assertTrue(result["ok"], result)
        self.assertEqual(len(result["warnings"]), 1)
        warning = result["warnings"][0]
        self.assertIn("机场 Fixture / 节点 A01（标签 A01）", warning)
        self.assertIn("出口1 第1位", warning)
        self.assertIn("出口10 第1位", warning)

    def test_connection_only_preserves_ip_facts(self):
        fields = ("egress", "egress_at", "egress_error", "egress_skipped_at", "egress_source",
                  "check_at", "check_status", "check_error")
        registry = self.builder.load_registry()
        registry["nodes"]["A02"].update(egress="", egress_error="出口IP查询失败（请求异常）", egress_source="")
        self.builder._write_registry(registry)
        before = {label: {key: row[key] for key in fields} for label, row in registry["nodes"].items()}
        for day, samples in enumerate(((90, 100, 110), (90, None, None), (None, None, None)), 1):
            with self.subTest(samples=samples), self.probe_runtime(
                    samples, "2021-01-%02dT00:00:00+00:00" % day) as (get, quality, select):
                events = []
                result = pm.test_nodes(["A01", "A02"], event=events.append)
                self.assertTrue(result["ok"], result)
                saved = self.builder.load_registry()["nodes"]
                for row in result["results"]:
                    self.assertEqual(set(row), {"label", "ok", "median", "max", "samples", "errors"})
                    self.assertEqual({key: saved[row["label"]][key] for key in fields}, before[row["label"]])
                    self.assertEqual(saved[row["label"]]["ok"], sum(value is not None for value in samples))
                final = [item["node"] for item in events if item["phase"] == "result"]
                self.assertEqual([node["label"] for node in final], ["A01", "A02"])
                for node in final:
                    self.assert_probe_snapshot(node, saved[node["label"]], node["label"], snapshot_only=True)
                get.assert_not_called()
                quality.assert_not_called()
                select.assert_not_called()

    def test_ip_success_failure_skip_and_recovery_update_only_relevant_facts(self):
        failed_at = "2021-01-02T00:00:00+00:00"
        failure = ""
        for day, action in enumerate(("success", "failure", "skip", "recovery"), 1):
            stamp = "2021-01-%02dT00:00:00+00:00" % day
            samples = (None, None, None) if action == "skip" else (90, 100, 110)
            with self.subTest(action=action), self.probe_runtime(samples, stamp) as (get, quality, select):
                if action == "failure":
                    get.return_value = ({"egress": "", "egress_source": "",
                                         "egress_error": "出口IP查询失败（icanhazip: 请求超时；ipify: HTTP 503）"}, False)
                elif action == "recovery":
                    get.return_value = ({"egress": "2606:4700:4700::1111", "egress_source": "ipify",
                                         "egress_error": ""}, False)
                result = pm.test_nodes(["A01"], quality=True)
                self.assertTrue(result["ok"], result)
                row = result["results"][0]
                saved = self.builder.load_registry()["nodes"]["A01"]
                self.assertEqual(row["check_at"], stamp)
                self.assertEqual(row["check_status"], {"success": "ok", "failure": "ip_failed",
                                                     "skip": "connection_failed", "recovery": "ok"}[action])
                if action in ("success", "recovery"):
                    self.assertEqual(row["check_error"], "")
                else:
                    self.assertTrue(row["check_error"])
                self.assert_probe_snapshot(row, saved, "A01")
                self.assert_state_observation(saved)
                last_ip = "2606:4700:4700::1111" if action == "recovery" else "8.8.8.8"
                last_at = stamp if action == "recovery" else "2021-01-01T00:00:00+00:00"
                last_source = "ipify" if action == "recovery" else "icanhazip"
                self.assertEqual((row["last_success_ip"], row["last_success_at"], row["last_success_source"]),
                                 (last_ip, last_at, last_source))
                if action == "skip":
                    self.assertEqual(row["egress_skipped_at"], stamp)
                    for key in ("egress", "egress_at", "egress_error", "egress_source"):
                        self.assertEqual(row[key], saved[key])
                    self.assertEqual(saved["egress"], "")
                    self.assertEqual(saved["egress_at"], failed_at)
                    self.assertEqual(saved["egress_error"], failure)
                    self.assertEqual(saved["egress_source"], "")
                    self.assertEqual(saved["egress_skipped_at"], stamp)
                    get.assert_not_called()
                    quality.assert_not_called()
                    select.assert_not_called()
                else:
                    expected_ip = "" if action == "failure" else (
                        "2606:4700:4700::1111" if action == "recovery" else "8.8.8.8")
                    expected_source = "" if action == "failure" else (
                        "ipify" if action == "recovery" else "icanhazip")
                    self.assertEqual(row["egress_source"], expected_source)
                    self.assertEqual(row["egress"], expected_ip)
                    self.assertEqual(row["egress_at"], stamp)
                    self.assertEqual(saved["egress_skipped_at"], "")
                    for key in ("egress", "egress_at", "egress_error", "egress_source"):
                        self.assertEqual(saved[key], row[key])
                    if action == "failure":
                        failure = row["egress_error"]
                        self.assertTrue(failure)
                        self.assertNotIn("fixture-secret", failure)
                        self.assertNotIn("private.invalid", failure)
                    else:
                        self.assertEqual(row["egress_error"], "")
                    get.assert_called_once()
                    quality.assert_called_once()

    def test_no_delay_skip_preserves_success_and_failure_history(self):
        fields = ("egress", "egress_at", "egress_error", "egress_source")
        registry = self.builder.load_registry()
        registry["nodes"]["A02"].update(egress="", egress_error="出口IP查询失败（请求异常）", egress_source="")
        self.builder._write_registry(registry)
        before = {label: {key: row[key] for key in fields} for label, row in registry["nodes"].items()}
        for day, samples in enumerate(((None, None, None), (0, False, -1)), 1):
            stamp = "2021-01-%02dT00:00:00+00:00" % day
            with self.subTest(samples=samples), self.probe_runtime(samples, stamp) as (get, quality, select):
                result = pm.test_nodes(["A01", "A02"], quality=True)
                self.assertTrue(result["ok"], result)
                saved = self.builder.load_registry()["nodes"]
                for row in result["results"]:
                    self.assertEqual(row["egress_skipped_at"], stamp)
                    self.assertEqual({key: row[key] for key in fields}, before[row["label"]])
                    self.assertEqual({key: saved[row["label"]][key] for key in fields}, before[row["label"]])
                    self.assertEqual(saved[row["label"]]["egress_skipped_at"], stamp)
                    self.assertEqual(saved[row["label"]]["quality"], self.proof["quality"])
                    self.assertEqual(row["check_status"], "connection_failed")
                    self.assertEqual(row["check_at"], stamp)
                    self.assertTrue(row["check_error"])
                    self.assert_probe_snapshot(row, saved[row["label"]], row["label"])
                get.assert_not_called()
                quality.assert_not_called()
                select.assert_not_called()

    def test_ip_all_sources_failed_persists_safe_error(self):
        query = pm._query_egress
        connections = [EgressQueries.connection(), EgressQueries.connection(503, b"fixture-secret")]
        connections[0].request.side_effect = TimeoutError("fixture-secret http://private.invalid/token")
        with self.probe_runtime() as (get, quality, _select), \
                mock.patch.object(pm.http.client, "HTTPSConnection", side_effect=connections):
            get.side_effect = query
            result = pm.test_nodes(["A01"], quality=True)
            self.assertTrue(result["ok"], result)
            row = result["results"][0]
            self.assertEqual(row["egress"], "")
            self.assertEqual(row["egress_source"], "")
            self.assertEqual((row["last_success_ip"], row["last_success_at"], row["last_success_source"]),
                             (self.proof["egress"], self.proof["egress_at"], self.proof["egress_source"]))
            self.assertEqual(row["egress_at"], "2021-01-01T00:00:00+00:00")
            self.assertIn("icanhazip: 请求超时", row["egress_error"])
            self.assertIn("ipify: HTTP 503", row["egress_error"])
            self.assertNotIn("fixture-secret", row["egress_error"])
            self.assertNotIn("private.invalid", row["egress_error"])
            saved = self.builder.load_registry()["nodes"]["A01"]
            for key in ("egress", "egress_at", "egress_error", "egress_source"):
                self.assertEqual(saved[key], row[key])
            self.assertEqual(saved["egress_skipped_at"], "")
            self.assertEqual(row["check_status"], "ip_failed")
            self.assertEqual(row["check_at"], "2021-01-01T00:00:00+00:00")
            self.assertTrue(row["check_error"])
            self.assertNotIn("fixture-secret", row["check_error"])
            self.assertNotIn("private.invalid", row["check_error"])
            self.assert_probe_snapshot(row, saved, "A01")
            self.assert_state_observation(saved)
            quality.assert_called_once()

    def test_ip_ruleid_block_saves_attempt_and_stops_quality_and_batch(self):
        query = pm._query_egress
        before = self.builder.load_registry()["nodes"]["A02"]
        connection = EgressQueries.connection(403, b"<html>RuleID fixture-secret</html>")
        events = []
        with self.probe_runtime() as (get, quality, select), \
                mock.patch.object(pm.http.client, "HTTPSConnection", return_value=connection) as factory:
            get.side_effect = query
            result = pm.test_nodes(["A01", "A02"], quality=True, event=events.append)
            self.assertFalse(result["ok"], result)
            self.assertIn("本批检测已停止", result["errors"][0])
            self.assertEqual([row["label"] for row in result["results"]], ["A01"])
            row = result["results"][0]
            self.assertEqual(row["egress"], "")
            self.assertEqual(row["egress_source"], "")
            self.assertIn("HTTP 403", row["egress_error"])
            self.assertIn("RuleID", row["egress_error"])
            self.assertNotIn("fixture-secret", row["egress_error"])
            saved = self.builder.load_registry()["nodes"]
            for key in ("egress", "egress_at", "egress_error", "egress_source"):
                self.assertEqual(saved["A01"][key], row[key])
            self.assertEqual({key: saved["A02"][key] for key in self.proof},
                             {key: before[key] for key in self.proof})
            self.assertEqual(saved["A01"]["quality"], self.proof["quality"])
            factory.assert_called_once()
            select.assert_called_once()
            quality.assert_not_called()
            self.assertEqual(row["check_status"], "ip_failed")
            self.assertIn("RuleID", row["check_error"])
            self.assertEqual([item["node"]["label"] for item in events if item["phase"] == "result"], ["A01"])
            self.assert_probe_snapshot(row, saved["A01"], "A01")
            self.assert_probe_snapshot(events[-1]["node"], saved["A01"], "A01")

    def test_global_core_failures_do_not_become_ip_attempts(self):
        fields = ("egress", "egress_at", "egress_error", "egress_skipped_at", "egress_source")
        before = {key: self.proof[key] for key in fields}
        for stage in ("启动临时检测核心", "载入临时检测配置", "查询节点A01出口IP"):
            with self.subTest(stage=stage), self.probe_runtime() as (get, quality, select):
                events = []
                if stage == "启动临时检测核心":
                    pm._start_test_core.side_effect = pm._TestFailure("fixture core unavailable")
                elif stage == "载入临时检测配置":
                    pm._start_test_core.return_value[3].open.side_effect = TimeoutError("fixture-secret")
                else:
                    select.side_effect = ConnectionRefusedError("fixture-secret")
                result = pm.test_nodes(["A01"], quality=True, event=events.append)
                self.assertFalse(result["ok"], result)
                self.assertIn(stage, result["errors"][0])
                self.assertNotIn("fixture-secret", json.dumps(result))
                saved = self.builder.load_registry()["nodes"]["A01"]
                self.assertEqual({key: saved[key] for key in fields}, before)
                if stage == "查询节点A01出口IP":
                    self.assertEqual(len(result["results"]), 1)
                    self.assertEqual(saved["median"], 100)
                    self.assertEqual(saved["ok"], 3)
                    self.assertEqual(saved["check_status"], "error")
                    self.assertTrue(saved["check_error"])
                    self.assert_probe_snapshot(result["results"][0], saved, "A01")
                    self.assert_probe_snapshot(events[-1]["node"], saved, "A01")
                else:
                    self.assertEqual(result["results"], [])
                    self.assertEqual(events, [])
                    self.assertEqual({key: saved[key] for key in self.proof}, self.proof)
                    pm._delay.assert_not_called()
                    pm._probe_batch.assert_not_called()
                get.assert_not_called()
                quality.assert_not_called()

    def test_ip_result_cannot_follow_a_changed_identity(self):
        identity = self.builder.load_registry()["nodes"]["A01"]
        measured = {"measured_at": "2021-01-01T00:00:00+00:00", "egress": "8.8.8.8",
                    "egress_at": "2021-01-01T00:00:00+00:00", "egress_error": "",
                    "egress_skipped_at": "", "egress_source": "ipify"}
        for field in ("airport", "key"):
            with self.subTest(field=field):
                replacement = {key: identity[key] for key in ("airport", "key", "name")}
                replacement[field] = "replacement"
                # Move the label without also assigning prefix A to two airports.
                self.builder._write_registry({"airports": {replacement["airport"]: "Fixture"},
                                              "nodes": {"A01": replacement}})
                before = Path(self.builder.REGISTRY).read_bytes()
                with self.assertRaises(pm._TestFailure):
                    pm._save_test_result(self.builder, "A01", identity, measured)
                self.assertEqual(Path(self.builder.REGISTRY).read_bytes(), before)

    def test_ip_queue_uses_current_latency_not_an_old_success_or_label_order(self):
        registry = self.builder.load_registry()
        slow, fast = (registry["nodes"][label] for label in ("A01", "A02"))
        # A01's older admission median of 1ms is not proof of speed after a recent miss.
        slow.update(median=1, latency_ms=None, latency_at="2020-02-01T00:00:00+00:00")
        fast.update(median=41, measured_at="2020-02-01T00:00:00+00:00", latency_ms=900)
        self.builder._write_registry(registry)
        with self.probe_runtime() as (_get, _quality, select):
            result = pm.test_nodes(["A01", "A02"], latency_only=True, with_ip=True)
        self.assertTrue(result["ok"], result)
        self.assertEqual([call.args[2] for call in select.call_args_list], ["A02", "A01"])

    def test_formal_ip_queries_follow_fresh_serial_medians(self):
        registry = self.builder.load_registry()
        registry["nodes"]["A01"].update(latency_ms=1)
        self.builder._write_registry(registry)
        real_batch = pm._probe_batch
        with self.probe_runtime() as (_get, _quality, select), mock.patch.object(pm, "SAME_SERVER_WAIT", 0):
            pm._probe_batch.side_effect = real_batch
            pm._delay.side_effect = lambda _o, _c, label: (120 if label == "A01" else 10, "")
            result = pm.test_nodes(["A01", "A02"], quality=True)
        self.assertTrue(result["ok"], result)
        self.assertEqual([call.args[2] for call in select.call_args_list], ["A02", "A01"])

    def test_late_success_preserves_newer_failure_and_never_reverts_newer_cached_address(self):
        registry = self.builder.load_registry()
        who = registry["nodes"]["A01"]
        fast, newer, failed = ["2022-03-%02dT00:00:00+00:00" % day for day in (1, 2, 3)]
        for order in itertools.permutations([(fast, "8.8.8.8"), (newer, "1.1.1.1"), (failed, "")]):
            with self.subTest(order=order):
                self.builder._write_registry(registry)
                for at, ip in order:
                    pm._save_test_result(self.builder, "A01", who, dict(egress=ip, egress_at=at,
                        egress_source="ipify" if ip else "", egress_error="" if ip else "timeout",
                        check_at=at, check_status="ok" if ip else "ip_failed", check_error="" if ip else "timeout"))
                with mock.patch.object(pm, "_groups", return_value=[]):
                    row = board.run_command("state", {})["nodes"]["A01"]
                self.assertEqual((row["egress"], row["egress_at"], row["check_status"]), ("", failed, "ip_failed"))
                self.assertEqual((row["last_success_ip"], row["last_success_at"], row["last_success_source"]),
                                 ("1.1.1.1", newer, "ipify"))
                self.assertTrue(pm._needs_admission(row))  # Display history is not admission evidence.

    def test_failed_first_recheck_retains_undated_legacy_ip_without_inventing_a_date(self):
        registry = self.builder.load_registry()
        who = registry["nodes"]["A01"]
        who.pop("egress_at"); who.pop("egress_source")
        self.builder._write_registry(registry)
        at = "2021-05-01T00:00:00+00:00"
        _, row = pm._save_test_result(self.builder, "A01", who, dict(egress="", egress_at=at, egress_error="timeout"))
        self.assertEqual((row["last_success_ip"], row["last_success_at"], row["last_success_source"]),
                         (self.proof["egress"], "", ""))
        self.assertEqual((row["egress"], row["egress_at"]), ("", at))

    def test_reconfirming_the_same_address_updates_its_success_time_and_source(self):
        first, second = "2021-01-01T00:00:00+00:00", "2021-01-02T00:00:00+00:00"
        for at, source in ((first, "icanhazip"), (second, "ipify")):
            with self.probe_runtime(stamp=at) as (get, _quality, _select):
                get.return_value = ({"egress": "8.8.8.8", "egress_source": source, "egress_error": ""}, False)
                events = []
                result = pm.test_nodes(["A01"], with_ip=True, latency_only=True, event=events.append)
            self.assertTrue(result["ok"], result)
            with mock.patch.object(pm, "_groups", return_value=[]):
                reloaded = board.run_command("state", {})["nodes"]["A01"]
            for row in (events[-1]["node"], result["results"][0], reloaded):
                self.assertEqual((row["last_success_ip"], row["last_success_at"], row["last_success_source"]),
                                 ("8.8.8.8", at, source))
                self.assertEqual(row["check_status"], "ok")

    def test_desktop_commands_only_json_true_opts_into_ip(self):
        identity = self.builder.load_registry()["nodes"]["A01"]
        expected = {"A01": {key: identity[key] for key in ("airport", "key")}}
        for index, (command, option) in enumerate(itertools.product(
                ("latency", "test"), ("absent", None, False, True, 1, "true")), 1):
            stamp = "2021-02-%02dT00:00:00+00:00" % index
            with self.subTest(command=command, option=option), self.probe_runtime(stamp=stamp) as (get, quality, select):
                payload = {"labels": ["A01"], "expected_nodes": expected}
                if option != "absent":
                    payload["with_ip"] = option
                with contextlib.redirect_stderr(io.StringIO()):
                    result = board.run_command(command, payload)
                self.assertTrue(result["ok"], result)
                row = result["results"][0]
                fields = {"egress", "egress_at", "egress_error", "egress_source", "egress_skipped_at"}
                if option is True:
                    self.assertTrue(fields.issubset(row))
                    self.assertEqual(row["egress"], "8.8.8.8")
                    self.assertEqual(row["egress_at"], stamp)
                    get.assert_called_once_with(28090)
                    self.assertEqual(select.call_args.args[1:], (28091, "A01"))
                else:
                    self.assertTrue(fields.isdisjoint(row))
                    get.assert_not_called()
                    select.assert_not_called()
                quality.assert_not_called()
                if command == "latency":
                    pm._delay.assert_called_once()
                    pm._probe_batch.assert_not_called()
                else:
                    self.assertEqual([call.args[4] for call in pm._probe_batch.call_args_list],
                                     [pm.SCREEN_SAMPLES, pm.SAMPLES])

    def test_desktop_latency_pairs_each_node_without_admission_or_quality(self):
        before = self.builder.load_registry()["nodes"]
        expected = {label: {key: row[key] for key in ("airport", "key")} for label, row in before.items()}
        events = []
        with self.probe_runtime() as (get, quality, select):
            def delay(_opener, _controller, label):
                events.append(("delay", label))
                return (95, "") if label == "A01" else (None, "fixture timeout")
            def choose(_opener, _controller, label):
                events.append(("select", label))
            def ip(_port):
                events.append(("ip", "A01"))
                return {"egress": "8.8.8.8", "egress_source": "ipify", "egress_error": ""}, False
            pm._delay.side_effect = delay
            select.side_effect = choose
            get.side_effect = ip
            with contextlib.redirect_stderr(io.StringIO()):
                result = board.run_command("latency", {"labels": ["A01", "A02"],
                                                      "expected_nodes": expected, "with_ip": True})
            quality.assert_not_called()
            pm._probe_batch.assert_not_called()
        self.assertTrue(result["ok"], result)
        self.assertEqual(events, [("delay", "A01"), ("select", "A01"), ("ip", "A01"), ("delay", "A02")])
        saved = self.builder.load_registry()["nodes"]
        for row in result["results"]:
            label = row["label"]
            for key in ("airport", "key", "latency_ms", "latency_at", "latency_error", "egress",
                        "egress_source", "egress_at", "egress_error", "egress_skipped_at"):
                self.assertEqual(row[key], saved[label][key])
            for key in ("median", "max", "ok", "measured_at", "quality"):
                self.assertEqual(saved[label][key], before[label][key])
        self.assertEqual(saved["A01"]["latency_ms"], 95)
        self.assertEqual(saved["A01"]["egress_skipped_at"], "")
        self.assertIsNone(saved["A02"]["latency_ms"])
        self.assertEqual(saved["A02"]["egress_skipped_at"], "2021-01-01T00:00:00+00:00")
        for key in ("egress", "egress_at", "egress_source", "egress_error"):
            self.assertEqual(saved["A02"][key], before["A02"][key])

    def test_latency_result_is_committed_before_the_next_node_delay(self):
        registry = self.builder.load_registry()
        for row in registry["nodes"].values():
            row.update(server="private.invalid", username="fixture-user", password="fixture-secret",
                       config={"token": "fixture-token"})
        self.builder._write_registry(registry)
        trace, snapshots, before_second = [], [], []
        first_at, second_at = "2021-01-01T00:00:00+00:00", "2021-01-02T00:00:00+00:00"
        with self.probe_runtime(stamp=first_at) as (get, quality, _select):
            def event(item):
                trace.append((item["phase"], item["node"]["label"]))
                if item["phase"] == "result":
                    snapshots.append((item["node"], self.builder.load_registry()["nodes"]))
            def delay(_opener, _controller, label):
                trace.append(("delay", label))
                if label == "A02":
                    before_second.append(self.builder.load_registry()["nodes"]["A01"])
                return (95, "") if label == "A01" else (None, "fixture timeout")
            def ip(_port):
                pm.datetime.datetime.now.return_value = pm.datetime.datetime.fromisoformat(second_at)
                return {"egress": "8.8.8.8", "egress_source": "ipify", "egress_error": ""}, False
            pm._delay.side_effect = delay
            get.side_effect = ip
            result = pm.test_nodes(["A01", "A02"], latency_only=True, with_ip=True, event=event)
            quality.assert_not_called()
        self.assertTrue(result["ok"], result)
        self.assertEqual([row["label"] for row in result["results"]], ["A01", "A02"])
        self.assertEqual(trace, [("running", "A01"), ("delay", "A01"), ("result", "A01"),
                                 ("running", "A02"), ("delay", "A02"), ("result", "A02")])
        self.assertEqual(len(snapshots), 2)
        self.assertEqual(before_second, [snapshots[0][1]["A01"]])
        self.assertEqual(snapshots[0][1]["A01"]["latency_ms"], 95)
        self.assertEqual(snapshots[0][1]["A01"]["egress"], "8.8.8.8")
        self.assertEqual(snapshots[0][1]["A02"]["latency_ms"], registry["nodes"]["A02"]["latency_ms"])
        saved = self.builder.load_registry()["nodes"]
        for event_node, committed in snapshots:
            self.assert_probe_snapshot(event_node, committed[event_node["label"]], event_node["label"], snapshot_only=True)
            self.assertNotIn("fixture-secret", json.dumps(event_node))
            self.assertNotIn("private.invalid", json.dumps(event_node))
        for row in result["results"]:
            self.assert_probe_snapshot(row, saved[row["label"]], row["label"])
        self.assertEqual(saved["A01"]["check_at"], first_at)
        self.assertEqual(saved["A01"]["check_status"], "ok")
        self.assertEqual(saved["A01"]["check_error"], "")
        self.assertEqual(saved["A02"]["check_at"], second_at)
        self.assertEqual(saved["A02"]["check_status"], "connection_failed")
        self.assertTrue(saved["A02"]["check_error"])
        self.assertEqual(saved["A02"]["egress_at"], self.proof["egress_at"])
        self.assert_state_observation(saved["A02"], "A02")

    def test_formal_running_precedes_screening_and_summary_with_per_node_check_clocks(self):
        batch = pm._probe_batch
        stamps = ["2021-01-%02dT00:00:00+00:00" % day for day in range(1, 5)]
        trace, snapshots, delayed = [], [], set()
        with self.probe_runtime(stamp=stamps[0]) as (_get, quality, select), \
                mock.patch.object(pm, "SCREEN_WORKERS", 1), \
                mock.patch.object(pm, "TIMING_WORKERS", 1), \
                mock.patch.object(pm, "SAME_SERVER_WAIT", 0):
            def event(item):
                trace.append((item["phase"], item["node"]["label"]))
                if item["phase"] == "result":
                    snapshots.append((item["node"], self.builder.load_registry()["nodes"][item["node"]["label"]]))
            def delay(_opener, _controller, label):
                trace.append(("delay", label))
                if label == "A01" and label not in delayed:
                    pm.datetime.datetime.now.return_value = pm.datetime.datetime.fromisoformat(stamps[1])
                delayed.add(label)
                return 95, ""
            def choose(_opener, _controller, label):
                trace.append(("select", label))
                pm.datetime.datetime.now.return_value = pm.datetime.datetime.fromisoformat(
                    stamps[2 if label == "A01" else 3])
            pm._probe_batch.side_effect = batch
            pm._delay.side_effect = delay
            select.side_effect = choose
            result = pm.test_nodes(["A01", "A02"], quality=True, event=event)
            self.assertEqual(quality.call_count, 2)
        self.assertTrue(result["ok"], result)
        last_delay = max(index for index, item in enumerate(trace) if item[0] == "delay")
        saved = self.builder.load_registry()["nodes"]
        for index, label in enumerate(("A01", "A02")):
            first_delay = trace.index(("delay", label))
            selected = trace.index(("select", label))
            self.assertLess(trace.index(("running", label)), first_delay)
            self.assertIn(("running", label), trace[last_delay + 1:selected])
            self.assertLess(selected, trace.index(("result", label)))
            self.assertEqual(saved[label]["check_at"], stamps[index])
            self.assertEqual(saved[label]["measured_at"], stamps[0])
            self.assertEqual(saved[label]["egress_at"], stamps[index + 2])
            self.assertEqual(saved[label]["check_status"], "ok")
        self.assertLess(trace.index(("result", "A01")), trace.index(("select", "A02")))
        self.assertEqual(len(snapshots), 2)
        for event_node, committed in snapshots:
            self.assert_probe_snapshot(event_node, committed, event_node["label"], snapshot_only=True)
        for row in result["results"]:
            self.assert_probe_snapshot(row, saved[row["label"]], row["label"])

    def test_desktop_stream_events_require_json_true_and_stdout_stays_one_document(self):
        options = ("absent", None, False, True, 0, 1, "true", [], {})
        for index, (command, option) in enumerate(itertools.product(("latency", "test"), options), 1):
            with self.subTest(command=command, option=option), self.probe_runtime(
                    stamp="2021-04-%02dT00:00:00+00:00" % index):
                payload = {"labels": ["A01"], "with_ip": True}
                if option != "absent":
                    payload["stream_events"] = option
                result, events = self.probe_cli(command, payload)
                self.assertTrue(result["ok"], result)
                saved = self.builder.load_registry()["nodes"]["A01"]
                self.assert_probe_snapshot(result["results"][0], saved, "A01")
                if option is True:
                    self.assertEqual(events[0]["phase"], "running")
                    self.assertEqual(events[-1]["phase"], "result")
                    self.assertEqual([item["node"]["label"] for item in events if item["phase"] == "result"], ["A01"])
                    self.assert_probe_snapshot(events[-1]["node"], saved, "A01", snapshot_only=True)
                    for item in events:
                        self.assertEqual(set(item), {"phase", "node"})
                        self.assertLessEqual(set(item["node"]), set(events[-1]["node"]))
                        self.assertEqual(item["node"]["label"], "A01")
                        self.assertIn(item["phase"], ("running", "result"))
                        self.assertEqual(item["node"]["airport"], saved["airport"])
                        self.assertEqual(item["node"]["key"], saved["key"])
                else:
                    self.assertEqual(events, [])

    def test_desktop_missing_stderr_does_not_discard_committed_results(self):
        for day, command in enumerate(("latency", "test"), 1):
            with self.subTest(command=command), self.probe_runtime(stamp="2021-05-%02dT00:00:00+00:00" % day):
                result, _ = self.probe_cli(command, {"labels": ["A01"], "with_ip": True,
                                                     "stream_events": True}, has_stderr=False)
                self.assertTrue(result["ok"], result)
                self.assert_probe_snapshot(result["results"][0], self.builder.load_registry()["nodes"]["A01"], "A01")

    def test_callback_failures_cannot_discard_committed_results_or_stop_the_next_node(self):
        initial = self.builder.load_registry()
        for latency_only, phase in itertools.product((False, True), ("running", "result")):
            with self.subTest(latency_only=latency_only, phase=phase):
                self.builder._write_registry(initial)
                events = []
                def failing_callback(item):
                    events.append(item)
                    if item["phase"] == phase:
                        raise RuntimeError("fixture callback failure")
                with self.probe_runtime():
                    result = pm.test_nodes(["A01", "A02"], latency_only=latency_only, with_ip=True,
                                           event=failing_callback)
                self.assertTrue(result["ok"], result)
                self.assertEqual([row["label"] for row in result["results"]], ["A01", "A02"])
                self.assertIn(phase, [item["phase"] for item in events])
                saved = self.builder.load_registry()["nodes"]
                for row in result["results"]:
                    self.assert_probe_snapshot(row, saved[row["label"]], row["label"])
                    self.assertEqual(row["check_status"], "ok")
                    self.assertEqual(row["check_error"], "")
                    self.assertEqual(row["latency_ms"] if latency_only else row["median"], 90 if latency_only else 100)

    def test_partial_and_full_positive_samples_query_ip_but_only_full_quality_scores(self):
        sample_sets = ((90, None, None), (90, 100, None), (90, 100, 110))
        for index, (want_quality, samples) in enumerate(itertools.product((False, True), sample_sets), 1):
            with self.subTest(quality=want_quality, samples=samples), self.probe_runtime(
                    samples, "2021-03-%02dT00:00:00+00:00" % index) as (get, quality, select):
                result = pm.test_nodes(["A01"], quality=want_quality, with_ip=not want_quality)
                self.assertTrue(result["ok"], result)
                row = result["results"][0]
                self.assertEqual(row["ok"], sum(value is not None for value in samples))
                self.assertEqual(row["median"], int(pm.statistics.median(value for value in samples if value)))
                self.assertEqual(row["egress"], "8.8.8.8")
                self.assertEqual(row["egress_skipped_at"], "")
                self.assertEqual(row["check_status"], "ok")
                self.assertEqual(row["check_error"], "")
                get.assert_called_once_with(28090)
                self.assertEqual(select.call_args.args[1:], (28091, "A01"))
                if want_quality and all(samples):
                    quality.assert_called_once_with(28090)
                else:
                    quality.assert_not_called()

    def test_paired_latency_legacy_ip_skip_does_not_invent_an_attempt(self):
        registry = self.builder.load_registry()
        row = registry["nodes"]["A01"]
        for field in ("egress_at", "egress_skipped_at", "egress_source", "check_at", "check_error", "check_status"):
            row.pop(field)
        row["egress_error"] = "legacy failure"
        self.builder._write_registry(registry)
        with self.probe_runtime((None, None, None)) as (get, quality, select):
            result = pm.test_nodes(["A01"], latency_only=True, with_ip=True)
            get.assert_not_called()
            quality.assert_not_called()
            select.assert_not_called()
        self.assertTrue(result["ok"], result)
        saved = self.builder.load_registry()["nodes"]["A01"]
        observed = result["results"][0]
        self.assertEqual(observed["egress"], "192.0.2.1")
        self.assertEqual(observed["egress_error"], "legacy failure")
        self.assertEqual(observed["egress_source"], "")
        self.assertEqual(observed["egress_at"], "")
        self.assertNotIn("egress_at", saved)
        self.assertNotIn("egress_source", saved)
        self.assertEqual(observed["egress_skipped_at"], "2021-01-01T00:00:00+00:00")
        self.assertEqual(observed["check_status"], "connection_failed")
        self.assert_probe_snapshot(observed, saved, "A01")

    def test_latency_ip_all_sources_failed_keeps_delay_and_clears_stale_ip(self):
        query = pm._query_egress
        connections = [EgressQueries.connection(503), EgressQueries.connection(503)]
        with self.probe_runtime() as (get, quality, _select), mock.patch.object(
                pm.http.client, "HTTPSConnection", side_effect=connections):
            get.side_effect = query
            result = pm.test_nodes(["A01"], latency_only=True, with_ip=True)
            quality.assert_not_called()
        self.assertTrue(result["ok"], result)
        row = result["results"][0]
        self.assertEqual(row["latency_ms"], 90)
        self.assertEqual(row["latency_error"], "")
        self.assertEqual(row["egress"], "")
        self.assertEqual(row["egress_source"], "")
        self.assertEqual(row["egress_skipped_at"], "")
        self.assertIn("icanhazip: HTTP 503", row["egress_error"])
        self.assertIn("ipify: HTTP 503", row["egress_error"])
        saved = self.builder.load_registry()["nodes"]["A01"]
        for field in ("latency_ms", "latency_at", "latency_error", "egress", "egress_at", "egress_error",
                      "egress_source", "egress_skipped_at"):
            self.assertEqual(row[field], saved[field])
        self.assertEqual(row["check_status"], "ip_failed")
        self.assertEqual(row["check_at"], "2021-01-01T00:00:00+00:00")
        self.assertTrue(row["check_error"])
        self.assert_probe_snapshot(row, saved, "A01")
        self.assert_state_observation(saved)

    def test_latency_ruleid_returns_partial_and_stops_before_next_delay(self):
        query = pm._query_egress
        before = self.builder.load_registry()["nodes"]["A02"]
        connection = EgressQueries.connection(403, b"<html>RuleID fixture-secret</html>")
        events = []
        with self.probe_runtime() as (get, quality, select), mock.patch.object(
                pm.http.client, "HTTPSConnection", return_value=connection) as factory:
            get.side_effect = query
            result = pm.test_nodes(["A01", "A02"], latency_only=True, with_ip=True, event=events.append)
            pm._delay.assert_called_once()
            select.assert_called_once()
            factory.assert_called_once()
            quality.assert_not_called()
        self.assertFalse(result["ok"], result)
        self.assertEqual([row["label"] for row in result["results"]], ["A01"])
        row = result["results"][0]
        self.assertEqual(row["latency_ms"], 90)
        self.assertIn("RuleID", row["egress_error"])
        self.assertNotIn("fixture-secret", row["egress_error"])
        saved = self.builder.load_registry()["nodes"]
        self.assertEqual(saved["A01"]["egress_error"], row["egress_error"])
        self.assertEqual(saved["A02"], before)
        self.assertEqual(row["check_status"], "ip_failed")
        self.assertIn("RuleID", row["check_error"])
        self.assertEqual([(item["phase"], item["node"]["label"]) for item in events],
                         [("running", "A01"), ("result", "A01")])
        self.assert_probe_snapshot(row, saved["A01"], "A01")
        self.assert_probe_snapshot(events[-1]["node"], saved["A01"], "A01")

    def test_latency_internal_failure_keeps_delay_without_claiming_ip_attempt(self):
        initial = self.builder.load_registry()
        for operation in ("selection", "query"):
            with self.subTest(operation=operation):
                self.builder._write_registry(initial)
                events = []
                with self.probe_runtime() as (get, quality, select):
                    if operation == "selection":
                        select.side_effect = ConnectionRefusedError("fixture-secret http://private.invalid/token")
                    else:
                        get.side_effect = RuntimeError("fixture-secret http://private.invalid/token")
                    result = pm.test_nodes(["A01", "A02"], latency_only=True, with_ip=True, event=events.append)
                    pm._delay.assert_called_once()
                    if operation == "selection":
                        get.assert_not_called()
                    else:
                        get.assert_called_once()
                    quality.assert_not_called()
                self.assertFalse(result["ok"], result)
                self.assertEqual(len(result["results"]), 1)
                row = result["results"][0]
                self.assertEqual(row["latency_ms"], 90)
                self.assertEqual(row["latency_error"], "")
                self.assertEqual(row["check_status"], "error")
                self.assertEqual(row["check_at"], "2021-01-01T00:00:00+00:00")
                self.assertTrue(row["check_error"])
                self.assertNotIn("fixture-secret", json.dumps(result))
                self.assertNotIn("private.invalid", json.dumps(result))
                for field in ("egress", "egress_at", "egress_error", "egress_source", "egress_skipped_at"):
                    self.assertEqual(row[field], self.proof[field])
                saved = self.builder.load_registry()["nodes"]
                self.assert_probe_snapshot(row, saved["A01"], "A01")
                self.assert_probe_snapshot(events[-1]["node"], saved["A01"], "A01")
                self.assertEqual(saved["A02"], initial["nodes"]["A02"])
                self.assert_state_observation(saved["A01"])
                with self.probe_runtime(stamp="2021-01-02T00:00:00+00:00"):
                    recovered = pm.test_nodes(["A01"], latency_only=True, with_ip=True)
                self.assertTrue(recovered["ok"], recovered)
                row = recovered["results"][0]
                self.assertEqual(row["check_status"], "ok")
                self.assertEqual(row["check_error"], "")
                self.assertEqual(row["check_at"], "2021-01-02T00:00:00+00:00")
                self.assert_state_observation(self.builder.load_registry()["nodes"]["A01"])

    def test_formal_internal_failure_preserves_admission_and_only_real_ip_evidence(self):
        initial = self.builder.load_registry()
        for operation in ("query", "quality"):
            with self.subTest(operation=operation):
                self.builder._write_registry(initial)
                events = []
                with self.probe_runtime() as (get, quality, _select):
                    failing = get if operation == "query" else quality
                    failing.side_effect = RuntimeError("fixture-secret http://private.invalid/token")
                    result = pm.test_nodes(["A01", "A02"], quality=True, event=events.append)
                self.assertFalse(result["ok"], result)
                self.assertEqual([row["label"] for row in result["results"]], ["A01"])
                row = result["results"][0]
                saved = self.builder.load_registry()["nodes"]
                self.assertEqual(row["median"], 100)
                self.assertEqual(row["ok"], 3)
                self.assertEqual(row["latency_ms"], initial["nodes"]["A01"]["latency_ms"])
                self.assertEqual(row["check_status"], "error")
                self.assertTrue(row["check_error"])
                self.assertNotIn("fixture-secret", json.dumps(result))
                self.assertNotIn("private.invalid", json.dumps(result))
                if operation == "query":
                    for field in ("egress", "egress_at", "egress_error", "egress_source", "egress_skipped_at"):
                        self.assertEqual(row[field], self.proof[field])
                    quality.assert_not_called()
                else:
                    self.assertEqual(row["egress"], "8.8.8.8")
                    self.assertEqual(row["egress_at"], "2021-01-01T00:00:00+00:00")
                self.assertEqual(saved["A01"]["quality"], self.proof["quality"])
                self.assertEqual(saved["A02"], initial["nodes"]["A02"])
                self.assert_probe_snapshot(row, saved["A01"], "A01")
                self.assert_probe_snapshot(events[-1]["node"], saved["A01"], "A01")
                self.assert_state_observation(saved["A01"])

    def test_evidence_groups_merge_out_of_order_across_modes(self):
        registry = self.builder.load_registry()
        identity = registry["nodes"]["A01"]
        other_builder = pm._builder()
        def stamp(year):
            return "%d-01-01T00:00:00+00:00" % year
        def ip(year, address):
            return {"egress": address, "egress_at": stamp(year), "egress_source": "ipify",
                    "egress_error": "", "egress_skipped_at": ""}
        observations = (
            ("latency_at", {"latency_ms": 404, "latency_at": stamp(2024), "latency_error": "", **ip(2021, "8.8.4.4"),
                            "check_at": stamp(2026), "check_status": "connection_failed", "check_error": "newest failure"}),
            ("measured_at", {"ok": 3, "median": 505, "max": 600, "measured_at": stamp(2025),
                             "quality": {"grade": "A", "score": 95}, **ip(2022, "8.8.8.8"),
                             "check_at": stamp(2022), "check_status": "ok", "check_error": ""}),
            ("measured_at", {"ok": 3, "median": 303, "max": 400, "measured_at": stamp(2023),
                             "quality": {"grade": "F", "score": 0}, **ip(2026, "1.1.1.1"),
                             "check_at": stamp(2023), "check_status": "ip_failed", "check_error": "old IP failure"}),
            ("latency_at", {"latency_ms": 202, "latency_at": stamp(2022), "latency_error": "", **ip(2024, "1.0.0.1"),
                            "check_at": stamp(2024), "check_status": "error", "check_error": "old core failure"}),
        )
        for order in itertools.permutations(observations):
            with self.subTest(order=[(field, value[field]) for field, value in order]):
                self.builder._write_registry(registry)
                for index, (field, observation) in enumerate(order):
                    pm._save_test_result(self.builder if index % 2 else other_builder,
                                         "A01", identity, observation, stamp_field=field)
                saved = self.builder.load_registry()["nodes"]["A01"]
                self.assertEqual(saved["latency_ms"], 404)
                self.assertEqual(saved["latency_at"], stamp(2024))
                self.assertEqual(saved["median"], 505)
                self.assertEqual(saved["max"], 600)
                self.assertEqual(saved["measured_at"], stamp(2025))
                self.assertEqual(saved["quality"], {"grade": "A", "score": 95})
                self.assertEqual(saved["egress"], "1.1.1.1")
                self.assertEqual(saved["egress_at"], stamp(2026))
                self.assertEqual(saved["egress_skipped_at"], "")
                self.assertEqual(saved["check_at"], stamp(2026))
                self.assertEqual(saved["check_status"], "connection_failed")
                self.assertEqual(saved["check_error"], "newest failure")

    def test_check_clock_rejects_late_and_equal_results_independently_of_other_evidence(self):
        registry = self.builder.load_registry()
        identity = registry["nodes"]["A01"]
        identity.update(check_at="2023-01-01T00:00:00+00:00", check_status="error", check_error="newer failure")
        for year, newer_primary in itertools.product((2022, 2023, 2024), (False, True)):
            with self.subTest(year=year, newer_primary=newer_primary):
                self.builder._write_registry(registry)
                primary_saved, saved = pm._save_test_result(self.builder, "A01", identity, {
                    "latency_ms": 95, "latency_at": "2025-01-01T00:00:00+00:00" if newer_primary else identity["latency_at"],
                    "latency_error": "", "check_at": "%d-01-01T00:00:00+00:00" % year,
                    "check_status": "ok", "check_error": "", "egress": "8.8.8.8", "egress_source": "ipify",
                    "egress_at": "2024-01-01T00:00:00+00:00", "egress_error": "",
                }, stamp_field="latency_at")
                self.assertEqual(primary_saved, newer_primary)
                self.assertEqual(saved["latency_ms"], 95 if newer_primary else identity["latency_ms"])
                self.assertEqual(saved["egress"], "8.8.8.8")
                if year <= 2023:
                    for field in ("check_at", "check_status", "check_error"):
                        self.assertEqual(saved[field], identity[field])
                else:
                    self.assertEqual(saved["check_at"], "2024-01-01T00:00:00+00:00")
                    self.assertEqual(saved["check_status"], "ok")
                    self.assertEqual(saved["check_error"], "")
                self.assert_probe_snapshot(saved, self.builder.load_registry()["nodes"]["A01"], "A01", snapshot_only=True)

    def test_skip_and_actual_attempt_clocks_merge_independently(self):
        registry = self.builder.load_registry()
        identity = registry["nodes"]["A01"]
        for actual_year in (2021, 2022, 2023):
            actual_stamp = "%d-01-01T00:00:00+00:00" % actual_year
            skipped_stamp = "2022-01-01T00:00:00+00:00"
            actual = {"latency_ms": 30, "latency_at": "2023-01-01T00:00:00+00:00", "latency_error": "",
                      "egress_at": actual_stamp, "egress": "8.8.8.8", "egress_source": "ipify", "egress_error": ""}
            skip = {"ok": 0, "median": None, "max": None, "measured_at": "2021-01-01T00:00:00+00:00",
                    "egress_skipped_at": skipped_stamp}
            for order in ((actual, skip), (skip, actual)):
                with self.subTest(actual_year=actual_year, actual_first=order[0] is actual):
                    self.builder._write_registry(registry)
                    for observation in order:
                        field = "latency_at" if observation is actual else "measured_at"
                        pm._save_test_result(self.builder, "A01", identity, observation, stamp_field=field)
                    saved = self.builder.load_registry()["nodes"]["A01"]
                    self.assertEqual(saved["egress"], "8.8.8.8")
                    self.assertEqual(saved["egress_at"], actual_stamp)
                    self.assertEqual(saved["egress_skipped_at"], skipped_stamp if actual_year < 2022 else "")
                    self.assertEqual(saved["latency_ms"], 30)
                    self.assertEqual(saved["ok"], 0)

    def test_paired_latency_returns_persisted_snapshot_when_its_delay_is_stale(self):
        initial = self.builder.load_registry()
        for concurrent_ip, concurrent_check in itertools.product((False, True), repeat=2):
            with self.subTest(concurrent_ip=concurrent_ip, concurrent_check=concurrent_check):
                self.builder._write_registry(initial)
                events = []
                with self.probe_runtime() as (get, _quality, _select):
                    def concurrent_write(_port):
                        registry = self.builder.load_registry()
                        row = registry["nodes"]["A01"]
                        row.update(latency_ms=250, latency_at="2022-01-01T00:00:00+00:00", latency_error="")
                        if concurrent_ip:
                            row.update(egress="", egress_source="", egress_at="2024-01-01T00:00:00+00:00",
                                       egress_error="newer IP failure", egress_skipped_at="2025-01-01T00:00:00+00:00")
                        if concurrent_check:
                            row.update(check_at="2022-01-01T00:00:00+00:00", check_status="error", check_error="newer failure")
                        self.builder._write_registry(registry)
                        return {"egress": "8.8.8.8", "egress_source": "ipify", "egress_error": ""}, False
                    get.side_effect = concurrent_write
                    result = pm.test_nodes(["A01"], latency_only=True, with_ip=True, event=events.append)
                self.assertTrue(result["ok"], result)
                self.assertTrue(result["warnings"])
                row = result["results"][0]
                saved = self.builder.load_registry()["nodes"]["A01"]
                self.assertEqual(row["latency_ms"], 250)
                self.assertEqual(row["egress"], "" if concurrent_ip else "8.8.8.8")
                for field in ("airport", "key", "latency_ms", "latency_at", "latency_error", "egress", "egress_at",
                              "egress_error", "egress_source", "egress_skipped_at"):
                    self.assertEqual(row[field], saved[field])
                self.assertEqual(row["check_status"], "error" if concurrent_check else "ok")
                self.assertEqual(row["check_error"], "newer failure" if concurrent_check else "")
                self.assert_probe_snapshot(row, saved, "A01")
                self.assert_probe_snapshot(events[-1]["node"], saved, "A01")

    def test_slow_quality_result_cannot_replace_newer_admission_but_can_update_ip(self):
        with self.probe_runtime() as (get, quality, select):
            later = pm.datetime.datetime.fromisoformat("2023-01-01T00:00:00+00:00")
            def selected(_opener, _controller, _label):
                pm.datetime.datetime.now.return_value = later
            select.side_effect = selected
            def newer_admission(_port):
                registry = self.builder.load_registry()
                registry["nodes"]["A01"].update(ok=2, median=250, max=300,
                                                measured_at="2022-01-01T00:00:00+00:00",
                                                quality={"grade": "B", "score": 80},
                                                check_at="2022-01-01T00:00:00+00:00",
                                                check_status="connection_failed", check_error="newer connection failure")
                self.builder._write_registry(registry)
                return {"egress": "8.8.8.8", "egress_source": "ipify", "egress_error": ""}, False
            get.side_effect = newer_admission
            result, events = self.probe_cli("test", {"labels": ["A01"], "quality": True, "stream_events": True})
            quality.assert_called_once()
        self.assertTrue(result["ok"], result)
        self.assertTrue(result["warnings"])
        saved = self.builder.load_registry()["nodes"]["A01"]
        self.assertEqual(saved["ok"], 2)
        self.assertEqual(saved["median"], 250)
        self.assertEqual(saved["max"], 300)
        self.assertEqual(saved["measured_at"], "2022-01-01T00:00:00+00:00")
        self.assertEqual(saved["quality"], {"grade": "B", "score": 80})
        self.assertEqual(saved["egress"], "8.8.8.8")
        self.assertEqual(saved["egress_at"], "2023-01-01T00:00:00+00:00")
        self.assertEqual(saved["check_at"], "2022-01-01T00:00:00+00:00")
        self.assertEqual(saved["check_status"], "connection_failed")
        self.assertEqual(saved["check_error"], "newer connection failure")
        row = result["results"][0]
        self.assertEqual(row["samples"], [90, 100, 110])
        self.assertEqual(row["errors"], [])
        self.assert_probe_snapshot(row, saved, "A01")
        self.assertEqual(events[-1]["phase"], "result")
        self.assert_probe_snapshot(events[-1]["node"], saved, "A01", snapshot_only=True)

    def test_desktop_test_ruleid_stops_before_selecting_next_node(self):
        query = pm._query_egress
        before = self.builder.load_registry()["nodes"]["A02"]
        connection = EgressQueries.connection(403, b"<html>RuleID fixture-secret</html>")
        with self.probe_runtime((90, None, None)) as (get, quality, select), mock.patch.object(
                pm.http.client, "HTTPSConnection", return_value=connection) as factory:
            get.side_effect = query
            with contextlib.redirect_stderr(io.StringIO()):
                result = board.run_command("test", {"labels": ["A01", "A02"], "with_ip": True})
            self.assertEqual(select.call_args.args[1:], (28091, "A01"))
            select.assert_called_once()
            factory.assert_called_once()
            quality.assert_not_called()
        self.assertFalse(result["ok"], result)
        self.assertEqual([row["label"] for row in result["results"]], ["A01"])
        row = result["results"][0]
        self.assertEqual(row["ok"], 1)
        self.assertEqual(row["median"], 90)
        self.assertIn("RuleID", row["egress_error"])
        saved = self.builder.load_registry()["nodes"]
        self.assertEqual(saved["A01"]["egress_error"], row["egress_error"])
        self.assertEqual(saved["A01"]["median"], 90)
        self.assertEqual(saved["A02"], before)

    def test_equal_ip_time_does_not_replace_real_attempt_or_clear_later_skip(self):
        registry = self.builder.load_registry()
        identity = registry["nodes"]["A01"]
        identity.update(egress="", egress_at="2022-01-01T00:00:00+00:00", egress_source="",
                        egress_error="actual failure", egress_skipped_at="2023-01-01T00:00:00+00:00")
        self.builder._write_registry(registry)
        saved, row = pm._save_test_result(self.builder, "A01", identity, {
            "latency_ms": 25, "latency_at": "2024-01-01T00:00:00+00:00", "latency_error": "",
            "egress": "8.8.8.8", "egress_source": "ipify", "egress_error": "",
            "egress_at": "2022-01-01T00:00:00+00:00", "egress_skipped_at": "",
        }, stamp_field="latency_at")
        self.assertTrue(saved)
        self.assertEqual(row["latency_ms"], 25)
        for field in ("egress", "egress_at", "egress_source", "egress_error", "egress_skipped_at"):
            self.assertEqual(row[field], identity[field])

    def test_implicit_quality_refresh_queries_partial_ip_without_quality_score(self):
        pm._atomic_json(pm.DRAFT, {"version": 1, "exits": [["A01"] for _ in range(10)]})
        pm.SCRIPT.write_text(script(), encoding="utf-8")
        before = pm.DRAFT.read_bytes(), pm.SCRIPT.read_bytes()
        with self.probe_runtime((90, None, None)) as (get, quality, select), mock.patch.object(
                pm, "_groups", return_value=[]), contextlib.redirect_stderr(io.StringIO()):
            result = board.run_command("refresh-pool", {"force": True})
            get.assert_called_once_with(28090)
            select.assert_called_once()
            quality.assert_not_called()
        self.assertTrue(result["ok"], result)
        self.assertEqual(result["nodes"]["A01"]["ok"], 1)
        self.assertEqual(result["nodes"]["A01"]["median"], 90)
        self.assertEqual(result["nodes"]["A01"]["egress"], "8.8.8.8")
        self.assertEqual(before, (pm.DRAFT.read_bytes(), pm.SCRIPT.read_bytes()))


class LocalHTTP(unittest.TestCase):
    def test_origin_length_and_probe_method(self):
        server = board.Board(("127.0.0.1", 0), board.Handler)
        port = server.server_port
        thread = threading.Thread(target=server.serve_forever, daemon=True)
        thread.start()
        import http.client
        def request(method, path, body=None, headers=None):
            conn = http.client.HTTPConnection("127.0.0.1", port, timeout=3)
            try:
                conn.request(method, path, body=body, headers=headers or {})
                response = conn.getresponse()
                response.read()
                return response.status
            finally:
                conn.close()
        try:
            with mock.patch.object(board.CACHE, "get", return_value={"rows": [{"port": 18081, "listening": True}]}), mock.patch.object(board.CACHE, "probe") as probe:
                self.assertEqual(request("GET", "/api/probe?port=all"), 405)
                self.assertEqual(request("POST", "/api/probe", '{"port":"all"}', {"Origin": "http://127.0.0.1:1"}), 403)
                self.assertEqual(request("POST", "/api/probe", "", {"Content-Length": "-1"}), 413)
                self.assertEqual(request("POST", "/api/probe", '{"port":1234}'), 400)
                probe.assert_not_called()
                self.assertEqual(request("POST", "/api/probe", '{"port":18081}', {"Origin": "http://127.0.0.1:%d" % port}), 200)
                probe.assert_called_once_with([18081])
        finally:
            server.shutdown()
            server.server_close()
            thread.join(3)


if __name__ == "__main__":
    unittest.main(verbosity=2)
