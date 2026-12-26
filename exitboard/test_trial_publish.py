"""Timed publication: disposable stores and a loopback-only core smoke."""
import json
import os
from pathlib import Path
import shutil
import subprocess
import sys
import time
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
        self.assertEqual((method, path), ("GET", "/proxies"))
        if not self.pid:
            raise ConnectionError()
        return 200, {"proxies": {"exit-%02d" % i: {"type": "URLTest", "all": [self.live], "now": self.live}
                                 for i in range(1, 11)}}

    def publish(self):
        result = pm.apply_script(self.candidate, trial_seconds=120)
        self.assertTrue(result["ok"], result.get("errors"))
        self.assertEqual(self.live, "B01")
        self.assertEqual(result["trial"]["phase"], "pending")
        return result["trial"]

    def test_confirmation_keeps_new_and_stale_timer_cannot_undo_it(self):
        trial = self.publish()
        new = self.pair()
        result = board.run_command("trial-confirm", {"trial_id": trial["id"]})
        self.assertTrue(result["ok"])
        self.assertEqual(result["trial"]["phase"], "confirmed")
        self.assertFalse(pm._trial_dir(trial["id"]).exists())
        with mock.patch.object(time, "time", return_value=trial["deadline"] + 1):
            self.assertFalse(pm.rollback_trial(trial["id"], automatic=True)["ok"])
        self.assertEqual(self.pair(), new)
        self.assertEqual(self.live, "B01")
        self.assertNotIn("fixture-only", (pm._trial_root() / "events.jsonl").read_text(encoding="utf-8"))

    def test_stale_clients_and_concurrent_writes_do_not_disarm_guard(self):
        trial = self.publish()
        self.assertFalse(pm.apply_script(self.candidate)["ok"])
        self.assertFalse(pm.stop_backend()["ok"])
        self.assertFalse(pm.confirm_trial("0" * 32)["ok"])
        self.assertFalse(pm.rollback_trial(trial["id"], automatic=True)["ok"])
        self.assertEqual(pm.trial_status()["trial"]["phase"], "pending")
        result = board.run_command("trial-rollback", {"trial_id": trial["id"]})
        self.assertTrue(result["ok"])
        self.assertEqual(self.live, "A01")
        self.assertEqual(self.pair(), self.old)

    def test_expired_confirm_rolls_back_even_if_status_was_not_polled(self):
        trial = self.publish()
        with mock.patch.object(time, "time", return_value=trial["deadline"]):
            self.assertEqual(pm.trial_status()["trial"]["remaining"], 0)
            self.assertEqual(self.live, "B01")
            result = pm.confirm_trial(trial["id"])
        self.assertFalse(result["ok"])
        self.assertEqual(result["trial"]["phase"], "rolled_back")
        self.assertEqual(self.live, "A01")
        self.assertEqual(self.pair(), self.old)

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

    def test_external_change_refuses_both_replacements(self):
        trial = self.publish()
        pm.RUNTIME.write_bytes(b"external: change")
        new = self.pair()
        result = pm.rollback_trial(trial["id"])
        self.assertFalse(result["ok"])
        self.assertEqual(result["trial"]["phase"], "conflict")
        self.assertEqual(self.pair(), new)
        self.assertTrue((pm._trial_dir(trial["id"]) / "runtime.yaml.bak").exists())
        self.assertEqual(self.live, "B01")

    def test_corrupt_second_backup_does_not_partially_restore_first(self):
        trial = self.publish()
        new = self.pair()
        (pm._trial_dir(trial["id"]) / "runtime.yaml.bak").write_bytes(b"wrong")
        self.assertFalse(pm.rollback_trial(trial["id"])["ok"])
        self.assertEqual(self.pair(), new)
        self.assertEqual(self.live, "B01")

    def test_retry_after_rollback_failure_preserves_both_backups(self):
        trial = self.publish()
        self.start.side_effect = ConnectionError()
        failed = pm.rollback_trial(trial["id"])
        self.assertEqual(failed["trial"]["phase"], "rollback_failed")
        self.assertFalse(pm.confirm_trial(trial["id"])["ok"])
        self.assertEqual(len(list(pm._trial_dir(trial["id"]).glob("*.bak"))), 2)
        self.start.side_effect = self.start_core
        self.assertTrue(pm.rollback_trial(trial["id"], automatic=True)["ok"])
        self.assertEqual(self.pair(), self.old)
        self.assertEqual(self.live, "A01")

    def test_wrong_running_members_keep_timer_armed(self):
        trial = self.publish()
        self.live = "C01"
        self.assertFalse(pm.confirm_trial(trial["id"])["ok"])
        self.assertEqual(pm.trial_status()["trial"]["phase"], "pending")
        self.assertTrue(pm.resume_trial_guard()["ok"])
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
        initial = rt._recorded_pid()
        # Shorten the isolated test clock only; the actual watcher and core
        # run outside this short-lived publisher and use real wall time.
        program = '''import pool_manager as pm, sys, time
pm.DELAY_URL = sys.argv[1]
with pm._operation():
    result = pm.apply_script(pm.VERGE / 'B01.js', trial_seconds=30)
    assert result['ok'], result.get('errors')
    record = pm._trial_record()
    record['deadline'] = time.time() + 3
    pm._write_trial(record)
'''
        subprocess.run([sys.executable, "-c", program, pm.DELAY_URL], cwd=Path(pm.__file__).parent,
                       check=True, timeout=25)
        record = pm._trial_record()
        assert record is not None
        guard = psutil.Process(record["watcher_pid"])
        self.assertNotEqual(initial, rt._recorded_pid())
        check(b"B01")
        guard.wait(timeout=25)
        self.assertEqual(pm.trial_status()["trial"]["phase"], "rolled_back")
        check(b"A01")
        result = pm.apply_script(rt.DATA / "B01.js", trial_seconds=120)
        self.assertTrue(result["ok"], result.get("errors"))
        record = pm._trial_record()
        assert record is not None
        guard = psutil.Process(record["watcher_pid"])
        self.assertTrue(pm.confirm_trial(result["trial"]["id"])["ok"])
        guard.wait(timeout=5)
        check(b"B01")
        self.assertEqual(rt.listening_ports(), set(range(controller, controller + 11)))
