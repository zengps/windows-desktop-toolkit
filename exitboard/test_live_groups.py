"""Offline desktop selection tests, with temporary configs and simulated cores."""
import contextlib
import json
from pathlib import Path
import tempfile
import unittest
from unittest import mock

import psutil
import yaml

import board
import pool_manager as pm
from test_pool_audit import sandbox_pool, script


class DesktopLiveGroups(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory(prefix="desktop-live-groups-")
        self.addCleanup(temp.cleanup)
        self.stack = contextlib.ExitStack()
        self.addCleanup(self.stack.close)
        home = Path(temp.name) / "ExitBoard-New"
        home.mkdir()
        sandbox_pool(self.stack, home)
        (home / "settings.json").write_text(json.dumps({"first_port": 38081}), encoding="utf-8")

        self.legacy_pipe = r"\\.\pipe\verge-fixture"
        self.old_cfg, self.old_proc, self.old_reply = self.fixture_core(
            pm.LEGACY_SCRIPT, pm.LEGACY_RUNTIME, pm.LEGACY_CORE, 1001, 18081, ["A01", "A02"],
            **{"external-controller-pipe": self.legacy_pipe})
        self.new_cfg, self.new_proc, self.new_reply = self.fixture_core(
            pm.SCRIPT, pm.RUNTIME, pm.CORE, 1002, 38081, ["A01", "A02", "A03"],
            **{"external-controller": "127.0.0.1:19091"})
        self.stack.enter_context(mock.patch.object(psutil, "process_iter", return_value=[self.old_proc]))
        self.stack.enter_context(mock.patch.object(psutil, "Process", return_value=self.new_proc))
        rt = pm.independent_runtime
        self.stack.enter_context(mock.patch.object(rt, "_recorded_pid", return_value=self.new_proc.pid))
        self.stack.enter_context(mock.patch.object(rt, "_owned_process", side_effect=lambda pid: pid == self.new_proc.pid))
        self.pipe_server = self.stack.enter_context(mock.patch.object(
            pm, "_pipe_server_pid", return_value=self.old_proc.pid))
        self.old_get = self.stack.enter_context(mock.patch.object(
            pm.legacy_control, "request_json", return_value=(200, self.old_reply)))
        self.new_get = self.stack.enter_context(mock.patch.object(
            rt, "_controller_request", return_value=(200, self.new_reply)))
        self.probe = self.stack.enter_context(mock.patch.object(pm, "test_nodes", side_effect=AssertionError("unexpected probe")))
        self.start = self.stack.enter_context(mock.patch.object(rt, "ensure_started", side_effect=AssertionError("unexpected start")))
        nodes = {label: {"name": label, "airport": "fixture", "key": label, "ok": 3,
                         "median": 100, "egress": "192.0.2.%d" % n}
                 for n, label in enumerate(("A01", "A02", "A03", "A04"), 1)}
        inventory = {"registry": {"nodes": nodes, "airports": {"fixture": "Fixture"}},
                     "airports": {"fixture": dict.fromkeys(nodes, {"type": "http", "server": "fixture.invalid", "port": 8080})}}
        self.stack.enter_context(mock.patch.object(pm, "_inventory", return_value=(None, inventory)))
        self.stack.enter_context(mock.patch.object(board, "NEW_INSTANCE", True))

    @staticmethod
    def connection(port):
        return mock.Mock(status=psutil.CONN_LISTEN, laddr=mock.Mock(ip="127.0.0.1", port=port))

    def fixture_core(self, script_path, runtime_path, exe, pid, first_port, members, **control):
        text = script(members, first_port=first_port)
        script_path.parent.mkdir(parents=True, exist_ok=True)
        script_path.write_text(text, encoding="utf-8")
        rows = pm.parse_exits(text)
        cfg = {**control, "secret": "fixture-only", "listeners": [
            {"name": account, "port": port, "proxy": group}
            for group, account, port, _nodes in rows]}
        runtime_path.write_text(yaml.safe_dump(cfg), encoding="utf-8")
        sockets = [self.connection(port) for _group, _account, port, _nodes in rows]
        if "external-controller" in control:
            sockets.append(self.connection(int(control["external-controller"].rsplit(":", 1)[1])))
        process = mock.Mock(pid=pid, info={"exe": str(exe), "cmdline": [str(exe), "-f", str(runtime_path)]})
        process.net_connections.return_value = sockets
        reply = {"proxies": {group: {"type": "URLTest", "all": labels, "now": labels[-1], "alive": True}
                             for group, _account, _port, labels in rows}}
        return cfg, process, reply

    @contextlib.contextmanager
    def old_desktop(self):
        with mock.patch.object(pm.independent_runtime, "_home", None), mock.patch.object(board, "NEW_INSTANCE", False):
            yield

    def test_instances_use_their_own_published_port_and_nonfirst_selection(self):
        with self.old_desktop():
            old = board.run_command("state", {})
            self.assertEqual(board.run_command("live-groups", {})["groups"][0],
                             {"group": "exit-01", "port": 18081, "now": "A02"})
        self.assertTrue(old["ok"], old)
        self.assertEqual(old["groups"][0], {"group": "exit-01", "display": "出口1", "account": "account-01",
                                            "port": 18081, "now": "A02"})
        self.assertNotIn("legacy_exit_ips", old)
        self.new_get.assert_not_called()
        self.assertEqual([c.args[:3] for c in self.old_get.call_args_list], [("GET", "/proxies", None)] * 2)
        self.assertEqual(self.old_get.call_args.args[-1], pm.LEGACY_RUNTIME)
        self.old_get.reset_mock()

        new = board.run_command("state", {})
        self.assertTrue(new["ok"], new)
        self.assertNotIn("legacy_exit_ips", new)
        self.assertEqual(new["draft"], old["draft"])  # Observation is not a draft migration.
        self.assertEqual(new["groups"][0]["port"], 38081)
        self.assertEqual(new["groups"][0]["now"], "A03")
        self.old_get.assert_not_called()
        self.new_get.assert_called_once()
        self.assertEqual(self.new_get.call_args.args[0], "127.0.0.1:19091")
        self.assertEqual(self.new_get.call_args.args[2:5], ("GET", "/proxies", None))

    def test_poll_ignores_unlistened_ports_stale_bindings_and_invalid_choices(self):
        self.new_proc.net_connections.return_value = [c for c in self.new_proc.net_connections.return_value
                                                       if c.laddr.port != 38082]
        self.new_cfg["listeners"][2]["proxy"] = "different-group"
        pm.RUNTIME.write_text(yaml.safe_dump(self.new_cfg), encoding="utf-8")
        proxies = self.new_reply["proxies"]
        proxies["exit-04"]["all"] = ["A01", "A03"]  # now still present, but wrong published membership.
        proxies["exit-05"]["now"] = "A04"  # A known registry label, not an actual member.
        proxies["exit-06"]["alive"] = False
        del proxies["exit-07"]

        reply = board.run_command("live-groups", {})
        self.assertEqual(reply, {"ok": True, "trial": {"phase": "idle"}, "groups": [
            {"group": "exit-%02d" % n, "port": 38080 + n, "now": "A03" if n in (1, 8, 9, 10) else ""}
            for n in range(1, 11)]})
        self.new_get.assert_called_once()
        self.old_get.assert_not_called()

    def test_controller_failure_clears_choices_without_crossing_instances(self):
        for get, other in ((self.old_get, self.new_get), (self.new_get, self.old_get)):
            with (self.old_desktop() if get is self.old_get else contextlib.nullcontext()):
                with self.subTest(target="legacy" if get is self.old_get else "private"):
                    get.return_value = (503, self.old_reply if get is self.old_get else self.new_reply)
                    for error in (None, TimeoutError("fixture unavailable")):
                        get.side_effect = error
                        reply = board.run_command("live-groups", {})
                        self.assertTrue(reply["ok"])
                        self.assertEqual([row["now"] for row in reply["groups"]], [""] * 10)
                    other.assert_not_called()
            get.reset_mock()

    def test_unowned_control_endpoints_receive_no_request(self):
        # The pipe name may exist, but its server is not the Verge process.
        self.pipe_server.return_value = self.new_proc.pid
        with self.old_desktop():
            reply = board.run_command("live-groups", {})
            self.assertEqual([row["now"] for row in reply["groups"]], [""] * 10)
            # Configured HTTP takes precedence over the pipe, but this TCP port
            # belongs to the private core, not Verge.
            self.old_cfg["external-controller"] = "127.0.0.1:19091"
            pm.LEGACY_RUNTIME.write_text(yaml.safe_dump(self.old_cfg), encoding="utf-8")
            self.assertEqual([row["now"] for row in board.run_command("live-groups", {})["groups"]], [""] * 10)
        self.old_get.assert_not_called()
        self.pipe_server.assert_called_once_with(self.legacy_pipe)

        self.new_proc.net_connections.return_value.pop()  # exits still bound, controller no longer owned
        self.assertEqual([row["now"] for row in board.run_command("live-groups", {})["groups"]], [""] * 10)
        self.new_get.assert_not_called()

    def test_unpublished_and_unreadable_scripts_do_not_get_a_controller_choice(self):
        with self.old_desktop():
            pm.LEGACY_SCRIPT.unlink()
            self.assertEqual(board.run_command("live-groups", {}), {"ok": True, "groups": []})
        pm.SCRIPT.write_text("not an exits table", encoding="utf-8")
        self.assertEqual(board.run_command("live-groups", {})["groups"], [])
        self.old_get.assert_not_called()
        self.new_get.assert_not_called()

    def test_full_edit_add_and_refresh_keep_current_choice_without_legacy_comparison(self):
        initial = board.run_command("state", {})
        self.assertTrue(initial["ok"], initial)
        edited = board.run_command("edit", {"exits": initial["draft"], "labels": ["A04"], "target": 0,
                                             "expected_revision": initial["revision"]})
        self.assertTrue(edited["ok"], edited)
        self.assertIn("A04", edited["draft"][0])
        refreshed = board.run_command("refresh-pool", {})
        self.assertTrue(refreshed["ok"], refreshed)
        # Even a matching running group cannot make an unpublished draft slot live.
        self.new_reply["proxies"]["exit-11"] = {"type": "URLTest", "all": ["A04"], "now": "A04"}
        self.new_cfg["listeners"].append({"name": "account-11", "port": 38091, "proxy": "exit-11"})
        pm.RUNTIME.write_text(yaml.safe_dump(self.new_cfg), encoding="utf-8")
        self.new_proc.net_connections.return_value.append(self.connection(38091))
        added = board.run_command("exit-add", {"expected_revision": refreshed["revision"]})
        self.assertTrue(added["ok"], added)
        for result in (edited, refreshed, added):
            self.assertEqual(result["groups"][0]["now"], "A03")
            self.assertNotIn("legacy_exit_ips", result)
        self.assertEqual(added["groups"][-1], {"group": "exit-11", "port": 38091, "now": "",
                                               "display": "出口11", "account": "account-11"})
        self.assertNotIn("exit-11", [row["group"] for row in board.run_command("live-groups", {})["groups"]])
        self.probe.assert_not_called()
        self.start.assert_not_called()

    def test_poll_works_without_loading_or_locking_the_draft(self):
        pm.DRAFT.write_bytes(b"broken draft")
        with mock.patch.object(pm, "_operation", side_effect=AssertionError("unexpected draft lock")) as operation, \
                mock.patch.object(pm, "_snapshot", side_effect=AssertionError("unexpected full state")) as full:
            reply = board.run_command("live-groups", {})
        self.assertEqual(reply["groups"][0]["now"], "A03")
        self.assertEqual(pm.DRAFT.read_bytes(), b"broken draft")
        operation.assert_not_called()
        full.assert_not_called()
        self.probe.assert_not_called()
        self.start.assert_not_called()
