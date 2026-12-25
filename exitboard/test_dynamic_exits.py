"""Isolated contract tests for dynamic draft exits.

The fixture only patches the pool paths and the bottom of the core/network
boundary.  It never touches the user's ExitBoard directory or starts mihomo.
"""
import contextlib
import json
from pathlib import Path
import subprocess
import tempfile
import unittest
from unittest import mock

import yaml

import pool_manager as pm
from clash.pool_format import parse_exits, parse_pool
from test_pool_audit import sandbox_pool


def dynamic_script(count=10, first_port=18081, members=None):
    members = list(members or ["A01"])
    pool = [{"name": label, "type": "http", "server": "fixture.invalid",
             "port": 8080, "password": "fixture-only"} for label in members]
    rows = [
        "['exit-%02d', 'account-%02d', %d, %s]%s" %
        (index, index, first_port + index - 1, repr(members), "," if index < count else " ")
        for index in range(1, count + 1)
    ]
    return ("var POOL = [\n" + "\n".join(json.dumps(node) + "," for node in pool) +
            "\n];\nvar EXITS = [\n" + "\n".join(rows) +
            "\n];\n" +
            "// type: 'url-test'\nvar HEALTH_INTERVAL = 60;\n"+
            "lazy: false; tolerance: 150;\n"+
            "var HEALTH_URL = 'http://www.gstatic.com/generate_204';\n")


class DynamicExitFixture(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory(prefix="exitboard-dynamic-")
        self.root = Path(self.temp.name)
        self.stack = contextlib.ExitStack()
        self.addCleanup(self.stack.close)
        self.addCleanup(self.temp.cleanup)
        sandbox_pool(self.stack, self.root)
        # New-instance discrimination is part of the public contract.  Keep
        # the path itself disposable while retaining its stable basename.
        self.new_home = self.root / "ExitBoard-New"
        self.new_home.mkdir()
        self.stack.enter_context(mock.patch.object(pm, "VERGE", self.new_home))
        (self.new_home / "settings.json").write_text(
            json.dumps({"first_port": 18081}), encoding="utf-8")
        self.inventory_data = self.inventory({"A01": self.node("A01")})
        self.builder = mock.Mock()
        self.stack.enter_context(mock.patch.object(
            pm, "_inventory", return_value=(self.builder, self.inventory_data)))
        self.write_live(10)
        self.write_runtime(10)

    @staticmethod
    def node(label, *, measured=True):
        return {"airport": "fixture", "key": label, "name": label,
                "server": "fixture.invalid", "ok": 3 if measured else 0,
                "median": 100 if measured else 0,
                "max": 120 if measured else 0,
                "egress": "192.0.2.1" if measured else "", "quality": {}}

    def inventory(self, nodes):
        registry_nodes = {key: dict(value) for key, value in nodes.items()}
        airports = {"fixture": {
            str(key): {"name": value["name"], "server": "fixture.invalid",
                       "port": 8080, "password": "fixture-only"}
            for key, value in registry_nodes.items()}}
        source = [{"key": "fixture", "name": "Fixture"}]
        return {"registry": {"nodes": registry_nodes,
                              "airports": {"fixture": "Fixture"},
                              "sources": source},
                "airports": airports, "sources": source,
                "source_errors": [], "new_sources": [], "gone_sources": [],
                "new": [], "gone": []}

    def write_live(self, count):
        pm.SCRIPT.write_text(dynamic_script(count), encoding="utf-8")

    def write_runtime(self, count):
        rows = parse_exits(pm.SCRIPT.read_text(encoding="utf-8"))
        cfg = {"external-controller": "127.0.0.1:19990", "secret": "fixture-only",
               "proxies": parse_pool(pm.SCRIPT.read_text(encoding="utf-8")),
               "proxy-groups": [{"name": row[0], "type": "url-test",
                                 "proxies": row[3]} for row in rows],
               "listeners": [{"name": row[1], "type": "http", "port": row[2],
                              "listen": "127.0.0.1", "proxy": row[0]} for row in rows]}
        pm.RUNTIME.write_text(yaml.safe_dump(cfg), encoding="utf-8")

    def fake_emit(self, _nodes, _airports, _rows, path, **_kwargs):
        text = dynamic_script(11)
        Path(path).write_text(text, encoding="utf-8")
        return text

    def controller_rows(self, count=11):
        return {"proxies": {
            "exit-%02d" % index: {"type": "URLTest", "all": ["A01"], "now": "A01"}
            for index in range(1, count + 1)}}

    def add_to_eleven(self):
        initial = pm.state()
        self.assertTrue(initial["ok"], initial)
        self.assertEqual(initial["exit_count"], 10)
        result = pm.exit_add(expected_revision=initial["revision"])
        self.assertTrue(result["ok"], result)
        self.assertEqual(result["exit_count"], 11)
        self.assertEqual(result["draft"][-1], [])
        self.assertEqual(len(result["live"]), 10)
        return result

    def test_exit_add_appends_empty_group_and_preserves_live_ten(self):
        result = self.add_to_eleven()
        self.assertEqual(len(result["groups"]), 11)
        self.assertEqual(result["groups"][-1]["port"], 18091)
        self.assertEqual(parse_exits(pm.SCRIPT.read_text(encoding="utf-8"))[-1][2], 18090)

    def test_add_requires_revision_and_maximum_is_twenty(self):
        current = self.add_to_eleven()
        stale = pm.exit_add(expected_revision="stale-revision")
        self.assertFalse(stale["ok"], stale)
        for _ in range(9):
            current = pm.exit_add(expected_revision=current["revision"])
            self.assertTrue(current["ok"], current)
        self.assertEqual(current["exit_count"], 20)
        refused = pm.exit_add(expected_revision=current["revision"])
        self.assertFalse(refused["ok"], refused)
        self.assertRegex(" ".join(refused["errors"]), "上限|最多支持")
        self.assertEqual(len(json.loads(pm.DRAFT.read_text(encoding="utf-8"))["exits"]), 20)

    def test_save_draft_cannot_cross_ten_without_exit_add(self):
        state = pm.state()
        proposed = [[] for _ in range(11)]
        result = pm.save_draft(proposed, expected_revision=state["revision"])
        self.assertFalse(result["ok"], result)
        self.assertFalse(pm.DRAFT.exists())

    def test_unpublished_group_is_editable_and_reset_restores_published_count(self):
        state = self.add_to_eleven()
        edited = pm.edit_draft(state["draft"], ["A01"], 10,
                               expected_revision=state["revision"])
        self.assertTrue(edited["ok"], edited)
        self.assertEqual(edited["draft"][10], ["A01"])
        discarded = pm.reset_draft(expected_revision=edited["revision"])
        self.assertTrue(discarded["ok"], discarded)
        state_after = pm.state()
        self.assertEqual(state_after["exit_count"], 10)
        self.assertEqual(len(state_after["live"]), 10)
        self.assertEqual(len(state_after["draft"]), 10)

    def test_candidate_shape_and_generate_eleven_ports(self):
        state = self.add_to_eleven()
        edited = pm.edit_draft(state["draft"], ["A01"], 10,
                               expected_revision=state["revision"])
        self.assertTrue(edited["ok"], edited)
        self.builder.emit.side_effect = self.fake_emit
        result = pm.emit_candidate(expected_revision=edited["revision"])
        self.assertTrue(result["ok"], result)
        self.assertEqual(result["validation"]["ok"], True)
        self.assertEqual(list(pm.POOL_DIR.glob("Script.*.js")), [])
        rows = parse_exits(dynamic_script(11))
        self.assertEqual([row[2] for row in rows], list(range(18081, 18092)))
    def test_candidate_apply_and_readback_include_group_eleven(self):
        state = self.add_to_eleven()
        edited = pm.edit_draft(state["draft"], ["A01"], 10,
                               expected_revision=state["revision"])
        self.assertTrue(edited["ok"], edited)
        self.builder.emit.side_effect = self.fake_emit
        self.stack.enter_context(mock.patch.object(
            pm.subprocess, "run",
            return_value=subprocess.CompletedProcess([], 0, "", "")))
        self.stack.enter_context(mock.patch.object(pm, "_reload"))
        self.stack.enter_context(mock.patch.object(
            pm, "_pipe_request", return_value=(200, self.controller_rows())))
        result = pm.apply_candidate(True, expected_revision=edited["revision"])
        self.assertTrue(result["ok"], result)
        self.assertEqual(len(result["groups"]), 11)
        self.assertEqual(result["groups"][-1]["name"], "exit-11")
        self.assertEqual(len(parse_exits(pm.SCRIPT.read_text(encoding="utf-8"))), 11)
        self.assertEqual(parse_exits(pm.SCRIPT.read_text(encoding="utf-8"))[-1][2], 18091)


class DynamicExitShape(unittest.TestCase):
    def test_parse_exits_accepts_eleven_and_rejects_duplicate_rows(self):
        text = dynamic_script(11)
        rows = parse_exits(text)
        self.assertEqual([row[0] for row in rows],
                         ["exit-%02d" % index for index in range(1, 12)])
        with self.assertRaises(ValueError):
            parse_exits(text.replace("exit-11", "exit-01"))


if __name__ == "__main__":
    unittest.main()
