"""Offline behavioral regressions for the shared exit observation protocol."""
import json
import os
from pathlib import Path
import ssl
import subprocess
import sys
import tempfile
import threading
import unittest
from unittest import mock

import board
import egress_status as es


PROXY = "http://127.0.0.1:18081"


def snapshot(mode="global", node="A", *, listeners=None, mixed_port=7897):
    core = ({"listeners": listeners if listeners is not None
             else [{"port": 18081, "proxy": "exit"}]},
            {"mode": mode, "mixed-port": mixed_port},
            {"GLOBAL": {"type": "Selector", "now": "exit"},
             "exit": {"type": "Fallback", "now": node},
             "A": {"type": "Shadowsocks"}, "B": {"type": "Shadowsocks"}},
            "config")
    return ([core], ({"A": ("机场甲", "节点甲"), "B": ("机场乙", "节点乙")},))

def dual_snapshot():
    first = snapshot()[0][0]
    second = ({"listeners": [{"port": 18082, "proxy": "exit"}]},
              {"mode": "global", "mixed-port": 7898},
              {"GLOBAL": {"type": "Selector", "now": "exit"},
               "exit": {"type": "Fallback", "now": "A"},
               "A": {"type": "Shadowsocks"}},
              "legacy-config")
    return ([first, second],
            ({"A": ("机场甲", "节点甲")}, {"A": ("机场乙", "节点乙")}))




class Observations(unittest.TestCase):
    def test_legacy_observer_can_read_route_evidence_but_not_change_it(self):
        with mock.patch.object(es.pm.legacy_control, "request_json", return_value=(200, {})) as request:
            for view in ("/configs", "/proxies", "/connections"):
                self.assertEqual(es.pm.legacy_request("GET", view), (200, {}))
            with self.assertRaises(ValueError):
                es.pm.legacy_request("DELETE", "/connections")
            with self.assertRaises(ValueError):
                es.pm.legacy_request("GET", "/configs", {"mode": "direct"})
            self.assertEqual(request.call_count, 3)

    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.addCleanup(self.temp.cleanup)
        self.cache = mock.patch.object(es, "CACHE", Path(self.temp.name) / "cache.json")
        self.cache.start()
        self.addCleanup(self.cache.stop)
        self.source = mock.patch.object(es, "_snapshot", return_value=snapshot())
        self.source_mock = self.source.start()
        self.addCleanup(self.source.stop)

    def test_same_port_owner_fails_closed(self):
        first = snapshot()[0][0]
        second = snapshot()[0][0]
        self.source_mock.return_value = (
            [first, second], ({"A": ("甲", "A")}, {"A": ("乙", "A")}))
        status = es.egress_statuses([PROXY])[PROXY]
        self.assertEqual(status["status"], "unknown")
        self.assertEqual(status["ip"], "")

    def test_names_follow_owned_core(self):
        self.source_mock.return_value = dual_snapshot()
        proxy = "http://127.0.0.1:18082"
        status = es.egress_statuses([proxy])[proxy]
        self.assertEqual(status["airport"], "机场乙")

    def test_instance_modes_scope_core_and_observation_cache(self):
        with tempfile.TemporaryDirectory() as home:
            new_env = dict(os.environ)
            new_env.pop("EXITBOARD_INSTANCE", None)
            new_env["EXITBOARD_HOME"] = home
            old_env = dict(os.environ)
            old_env.pop("EXITBOARD_HOME", None)
            old_env["EXITBOARD_INSTANCE"] = "legacy"
            bridge_env = dict(os.environ)
            bridge_env.pop("EXITBOARD_HOME", None)
            bridge_env.pop("EXITBOARD_INSTANCE", None)
            code = ("import json, egress_status as e; "
                    "import pool_manager as p; "
                    "print(json.dumps({'cache': str(e.CACHE), "
                    "'data': str(p.independent_runtime.DATA), "
                    "'draft': str(p.DRAFT), "
                    "'runtimes': [str(row[0]) for row in e._cores()]}))")

            def inspect(env):
                child = subprocess.run([sys.executable, "-c", code],
                                       cwd=str(Path(es.__file__).parent), env=env,
                                       capture_output=True, text=True, timeout=10)
                self.assertEqual(child.returncode, 0, child.stderr)
                return json.loads(child.stdout)

            new, old, bridge = (inspect(env) for env in (new_env, old_env, bridge_env))
            private_home = Path(home).resolve()
            shared_cache = str(Path(es.__file__).resolve().parent / "var" / "egress-status.json")
            self.assertEqual(Path(new["cache"]), private_home / "var" / "egress-status.json")
            self.assertEqual(Path(new["draft"]), private_home / "draft.json")
            self.assertEqual(new["runtimes"], [str(private_home / "runtime.yaml")])
            self.assertEqual(old["cache"], shared_cache)
            self.assertEqual(old["runtimes"], [str(es.pm.LEGACY_RUNTIME)])
            self.assertNotEqual(Path(new["draft"]), Path(old["draft"]))
            self.assertEqual(bridge["cache"], shared_cache)
            bridge_home = Path(bridge["data"])
            self.assertEqual(bridge["runtimes"],
                             [str(bridge_home / "runtime.yaml"), str(es.pm.LEGACY_RUNTIME)])

    def test_read_only_and_ttl(self):
        with mock.patch.object(es, "_measure", return_value="203.0.113.7") as measure, mock.patch.object(es, "_schedule") as schedule:
            self.assertEqual(es.egress_statuses([PROXY])[PROXY]["ip"], "")
            measure.assert_not_called()
            schedule.assert_not_called()
            status = es.probe_statuses([PROXY])[PROXY]
            self.assertEqual(status["ip"], "203.0.113.7")
            self.assertIn("机场甲", status["text"])
            es.egress_statuses([PROXY], probe=True)
            schedule.assert_not_called()
            with mock.patch.object(es.time, "time", return_value=status["measured_at"] + es.TTL + 1):
                expired = es.egress_statuses([PROXY])[PROXY]
                self.assertEqual(expired["ip"], "")
                self.assertEqual(expired["status"], "expired")

    def test_bridge_refresh_renews_expired_cache_without_a_window(self):
        with mock.patch.object(es, "_measure", side_effect=["203.0.113.7", "203.0.113.8"]) as measure:
            with mock.patch.object(es.time, "time", return_value=1000):
                first = es.refresh_statuses([PROXY])[PROXY]
            with mock.patch.object(es.time, "time", return_value=1000 + es.TTL - 1):
                shared = es.refresh_statuses(["127.0.0.1:18081"])["127.0.0.1:18081"]
                self.assertEqual(shared["measured_at"], first["measured_at"])
                self.assertEqual(measure.call_count, 1)
            with mock.patch.object(es.time, "time", return_value=1000 + es.TTL):
                fresh = es.refresh_statuses([PROXY])[PROXY]
            self.assertEqual(fresh["ip"], "203.0.113.8")
            self.assertEqual(fresh["status"], "ok")
            self.assertEqual(fresh["measured_at"], 1000 + es.TTL)
            self.assertEqual(measure.call_count, 2)

    def test_bridge_refresh_respects_busy_worker_and_failure_stop(self):
        with mock.patch.object(es, "_measure", side_effect=ConnectionRefusedError("secret")) as measure:
            with es._lock() as acquired:
                self.assertTrue(acquired)
                self.assertEqual(es.refresh_statuses([PROXY])[PROXY]["status"], "unmeasured")
                measure.assert_not_called()
            for at in (1000, 1000 + es.TTL, 1000 + es.TTL * 2):
                with mock.patch.object(es.time, "time", return_value=at):
                    status = es.refresh_statuses([PROXY])[PROXY]
            self.assertEqual(status["status"], "stopped")
            self.assertEqual(status["ip"], "")
            self.assertNotIn("secret", status["error"])
            self.assertEqual(measure.call_count, 2)

    def test_changed_route_hides_previous_ip(self):
        with mock.patch.object(es, "_measure", return_value="203.0.113.7"):
            es.probe_statuses([PROXY])
        self.source_mock.return_value = snapshot(node="B")
        status = es.egress_statuses([PROXY])[PROXY]
        self.assertEqual(status["ip"], "")
        self.assertEqual(status["node"], "节点乙")

    def test_change_during_probe_rejects_observation(self):
        def change(_proxy):
            self.source_mock.return_value = snapshot(node="B")
            return "203.0.113.7"
        with mock.patch.object(es, "_measure", side_effect=change):
            self.assertEqual(es.probe_statuses([PROXY])[PROXY]["ip"], "")

    def test_transient_cooldown_reopens_on_demand_and_resets(self):
        attempts = [TimeoutError("secret"), ConnectionResetError(), BrokenPipeError(),
                    es.http.client.RemoteDisconnected(), ConnectionAbortedError(), "203.0.113.7"]
        with (mock.patch.object(es, "_measure", side_effect=attempts) as measure,
              mock.patch.object(es, "_schedule") as schedule,
              mock.patch.object(es.time, "time", return_value=1000) as now):
            for count, delay in enumerate((1, 2, 3, 4, 4), 1):
                status = es.refresh_statuses([PROXY])[PROXY]
                self.assertEqual(status["status"], "error")
                self.assertEqual(status["ip"], "")
                self.assertNotIn("secret", str(status))
                self.assertNotIn("secret", es.CACHE.read_text(encoding="utf-8"))
                now.return_value += delay * es.TTL - 1
                self.assertEqual(es.egress_statuses([PROXY], probe=True)[PROXY]["status"], "error")
                es.refresh_statuses([PROXY])
                self.assertEqual(measure.call_count, count)
                now.return_value += 1
            schedule.assert_not_called()
            self.assertEqual(es.egress_statuses([PROXY], probe=True)[PROXY]["status"], "probing")
            schedule.assert_called_once_with([PROXY])
            self.assertEqual(es.refresh_statuses([PROXY])[PROXY]["ip"], "203.0.113.7")
            self.assertEqual(es._read_cache()[es._key(PROXY)]["failures"], 0)

    def test_two_failures_stop_and_manual_retry(self):
        denied, limited = mock.Mock(status=403), mock.Mock(status=429)
        ok = mock.Mock(status=200)
        ok.read.return_value = b"203.0.113.8\n"
        for first, second in ((denied, denied), (limited, limited),
                              (ssl.SSLCertVerificationError("secret"), TimeoutError()),
                              (TimeoutError(), ValueError("secret"))):
            with (self.subTest(first=first, second=second),
                  mock.patch.object(es.http.client, "HTTPConnection") as client,
                  mock.patch.object(es, "_schedule") as schedule,
                  mock.patch.object(es.time, "time", return_value=1000) as now):
                es.CACHE.unlink(missing_ok=True)
                conn = client.return_value
                conn.getresponse.side_effect = [first, second, ok]
                es.refresh_statuses([PROXY])
                now.return_value += es.TTL
                es.refresh_statuses([PROXY])
                now.return_value += 10 * es.TTL
                self.assertEqual(es.refresh_statuses([PROXY])[PROXY]["status"], "stopped")
                es.egress_statuses([PROXY], probe=True)
                schedule.assert_not_called()
                self.assertEqual(conn.request.call_count, 2)
                self.assertEqual(es.probe_statuses([PROXY])[PROXY]["ip"], "203.0.113.8")

    def test_legacy_failure_count_does_not_prove_transient_errors(self):
        record = {"fingerprint": es._routes([PROXY])[PROXY]["fingerprint"],
                  "attempted_at": 1, "failures": 2, "error": "探测失败：TimeoutError"}
        es.CACHE.write_text(json.dumps({es._key(PROXY): record}), encoding="utf-8")
        with mock.patch.object(es, "_measure") as measure:
            self.assertEqual(es.refresh_statuses([PROXY])[PROXY]["status"], "stopped")
            measure.assert_not_called()

    def test_serial_lock_and_duplicate_dedup(self):
        entered, release = threading.Event(), threading.Event()
        def measure(_proxy):
            entered.set()
            release.wait(3)
            return "203.0.113.7"
        with mock.patch.object(es, "_measure", side_effect=measure) as probe:
            worker = threading.Thread(target=es.probe_statuses, args=([PROXY, PROXY],))
            worker.start()
            try:
                self.assertTrue(entered.wait(2))
                es.probe_statuses([PROXY])
                self.assertEqual(probe.call_count, 1)
            finally:
                release.set()
                worker.join(3)
            self.assertFalse(worker.is_alive())

    def test_lock_is_cross_process(self):
        code = ("import pathlib,sys; import egress_status as e; "
                "e.CACHE=pathlib.Path(sys.argv[1]); "
                "ctx=e._lock(); print(next(ctx.gen)); ctx.gen.close()")
        with es._lock() as acquired:
            self.assertTrue(acquired)
            child = subprocess.run([sys.executable, "-c", code, str(es.CACHE)],
                                   cwd=str(Path(es.__file__).parent), capture_output=True,
                                   text=True, timeout=10)
        self.assertEqual(child.returncode, 0, child.stderr)
        self.assertEqual(child.stdout.strip(), "False")

    def test_rule_target_scope_direct_and_remote(self):
        self.source_mock.return_value = snapshot(mode="rule")
        proxy = "http://127.0.0.1:7897"
        with mock.patch.object(es, "_measure", return_value="203.0.113.9"):
            status = es.probe_statuses([proxy])[proxy]
        self.assertEqual(status["ip"], "203.0.113.9")
        self.assertIn("规则分流", status["node"])
        self.assertNotIn("不代表模型目标", status["text"])
        self.assertNotIn("http://", status["text"])
        self.assertNotIn("[U+", status["text"])
        routes = es.egress_statuses(["", "http://remote.invalid:7897"])
        self.assertEqual(routes[""]["node"], "系统直连")
        self.assertEqual(routes["http://remote.invalid:7897"]["status"], "unknown")
        self.source_mock.return_value = snapshot(mode="direct")
        self.assertEqual(es.egress_statuses([proxy])[proxy]["node"], "DIRECT")

    def test_worker_auto_deduplicates_shared_cache(self):
        with mock.patch.object(es, "_measure", return_value="203.0.113.7") as measure:
            es._probe_locked([PROXY, PROXY])
            es._probe_locked([PROXY])
            self.assertEqual(measure.call_count, 1)
        data = json.loads(es.CACHE.read_text())
        self.assertNotIn(PROXY, data)

    def test_rule_chain_is_socket_and_target_scoped(self):
        connections = {"connections": [
            {"metadata": {"inboundPort": 7897, "sourcePort": "54321", "host": "icanhazip.com"},
             "chains": ["A", "exit"]},
            {"metadata": {"inboundPort": 7897, "sourcePort": "54322", "host": "icanhazip.com"},
             "chains": ["DIRECT"]}]}
        request = mock.Mock(return_value=(200, connections))
        cores, names = snapshot()
        self.source_mock.return_value = ([(*cores[0], request)], names)
        with mock.patch.object(es.pm, "core_request", side_effect=AssertionError("wrong controller")):
            self.assertEqual(es._connection_chain(7897, 54321, "icanhazip.com"), ["A", "exit"])
            self.assertEqual(es._connection_chain(7897, 54321, "other.invalid"), [])
        self.source_mock.return_value = snapshot(mode="rule")
        proxy = "http://127.0.0.1:7897"
        with mock.patch.object(es, "_measure", return_value=("203.0.113.9", ["A", "exit"])):
            status = es.probe_statuses([proxy])[proxy]
        self.assertEqual(status["airport"], "机场甲")
        self.assertEqual(status["node"], "节点甲")
        self.assertNotIn("不代表模型目标", status["text"])
        self.assertNotIn("http://", status["text"])
        self.assertNotIn("[U+", status["text"])
        with mock.patch.object(es.time, "time", return_value=status["measured_at"] + es.TTL + 1):
            expired = es.egress_statuses([proxy])[proxy]
        self.assertEqual(expired["ip"], "")
        self.assertIn("规则分流", expired["node"])

    def test_probe_captures_socket_before_response_close(self):
        events = []
        connection = mock.MagicMock()
        connection.sock.getsockname.return_value = ("127.0.0.1", 54321)
        response = connection.getresponse.return_value
        response.status = 200
        response.read.return_value = b"203.0.113.7\n"
        response.close.side_effect = lambda: events.append("close")
        def capture(*args):
            events.append("capture")
            self.assertEqual(args, (18081, 54321, "icanhazip.com"))
            return ["A", "exit"]
        with mock.patch.object(es.http.client, "HTTPConnection", return_value=connection), \
                mock.patch.object(es, "_connection_chain", side_effect=capture):
            self.assertEqual(es._measure(PROXY), ("203.0.113.7", ["A", "exit"]))
        self.assertEqual(events, ["capture", "close"])
        self.assertEqual(connection.request.call_count, 1)
        self.assertEqual(connection.request.call_args.args[:2], ("GET", es.TARGET))

    def test_local_aliases_share_measurement(self):
        alias = "http://localhost:18081"
        with mock.patch.object(es, "_measure", return_value="203.0.113.7") as measure:
            es._probe_locked([PROXY, alias])
            self.assertEqual(measure.call_count, 1)
        self.assertEqual(es.egress_statuses([alias])[alias]["ip"], "203.0.113.7")

    def test_bare_bridge_authority_shares_http_status(self):
        bare = "127.0.0.1:18081"
        with mock.patch.object(es, "_measure", return_value="203.0.113.7") as measure:
            es._probe_locked([PROXY, bare, "localhost:18081", "[::1]:18081"])
        self.assertEqual(measure.call_count, 1)
        statuses = es.egress_statuses([PROXY, bare])
        self.assertEqual(statuses[PROXY], statuses[bare])
        self.assertEqual(statuses[bare]["airport"], "机场甲")
        self.assertEqual(statuses[bare]["ip"], "203.0.113.7")
        self.assertEqual(es._key(PROXY), es._key(bare))

    def test_four_bridge_health_proxies_share_cache_across_bridges(self):
        ports = (18081, 18082, 18083, 7897)
        bare = ["127.0.0.1:%d" % port for port in ports]
        urls = ["http://" + proxy for proxy in bare]
        current = snapshot(mode="rule", listeners=[{"port": port, "proxy": "exit"}
                                                   for port in ports[:-1]])
        self.source_mock.return_value = current
        with mock.patch.object(es, "_measure", return_value=("203.0.113.7", ["A", "exit"])) as measure:
            # Codex /health reports bare addresses; the other bridge may use URLs.
            es._probe_locked(bare)
            measure.assert_has_calls([mock.call(proxy) for proxy in urls])
            self.assertEqual(measure.call_count, len(ports))
            es._probe_locked(urls)
            self.assertEqual(measure.call_count, len(ports))
        codex = es.egress_statuses(bare)
        other_bridge = es.egress_statuses(urls)
        for authority, url in zip(bare, urls):
            with self.subTest(proxy=authority):
                self.assertEqual(es._key(authority), es._key(url))
                self.assertEqual(codex[authority], other_bridge[url])
                self.assertEqual(codex[authority]["status"], "ok")
                self.assertEqual(codex[authority]["airport"], "机场甲")
                self.assertEqual(codex[authority]["node"], "节点甲")
                self.assertEqual(codex[authority]["ip"], "203.0.113.7")
        cache = json.loads(es.CACHE.read_text())
        self.assertEqual(set(cache), {es._key(proxy) for proxy in urls})
        self.assertEqual(len(cache), len(ports))

    def test_bare_authority_does_not_accept_invalid_urls(self):
        invalid = ["127.0.0.1", "127.0.0.1:0", "127.0.0.1:65536",
                   "127.0.0.1:bad", "127.0.0.1:18081/path",
                   "127.0.0.1:18081?x=1", "127.0.0.1:18081#fragment",
                   "user:pass@127.0.0.1:18081", " 127.0.0.1:18081",
                   "http:/127.0.0.1:18081", "bad..host:18081"]
        for proxy, status in es.egress_statuses(invalid).items():
            with self.subTest(proxy=proxy):
                self.assertEqual(es._canonical(proxy), proxy)
                self.assertEqual(status["status"], "unknown")
                self.assertEqual(status["ip"], "")


class BoardOverview(unittest.TestCase):
    def test_new_manager_snapshot_is_instance_scoped_and_read_only(self):
        ports = list(range(38081, 38091))
        script = "var EXITS = [\n" + "\n".join(
            "['exit-%02d', 'slot-%02d', %d, []]," % (i, i, port)
            for i, port in enumerate(ports, 1)) + "\n];\n"
        consumers = [{"port": p, "id": "fixture"} for p in (18081, 38081)]
        providers = [{"port": p, "id": str(p), "name": "供应商", "enabled": True}
                     for p in (18081, 38081)]
        with tempfile.TemporaryDirectory() as tmp:
            path = Path(tmp) / "pool.js"
            path.write_text(script, encoding="utf-8")
            with (mock.patch.object(board, "NEW_INSTANCE", True),
                  mock.patch.object(board, "SCRIPT_JS", path),
                  mock.patch.object(board, "POOL_REGISTRY", path.with_suffix(".json")),
                  mock.patch.object(board, "read_loaded_listeners", return_value={}),
                  mock.patch.object(board, "read_core", return_value=({}, "")),
                  mock.patch.object(board, "read_magpie", return_value=(providers, "")),
                  mock.patch.object(board, "read_axonhub", return_value=([], "")),
                  mock.patch.object(board, "read_fpbrowser", return_value=(consumers, [], "")),
                  mock.patch.object(board, "port_open", return_value=False),
                  mock.patch.object(es, "_snapshot", return_value=snapshot(listeners=[
                      {"port": p, "proxy": "exit"} for p in ports])),
                  mock.patch.object(es, "CACHE", Path(tmp) / "observations.json"),
                  mock.patch.object(es, "_schedule", side_effect=AssertionError("unexpected probe"))):
                cache = board.Cache()
                snap = cache.get()
                self.assertEqual([r["port"] for r in snap["rows"]], ports)
                self.assertEqual(snap["rows"][0]["fpb"], [consumers[1]])
                self.assertNotIn("sub2", snap["rows"][0])
                self.assertEqual(snap["rows"][0]["magpie"], [providers[1]])
                self.assertEqual(snap["magpie_all"], [providers[1]])
                self.assertFalse(snap["probed"])
                self.assertEqual(snap["rows"][0]["egress"]["status"], "unmeasured")
                with mock.patch.object(es, "_measure", return_value="203.0.113.7"):
                    cache.probe(ports[:1])
                refreshed = cache.get()
                self.assertTrue(refreshed["probed"])
                self.assertEqual(refreshed["rows"][0]["exit_ip"], "203.0.113.7")

    def test_read_magpie_allowlists_fields_and_collect_isolates_instances(self):
        endpoint = "https://private.invalid/v1/path?token=hidden"
        local = "http://127.0.0.1:18084"
        providers = [
            {"id": "s2-31", "name": "林夕", "anthropic": endpoint, "proxy": local,
             "api_key": "fixture-key", "headers": {"Authorization": "fixture-header"}},
            {"id": "s2-32", "name": "停用号", "chat": endpoint, "proxy": local, "off": True},
            {"id": "s2-33", "name": "直连号", "responses": endpoint, "proxy": "direct"},
            {"id": "s2-34", "name": "主入口号", "proxy": "http://user:pass@127.0.0.1:7897/path?token=hidden"},
        ]
        axon = [{"id": 1, "name": "共用主入口", "status": "enabled", "port": 7897},
                {"id": 2, "name": "另一个号", "status": "enabled", "port": 18084}]
        with tempfile.TemporaryDirectory() as tmp:
            path = Path(tmp) / "providers.json"
            path.write_text(json.dumps({"providers": providers}, ensure_ascii=False), encoding="utf-8-sig")
            with (mock.patch.object(board, "MAGPIE_PROVIDERS", path),
                  mock.patch.object(board, "read_exits", return_value=([], "")),
                  mock.patch.object(board, "read_pool", return_value=({"nodes": {}, "stale": []}, "")),
                  mock.patch.object(board, "read_loaded_listeners", return_value={18084: {}}),
                  mock.patch.object(board, "read_core", return_value=({}, "")),
                  mock.patch.object(board, "read_axonhub", return_value=(axon, "")),
                  mock.patch.object(board, "read_fpbrowser", return_value=([], [], "")),
                  mock.patch.object(board, "port_open", return_value=False),
                  mock.patch.object(es, "_snapshot", return_value=snapshot()),
                  mock.patch.object(es, "CACHE", Path(tmp) / "observations.json"),
                  mock.patch.object(es, "_schedule", side_effect=AssertionError("unexpected probe"))):
                with mock.patch.object(board, "NEW_INSTANCE", False):
                    snap = board.run_command("overview", {"auto_probe": False})["overview"]
                with mock.patch.object(board, "NEW_INSTANCE", True):
                    new_snap = board.collect()

        text = board.render_text(snap)
        serialized = json.dumps([snap, new_snap], ensure_ascii=False) + text
        for forbidden in ("fixture-key", "fixture-header", "Authorization", "user:pass", "hidden",
                          "private.invalid", "http://127.0.0.1", "Sub2API", "sub2_all"):
            self.assertNotIn(forbidden, serialized)
        self.assertIn("Magpie 直连（不占用出口端口）：直连号", text)
        self.assertIn("林夕、停用号(停)", text)
        self.assertEqual([r["port"] for r in snap["rows"]], [7897, 18084])
        self.assertEqual([r["id"] for r in snap["rows"][0]["magpie"]], ["s2-34"])
        self.assertEqual(snap["rows"][1]["magpie"], [
            {"id": "s2-31", "name": "林夕", "enabled": True, "port": 18084},
            {"id": "s2-32", "name": "停用号", "enabled": False, "port": 18084},
        ])
        self.assertEqual(len(snap["findings"]), 1)
        conflict = snap["findings"][0]["text"]
        for label in ("18084", "林夕", "另一个号"):
            self.assertIn(label, conflict)
        self.assertNotIn("停用号", conflict)
        self.assertEqual([r["port"] for r in new_snap["rows"]], [18084])
        self.assertEqual(new_snap["magpie_all"], snap["rows"][1]["magpie"])
        self.assertEqual(new_snap["axon_all"], [axon[1]])

    def test_magpie_bad_or_remote_assignments_cannot_claim_a_local_port(self):
        with tempfile.TemporaryDirectory() as tmp:
            path = Path(tmp) / "providers.json"
            with mock.patch.object(board, "MAGPIE_PROVIDERS", path):
                for content in (None, b'\xff', b'{"providers": "private"}', b'[{"private":'):
                    if content is not None:
                        path.write_bytes(content)
                    rows, err = board.read_magpie()
                    self.assertEqual(rows, [])
                    self.assertIn("Magpie", err)
                    self.assertNotIn("private", err)
                path.write_text(json.dumps({"providers": [
                    {"id": "remote", "proxy": "http://private.invalid:18084"},
                    {"id": "invalid", "proxy": "http://127.0.0.1:99999"},
                    {"id": "bad", "proxy": {"key": "private"}},
                    {"id": "ok", "name": {"key": "private"}, "proxy": PROXY},
                    {"id": "label", "name": "Authorization: Bearer private", "proxy": PROXY},
                    {"id": "sk-private", "proxy": PROXY},
                ]}), encoding="utf-8")
                rows, err = board.read_magpie()
                self.assertEqual(rows, [
                    {"id": "ok", "name": "ok", "enabled": True, "port": 18081},
                    {"id": "label", "name": "label", "enabled": True, "port": 18081},
                ])
                self.assertIn("Magpie", err)
                self.assertNotIn("private", err)


if __name__ == "__main__":
    unittest.main()
