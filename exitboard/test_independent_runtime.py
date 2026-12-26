"""Private-runtime regressions. No subscription, controller or listener outside loopback."""
import base64
from contextlib import ExitStack, contextmanager, redirect_stderr, redirect_stdout
import http.client
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import importlib.util
import io
import json
import os
from pathlib import Path
import shutil
import socket
import tempfile
import threading
import unittest
import urllib.error
from email.message import Message
from unittest import mock

import yaml

if __package__:
    from . import pool_manager as pm, restore_exits
else:
    import pool_manager as pm
    import restore_exits


LOOPBACK = "127.0.0.1"
URL_TOKEN = "fixture-private-subscription-token"
NODE_PASSWORD = "fixture-private-node-password"


class FixtureServer(ThreadingHTTPServer):
    routes: dict[str, tuple[int, bytes]]
    requests: list[str]
    tunnel_target: str | None
    url: str


class FixtureHTTP(BaseHTTPRequestHandler):
    """Serve only canned responses. Even a CONNECT never opens another socket."""
    timeout = 5

    def log_message(self, *_):
        pass  # A subscription request's query string is private.

    def do_CONNECT(self):
        if self.path != self.server.tunnel_target:
            self.send_error(403)
            return
        self.send_response_only(200, "Connection Established")
        self.end_headers()
        # The smoke target is plain HTTP. Serve the tunneled HTTP request here.
        self.close_connection = False

    def do_GET(self):
        self.server.requests.append(self.path)
        status, body = self.server.routes.get(self.path, (404, b"not a fixture route"))
        self.send_response(status)
        self.send_header("Content-Length", str(len(body)))
        self.send_header("Connection", "close")
        quota = getattr(self.server, "quota_header", None)
        if quota:
            self.send_header("Subscription-Userinfo", quota)
        self.end_headers()
        if self.command != "HEAD":
            self.wfile.write(body)

    do_HEAD = do_GET


@contextmanager
def loopback_server():
    with FixtureServer((LOOPBACK, 0), FixtureHTTP) as server:
        server.routes = {}
        server.requests = []
        server.tunnel_target = None
        server.url = "http://%s:%d" % server.server_address
        worker = threading.Thread(target=server.serve_forever, kwargs={"poll_interval": .05}, daemon=True)
        worker.start()
        try:
            yield server
        finally:
            server.shutdown()
            worker.join()


def yaml_bytes(doc):
    return yaml.safe_dump(doc, allow_unicode=True, sort_keys=False).encode("utf-8")


class PrivateHome(unittest.TestCase):
    def setUp(self):
        self.stack = ExitStack()
        self.addCleanup(self.stack.close)
        root = Path(self.stack.enter_context(tempfile.TemporaryDirectory(prefix="exitboard-private-")))
        home = root / "private"
        self.verge = root / "verge-fixture"
        self.stack.enter_context(mock.patch.dict(os.environ, {"EXITBOARD_HOME": str(home)}))
        # Paths are resolved once per command, at import. Load a fresh module
        # under the fixture home, without reloading another test's module.
        spec = importlib.util.spec_from_file_location("fixture_independent_runtime", pm.independent_runtime.__file__)
        self.rt = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(self.rt)
        self.assertEqual(self.rt.DATA, home.resolve())
        self.assertEqual(self.rt.CORE.parent, home.resolve())
        self.rt.VERGE_CORE = self.verge / "absent-core.exe"
        self.stack.enter_context(mock.patch.multiple(
            pm, independent_runtime=self.rt, ROOT=root, VERGE=self.rt.DATA,
            LEGACY_VERGE=self.verge, LEGACY_RUNTIME=self.verge / "clash-verge.yaml",
            PROFILES=self.rt.PROFILES, RUNTIME=self.rt.RUNTIME, SCRIPT=self.rt.POOL_SCRIPT,
            CORE=self.rt.CORE, DRAFT=home / "draft.json", POOL_DIR=home / "work"))


class ControllerResponses(PrivateHome):
    def test_http_failure_preserves_only_status_without_echoing_body_or_secret(self):
        secret = "fixture-private-controller-secret"
        body = "fixture-private-controller-body"
        error = urllib.error.HTTPError("http://127.0.0.1:19990/configs", 503,
                                       "fixture failure", Message(), io.BytesIO(body.encode()))
        opener = mock.Mock()
        opener.open.side_effect = error
        with mock.patch.object(self.rt, "_direct", return_value=opener):
            with self.assertRaises(self.rt._ControllerHTTPError) as caught:
                self.rt._controller_request("127.0.0.1:19990", secret, "PUT",
                                            "/configs?force=true", {"path": "fixture"}, 1)
        self.assertEqual(caught.exception.status, 503)
        self.assertNotIn(secret, str(caught.exception))
        self.assertNotIn(body, str(caught.exception))


class PreviousBoot(PrivateHome):
    @unittest.skipUnless(os.name == "nt", "Windows logon")
    def test_previous_boot_pid_cannot_block_or_be_stopped(self):
        self.rt.ensure_layout()
        record = self.rt.DATA / "mihomo.pid"
        record.write_bytes(b"1234\n")
        os.utime(record, (1, 1))
        with mock.patch.object(self.rt, "_owned_process", side_effect=PermissionError):
            self.assertEqual(self.rt.listening_ports(), set())
            self.assertFalse(self.rt.stop()["stopped"])


class IndependentSources(PrivateHome):
    def setUp(self):
        super().setUp()
        self.server = self.stack.enter_context(loopback_server())
        self.path = "/subscription?token=" + URL_TOKEN
        self.url = self.server.url + self.path
        self.console = io.StringIO()
        self.stack.enter_context(redirect_stdout(self.console))
        self.stack.enter_context(redirect_stderr(self.console))

    def node(self, name):
        return {"name": name, "type": "http", "server": LOOPBACK,
                "port": self.server.server_port, "username": name, "password": NODE_PASSWORD}

    def payload(self, *names):
        return yaml_bytes({"proxies": [self.node(name) for name in names]})

    def cached(self):
        # Ask the real consumer, not the private metadata writer, which cache
        # is active and which nodes (including overrides) it actually sees.
        _, inventory = pm._inventory()
        self.assertEqual(inventory["source_errors"], [])
        source, = inventory["sources"]
        nodes = inventory["airports"][source["key"]].values()
        return (self.rt.PROFILES / source["file"]).read_bytes(), [node["name"] for node in nodes]

    def assert_public(self, *values):
        public = json.dumps(values, ensure_ascii=False) + self.console.getvalue()
        for private in (URL_TOKEN, NODE_PASSWORD, self.url):
            self.assertNotIn(private, public)

    def test_import_is_offline_and_keeps_working_without_verge(self):
        profiles = self.verge / "profiles"
        profiles.mkdir(parents=True)
        original = self.payload("cached", "removed")
        (profiles / "remote.yaml").write_bytes(original)
        (profiles / "owner-edits.yml").write_bytes(yaml_bytes({
            "prepend": [self.node("first")], "append": [self.node("last")], "delete": ["removed"]}))
        # Real overrides are referenced by UID, not necessarily by file stem.
        (self.verge / "profiles.yaml").write_bytes(yaml_bytes({"items": [
            {"uid": "remote", "type": "remote", "url": self.url, "name": self.url,
             "file": "remote.yaml", "option": {"proxies": "edits"}},
            {"uid": "edits", "type": "proxies", "file": "owner-edits.yml"}]}))
        fresh = self.payload("refreshed", "removed")
        self.server.routes[self.path] = (200, fresh)
        summary = self.rt.bootstrap_from_verge(self.verge)
        self.assertTrue(summary["ok"], summary)
        self.assertEqual(summary["errors"], [])
        self.assertEqual((summary["imported"], summary["overrides"]), (1, 1))
        self.assertEqual(self.server.requests, [], "Import must not fetch the subscription")

        shutil.rmtree(self.verge)
        unavailable = mock.MagicMock(spec=os.PathLike)
        unavailable.__fspath__.side_effect = AssertionError("Verge was consulted after import")
        self.assertTrue(self.rt.bootstrap_from_verge(unavailable)["skipped"])
        self.assertEqual(self.cached(), (original, ["first", "cached", "last"]))
        row, = self.rt.list_sources()
        updated = self.rt.refresh_subscription(row["id"])
        self.assertEqual(updated["id"], row["id"])
        self.assertEqual(self.server.requests, [self.path])
        self.assertEqual(self.cached(), (fresh, ["first", "refreshed", "last"]))
        self.assertEqual(row["host"], LOOPBACK)
        self.assertIsNone(row["total_bytes"])
        self.assert_public(summary, row, updated, self.rt.list_sources())

    def test_rename_migrated_source_preserves_binding_and_refresh(self):
        profiles = self.verge / "profiles"
        profiles.mkdir(parents=True)
        (profiles / "old.yaml").write_bytes(self.payload("kept"))
        # 用合成的旧订阅标识验证迁移，不依赖任何个人订阅或本地历史。
        uid = 'RDemoLegacy1'
        legacy_builder = pm._legacy_builder
        def fixture_builder():
            builder = legacy_builder()
            builder.LEGACY_SOURCES = {uid: ('DemoSource', 'D')}
            return builder
        self.enterContext(mock.patch.object(pm, '_legacy_builder', side_effect=fixture_builder))
        (self.verge / "profiles.yaml").write_bytes(yaml_bytes({"items": [
            {"uid": uid, "type": "remote", "url": self.url, "name": "原名", "file": "old.yaml"}]}))
        self.rt.bootstrap_from_verge(self.verge)
        source, = self.rt.list_sources()
        self.assertNotEqual(source["id"], uid)
        builder, before = pm._inventory(reserve=True)
        label, = before["registry"]["nodes"]
        before["registry"]["nodes"][label]["median"] = 47
        builder._write_registry(before["registry"])
        pm.DRAFT.write_text(json.dumps({"version": 1, "exits": [[label]] + [[] for _ in range(9)]}))
        draft = pm.DRAFT.read_bytes()
        old_catalog = self.rt.PROFILES_INDEX.read_bytes()
        for bad in ("  ", "X" * 101, self.url, None):
            reply = pm.rename_subscription(source["id"], bad)
            self.assertFalse(reply["ok"])
            self.assert_public(reply)
        self.assertEqual(old_catalog, self.rt.PROFILES_INDEX.read_bytes())
        result = pm.rename_subscription(source["id"], "  北区  ")
        self.assertTrue(result["ok"], result)
        self.assertEqual(result["sources"], [{**source, "name": "北区"}])
        state = pm.state(desktop=True, reconcile=False)
        node = state["nodes"][label]
        self.assertEqual((node["airport_name"], node["median"]), ("北区", 47))
        self.assertEqual(node["key"], before["registry"]["nodes"][label]["key"])
        self.assertEqual(builder.load_registry()["airports"][node["airport"]], "北区")
        self.assertFalse(pm.delete_subscription(source["id"], True)["ok"])
        self.assertEqual(pm.DRAFT.read_bytes(), draft)
        self.assertEqual(self.server.requests, [])
        self.server.routes[self.path] = (200, self.payload("new"))
        self.assertEqual(self.rt.refresh_subscription(source["id"])["name"], "北区")
        self.assertEqual(self.cached()[1], ["new"])
        self.assert_public(result, state)

    def test_deletion_checks_stale_draft_and_published_backups_without_writing(self):
        self.server.routes[self.path] = (200, self.payload("old"))
        source = self.rt.add_subscription("same", self.url)
        self.server.routes["/other"] = (200, self.payload("other"))
        self.rt.add_subscription("same", self.server.url + "/other")
        _, inventory = pm._inventory(reserve=True)
        labels = {r["name"]: k for k, r in inventory["registry"]["nodes"].items()}
        self.server.routes[self.path] = (200, self.payload("replacement"))
        self.rt.refresh_subscription(source["id"])
        pm.RUNTIME.write_bytes(b"untouched")
        for scope in ("草稿", "已发布", "无法确认"):
            with self.subTest(scope=scope):
                first, backup = labels["other"], labels["old"]
                exits = [[first] for _ in range(10)]
                if scope == "草稿":
                    exits[3].append(backup)
                if scope == "无法确认":
                    exits[3].append("Z999")
                pm.DRAFT.write_text(json.dumps({"exits": exits}))
                rows = ["['exit-%02d', 'account-%02d', %d, %s]," %
                        (i, i, 38080 + i, repr([first, backup] if i == 4 and scope == "已发布" else [first]))
                        for i in range(1, 11)]
                pm.SCRIPT.write_text("var EXITS = [\n" + "\n".join(rows) + "\n];\n")
                paths = [pm.DRAFT, pm.SCRIPT, pm.RUNTIME, self.rt.PROFILES_INDEX, self.rt.REGISTRY]
                snapshot = [p.read_bytes() for p in paths]
                result = pm.delete_subscription(source["id"], True)
                self.assertFalse(result["ok"])
                self.assertIn(scope, result["errors"][0])
                self.assertIn("出口4", result["errors"][0])
                self.assertEqual(snapshot, [p.read_bytes() for p in paths])
                self.assert_public(result)
        # With only the other subscription's labels left, no draft is required.
        pm.DRAFT.unlink()
        published = pm.SCRIPT.read_bytes(), pm.RUNTIME.read_bytes()
        self.assertTrue(pm.delete_subscription(source["id"], True)["ok"])
        self.assertFalse(pm.DRAFT.exists())
        self.assertEqual((pm.SCRIPT.read_bytes(), pm.RUNTIME.read_bytes()), published)

    def test_delete_only_owned_cache_after_commit_and_allow_reimport(self):
        self.server.routes[self.path] = (200, self.payload("one"))
        source = self.rt.add_subscription("same", self.url)
        self.rt.refresh_subscription(source["id"])
        self.server.routes["/two"] = (200, self.payload("two"))
        other = self.rt.add_subscription("same", self.server.url + "/two")
        index = self.rt.PROFILES_INDEX
        cached, kept = [self.rt.PROFILES / it["file"] for it in yaml.safe_load(index.read_bytes())["items"]]
        before = index.read_bytes(), cached.read_bytes(), kept.read_bytes()
        with mock.patch.object(self.rt, "_home", None):
            self.assertFalse(pm.rename_subscription(source["id"], "different")["ok"])
            self.assertFalse(pm.delete_subscription(source["id"], True)["ok"])
        for confirmation in (False, "true", 1):
            self.assertFalse(pm.delete_subscription(source["id"], confirmation)["ok"])
        with mock.patch.object(self.rt, "_save_catalog", side_effect=OSError(URL_TOKEN)):
            failure = pm.delete_subscription(source["id"], True)
            self.assertFalse(failure["ok"])
        self.assertEqual(before, (index.read_bytes(), cached.read_bytes(), kept.read_bytes()))
        result = pm.delete_subscription(source["id"], True)
        self.assertTrue(result["ok"], result)
        self.assertEqual(self.rt.list_sources(), [other])
        self.assertFalse(cached.exists())
        self.assertEqual(self.cached(), (before[2], ["two"]))
        self.assertFalse(pm.delete_subscription(source["id"], True)["ok"])
        self.assertEqual(self.server.requests, [self.path, self.path, "/two"])
        self.assertNotEqual(self.rt.add_subscription("same", self.url)["id"], source["id"])
        self.assert_public(result, failure)

    def test_delete_preserves_shared_override_and_rejects_ambiguous_id(self):
        self.server.routes[self.path] = (200, self.payload("original"))
        one = self.rt.add_subscription("first", self.url)
        self.server.routes["/second"] = (200, self.payload("second"))
        self.rt.add_subscription("second", self.server.url + "/second")
        index = self.rt.PROFILES_INDEX
        catalog = yaml.safe_load(index.read_bytes())
        shared = self.rt.PROFILES / catalog["items"][0]["file"]
        catalog["items"][1]["option"] = {"proxies": shared.stem}
        catalog["sources"].append(dict(catalog["sources"][0]))
        index.write_bytes(yaml_bytes(catalog))
        self.assertFalse(pm.delete_subscription(one["id"], True)["ok"])
        self.assertFalse(pm.rename_subscription(one["id"], "changed")["ok"])
        catalog["sources"].pop()
        index.write_bytes(yaml_bytes(catalog))
        self.assertTrue(pm.delete_subscription(one["id"], True)["ok"])
        self.assertEqual(shared.read_bytes(), self.payload("original"))

    def test_fetch_failure_preserves_active_bytes_and_redacts_errors(self):
        original = self.payload("first", "second")
        self.server.routes[self.path] = (200, base64.b64encode(original))
        self.stack.enter_context(mock.patch.object(self.server, "quota_header",
                                 "upload=5; download=15; total=100; expire=1924992000", create=True))
        added = self.rt.add_subscription("Fixture subscription", self.url)
        self.assertEqual(self.server.requests, [self.path])
        self.assertEqual(self.cached(), (original, ["first", "second"]))
        self.assertEqual(added["node_count"], 2)
        self.assertEqual(added["host"], LOOPBACK)
        self.assertEqual((added["used_bytes"], added["total_bytes"], added["expire"]), (20, 100, 1924992000))
        with self.assertRaisesRegex(ValueError, "已导入"):
            self.rt.add_subscription(None, self.url)
        self.assertEqual(self.server.requests, [self.path], "Duplicate links should not fetch again")
        self.assert_public(added, self.rt.list_sources())
        for response in ((503, URL_TOKEN.encode()), (200, ("proxies: [" + NODE_PASSWORD).encode())):
            with self.subTest(status=response[0]):
                self.server.routes[self.path] = response
                with self.assertRaises(ValueError) as caught:
                    self.rt.refresh_subscription(added["id"])
                row, = self.rt.list_sources()
                self.assertTrue(row["error"])
                self.assertEqual((row["id"], row["updated"], row["node_count"]),
                                 (added["id"], added["updated"], 2))
                self.assertEqual(self.cached(), (original, ["first", "second"]))
                self.assert_public(str(caught.exception), row)
        replacement = self.payload("new")
        self.server.routes[self.path] = (200, replacement)
        updated = self.rt.refresh_subscription(added["id"])
        self.assertEqual((updated["node_count"], updated["error"]), (1, ""))
        self.assertEqual(self.cached(), (replacement, ["new"]))
        self.assert_public(updated, self.rt.list_sources())


@contextmanager
def reserved_loopback_block(size):
    """Let the OS pick the start; reserve every adjacent port until launch."""
    for _ in range(64):
        with ExitStack() as sockets:
            def bind(port):
                sock = sockets.enter_context(socket.socket())
                if os.name == "nt":
                    sock.setsockopt(socket.SOL_SOCKET, socket.SO_EXCLUSIVEADDRUSE, 1)
                sock.bind((LOOPBACK, port))
                return sock.getsockname()[1]

            first = bind(0)
            if first + size > 65536:
                continue
            try:
                for port in range(first + 1, first + size):
                    bind(port)
            except OSError:
                continue
            yield first
            return
    raise RuntimeError("No unused loopback port block available")


@unittest.skipUnless(os.environ.get("EXITBOARD_REAL_CORE_SMOKE", "").strip() == "1",
                     "Set EXITBOARD_REAL_CORE_SMOKE=1 to exercise a disposable real core")
class IndependentRuntimeSmoke(PrivateHome):
    def test_real_core_local_traffic(self):
        binary = Path(os.environ.get("EXITBOARD_TEST_CORE") or "D:/APP/ExitBoard/mihomo.exe")
        if not binary.is_file():
            self.skipTest("No installed private core; point EXITBOARD_TEST_CORE at a local mihomo executable")
        self.rt.ensure_layout()
        shutil.copy2(binary, self.rt.CORE)  # Never start the installed executable in place.
        origin = self.stack.enter_context(loopback_server())
        target = origin.url + "/traffic"
        upstreams = [self.stack.enter_context(loopback_server()) for _ in range(pm.EXIT_COUNT)]
        labels = ["A%02d" % (i + 1) for i in range(len(upstreams))]
        nodes = []
        for upstream, label in zip(upstreams, labels):
            upstream.tunnel_target = "%s:%d" % origin.server_address
            nodes.append({"name": label, "type": "http", "server": LOOPBACK, "port": upstream.server_port})
            for path in ("/traffic", target):
                upstream.routes[path] = (200, label.encode("ascii"))
            for path in ("/health", origin.url + "/health"):
                upstream.routes[path] = (204, b"")

        with reserved_loopback_block(pm.EXIT_COUNT + 1) as controller:
            first = controller + 1
            self.rt.CONTROLLER = "%s:%d" % (LOOPBACK, controller)
            self.rt.ensure_runtime()
            private_config = yaml.safe_load(self.rt.RUNTIME.read_bytes())
            private_config["dns"] = {"enable": True, "ipv6": False,
                                      "enhanced-mode": "redir-host",
                                      "nameserver": ["223.5.5.5"]}
            self.rt.RUNTIME.write_bytes(yaml_bytes(private_config))
            (self.rt.DATA / "settings.json").write_text(json.dumps({"first_port": first}), encoding="utf-8")
            pm.POOL_DIR.mkdir()
            rows = ["['exit-%02d', 'account-%02d', %d, ['%s']]," % (i, i, first + i - 1, label)
                    for i, label in enumerate(labels, 1)]
            self.rt.POOL_SCRIPT.write_text("var POOL = [\n%s\n];\nvar EXITS = [\n%s\n];\n" %
                                           (",\n".join(map(json.dumps, nodes)), "\n".join(rows)), encoding="utf-8")
            with mock.patch.object(pm, "DELAY_URL", origin.url + "/health"):
                scratch = pm._runtime_scratch(self.rt.POOL_SCRIPT)
            # Check the generated destinations BEFORE letting any core use them.
            cfg = yaml.safe_load(scratch.read_bytes())
            self.assertEqual(cfg["proxies"], nodes)
            self.assertEqual({g["url"] for g in cfg["proxy-groups"]}, {origin.url + "/health"})
            self.assertEqual(cfg["external-controller"], self.rt.CONTROLLER)
            self.assertEqual(cfg["rules"], ["MATCH,REJECT"])
            self.assertIs(cfg["allow-lan"], False)
            self.assertCountEqual([(l["listen"], l["port"]) for l in cfg["listeners"]],
                                  [(LOOPBACK, port) for port in range(first, first + pm.EXIT_COUNT)])
            scratch.replace(self.rt.RUNTIME)

        self.addCleanup(self.rt.stop)
        # Boot from the committed pair even when an unfinished draft cannot be read.
        pm.DRAFT.write_bytes(b"unfinished draft")
        published = {path: path.read_bytes() for path in (pm.SCRIPT, pm.RUNTIME, pm.DRAFT)}
        restore_exits.start_private()
        pid = self.rt._recorded_pid()
        self.assertTrue(pid)
        self.assertEqual(restore_exits.check(legacy=False)["state"], "ready")
        restore_exits.start_private()
        self.assertEqual(pid, self.rt._recorded_pid())
        self.assertEqual(published, {path: path.read_bytes() for path in published})
        self.assertFalse(self.rt.ensure_started()["started"], "Repeated start must reuse the private core")
        for round_number in range(3):
            if round_number == 2:
                # A port held by another program must block the entire start, not silently
                # leave nine working inbounds. Retest all ten after releasing that port.
                self.assertTrue(self.rt.stop()["stopped"])
                with socket.socket() as other:
                    other.bind((LOOPBACK, first + 7))
                    other.listen(1)
                    self.assertFalse(pm.ensure_backend()["ok"])
                    self.assertFalse(self.rt.listening_ports())
                self.assertTrue(pm.ensure_backend()["ok"])
            for i, label in enumerate(labels):
                with self.subTest(round=round_number + 1, exit=i + 1):
                    conn = http.client.HTTPConnection(LOOPBACK, first + i, timeout=3)
                    try:
                        conn.request("GET", target, headers={"Connection": "close"})
                        response = conn.getresponse()
                        self.assertEqual((response.status, response.read()), (200, label.encode("ascii")))
                    finally:
                        conn.close()
        self.assertNotIn("/traffic", origin.requests, "An exit bypassed its assigned proxy")
        self.assertTrue(self.rt.stop()["stopped"])
        self.assertFalse(self.rt.stop()["stopped"])
        with socket.socket() as probe:
            probe.settimeout(2)
            self.assertNotEqual(probe.connect_ex((LOOPBACK, first)), 0, "The stopped core still serves traffic")


if __name__ == "__main__":
    unittest.main()
