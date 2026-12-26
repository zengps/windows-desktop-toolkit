"""Run a foreground handover for two preconfigured, independent mihomo instances.

Only stdin can change the route. No administration server, automatic core
management, persistent changes to the plan or inspection of client traffic.
"""
import argparse
import asyncio
from contextlib import closing
import http.client
import json
from pathlib import Path
import ssl
import sys
from urllib.parse import urlsplit

import psutil
import yaml

if __package__:
    from .exit_switch import ExitSwitch
else:
    from exit_switch import ExitSwitch


def _snapshot(home, ports):
    """Fail closed on missing, recycled, misconfigured or inaccessible processes."""
    try:
        pid = int((home / "mihomo.pid").read_bytes())
        process = psutil.Process(pid)
        if (Path(process.exe()).resolve() != home / "mihomo.exe" or
                process.cmdline()[1:] != ["-d", str(home), "-f", str(home / "runtime.yaml")]):
            return None
        # Reject a plan covering only part of an instance, or a changed
        # port-to-group order, even when both routes share one public IP.
        runtime = (home / "runtime.yaml").read_bytes()
        config = yaml.safe_load(runtime)
        rows = config.get("listeners") if isinstance(config, dict) else None
        if not isinstance(rows, list) or len(rows) != len(ports):
            return None
        for i, (row, port) in enumerate(zip(rows, ports), 1):
            if (not isinstance(row, dict) or row.get("listen") != "127.0.0.1" or row.get("type") != "http"
                    or row.get("port") != port or row.get("proxy") != "exit-%02d" % i):
                return None
        listeners = set()
        busy = 0
        closing = set()
        for conn in process.net_connections(kind="tcp"):
            if conn.laddr.port not in ports:
                continue
            if conn.status == psutil.CONN_LISTEN:
                if conn.laddr.ip != "127.0.0.1":
                    return None
                listeners.add(conn.laddr.port)
            elif conn.status == psutil.CONN_CLOSING:
                # Windows can keep simultaneous FINs on the process long after
                # the loopback peer is gone. Never ignore a half-open peer.
                closing.add((conn.raddr, conn.laddr))
            elif conn.status not in (psutil.CONN_TIME_WAIT, psutil.CONN_CLOSE):
                busy += 1
        if closing and not busy:
            for peer in psutil.net_connections(kind="tcp4"):
                if ((peer.laddr, peer.raddr) in closing and peer.status not in
                        (psutil.CONN_CLOSING, psutil.CONN_TIME_WAIT, psutil.CONN_CLOSE)):
                    busy += 1
        if listeners == set(ports) and process.is_running():
            return (pid, process.create_time(), runtime), busy
    except (OSError, ValueError, OverflowError, RecursionError, yaml.YAMLError, psutil.Error):
        pass
    return None


class SwitchPlan:
    def __init__(self, data):
        self._url = data["probe_url"]
        endpoint = urlsplit(self._url)
        if (not endpoint.hostname or endpoint.username is not None or endpoint.fragment or endpoint.query
                or endpoint.port == 0 or not self._url.isascii() or not self._url.isprintable()
                or " " in self._url or "\\" in self._url
                or not (endpoint.scheme == "https" or
                        (endpoint.scheme == "http" and endpoint.hostname == "127.0.0.1"))):
            raise ValueError("探测需要无凭据的 HTTPS 地址；HTTP 只允许本机隔离演练")
        self._endpoint = endpoint
        self._tls = ssl.create_default_context() if endpoint.scheme == "https" else None
        self._homes = {}
        self._expected = {}
        for name in ("blue", "green"):
            item = data[name]
            home = Path(item["home"])
            labels = item["expect"]
            if (not home.is_absolute() or not isinstance(labels, list) or not 1 <= len(labels) <= 20 or
                    any(not isinstance(label, str) or not label.strip() or label.strip() != label or
                        len(label.encode()) > 256 for label in labels)):
                raise ValueError("请指定独立实例绝对目录，并按端口顺序给出预期响应")
            self._homes[name] = home.resolve()
            self._expected[name] = tuple(label.encode() for label in labels)
        count = len(self._expected["blue"])
        if self._homes["blue"] == self._homes["green"] or len(self._expected["green"]) != count:
            raise ValueError("两核心应独立且出口数一致")

        def block(first):
            if type(first) is not int:
                raise ValueError("起始端口应为整数")
            return range(first, first + count)

        self.switch = ExitSwitch(block(data["first_port"]), block(data["blue"]["first_port"]),
                                 block(data["green"]["first_port"]), self._verify,
                                 alternate=block(data["alternate_port"]) if "alternate_port" in data else (),
                                 drained=self._drained)

    def _probe(self, port, expected):
        # Explicit proxy only. No environmental fallback, redirects or credentials.
        if self._tls:
            conn = http.client.HTTPSConnection("127.0.0.1", port, timeout=3, context=self._tls)
            conn.set_tunnel(self._endpoint.hostname, self._endpoint.port or 443)
            target = self._endpoint.path or "/"
        else:
            conn = http.client.HTTPConnection("127.0.0.1", port, timeout=3)
            target = self._url
        try:
            with closing(conn):
                conn.request("GET", target, headers={"Host": self._endpoint.netloc, "Connection": "close"})
                with conn.getresponse() as response:
                    if response.status != 200:
                        return False
                    body = response.read(513)
                    return response.length in (None, 0) and len(body) <= 512 and body.strip() == expected
        except (OSError, ValueError, http.client.HTTPException):
            return False

    async def _verify(self, name, ports):
        home = self._homes[name]
        before = await asyncio.to_thread(_snapshot, home, ports)
        if before is None:
            return False
        checks = await asyncio.gather(*(asyncio.to_thread(self._probe, port, expected)
                                        for port, expected in zip(ports, self._expected[name], strict=True)))
        after = await asyncio.to_thread(_snapshot, home, ports)
        return all(checks) and after is not None and before[0] == after[0]

    async def _drained(self, name, ports):
        snapshot = await asyncio.to_thread(_snapshot, self._homes[name], ports)
        return snapshot is not None and snapshot[1] == 0


async def _command(switch, command):
    match command.split():
        case ["status"]:
            return True
        case ["check"]:
            return await switch.check_active()
        case ["promote", ("green" | "blue") as target] if target != switch.active:
            return await switch.promote(target)
        case ["rollback"]:
            return await switch.rollback()
        case ["detach", ("green" | "blue") as target]:
            return await switch.detach(target)
        case _:
            return False


async def _serve(switch, initial):
    def report(ok):
        print(json.dumps({"ok": ok, "active": switch.active, "fallback": switch.fallback,
                          "connections": switch.connections}), flush=True)

    await switch.start(initial)
    try:
        report(True)
        while line := await asyncio.to_thread(sys.stdin.readline):
            if line.strip() == "quit":
                break
            report(await _command(switch, line))
    finally:
        await switch.close()


def main():
    parser = argparse.ArgumentParser(description="双核心前台切换：只管理回环入口，不启停或发布核心")
    parser.add_argument("--plan", required=True, type=Path, help="本地 JSON 方案；会通过每个出口请求指定探测地址")
    parser.add_argument("--initial", choices=("blue", "green"), required=True)
    args = parser.parse_args()
    try:
        plan = SwitchPlan(json.loads(args.plan.read_text(encoding="utf-8-sig")))
    except (OSError, ValueError, KeyError, TypeError, AttributeError):
        parser.error("无法读取方案，请核对目录、探测地址、预期响应和端口段")
    try:
        asyncio.run(_serve(plan.switch, args.initial))
    except (OSError, RuntimeError):
        parser.exit(1, "入口未就绪或运行失败，请检查端口、进程归属和逐出口探测结果。\n")


if __name__ == "__main__":
    main()
