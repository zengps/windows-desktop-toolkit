"""Loopback TCP handover for two independently managed ExitBoard cores.

One event loop owns all listeners. The caller supplies an asynchronous, end-to-end
readiness check for the complete port map. This module never starts, reloads or
stops a core and never reads, logs or retries an application request.
"""
import asyncio
from contextlib import suppress
from functools import partial


_HOST = "127.0.0.1"


async def _pump(reader, writer):
    while data := await reader.read(65536):
        writer.write(data)
        await writer.drain()
    # CONNECT clients can finish writing before the last response bytes arrive.
    writer.write_eof()


async def _close(writer):
    writer.close()
    with suppress(OSError):
        await writer.wait_closed()


class ExitSwitch:
    """Pin each accepted TCP stream to a single generation, including pending dials."""

    def __init__(self, entrances, blue, green, verify, *, alternate=(), drained=None):
        # Both sets follow the same active core. Changing only the front URL
        # lets a client retire a busy HTTP/2 pool without cutting its streams.
        front, alternate = tuple(entrances), tuple(alternate)
        self._ports = {"blue": tuple(blue), "green": tuple(green)}
        self._listeners = [*enumerate(front), *enumerate(alternate)]
        ports = front + alternate + self._ports["blue"] + self._ports["green"]
        if (not front or len(alternate) not in (0, len(front))
                or any(len(v) != len(front) for v in self._ports.values())
                or any(type(p) is not int or not 1 <= p <= 65535 for p in ports)
                or len(set(ports)) != len(ports)):
            raise ValueError("入口和两套核心需要等长、互不重叠的端口表")
        self._verify = verify
        self._drained = drained
        self._servers = []
        self._tasks = set()
        self._pins = {name: 0 for name in self._ports}
        self._change = asyncio.Lock()
        self._active = self._fallback = None
        self._epoch = 0

    @property
    def active(self):
        return self._active

    @property
    def fallback(self):
        return self._fallback

    @property
    def connections(self):
        return dict(self._pins)

    async def _ready(self, name):
        if name not in self._ports:
            raise ValueError("核心必须是 blue 或 green")
        try:
            async with asyncio.timeout(10):
                return await self._verify(name, self._ports[name]) is True
        except OSError:
            return False

    async def start(self, initial="blue"):
        async with self._change:
            if self._active is not None or self._tasks:
                raise RuntimeError("入口已启动或仍有连接")
            if not await self._ready(initial):
                raise RuntimeError("初始核心未通过全部出口验证")
            try:
                for i, port in self._listeners:
                    server = await asyncio.start_server(partial(self._accept, i), _HOST, port,
                                                        start_serving=False)
                    self._servers.append(server)
                self._active = initial
                for server in self._servers:
                    await server.start_serving()
            except BaseException:
                self._stop_accepting()
                raise

    async def promote(self, target):
        """Switch all new connections together. Old streams run to completion."""
        async with self._change:
            if self._active is None or target == self._active:
                raise ValueError("需要运行中的入口和另一套核心")
            if not await self._ready(self._active) or not await self._ready(target):
                return False
            self._active, self._fallback = target, self._active
            self._epoch += 1
            return True

    async def check_active(self):
        """An explicit health sample can catch a listening but unusable core."""
        async with self._change:
            if self._active is None:
                return False
            return await self._ready(self._active) or await self._rollback()

    async def rollback(self):
        async with self._change:
            return await self._rollback()

    async def _rollback(self):
        if self._fallback is None or not await self._ready(self._fallback):
            return False
        self._active, self._fallback = self._fallback, None
        self._epoch += 1
        return True

    async def detach(self, name):
        """Disarm fallback only after drain. This does not fence new direct clients."""
        async with self._change:
            if self._active is None or name not in self._ports or name == self._active or self._pins[name]:
                return False
            if not await self._ready(self._active):
                return False
            if self._drained is not None and await self._drained(name, self._ports[name]) is not True:
                return False
            self._fallback = None
            return True

    def _accept(self, index, reader, writer):
        name = self._active
        if name is None:
            writer.close()
            return
        self._pins[name] += 1
        task = asyncio.create_task(self._relay(index, name, self._epoch, reader, writer))
        self._tasks.add(task)
        task.add_done_callback(self._tasks.discard)

    async def _dial(self, name, index):
        return await asyncio.wait_for(asyncio.open_connection(_HOST, self._ports[name][index]), 2)

    async def _relay(self, index, name, epoch, reader, writer):
        upstream = None
        try:
            try:
                source, upstream = await self._dial(name, index)
            except OSError:
                # No bytes have been forwarded. Only one failing dial may initiate
                # failback; a stale failure must not undo a later operator decision.
                async with self._change:
                    if self._epoch == epoch and not await self._rollback():
                        # Coalesce failures of dials already waiting on this sample.
                        self._epoch += 1
                        return
                    if self._active is None or self._active == name:
                        return
                    self._pins[name] -= 1
                    name = self._active
                    self._pins[name] += 1
                source, upstream = await self._dial(name, index)
            try:
                async with asyncio.TaskGroup() as tasks:
                    tasks.create_task(_pump(reader, upstream))
                    tasks.create_task(_pump(source, writer))
            except* OSError:
                pass  # Once connected, a reset closes both sides. Never replay.
        except OSError:
            pass  # Either dial failed and no verified alternate was available.
        finally:
            try:
                if upstream is not None:
                    await _close(upstream)
                await _close(writer)
            finally:
                self._pins[name] -= 1

    def _stop_accepting(self):
        self._active = self._fallback = None
        self._epoch += 1
        for server in self._servers:
            server.close()
        self._servers.clear()

    async def close(self):
        """Stop accepting, then wait for both sides of every stream to finish."""
        async with self._change:
            self._stop_accepting()
            pending = tuple(self._tasks)
        if pending:
            await asyncio.gather(*pending)
