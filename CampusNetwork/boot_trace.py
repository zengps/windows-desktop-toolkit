"""校园网离线记录器：只读 Windows 事件、当前配置和守护日志，不主动发包。"""
from __future__ import annotations

import ctypes
import fnmatch
import json
import os
import re
import socket
import time
import winreg
import xml.etree.ElementTree as ET
from datetime import datetime
from pathlib import Path

import psutil
import srun
import win32evtlog as evt
from pywintypes import error as WinError

OUT = srun.STATE_DIR / "开机诊断"
DURATION = 3600
WLAN = "Microsoft-Windows-WLAN-AutoConfig/Operational"
NCSI = "Microsoft-Windows-NCSI/Operational"
DHCP = "Microsoft-Windows-Dhcp-Client/Admin"
CHANNELS = {
    WLAN: "EventID=8000 or EventID=8001 or EventID=8002 or EventID=8003",
    NCSI: "EventID=4042",
    "System": "(Provider[@Name='Microsoft-Windows-Kernel-Boot'] and EventID=27) or "
              "(Provider[@Name='Microsoft-Windows-Kernel-General'] and EventID=13) or "
              "(Provider[@Name='Microsoft-Windows-Kernel-Power'] and (EventID=41 or EventID=42 or EventID=107)) or "
              "(Provider[@Name='Microsoft-Windows-Dhcp-Client'] and (Level=2 or Level=3))",
    DHCP: "EventID=1003",
}
LINK_EVENTS = {8000: "尝试连接", 8001: "已连接", 8002: "连接失败", 8003: "已断开"}
POWER = {27: "Windows 启动", 13: "系统关机", 41: "上次未正常关机", 42: "进入睡眠", 107: "从睡眠恢复"}


def stamp(when: float) -> str:
    return datetime.fromtimestamp(when).isoformat(sep=" ", timespec="milliseconds")


def read_config() -> dict:
    # srun.load_config 在账号为空时会请求门户，记录器不能调用它。
    settings = json.loads(srun.CONFIG_PATH.read_text(encoding="utf-8-sig"))
    keys = ("wifi_interface", "wifi_profile", "wifi_ssid", "wifi_autoconnect", "wifi_switch_on_startup", "host")
    return {key: settings.get(key, srun.DEFAULT_CONFIG[key]) for key in keys}


def number(value: str) -> str:
    return value if re.fullmatch(r"(?:0x[0-9A-Fa-f]{1,8}|\d{1,10})", value) else "?"


def event_text(channel: str, event_id: int, data: dict, guid: str, target: str) -> str:
    if channel == "System":
        if event_id == 27:
            return f"Windows 启动 BootType={number(data.get('BootType', ''))}"
        return POWER.get(event_id, "DHCP 客户端警告或错误（系统范围）")
    if channel == DHCP:
        code = number(data.get("StatusCode", ""))
        return f"IPv4 续租失败（系统范围）状态码={code}" + (" 超时" if code == "121" else "")
    interface = data.get("InterfaceGuid", "").strip("{}").lower()
    if guid and interface != guid:
        return ""
    prefix = "" if guid else "接口未核对 "
    if channel == NCSI:
        family = {"0": "IPv4", "1": "IPv6"}.get(data.get("Family", ""))
        if not family:
            return ""
        level = {"0": "无连接", "1": "本地", "2": "Internet"}.get(data.get("Capability", ""), "未知")
        code = number(data.get("CapabilityChangeReason", ""))
        reason = {"1": "无地址", "4": "HTTP 探测成功", "7": "检测到认证入口", "14": "状态重置"}.get(code, "状态变化")
        return f"{prefix}Windows {family}={level} {reason} 原因码={code}"
    mode = data.get("ConnectionMode", "").lower()
    kind = "自动" if "自动" in mode or "automatic" in mode else "手动或程序" if "手动" in mode or "manual" in mode else "方式未知"
    ssid = data.get("SSID", "")
    net = target if ssid == target else "其他 Wi-Fi" if ssid else "SSID 未知"
    text = f"{prefix}{LINK_EVENTS[event_id]} {net} ({kind})"
    if event_id in (8002, 8003):
        code = number(data.get("ReasonCode", ""))
        text += f" 原因码={code}"
        if event_id == 8003:
            text += {"2": " 用户断开", "3": " 切换连接"}.get(code, "")
    return text


def windows_events(channel: str, since: float, last_id: int, guid: str, target: str):
    # 先按记录号增量取；启动首轮按时间补录登录前、上次关机前的事件。
    window = max(0, int((time.time() - since) * 1000))
    after = f"EventRecordID > {last_id}" if last_id else f"TimeCreated[timediff(@SystemTime) <= {window}]"
    query = f"*[System[({CHANNELS[channel]}) and {after}]]"
    handle = evt.EvtQuery(channel, evt.EvtQueryChannelPath | evt.EvtQueryReverseDirection, query)
    rows = []
    newest = last_id
    while batch := evt.EvtNext(handle, 32):
        for item in batch:
            xml = ET.fromstring(evt.EvtRender(item, evt.EvtRenderEventXml))
            created = xml.find("{*}System/{*}TimeCreated")
            if created is None:
                continue
            rec_id = int(xml.findtext("{*}System/{*}EventRecordID") or "0")
            newest = max(newest, rec_id)
            event_id = int(xml.findtext("{*}System/{*}EventID") or "0")
            fields = {v.get("Name"): v.text or "" for v in xml.findall("{*}EventData/{*}Data")}
            text = event_text(channel, event_id, fields, guid, target)
            if text:
                when = datetime.fromisoformat(created.attrib["SystemTime"]).timestamp()
                tag = {WLAN: "无线", NCSI: "联网", "System": "系统", DHCP: "DHCP"}[channel]
                if channel == NCSI and fields.get("Family") == "1":
                    tag = "联网 IPv6"
                rows.append((when, tag, f"{event_id} {text}"))
    rows.reverse()
    return newest, rows


# 绝不逐行转存原日志：包含账号、地址及可能带查询参数的异常文本。
DAEMON_STAGES = (
    ("守护无法启动", "守护启动失败"), ("已有守护在运行", "重复启动已跳过"),
    ("守护启动", "守护启动"), ("守护已停止", "守护已停止"),
    ("启动选网出错", "启动选网异常"), ("无线恢复出错", "无线恢复异常"),
    ("未扫描到", "未扫描到目标，保留当前网络"), ("没有扫描到", "未扫描到目标"),
    ("手动断开", "尊重手动断开，未自动连回"), ("不切换到", "保留其他 Wi-Fi"),
    ("没有有效 IPv4", "未取得有效 IPv4"), ("没拿到 IPv4", "等待 DHCP"),
    ("尝试 DHCP 续租", "尝试 DHCP 续租"), ("DHCP 续租命令超时", "DHCP 续租命令超时"),
    ("DHCP 续租命令失败", "DHCP 续租命令失败"),
    ("未连接目标无线", "等待目标 Wi-Fi"), ("门户不可达", "等待认证门户"),
    ("检测到未认证", "未认证，开始登录"), ("开始重建会话", "开始重认证"),
    ("门户在线但外网探测失败", "门户在线、外网探测失败"),
    ("门户接受认证", "认证已接受，外网尚未通过"), ("重连被拒", "认证被拒"),
    ("重连完成", "自动认证完成，外网验证通过"), ("手动登录成功", "手动登录成功"),
    ("网络可用 本机ip=", "外网探测通过"), ("链路不可用", "链路不可用，等待恢复"),
    ("配置调整异常", "无线配置调整异常"), ("设为自动连接", "已设为自动连接"),
    ("优先级置顶", "已置顶目标配置"), ("没有成功", "无线连接未成功"),
    ("切换到", "尝试切回目标网络"), ("已连接 ", "无线已连回"),
)


def daemon_stage(message: str) -> str:
    retry = re.match(r"第 \d+ 次失败，\d+s 后重试", message)
    if retry:
        return retry[0]
    for marker, label in DAEMON_STAGES:
        if marker in message:
            code = re.search(r"WinError \d+|timed out|HTTP Error \d{3}", message)
            return f"{label} ({code[0]})" if code else label
    return ""


def daemon_rows(path: Path, pos: int, since: float):
    rows = []
    with path.open("rb") as stream:
        if pos <= os.fstat(stream.fileno()).st_size:
            stream.seek(pos)
        while raw := stream.readline():
            if not raw.endswith(b"\n"):
                stream.seek(-len(raw), os.SEEK_CUR)
                break
            line = raw.decode("utf-8", errors="replace")
            try:
                when = datetime.fromisoformat(line[:19]).timestamp()
            except ValueError:
                continue
            if when >= since and (stage := daemon_stage(line[20:])):
                rows.append((when, "守护", stage))
        return stream.tell(), rows


def wifi_state(cfg: dict, group: dict) -> str:
    state = group.get("状态") or group.get("State") or ""
    if not group:
        return "网卡尚不可见或状态读取失败"
    if state in srun._WLAN_DISCONNECTED:
        return "未连接"
    if state not in srun._WLAN_CONNECTED:
        return "正在连接或状态未知"
    name = cfg["wifi_ssid"] if srun.wlan_connected(cfg, linked=group) else "其他 Wi-Fi"
    addr = next((i for n, i, _ in srun._adapter_ipv4_addresses() if n == cfg["wifi_interface"]), None)
    if not addr:
        return f"{name} 已连接，等待有效 IPv4"
    best = ctypes.c_ulong()
    ip = int.from_bytes(socket.inet_aton(cfg["host"]), "little")
    rc = ctypes.windll.iphlpapi.GetBestInterface(ctypes.c_ulong(ip), ctypes.byref(best))
    route = "无路由或未知" if rc else "目标网卡" if addr == best.value else "其他接口"
    return f"{name} IPv4 就绪，门户系统选路={route}"


def profile_state(cfg: dict, group: dict) -> str:
    names = srun._wlan_profiles(cfg)
    name = cfg["wifi_profile"]
    position = names.index(name) + 1 if name in names else "未找到"
    mode = {"manual": "手动", "auto": "自动"}.get(srun._wlan_profile_mode(cfg), "未知")
    text = f"{name} Windows={mode} 优先级={position}"
    if not srun.wlan_connected(cfg, linked=group):
        visible = cfg["wifi_ssid"] in srun._visible_ssids(cfg)
        text += " 可见列表=" + ("有目标" if visible else "未见目标或无法读取")
    return text


def proxy_state(host: str) -> str:
    with winreg.OpenKey(winreg.HKEY_CURRENT_USER, r"Software\Microsoft\Windows\CurrentVersion\Internet Settings") as key:
        def field(name):
            try:
                return winreg.QueryValueEx(key, name)[0]
            except FileNotFoundError:
                return ""
        server = "关闭"
        if field("ProxyEnable"):
            server = "本机7897" if field("ProxyServer") == "127.0.0.1:7897" else "其他代理"
        patterns = field("ProxyOverride").lower().split(";")
    names = [host, "uas.example.invalid", "tac.example.invalid", "www.msftconnecttest.com"]
    missing = [n for n in names if not any(fnmatch.fnmatchcase(n, p.strip()) for p in patterns)]
    bypass = "缺 " + ",".join(missing) if missing else "已包含门户与 Windows 探测"
    return f"系统代理={server} 绕过列表={bypass}"


def services() -> str:
    running = {}
    for proc in psutil.process_iter(["name"]):
        name = (proc.info["name"] or "").lower()
        if name in ("clash-verge.exe", "verge-mihomo.exe"):
            try:
                running[name] = f"启动于{stamp(proc.create_time())}"
            except psutil.Error:
                running[name] = "已启动"
    listeners = any(c.status == psutil.CONN_LISTEN and c.laddr and c.laddr.port == 7897
                    for c in psutil.net_connections(kind="tcp4"))
    daemon = "运行" if srun.daemon_running() else "未运行"
    return (f"守护={daemon} Clash={running.get('clash-verge.exe', '未见')} "
            f"核心={running.get('verge-mihomo.exe', '未见')} 7897={'监听' if listeners else '未监听'}")


class Trace:
    def __init__(self, folder: Path, started: float):
        folder.mkdir(parents=True, exist_ok=True)
        previous = sorted(folder.glob("campus-*.log"))
        # 上轮在断开后即关机，来不及写最后一轮时也能从系统日志补回来。
        last = previous[-1].stat().st_mtime if previous else started
        self.since = max(started - 72 * 3600, min(last, started) - 600)
        self.started = started
        self.booted = psutil.boot_time()
        self.path = folder / f"campus-{datetime.fromtimestamp(started):%Y%m%d-%H%M%S}-{os.getpid()}.log"
        self.path.write_text(f"{stamp(started)} 记录器开始。以下按本机时间记录；[回溯] 来自既有日志。\n", encoding="utf-8-sig")
        self.latest = {}
        self.offset = 0
        self.ids = {}
        self.guid = ""
        self.heartbeat = 0.0
        self.next_profile = 0.0
        try:
            self.cfg = read_config()
        except (OSError, ValueError, AttributeError) as exc:
            self.cfg = srun.DEFAULT_CONFIG
            self.append([(started, "配置读取", f"{type(exc).__name__}，仅按默认目标观察")])
        self.append([(started, "本轮", f"系统启动时间估计={stamp(self.booted)} "
                      f"无线恢复={bool(self.cfg['wifi_autoconnect'])} 启动切换={bool(self.cfg['wifi_switch_on_startup'])}")])

    def collect(self):
        now = time.time()
        rows = []
        errors = (OSError, WinError, psutil.Error, ValueError, ET.ParseError)

        def change(tag, text):
            if self.latest.get(tag, (None, None))[1] != text:
                rows.append((time.time(), tag, text))

        def sample(tag, fn):
            try:
                change(tag, fn())
            except errors as exc:
                change(tag, f"读取失败：{type(exc).__name__}")

        sample("进程", services)
        sample("代理", lambda: proxy_state(self.cfg["host"]))
        group = srun._target_wlan_state(self.cfg)
        if group.get("GUID"):
            self.guid = group["GUID"].strip("{}").lower()
        sample("网卡", lambda: wifi_state(self.cfg, group))
        if now >= self.next_profile or any(tag == "网卡" for _, tag, _ in rows):
            sample("配置", lambda: profile_state(self.cfg, group))
            self.next_profile = now + (10 if now - self.started < 180 else 60)
        for channel in CHANNELS:
            try:
                self.ids[channel], events = windows_events(
                    channel, self.since, self.ids.get(channel, 0), self.guid, self.cfg["wifi_ssid"]
                )
                rows.extend(events)
                if channel in self.latest:
                    change(channel, "读取正常")
            except errors as exc:
                change(channel, f"事件读取失败：{type(exc).__name__} {getattr(exc, 'winerror', '')}")
        try:
            self.offset, events = daemon_rows(srun.LOG_PATH, self.offset, self.since)
            rows.extend(events)
            if "守护日志" in self.latest:
                change("守护日志", "读取正常")
        except OSError as exc:
            change("守护日志", f"读取失败：{type(exc).__name__}")
        if now >= self.heartbeat:
            rows.append((time.time(), "记录器", "采集中"))
            self.heartbeat = now + 60
        self.append(rows)

    def append(self, rows):
        if not rows:
            return
        with self.path.open("a", encoding="utf-8") as log:
            for when, tag, text in sorted(rows, key=lambda x: x[0]):
                history = "[回溯]" if when < self.started else ""
                log.write(f"{stamp(when)} {history}[{tag}] {text}\n")
                # 完整时间线保留关机前后的上下文，摘要不把上轮 DHCP 超时算在本轮。
                if when >= self.booted and (tag not in self.latest or self.latest[tag][0] <= when):
                    self.latest[tag] = when, text
            log.flush()
            os.fsync(log.fileno())
        out = self.path.with_name("最新诊断.txt")
        tmp = self.path.with_suffix(".tmp")
        lines = [f"校园网离线记录 | 开始 {stamp(self.started)} | 最近写入 {stamp(time.time())}",
                 f"完整时间线：{self.path.name}", "以下仅列本次系统启动后各项最后一次变化，关机前的记录见完整时间线。"]
        lines.extend(f"{stamp(ts)} [{tag}] {msg}" for tag, (ts, msg) in sorted(self.latest.items(), key=lambda pair: pair[1][0]))
        tmp.write_text("\n".join(lines) + "\n", encoding="utf-8-sig")
        try:
            tmp.replace(out)
        except PermissionError:
            # 阅读器独占打开摘要时，完整日志仍然可用。
            tmp.unlink(missing_ok=True)


def main():
    start = time.time()
    trace = Trace(OUT, start)
    deadline = time.monotonic() + DURATION
    while time.monotonic() < deadline:
        trace.collect()
        delay = 2 if time.time() - start < 180 else 10
        time.sleep(max(0, min(delay, deadline - time.monotonic())))
    trace.append([(time.time(), "记录器", "本轮采集结束")])


if __name__ == "__main__":
    main()
