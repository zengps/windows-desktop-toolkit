"""Timed publication: disposable stores and a loopback-only core smoke."""
import json
import os
from pathlib import Path
import shutil
import subprocess
import sys
import unittest
from unittest import mock
import urllib.request

import psutil

import board
import pool_manager as pm
from test_dynamic_exits import dynamic_script
from test_independent_runtime import PrivateHome, loopback_server, reserved_loopback_block


class TrialFixture(PrivateHome):
    def setUp(self):
        super().setUp()
        self.rt.ensure_runtime()
        pm.POOL_DIR.mkdir()
        pm.SCRIPT.write_text(dynamic_script(first_port=38081), encoding="utf-8")
        pm._runtime_scratch(pm.SCRIPT).replace(pm.RUNTIME)
        self.candidate = pm.VERGE / "candidate.js"
        self.candidate.write_text(dynamic_script(first_port=38081, members=["B01"]), encoding="utf-8")
        self.old = self.pair()
        self.pid = 111
        self.next_pid = 111
        self.stack.enter_context(mock.patch.object(self.rt, "_recorded_pid", side_effect=lambda: self.pid))
        self.stack.enter_context(mock.patch.object(self.rt, "ensure_core"))
        self.stack.enter_context(mock.patch.object(pm.subprocess, "run", return_value=subprocess.CompletedProcess([], 0)))
        self.stack.enter_context(mock.patch.object(pm, "_check_listener_ports"))
        self.spawn = self.stack.enter_context(mock.patch.object(pm, "_spawn_trial_watcher"))
        self.spawn.return_value.pid = 444
        self.spawn.return_value.poll.return_value = None
        self.stopped = self.stack.enter_context(mock.patch.object(self.rt, "stop", side_effect=self.stop_core))
        self.start = self.stack.enter_context(mock.patch.object(self.rt, "ensure_started", side_effect=self.start_core))
        self.live = "A01"
        self.unavailable_groups = set()
        self.stack.enter_context(mock.patch.object(pm, "_pipe_request", side_effect=self.controller))

    @staticmethod
    def pair():
        return pm.SCRIPT.read_bytes(), pm.RUNTIME.read_bytes()

    def stop_core(self):
        self.pid = None
        self.live = None
        return {"ok": True, "stopped": True}

    def start_core(self):
        if self.pid is None:
            self.next_pid += 1
            self.pid = self.next_pid
            self.live = pm.parse_exits(pm.SCRIPT.read_text(encoding="utf-8"))[0][3][0]
        return {"ok": True, "pid": self.pid}

    def controller(self, method, path):
        if not self.pid:
            raise ConnectionError()
        if method == "PUT":
            self.assertEqual(path, "/configs?force=true")
            return 200, {}
        self.assertEqual((method, path), ("GET", "/proxies"))
        proxies = {}
        for i in range(1, 11):
            group = "exit-%02d" % i
            row = {"type": "URLTest", "all": [self.live], "now": self.live, "alive": True}
            if group in self.unavailable_groups:
                row.update(now="", alive=False)
            proxies[group] = row
        return 200, {"proxies": proxies}

    def publish(self):
        result = pm.apply_script(self.candidate, trial_seconds=120)
        self.assertTrue(result["ok"], result.get("errors"))
        self.assertEqual(self.live, "B01")
        self.assertEqual(result["trial"]["phase"], "confirmed")
        self.assertEqual(result["messages"], ["新出口已发布并自动确认，无需再次操作"])
        self.assertFalse(pm._trial_dir(result["trial"]["id"]).exists())
        return result["trial"]

    def test_publish_is_confirmed_by_one_action_without_a_keep_button(self):
        trial = self.publish()
        new = self.pair()
        second = board.run_command("trial-confirm", {"trial_id": trial["id"]})
        self.assertFalse(second["ok"])
        self.assertEqual(second["trial"]["phase"], "confirmed")
        self.assertEqual(self.pair(), new)
        self.assertEqual(self.live, "B01")
        self.assertNotIn("fixture-only", (pm._trial_root() / "events.jsonl").read_text(encoding="utf-8"))

    def test_completed_publish_leaves_no_active_write_and_next_publish_is_one_click(self):
        self.publish()
        self.assertEqual(pm.trial_status()["trial"]["phase"], "confirmed")
        result = pm.apply_script(self.candidate, trial_seconds=120)
        self.assertTrue(result["ok"], result.get("errors"))
        self.assertEqual(result["trial"]["phase"], "confirmed")
        self.assertEqual(self.live, "B01")

    def test_unavailable_single_exit_does_not_cancel_a_complete_published_configuration(self):
        self.unavailable_groups = {"exit-10"}
        trial = self.publish()
        self.assertEqual(trial["phase"], "confirmed")
        self.assertEqual(self.live, "B01")
        record = pm._trial_record()
        self.assertIsNotNone(record)
        assert record is not None
        self.assertTrue(all(pm._file_hash(path) == record["new_hashes"][path.name]
                            for path in (pm.SCRIPT, pm.RUNTIME)))

    def test_guard_must_be_armed_before_any_file_or_core_change(self):
        def unavailable(_):
            self.assertEqual(self.pair(), self.old)
            raise OSError("fixture-only")
        self.spawn.side_effect = unavailable
        result = pm.apply_script(self.candidate, trial_seconds=120)
        self.assertFalse(result["ok"])
        self.assertNotIn("fixture-only", str(result))
        self.stopped.assert_not_called()
        self.assertEqual(self.pair(), self.old)
        self.assertEqual(pm.trial_status()["trial"]["phase"], "idle")

    def test_activation_failure_immediately_restores_old_service(self):
        def fail_new():
            if pm.SCRIPT.read_bytes() != self.old[0]:
                raise RuntimeError("fixture-only")
            return self.start_core()
        self.start.side_effect = fail_new
        result = pm.apply_script(self.candidate, trial_seconds=120)
        self.assertFalse(result["ok"])
        self.assertEqual(result["trial"]["phase"], "rolled_back")
        self.assertEqual(self.live, "A01")
        self.assertEqual(self.pair(), self.old)

    def test_external_change_mid_activation_never_replaces_the_external_file(self):
        original_check = pm._check_trial_live
        calls = 0
        def external_change(rows):
            nonlocal calls
            calls += 1
            if calls == 1:
                return original_check(rows)
            pm.RUNTIME.write_bytes(b"external: change")
            raise pm._PoolFailure("fixture-only")
        with mock.patch.object(pm, "_check_trial_live", side_effect=external_change):
            result = pm.apply_script(self.candidate, trial_seconds=120)
        self.assertFalse(result["ok"])
        self.assertEqual(result["trial"]["phase"], "conflict")
        self.assertEqual(pm.RUNTIME.read_bytes(), b"external: change")
        self.assertNotEqual(pm.SCRIPT.read_bytes(), self.old[0])
        trial_dir = pm._trial_dir(result["trial"]["id"])
        self.assertTrue((trial_dir / "runtime.yaml.bak").is_file())
        self.assertEqual(self.live, "B01")

    def test_corrupt_second_backup_does_not_partially_restore_first(self):
        original_check = pm._check_trial_live
        calls = 0
        def fail_new_and_old_once(rows):
            nonlocal calls
            calls += 1
            if calls in (2, 3):
                raise pm._PoolFailure("fixture-only")
            return original_check(rows)
        with mock.patch.object(pm, "_check_trial_live", side_effect=fail_new_and_old_once):
            failed = pm.apply_script(self.candidate, trial_seconds=120)
        trial_id = failed["trial"]["id"]
        trial_dir = pm._trial_dir(trial_id)
        before = self.pair()
        self.assertEqual(failed["trial"]["phase"], "rollback_failed")
        (trial_dir / "runtime.yaml.bak").write_bytes(b"wrong")
        rejected = pm.rollback_trial(trial_id)
        self.assertFalse(rejected["ok"])
        self.assertEqual(rejected["trial"]["phase"], "rollback_failed")
        self.assertEqual(self.pair(), before)
        self.assertEqual(self.live, "A01")

    def test_retry_after_rollback_failure_preserves_both_backups(self):
        original_check = pm._check_trial_live
        calls = 0
        def fail_new_and_old_once(rows):
            nonlocal calls
            calls += 1
            if calls in (2, 3):
                raise pm._PoolFailure("fixture-only")
            return original_check(rows)
        with mock.patch.object(pm, "_check_trial_live", side_effect=fail_new_and_old_once):
            failed = pm.apply_script(self.candidate, trial_seconds=120)
        self.assertFalse(failed["ok"])
        self.assertEqual(failed["trial"]["phase"], "rollback_failed")
        trial_id = failed["trial"]["id"]
        trial_dir = pm._trial_dir(trial_id)
        self.assertEqual(len(list(trial_dir.glob("*.bak"))), 2)
        self.assertEqual(self.pair(), self.old)
        recovered = pm.rollback_trial(trial_id)
        self.assertTrue(recovered["ok"])
        self.assertEqual(recovered["trial"]["phase"], "rolled_back")
        self.assertFalse(trial_dir.exists())
        self.assertEqual(self.pair(), self.old)

    def test_group_membership_mismatch_still_rolls_back(self):
        def wrong_candidate(method, path, *_args, **_kwargs):
            if method == "PUT":
                return self.controller(method, path)
            if pm.SCRIPT.read_bytes() != self.old[0]:
                reply = self.controller(method, path)[1]
                reply["proxies"]["exit-10"]["all"] = ["WRONG"]
                return 200, reply
            return self.controller(method, path)
        with mock.patch.object(pm, "_pipe_request", side_effect=wrong_candidate):
            result = pm.apply_script(self.candidate, trial_seconds=120)
        self.assertFalse(result["ok"])
        self.assertEqual(result["trial"]["phase"], "rolled_back")
        self.assertEqual(self.pair(), self.old)
        self.assertEqual(self.live, "A01")

    def test_first_publication_and_invalid_time_never_silently_drop_protection(self):
        for seconds in (False, 0, 29, 1801, "120"):
            self.assertFalse(pm.apply_candidate(True, trial_seconds=seconds)["ok"])
        pm.SCRIPT.unlink()
        self.assertFalse(pm.apply_script(self.candidate, trial_seconds=120)["ok"])
        self.stopped.assert_not_called()
        self.assertFalse(pm.SCRIPT.exists())


@unittest.skipUnless(os.environ.get("EXITBOARD_REAL_CORE_SMOKE") == "1", "Explicit real-core smoke only")
class TrialSmoke(PrivateHome):
    def test_detached_timeout_after_publisher_exits_and_confirmed_restart(self):
        binary = Path(os.environ.get("EXITBOARD_TEST_CORE") or "D:/APP/ExitBoard/mihomo.exe")
        if not binary.is_file():
            self.skipTest("Set EXITBOARD_TEST_CORE to a local mihomo executable")
        rt = self.rt
        rt.ensure_layout()
        shutil.copy2(binary, rt.CORE)
        origin = self.stack.enter_context(loopback_server())
        upstreams = {name: self.stack.enter_context(loopback_server()) for name in ("A01", "B01")}
        with reserved_loopback_block(11) as controller:
            with mock.patch.object(rt, "CONTROLLER", "127.0.0.1:%d" % controller):
                rt.ensure_runtime()
            (rt.DATA / "settings.json").write_text(json.dumps({"first_port": controller + 1}), encoding="utf-8")
        self.stack.enter_context(mock.patch.object(pm, "DELAY_URL", origin.url + "/health"))
        for name, proxy in upstreams.items():
            proxy.tunnel_target = "%s:%d" % origin.server_address
            for prefix in ("", origin.url):
                proxy.routes[prefix + "/label"] = (200, name.encode("ascii"))
                proxy.routes[prefix + "/health"] = (204, b"")
            node = {"name": name, "type": "http", "server": "127.0.0.1", "port": proxy.server_port}
            rows = ["['exit-%02d', 'account-%02d', %d, ['%s']]," % (i, i, controller + i, name) for i in range(1, 11)]
            (rt.DATA / (name + ".js")).write_text("var POOL = [\n%s\n];\nvar EXITS = [\n%s\n];\n" %
                                                  (json.dumps(node), "\n".join(rows)), encoding="utf-8")
        self.stack.callback(rt.stop)
        def check(expected):
            for port in range(controller + 1, controller + 11):
                request = urllib.request.Request(origin.url + "/label")
                request.set_proxy("127.0.0.1:%d" % port, "http")
                with urllib.request.build_opener(urllib.request.ProxyHandler({})).open(request, timeout=3) as response:
                    self.assertEqual(response.read(), expected)
        first = pm.apply_script(rt.DATA / "A01.js")
        self.assertTrue(first["ok"], first.get("errors"))
        check(b"A01")
        # A successful apply automatically confirms after full config and all
        # business listeners are read back; no second UI action is required.
        result = pm.apply_script(rt.DATA / "B01.js", trial_seconds=120)
        self.assertTrue(result["ok"], result.get("errors"))
        self.assertEqual(result["trial"]["phase"], "confirmed")
        check(b"B01")
        trial_id = result["trial"]["id"]
        record = pm._trial_record()
        self.assertIsNotNone(record)
        assert record is not None
        guard_pid = record["watcher_pid"]
        self.assertTrue(guard_pid)
        try:
            psutil.Process(guard_pid).wait(timeout=10)
        except psutil.NoSuchProcess:
            pass
        self.assertEqual(pm.trial_status()["trial"]["phase"], "confirmed")
        self.assertFalse(pm._trial_dir(trial_id).exists())

        # If the publishing process exits while both new files are installed,
        # the already-running watchdog restores the last good live pair.
        crashed = """import os, sys\nimport pool_manager as pm\nfrom pathlib import Path\nreal = pm._replace_across_volumes\ndef replace(source, target, expected=None):\n    result = real(source, target, expected)\n    if Path(target) == pm.RUNTIME:\n        os._exit(86)\n    return result\npm._replace_across_volumes = replace\npm.apply_script(pm.VERGE / 'B01.js', trial_seconds=120)\n"""
        child = subprocess.run([sys.executable, "-c", crashed], cwd=Path(pm.__file__).parent,
                               env={**os.environ, "EXITBOARD_HOME": str(rt.DATA)}, timeout=20)
        self.assertEqual(child.returncode, 86)
        recovery = pm._trial_record()
        self.assertIsNotNone(recovery)
        assert recovery is not None
        recovery_id, guard_pid = recovery["id"], recovery.get("watcher_pid")
        self.assertTrue(guard_pid)
        try:
            psutil.Process(guard_pid).wait(timeout=30)
        except psutil.NoSuchProcess:
            pass
        self.assertEqual(pm.trial_status()["trial"]["phase"], "rolled_back")
        check(b"A01")
        self.assertFalse(pm._trial_dir(recovery_id).exists())
        self.assertEqual(rt.listening_ports(), set(range(controller, controller + 11)))
