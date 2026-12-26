"""Logon edge cases: only temporary publications and simulated Windows owners."""
from contextlib import ExitStack
from pathlib import Path
import subprocess
import tempfile
import unittest
from unittest import mock

import yaml

import pool_manager as pm
import restore_exits as recovery
from test_dynamic_exits import dynamic_script
from test_pool_audit import sandbox_pool


class LogonRecovery(unittest.TestCase):
    def setUp(self):
        stack = ExitStack()
        self.addCleanup(stack.close)
        root = Path(stack.enter_context(tempfile.TemporaryDirectory())) / "ExitBoard-New"
        root.mkdir()
        sandbox_pool(stack, root)
        self.backend = stack.enter_context(mock.patch.object(pm, "ensure_backend", return_value={"ok": True}))
        self.launch = stack.enter_context(mock.patch.object(subprocess, "Popen"))
        self.sleep = stack.enter_context(mock.patch.object(recovery.time, "sleep"))
        stack.enter_context(mock.patch.object(recovery.time, "monotonic", side_effect=range(20)))
        self.events = []
        self.rows = {True: pm.parse_exits(dynamic_script()),
                     False: pm.parse_exits(dynamic_script(count=11, first_port=38081))}
        pm.SCRIPT.write_text(dynamic_script(count=11, first_port=38081), encoding="utf-8")
        pm.DRAFT.write_text("not the publication", encoding="utf-8")
        self.cfg = {"allow-lan": False, "proxies": pm.parse_pool(pm.SCRIPT.read_text(encoding="utf-8")),
                    "proxy-groups": [{"name": g, "type": "url-test", "proxies": m}
                                     for g, _, _, m in self.rows[False]],
                    "listeners": [{"name": a, "type": "http", "listen": "127.0.0.1", "port": p, "proxy": g}
                                  for g, a, p, _ in self.rows[False]]}
        pm.RUNTIME.write_text(yaml.safe_dump(self.cfg), encoding="utf-8")
        self.live = {True: {}, False: {}}
        stack.enter_context(mock.patch.object(pm, "_desktop_live_rows",
                            side_effect=lambda legacy: (self.rows[legacy], self.live[legacy])))

    def online(self, legacy):
        self.live[legacy] = {(g, p): members[0] for g, _, p, members in self.rows[legacy]}

    def run_recovery(self, *, logon=True, timeout=5):
        return recovery.restore(logon=logon, timeout=timeout,
                                report=lambda name, event: self.events.append((name, event)))

    def test_private_retries_without_opening_or_waiting_for_clash(self):
        self.backend.side_effect = [pm._PoolBusy("busy"), {"ok": True}]

        def advance(_):
            if self.sleep.call_count == 2:
                self.online(False)

        self.sleep.side_effect = advance
        self.assertTrue(self.run_recovery())
        self.assertEqual(self.backend.call_count, 2)
        self.launch.assert_not_called()
        self.assertEqual({name for name, _ in self.events}, {"new"})
        self.assertEqual(dict(self.events)["new"]["state"], "ready")
        self.assertEqual(pm.DRAFT.read_text(encoding="utf-8"), "not the publication")

    def test_already_live_does_not_launch_or_reload(self):
        self.online(False)
        self.online(True)
        self.assertTrue(self.run_recovery())
        self.backend.assert_not_called()
        self.launch.assert_not_called()
        self.sleep.assert_not_called()

    def test_check_is_read_only_and_counts_unready_extra_port(self):
        self.online(True)
        self.online(False)
        del self.live[False]["exit-11", 38091]
        self.assertFalse(self.run_recovery(logon=False))
        self.assertEqual(dict(self.events)["new"]["pending"], [38091])
        self.backend.assert_not_called()
        self.launch.assert_not_called()
        self.sleep.assert_not_called()

    def test_invalid_pair_is_not_started_or_rebuilt_and_verge_is_independent(self):
        self.cfg["listeners"][0]["proxy"] = "wrong-group"
        pm.RUNTIME.write_text(yaml.safe_dump(self.cfg), encoding="utf-8")
        original = pm.RUNTIME.read_bytes()
        self.assertFalse(self.run_recovery())
        self.assertEqual(dict(self.events)["new"]["state"], "invalid-publication")
        self.assertNotIn("legacy", dict(self.events))
        self.launch.assert_not_called()
        self.backend.assert_not_called()
        self.assertEqual(pm.RUNTIME.read_bytes(), original)
        self.assertNotIn("fixture-only", str(self.events))

    def test_verge_offline_does_not_block_logon_but_is_visible_to_check(self):
        self.online(False)
        self.assertTrue(self.run_recovery())
        self.sleep.assert_not_called()
        self.assertFalse(self.run_recovery(logon=False))
        self.assertEqual(dict(self.events)["legacy"]["state"], "waiting")
        self.launch.assert_not_called()
        self.backend.assert_not_called()

    def test_failed_trial_recovery_prevents_start_even_if_candidate_is_valid(self):
        with mock.patch.object(pm, "_trial_record", return_value={"phase": "pending"}), \
                mock.patch.object(pm, "resume_trial_guard", return_value={"ok": False}) as recover:
            self.assertFalse(self.run_recovery(timeout=0))
            self.assertEqual(self.events[0][1]["state"], "start-pending")
            self.assertFalse(self.run_recovery(logon=False))
            recover.assert_called_once()
        self.backend.assert_not_called()
        self.launch.assert_not_called()

    def test_missing_publication_is_not_initialized_from_a_draft(self):
        self.online(True)
        self.rows[False] = []
        self.assertFalse(self.run_recovery(timeout=0))
        self.backend.assert_not_called()
        self.launch.assert_not_called()


if __name__ == "__main__":
    unittest.main()
