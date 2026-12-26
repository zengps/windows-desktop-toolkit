"""Exercise handover with loopback clients. Real-core tests require an explicit opt-in."""
import asyncio
from contextlib import AsyncExitStack, closing, suppress
import json
import os
from pathlib import Path
import shutil
import socket
import sys
import unittest
from unittest.mock import patch

if __package__:
    from .exit_switch import ExitSwitch
    from .switch_console import SwitchPlan
    from .test_independent_runtime import LOOPBACK, PrivateHome, pm, reserved_loopback_block
else:
    from exit_switch import ExitSwitch
    from switch_console import SwitchPlan
    from test_independent_runtime import LOOPBACK, PrivateHome, pm, reserved_loopback_block


async def _exchange(port, payload):
    async with asyncio.timeout(5):
        reader, writer = await asyncio.open_connection(LOOPBACK, port)
        with closing(writer):
            writer.write(payload)
            writer.write_eof()
            return await reader.read()


async def _drained(switch, name):
    async with asyncio.timeout(3):
        while switch.connections[name]:
            await asyncio.sleep(.01)


class SwitchTests(unittest.IsolatedAsyncioTestCase):
    async def asyncSetUp(self):
        self.seen = {"blue": [], "green": []}
        self.unhealthy = set()

        async def backend(name, reader, writer):
            with closing(writer):
                request = await reader.read()
                self.seen[name].append(request)
                if request != b"drop":
                    writer.write(name.encode() + b":" + request)
                    await writer.drain()

        async def verify(name, _ports):
            return name not in self.unhealthy

        with reserved_loopback_block(3) as self.port:
            blue, green = self.port + 1, self.port + 2
        self.blue = await self.enterAsyncContext(await asyncio.start_server(
            lambda r, w: backend("blue", r, w), LOOPBACK, blue))
        self.green = await self.enterAsyncContext(await asyncio.start_server(
            lambda r, w: backend("green", r, w), LOOPBACK, green))
        self.switch = ExitSwitch([self.port], [blue], [green], verify)
        self.addAsyncCleanup(self.switch.close)
        await self.switch.start()

    async def test_half_close_no_replay_and_automatic_failback_before_first_byte(self):
        self.assertTrue(await self.switch.promote("green"))
        self.assertEqual(await _exchange(self.port, b"drop"), b"")
        self.assertEqual(self.seen, {"blue": [], "green": [b"drop"]})
        self.green.close()
        await self.green.wait_closed()
        result = await asyncio.gather(*(_exchange(self.port, bytes([i])) for i in range(3)))
        self.assertEqual(result, [b"blue:" + bytes([i]) for i in range(3)])
        self.assertEqual(self.switch.active, "blue")
        self.assertCountEqual(self.seen["blue"], [b"\0", b"\1", b"\2"])

    async def test_unhealthy_standby_then_failed_active_and_disarmed_rollback(self):
        self.unhealthy.add("green")
        self.assertFalse(await self.switch.promote("green"))
        self.assertEqual(await _exchange(self.port, b"a"), b"blue:a")
        self.unhealthy.clear()
        self.assertTrue(await self.switch.promote("green"))
        self.unhealthy.update(("green", "blue"))
        self.assertFalse(await self.switch.check_active())
        self.assertEqual(self.switch.active, "green")
        self.unhealthy.remove("blue")
        self.assertTrue(await self.switch.check_active())
        self.assertEqual(await _exchange(self.port, b"b"), b"blue:b")
        self.unhealthy.clear()
        self.assertTrue(await self.switch.promote("green"))
        await _drained(self.switch, "blue")
        self.assertTrue(await self.switch.detach("blue"))
        self.assertFalse(await self.switch.rollback())
        self.assertEqual(await _exchange(self.port, b"c"), b"green:c")

    async def test_port_conflict_does_not_leave_partial_listeners(self):
        with reserved_loopback_block(6) as p:
            ports = [p, p + 1]
        with self.assertRaises(ValueError):
            ExitSwitch(ports, ports, ports, None)

        async def ready(_name, _ports):
            return True

        switch = ExitSwitch(ports, [p + 2, p + 3], [p + 4, p + 5], ready)
        self.addAsyncCleanup(switch.close)
        with socket.socket() as occupied:
            occupied.bind((LOOPBACK, p + 1))
            occupied.listen()
            with self.assertRaises(OSError):
                await switch.start()
            self.assertIsNone(switch.active)
            with socket.socket() as first:
                first.bind((LOOPBACK, p))
                first.listen()
        await switch.start()
        self.assertEqual(switch.active, "blue")

    async def test_alternate_front_follows_active_and_refuses_direct_client_drain(self):
        direct = {"blue"}

        async def drained(name, _ports):
            return name not in direct

        async def ready(name, _ports):
            return name not in self.unhealthy

        with reserved_loopback_block(2) as p:
            front = [p]
            alternate = [p + 1]
        bp = [self.blue.sockets[0].getsockname()[1]]
        gp = [self.green.sockets[0].getsockname()[1]]
        with self.assertRaises(ValueError):
            ExitSwitch(front, bp, gp, ready, alternate=bp)
        switch = ExitSwitch(front, bp, gp, ready, alternate=alternate, drained=drained)
        self.addAsyncCleanup(switch.close)
        self.assertFalse(await switch.detach("blue"))
        await switch.start()
        for port in front + alternate:
            self.assertEqual(await _exchange(port, b"1"), b"blue:1")
        await _drained(switch, "blue")
        self.assertTrue(await switch.promote("green"))
        for port in front + alternate:
            self.assertEqual(await _exchange(port, b"2"), b"green:2")
        self.assertFalse(await switch.detach("blue"))
        direct.clear()
        self.unhealthy.add("green")
        self.assertFalse(await switch.detach("blue"))
        self.assertEqual(switch.fallback, "blue")
        self.unhealthy.clear()
        self.assertTrue(await switch.detach("blue"))
        self.assertIsNone(switch.fallback)


class PlanValidation(unittest.TestCase):
    def test_bad_probe_or_ambiguous_port_map_never_opens_a_listener(self):
        base = Path(__file__).resolve().parent
        plan = {"first_port": 41000, "probe_url": "https://probe.invalid/id",
                "blue": {"home": str(base / "a"), "first_port": 42000, "expect": ["a", "b"]},
                "green": {"home": str(base / "b"), "first_port": 43000, "expect": ["c", "d"]}}
        for override in ({"probe_url": "http://example.invalid"}, {"probe_url": "https://u:p@probe.invalid"},
                         {"probe_url": "https://probe.invalid/id?auth=x"}, {"alternate_port": 41001},
                         {"first_port": 65535}, {"green": dict(plan["green"], expect=["c"])},
                         {"green": dict(plan["green"], home=plan["blue"]["home"])},
                         {"green": dict(plan["green"], expect=["c", ""])}):
            with self.subTest(change=next(iter(override))), self.assertRaises(ValueError):
                SwitchPlan(plan | override)


class _LocalExit:
    """A labelled HTTP proxy fixture. No request (even CONNECT) is sent off-box."""
    def __init__(self, label):
        self.label = label.encode("ascii")
        self.finish = asyncio.Event()

    async def handle(self, reader, writer):
        with closing(writer), suppress(OSError, asyncio.IncompleteReadError):
            request = await reader.readuntil(b"\r\n\r\n")
            if request.startswith(b"CONNECT "):
                writer.write(b"HTTP/1.1 200 Connection Established\r\n\r\n")
                await writer.drain()
                request = await reader.readuntil(b"\r\n\r\n")
            route = request.split(b" ", 2)[1]
            if route.endswith(b"/events"):
                writer.write(b"HTTP/1.1 200 OK\r\nContent-Type: text/event-stream\r\n"
                             b"Connection: close\r\n\r\ndata: " + self.label + b" first\n\n")
                await writer.drain()
                await self.finish.wait()
                writer.write(b"data: " + self.label + b" last\n\n")
            elif route.endswith(b"/label"):
                writer.write(b"HTTP/1.1 200 OK\r\nContent-Length: %d\r\nConnection: close\r\n\r\n" %
                             len(self.label) + self.label)
            else:
                writer.write(b"HTTP/1.1 204 No Content\r\nConnection: close\r\n\r\n")
            await writer.drain()


@unittest.skipUnless(os.environ.get("EXITBOARD_REAL_CORE_SMOKE") == "1", "Explicit real-core smoke only")
class DualCoreSmoke(unittest.TestCase):
    def test_real_handover(self):
        self.binary = Path(os.environ.get("EXITBOARD_TEST_CORE") or "D:/APP/ExitBoard/mihomo.exe")
        if not self.binary.is_file():
            self.skipTest("Set EXITBOARD_TEST_CORE to a local mihomo executable")
        asyncio.run(self._exercise())

    async def _start_core(self, stack, prefix):
        home = PrivateHome()
        stack.callback(home.doCleanups)
        home.setUp()
        rt = home.rt
        rt.ensure_layout()
        shutil.copy2(self.binary, rt.CORE)
        nodes, upstreams = [], []
        for i in range(pm.EXIT_COUNT):
            label = "%s%02d" % (prefix, i + 1)
            fixture = _LocalExit(label)
            proxy = await stack.enter_async_context(await asyncio.start_server(fixture.handle, LOOPBACK, 0))
            upstreams.append(fixture)
            nodes.append({"name": label, "type": "http", "server": LOOPBACK,
                          "port": proxy.sockets[0].getsockname()[1]})
        with reserved_loopback_block(pm.EXIT_COUNT + 1) as controller:
            ports = tuple(range(controller + 1, controller + 1 + pm.EXIT_COUNT))
            with patch.object(rt, "CONTROLLER", "%s:%d" % (LOOPBACK, controller)):
                rt.ensure_runtime()
            (rt.DATA / "settings.json").write_text(json.dumps({"first_port": ports[0]}), encoding="utf-8")
        rows = ["['exit-%02d', 'account-%02d', %d, ['%s']]," % (i, i, port, node["name"])
                for i, (port, node) in enumerate(zip(ports, nodes), 1)]
        candidate = rt.DATA / "candidate.js"
        candidate.write_text("var POOL = [\n%s\n];\nvar EXITS = [\n%s\n];\n" %
                             (",\n".join(map(json.dumps, nodes)), "\n".join(rows)), encoding="utf-8")
        stack.callback(rt.stop)
        result = await asyncio.to_thread(pm.apply_script, candidate)
        self.assertTrue(result["ok"], result.get("errors"))
        return rt, ports, upstreams, candidate

    async def _request(self, port, stream=False):
        reader, writer = await asyncio.open_connection(LOOPBACK, port)
        try:
            if stream:
                writer.write(b"CONNECT " + self.target + b" HTTP/1.1\r\nHost: " + self.target + b"\r\n\r\n")
                self.assertIn(b" 200 ", await reader.readuntil(b"\r\n\r\n"))
            path = b"/events" if stream else b"http://" + self.target + b"/label"
            writer.write(b"GET " + path + b" HTTP/1.1\r\nHost: " + self.target + b"\r\nConnection: close\r\n\r\n")
            self.assertIn(b" 200 ", await reader.readuntil(b"\r\n\r\n"))
            if stream:
                self.clients.callback(writer.close)
            return reader, writer
        except BaseException:
            writer.close()
            raise

    async def _labels(self, ports):
        async def label(port):
            reader, writer = await self._request(port)
            with closing(writer):
                return await reader.read()

        async with asyncio.timeout(5):
            return await asyncio.gather(*(label(port) for port in ports))

    async def _exercise(self):
        async with AsyncExitStack() as stack, asyncio.timeout(30):
            # Even a routing error can only reach this reserved, non-listening local target.
            target = stack.enter_context(socket.socket())
            target.bind((LOOPBACK, 0))
            self.target = ("%s:%d" % target.getsockname()).encode("ascii")
            stack.enter_context(patch.object(pm, "DELAY_URL", "http://" + self.target.decode() + "/health"))
            blue, bp, a, _ = await self._start_core(stack, "A")
            green, gp, b, candidate = await self._start_core(stack, "B")
            expected = {name: [f.label for f in fixtures] for name, fixtures in (("blue", a), ("green", b))}

            with reserved_loopback_block(pm.EXIT_COUNT * 2) as first:
                front = tuple(range(first, first + pm.EXIT_COUNT))
                alternate = tuple(range(first + pm.EXIT_COUNT, first + pm.EXIT_COUNT * 2))
            plan = {"first_port": first, "alternate_port": alternate[0],
                    "probe_url": "http://" + self.target.decode() + "/label"}
            for name, rt, ports in (("blue", blue, bp), ("green", green, gp)):
                plan[name] = {"home": str(rt.DATA), "first_port": ports[0],
                              "expect": [label.decode() for label in expected[name]]}
            partial = {name: dict(plan[name], expect=plan[name]["expect"][:-1]) for name in expected}
            with self.assertRaises(RuntimeError):
                await SwitchPlan(plan | partial).switch.start()
            switch = SwitchPlan(plan).switch
            await switch.start()
            stack.push_async_callback(switch.close)
            self.clients = await stack.enter_async_context(AsyncExitStack())
            stack.callback(a[0].finish.set)
            stack.callback(b[1].finish.set)
            stack.callback(b[2].finish.set)
            self.assertEqual(await self._labels(front), expected["blue"])
            old, client = await self._request(front[0], stream=True)
            self.assertEqual(await old.readuntil(b"\n\n"), b"data: A01 first\n\n")
            # Exercise the real PUT reload branch on the standby before promoting it.
            old_pid = green._recorded_pid()
            result = await asyncio.to_thread(pm.apply_script, candidate)
            self.assertTrue(result["ok"], result.get("errors"))
            self.assertEqual(old_pid, green._recorded_pid())
            b[-1].label = b"wrong-exit"
            self.assertFalse(await switch.promote("green"))
            self.assertEqual(await self._labels(front), expected["blue"])
            b[-1].label = expected["green"][-1]
            self.assertTrue(await switch.promote("green"))
            self.assertEqual(await self._labels(front), expected["green"])
            self.assertEqual(await self._labels(alternate), expected["green"])
            self.assertFalse(await switch.detach("blue"))
            self.assertTrue(await switch.rollback())
            self.assertEqual(await self._labels(front), expected["blue"])
            self.assertTrue(await switch.promote("green"))
            await _drained(switch, "green")
            self.assertTrue((await asyncio.to_thread(green.stop))["stopped"])
            self.assertEqual(await self._labels(front), expected["blue"])
            self.assertEqual(switch.active, "blue")
            self.assertTrue((await asyncio.to_thread(green.ensure_started))["started"])
            self.assertTrue(await switch.promote("green"))
            new, other = await self._request(front[1], stream=True)
            self.assertEqual(await new.readuntil(b"\n\n"), b"data: B02 first\n\n")
            a[0].finish.set()
            self.assertEqual(await old.read(), b"data: A01 last\n\n")
            client.close()
            await _drained(switch, "blue")
            self.assertTrue(await switch.detach("blue"))
            self.assertGreater(switch.connections["green"], 0)
            self.assertTrue((await asyncio.to_thread(blue.stop))["stopped"])
            self.assertEqual(await self._labels(front), expected["green"])
            self.assertTrue((await asyncio.to_thread(blue.ensure_started))["started"])
            self.assertTrue(await switch.promote("blue"))
            self.assertEqual(await self._labels(front), expected["blue"])
            b[1].finish.set()
            self.assertEqual(await new.read(), b"data: B02 last\n\n")
            other.close()
            await _drained(switch, "green")
            direct, bypass = await self._request(gp[2], stream=True)
            self.assertEqual(await direct.readuntil(b"\n\n"), b"data: B03 first\n\n")
            self.assertFalse(await switch.detach("green"))
            self.assertEqual(switch.fallback, "green")
            b[2].finish.set()
            self.assertEqual(await direct.read(), b"data: B03 last\n\n")
            bypass.close()
            await bypass.wait_closed()
            self.assertTrue(await switch.detach("green"))
            await switch.close()
            await self._console(plan, blue.DATA / "plan.json", front, expected)

    async def _console(self, plan, file, front, expected):
        file.write_text(json.dumps(plan), encoding="utf-8")
        cli = Path(__file__).with_name("switch_console.py")
        proc = await asyncio.create_subprocess_exec(sys.executable, str(cli), "--plan", str(file),
                                                    "--initial", "green", stdin=asyncio.subprocess.PIPE,
                                                    stdout=asyncio.subprocess.PIPE)
        try:
            for command, ok, name in ((None, True, "green"), ("status", True, "green"),
                                      ("promote blue", True, "blue"), ("check", True, "blue"),
                                      ("detach blue", False, "blue"), ("rollback", True, "green"),
                                      ("promote blue", True, "blue"), ("detach green", True, "blue"),
                                      ("rollback", False, "blue")):
                if command:
                    proc.stdin.write((command + "\n").encode())
                status = json.loads(await asyncio.wait_for(proc.stdout.readline(), 5))
                self.assertEqual((status["ok"], status["active"]), (ok, name), command)
                self.assertEqual(await self._labels(front), expected[name])
            proc.stdin.write(b"quit\n")
            self.assertEqual(await asyncio.wait_for(proc.wait(), 3), 0)
        finally:
            if proc.returncode is None:
                proc.kill()
                await proc.wait()


if __name__ == "__main__":
    unittest.main()
