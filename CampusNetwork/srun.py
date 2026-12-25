"""校园网自动重连 - 深澜 Srun V1.18 门户客户端。

协议逐行取自门户自身的 JS (http://192.0.2.1/static/themes/test/js/Portal.js)，
不是猜的:

  1. GET /cgi-bin/get_challenge   -> token (challenge)
  2. hmd5   = HMAC-MD5(key=token, msg=password)          Portal.js:1145
  3. info   = '{SRBX1}' + b64_srun(xxtea(json, token))   Portal.js:791-861
  4. chksum = SHA1(token+username token+hmd5 token+ac_id
                   token+ip token+n token+type token+info)  Portal.js:1155-1178
  5. GET /cgi-bin/srun_portal?action=login&password={MD5}<hmd5>&...

注销走 /cgi-bin/rad_user_dm，因为该门户 CONFIG.portal.MacAuth 为 true
(Portal.js:3033 据此在 logoutDm 和 logoutNormal 之间二选一)。

密码用 Windows DPAPI 加密后保存在软件目录的 data 文件夹，只有当前
Windows 用户能解开，不写明文。
"""

from __future__ import annotations

import argparse
import ctypes
import hashlib
import hmac
import http.client
import json
import os
import re
import socket
import ssl
import struct
import subprocess
import sys
import time
import urllib.error
import urllib.parse
import urllib.request
import uuid
import winreg
from ctypes import wintypes
from pathlib import Path

# ---------------------------------------------------------------- 路径与配置

APP_DIR = Path(__file__).resolve().parent
STATE_DIR = APP_DIR / "data"
CONFIG_PATH = STATE_DIR / "config.json"
SECRET_PATH = STATE_DIR / "secret.bin"
PID_PATH = STATE_DIR / "daemon.pid"
LOG_PATH = STATE_DIR / "campus-net.log"

DEFAULT_CONFIG = {
    # 门户地址。掉线时这个地址一定可达，因为它就是劫持你的那台设备。
    "host": "192.0.2.1",
    "username": "",
    # ac_id 由接入点决定。登录成功后会把真正生效的值写回这里。
    # 示例值，请使用本校门户给出的接入点编号。
    "ac_id": "1",
    "ac_id_candidates": ["1"],
    # 目标无线。WLAN 断开或连着它却拿不到 IPv4 时按 wifi_profile 连回 (见「无线恢复」)；
    # 已经连在别的网络上时不切换。
    "wifi_profile": "Campus-WiFi",
    "wifi_ssid": "Campus-WiFi",
    "wifi_interface": "WLAN",
    # 守护的无线恢复开关。false 时守护只等待；界面「登录 / 修复网络」仍会连接。
    "wifi_autoconnect": True,
    # 仅在目标无线缺少 IPv4 时尝试一次 DHCP 续租，不释放现有地址。
    "wifi_dhcp_renew": True,
    # 启动或修复时确保目标配置文件为「自动连接」且排在优先级第一位，
    # 防止重启后 Windows 跳过目标网络去连其他 Wi-Fi。
    "wifi_profile_auto": True,
    # 守护刚启动时若 Windows 自动连上了其他 Wi-Fi (非用户手动切过去)，
    # 且扫描到目标 Wi-Fi，允许切回一次；运行期间仍不抢网。
    "wifi_switch_on_startup": True,
    # 守护轮询间隔，秒。
    "interval": 20,
    # 连续失败后的退避上限，秒。
    "backoff_max": 300,
    # 数据面自愈: 门户说在线但外网不通时，两次重新认证之间的最小间隔，秒。
    "reauth_min_gap": 180,
    # 防止一次探测抖动就注销当前会话。
    "stale_probe_failures": 3,
}

TIMEOUT = 8


def load_config() -> dict:
    cfg = dict(DEFAULT_CONFIG)
    if CONFIG_PATH.exists():
        try:
            cfg.update(json.loads(CONFIG_PATH.read_text(encoding="utf-8")))
        except (ValueError, OSError) as exc:
            log("config read failed, using defaults: %s" % exc)
    # 账号名门户自己会报，不必让用户手抄。只在还没设过时补。
    if not cfg.get("username"):
        try:
            name = user_info(cfg).get("user_name", "")
            if name:
                cfg["username"] = name
        except (urllib.error.URLError, OSError, ValueError):
            pass
    return cfg


def save_config(cfg: dict) -> None:
    STATE_DIR.mkdir(parents=True, exist_ok=True)
    CONFIG_PATH.write_text(
        json.dumps(cfg, ensure_ascii=False, indent=2), encoding="utf-8"
    )


def log(message: str) -> None:
    line = "%s %s" % (time.strftime("%Y-%m-%d %H:%M:%S"), message)
    print(line, flush=True)
    try:
        STATE_DIR.mkdir(parents=True, exist_ok=True)
        # 日志超过 1 MB 就截半，没有外部依赖也不需要轮转任务。
        if LOG_PATH.exists() and LOG_PATH.stat().st_size > 1_000_000:
            tail = LOG_PATH.read_text(encoding="utf-8", errors="replace")[-400_000:]
            LOG_PATH.write_text(tail, encoding="utf-8")
        with LOG_PATH.open("a", encoding="utf-8") as handle:
            handle.write(line + "\n")
    except OSError:
        pass


# ---------------------------------------------------------------- 凭据 (DPAPI)


class _Blob(ctypes.Structure):
    _fields_ = [("cbData", wintypes.DWORD), ("pbData", ctypes.POINTER(ctypes.c_char))]


def _blob_bytes(blob: _Blob) -> bytes:
    return ctypes.string_at(blob.pbData, blob.cbData)


_CRYPT32 = ctypes.windll.crypt32
_KERNEL32 = ctypes.windll.kernel32
_ENTROPY = b"OMP campus-net srun credential v1"


def dpapi_protect(plain: str) -> bytes:
    raw = plain.encode("utf-8")
    src = _Blob(len(raw), ctypes.cast(ctypes.create_string_buffer(raw), ctypes.POINTER(ctypes.c_char)))
    ent_raw = ctypes.create_string_buffer(_ENTROPY)
    ent = _Blob(len(_ENTROPY), ctypes.cast(ent_raw, ctypes.POINTER(ctypes.c_char)))
    out = _Blob()
    if not _CRYPT32.CryptProtectData(
        ctypes.byref(src), None, ctypes.byref(ent), None, None, 0, ctypes.byref(out)
    ):
        raise OSError("CryptProtectData failed: %d" % ctypes.get_last_error())
    try:
        return _blob_bytes(out)
    finally:
        _KERNEL32.LocalFree(out.pbData)


def dpapi_unprotect(cipher: bytes) -> str:
    src = _Blob(len(cipher), ctypes.cast(ctypes.create_string_buffer(cipher), ctypes.POINTER(ctypes.c_char)))
    ent_raw = ctypes.create_string_buffer(_ENTROPY)
    ent = _Blob(len(_ENTROPY), ctypes.cast(ent_raw, ctypes.POINTER(ctypes.c_char)))
    out = _Blob()
    if not _CRYPT32.CryptUnprotectData(
        ctypes.byref(src), None, ctypes.byref(ent), None, None, 0, ctypes.byref(out)
    ):
        raise OSError("CryptUnprotectData failed: %d" % ctypes.get_last_error())
    try:
        return _blob_bytes(out).decode("utf-8")
    finally:
        _KERNEL32.LocalFree(out.pbData)


def read_password() -> str:
    if not SECRET_PATH.exists():
        raise SystemExit(
            "尚未保存密码。先运行: srun.py setpass  (或在菜单里选 [6] 设置账号密码)"
        )
    return dpapi_unprotect(SECRET_PATH.read_bytes())


def write_password(password: str) -> None:
    STATE_DIR.mkdir(parents=True, exist_ok=True)
    SECRET_PATH.write_bytes(dpapi_protect(password))


# ---------------------------------------------------------------- 门户加密原语

# Portal.js:791 自定义 base64 字母表。顺序被打乱过，不能用标准表。
_B64_ALPHA = "LVoJPiCN2R8G90yg+hmFHuacZ1OWMnrsSTXkYpUq/3dlbfKwv6xztjI7DeBE45QA"
_PAD = "="


def b64_srun(data: bytes) -> str:
    """门户自带的 base64 变体: 标准分组算法配上被打乱的字母表。"""
    out = []
    for i in range(0, len(data) - len(data) % 3, 3):
        n = (data[i] << 16) | (data[i + 1] << 8) | data[i + 2]
        out.append(_B64_ALPHA[(n >> 18) & 63])
        out.append(_B64_ALPHA[(n >> 12) & 63])
        out.append(_B64_ALPHA[(n >> 6) & 63])
        out.append(_B64_ALPHA[n & 63])
    rest = len(data) % 3
    if rest == 1:
        n = data[-1] << 16
        out.append(_B64_ALPHA[(n >> 18) & 63])
        out.append(_B64_ALPHA[(n >> 12) & 63])
        out.append(_PAD)
        out.append(_PAD)
    elif rest == 2:
        n = (data[-2] << 16) | (data[-1] << 8)
        out.append(_B64_ALPHA[(n >> 18) & 63])
        out.append(_B64_ALPHA[(n >> 12) & 63])
        out.append(_B64_ALPHA[(n >> 6) & 63])
        out.append(_PAD)
    return "".join(out)


def _utf16_units(text: str) -> list[int]:
    """JS 的 charCodeAt 走的是 UTF-16 码元，这里严格照搬，不是按字节。"""
    raw = text.encode("utf-16-le")
    return list(struct.unpack("<%dH" % (len(raw) // 2), raw))


def _pack(text: str, append_len: bool) -> list[int]:
    """Portal.js:832 的 s(a, b)。码元按小端塞进 uint32。"""
    units = _utf16_units(text)
    count = len(units)
    words = []
    for i in range(0, count, 4):
        value = 0
        for j in range(4):
            if i + j < count:
                value |= units[i + j] << (8 * j)
        words.append(value & 0xFFFFFFFF)
    if append_len:
        words.append(count)
    return words


def _unpack(words: list[int]) -> bytes:
    """Portal.js:844 的 l(a, false)。每个 uint32 摊成 4 个字节。"""
    out = bytearray()
    for word in words:
        out.append(word & 0xFF)
        out.append((word >> 8) & 0xFF)
        out.append((word >> 16) & 0xFF)
        out.append((word >> 24) & 0xFF)
    return bytes(out)


_MASK = 0xFFFFFFFF
_DELTA = 0x9E3779B9  # Portal.js:803 里被拆成 0x86014019 | 0x183639A0


def xxtea_encrypt(text: str, key: str) -> bytes:
    """Portal.js:795 的 encode(str, key)。空串按 JS 语义返回空。"""
    if text == "":
        return b""
    v = _pack(text, True)
    k = _pack(key, False)
    while len(k) < 4:
        k.append(0)

    n = len(v) - 1
    z = v[n]
    q = 6 + 52 // (n + 1)
    d = 0
    while q > 0:
        q -= 1
        d = (d + _DELTA) & _MASK
        e = (d >> 2) & 3
        for p in range(n):
            y = v[p + 1]
            m = (z >> 5) ^ ((y << 2) & _MASK)
            m = (m + (((y >> 3) ^ ((z << 4) & _MASK)) ^ (d ^ y))) & _MASK
            m = (m + (k[(p & 3) ^ e] ^ z)) & _MASK
            z = v[p] = (v[p] + m) & _MASK
        p = n
        y = v[0]
        m = (z >> 5) ^ ((y << 2) & _MASK)
        m = (m + (((y >> 3) ^ ((z << 4) & _MASK)) ^ (d ^ y))) & _MASK
        m = (m + (k[(p & 3) ^ e] ^ z)) & _MASK
        z = v[n] = (v[n] + m) & _MASK
    return _unpack(v)


def encode_user_info(info: dict, token: str) -> str:
    """Portal.js:786 的 encodeUserInfo。键序必须与 JS 对象字面量一致。"""
    payload = json.dumps(info, ensure_ascii=False, separators=(",", ":"))
    return "{SRBX1}" + b64_srun(xxtea_encrypt(payload, token))


def hmac_md5_hex(password: str, token: str) -> str:
    """Portal.js:1145 的 md5(password, token)。token 是 key，不是消息。"""
    return hmac.new(token.encode("utf-8"), password.encode("utf-8"), hashlib.md5).hexdigest()


def sha1_hex(text: str) -> str:
    return hashlib.sha1(text.encode("utf-8")).hexdigest()


# ---------------------------------------------------------------- 门户 HTTP

_JSONP = re.compile(r"^[^(]*\((.*)\)\s*;?\s*$", re.S)

_UA = "Mozilla/5.0 (Windows NT 10.0; Win64; x64)"


class CampusLinkError(OSError):
    """目标无线或其有效 IPv4 暂不可用，不应向门户发请求。"""


def _socket_for_binding(cfg: dict, host: str, port: int, timeout, expected_ip: str = "") -> socket.socket:
    ip, if_index, detail = campus_binding(cfg)
    if detail or not ip or not if_index:
        raise CampusLinkError(detail or "没有可用的校园网接口")
    if expected_ip and ip != expected_ip:
        raise CampusLinkError("认证过程中 IPv4 已变化，等待重新检查链路")
    sock = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
    try:
        sock.settimeout(timeout)
        # Windows 的 IP_UNICAST_IF 需要网络字节序的接口索引。
        sock.setsockopt(socket.IPPROTO_IP, 31, struct.pack("!I", int(if_index)))
        sock.bind((ip, 0))
        sock.connect((host, port))
        return sock
    except BaseException:
        sock.close()
        raise


class _BoundHTTPConnection(http.client.HTTPConnection):
    def __init__(self, host, cfg, timeout=TIMEOUT, expected_ip="", **kwargs):
        self._cfg = cfg
        self._expected_ip = expected_ip
        super().__init__(host, timeout=timeout, **kwargs)

    def connect(self):
        self.sock = _socket_for_binding(
            self._cfg, self.host, self.port, self.timeout, self._expected_ip
        )


class _BoundHTTPSConnection(http.client.HTTPSConnection):
    def __init__(self, host, cfg, timeout=TIMEOUT, expected_ip="", context=None, **kwargs):
        self._cfg = cfg
        self._expected_ip = expected_ip
        self._tls_context = context or ssl.create_default_context()
        super().__init__(host, timeout=timeout, context=self._tls_context, **kwargs)

    def connect(self):
        sock = _socket_for_binding(
            self._cfg, self.host, self.port, self.timeout, self._expected_ip
        )
        try:
            self.sock = self._tls_context.wrap_socket(sock, server_hostname=self.host)
        except BaseException:
            sock.close()
            raise


class _BoundHTTPHandler(urllib.request.HTTPHandler):
    def __init__(self, cfg):
        super().__init__()
        self._cfg = cfg

    def http_open(self, req):
        expected_ip = urllib.parse.parse_qs(urllib.parse.urlsplit(req.full_url).query).get("ip", [""])[0]
        return self.do_open(
            lambda host, **kwargs: _BoundHTTPConnection(
                host, self._cfg, expected_ip=expected_ip, **kwargs
            ),
            req,
        )


class _BoundHTTPSHandler(urllib.request.HTTPSHandler):
    def __init__(self, cfg):
        super().__init__()
        self._cfg = cfg

    def https_open(self, req):
        expected_ip = urllib.parse.parse_qs(urllib.parse.urlsplit(req.full_url).query).get("ip", [""])[0]
        return self.do_open(
            lambda host, **kwargs: _BoundHTTPSConnection(
                host, self._cfg, expected_ip=expected_ip, **kwargs
            ),
            req,
        )


def _open_url(cfg: dict, request, timeout=TIMEOUT):
    # 每次请求重新建 opener，既禁用系统代理，也让连接必经当前绑定。
    opener = urllib.request.build_opener(
        urllib.request.ProxyHandler({}),
        _BoundHTTPHandler(cfg),
        _BoundHTTPSHandler(cfg),
    )
    return opener.open(request, timeout=timeout)


def _get_json(cfg: dict, url: str) -> dict:
    request = urllib.request.Request(url, headers={"User-Agent": _UA, "Accept": "*/*"})
    with _open_url(cfg, request, timeout=TIMEOUT) as response:
        body = response.read().decode("utf-8", errors="replace")
    match = _JSONP.match(body.strip())
    if match:
        body = match.group(1)
    return json.loads(body)


def portal_url(cfg: dict, path: str, params: dict) -> str:
    params = dict(params)
    params["callback"] = "cb"
    params["_"] = str(int(time.time() * 1000))
    return "http://%s%s?%s" % (cfg["host"], path, urllib.parse.urlencode(params))


def user_info(cfg: dict) -> dict:
    return _get_json(cfg, portal_url(cfg, "/cgi-bin/rad_user_info", {}))


def is_online(cfg: dict) -> tuple[bool, dict]:
    """在线判定只认门户自己的说法，不用 ping。"""
    try:
        info = user_info(cfg)
    except (urllib.error.URLError, OSError, ValueError) as exc:
        return False, {"error": "portal_unreachable", "detail": str(exc)}
    return info.get("error") == "ok", info


def local_ip(cfg: dict) -> str:
    """返回当前目标接口的有效 IPv4，不按系统路由猜接口。"""
    try:
        ip, _, _ = campus_binding(cfg)
        return ip
    except (CampusLinkError, OSError, ValueError):
        return ""


# 数据面探测端点。都是国内直连可达、返回体固定的轻量地址。被门户劫持时
# 回的是门户 HTML，所以必须校验内容，光看 HTTP 状态码分不出劫持和真通。
_PROBE_URLS = (
    "http://connect.rom.miui.com/generate_204",
    "http://wifi.vivo.com.cn/generate_204",
    "http://www.msftconnecttest.com/connecttest.txt",
)


def _probe_once(cfg: dict, url: str, timeout: int) -> bool:
    request = urllib.request.Request(url, headers={"User-Agent": _UA})
    with _open_url(cfg, request, timeout=timeout) as response:
        status = response.status
        body = response.read(64)
    if url.endswith("generate_204"):
        return status == 204 and not body.strip()
    return status == 200 and b"Microsoft Connect Test" in body


def internet_ok(cfg: dict, timeout: int = 4) -> bool:
    """外网数据面是否真的通。任一端点通过即算通。"""
    for url in _PROBE_URLS:
        try:
            if _probe_once(cfg, url, timeout):
                return True
        except (urllib.error.URLError, OSError, ValueError):
            continue
    return False


def _waiting(
    detail: str, wifi_ok: bool = False, ip: str = "", link: str = "", wifi_current: str = ""
) -> dict:
    """链路不可用统一返回 waiting，不把传输失败当成未认证。

    link 是目标接口的局面 (见 _link_kind，门户不可达为 portal)，无线恢复据此决定动不动。"""
    return {
        "state": "waiting",
        "wifi_ok": wifi_ok,
        "wifi_current": wifi_current,
        "portal_ok": False,
        "internet_ok": False,
        "ip_local": ip,
        "ip_portal": "",
        "info": {"error": "portal_unreachable", "detail": detail},
        "detail": detail,
        "link": link,
    }


def _link_snapshot(cfg: dict) -> tuple[str, str, dict | None]:
    group = _target_wlan_state(cfg)
    linked = wlan_connected(cfg, linked=group)
    state = (group.get("状态") or group.get("State") or "").strip()
    ssid = (group.get("SSID") or "").strip() if state in _WLAN_CONNECTED else ""
    ip, _, detail = campus_binding(cfg, linked=linked)
    if ip and not detail:
        return ssid, ip, None
    return ssid, "", _waiting(
        detail or "校园网链路不可用", wifi_ok=linked,
        link=_link_kind(cfg, group, linked, detail), wifi_current=ssid,
    )


def health(cfg: dict) -> dict:
    """先检查目标无线及 IPv4，再判定 online / stale / offline / waiting。

    外网真实可用就直接返回 online；只有门户明确可达且未认证才是
    offline。门户会话在线但数据面不通为 stale，传输失败为 waiting。
    waiting 绝不触发认证；health 只判定，不动网卡或全局路由。"""
    current_ssid, ip, waiting = _link_snapshot(cfg)
    if waiting is not None:
        return waiting

    net = internet_ok(cfg)
    portal_ok, info = is_online(cfg)
    current = {
        "state": "online",
        "wifi_ok": True,
        "wifi_current": current_ssid,
        "portal_ok": portal_ok,
        "internet_ok": net,
        "ip_local": ip,
        "ip_portal": info.get("online_ip", "") or "",
        "info": info,
        "detail": "",
        "link": "ok",
    }
    # A live campus data path wins even if the information endpoint is briefly
    # unavailable; portal failure alone must never trigger reauthentication.
    if net:
        return current

    if info.get("error") == "portal_unreachable":
        # DHCP 可能在探测途中失效。不要把失去地址当成门户故障再多等一轮。
        current_ssid, ip, waiting = _link_snapshot(cfg)
        if waiting is not None:
            return waiting
        return _waiting(
            "门户不可达: %s" % (info.get("detail") or "?"),
            wifi_ok=True,
            ip=ip,
            link="portal",
            wifi_current=current_ssid,
        )
    current["state"] = "stale" if portal_ok else "offline"
    return current


def detect_ac_id(cfg: dict) -> str | None:
    """掉线时向探测地址发一枪，从劫持回来的门户 URL 里读真正的 ac_id。"""
    request = urllib.request.Request(
        "http://www.msftconnecttest.com/redirect",
        headers={"User-Agent": _UA},
    )
    with _open_url(cfg, request, timeout=TIMEOUT) as response:
        final = response.geturl()
        body = response.read(4096).decode("utf-8", errors="replace")
    for text in (final, body):
        match = re.search(r"ac_id=(\d+)", text)
        if match:
            return match.group(1)
    return None


# ------------------------------------------------------------ 上网承诺 (协议)


def _post_json(cfg: dict, url: str, params: dict) -> dict:
    """协议绑定接口只吃 POST 表单，Portal.js:143 的 ajax.post 就是这个形状。"""
    data = urllib.parse.urlencode(params).encode("ascii")
    request = urllib.request.Request(
        url,
        data=data,
        headers={
            "User-Agent": _UA,
            "Content-Type": "application/x-www-form-urlencoded; charset=UTF-8",
            "Accept": "application/json, text/javascript, */*",
        },
    )
    with _open_url(cfg, request, timeout=TIMEOUT) as response:
        body = response.read().decode("utf-8", errors="replace")
    return json.loads(body)


def _plain_url(cfg: dict, path: str, params: dict) -> str:
    """协议系列接口不是 JSONP，别塞 callback，否则返回体不是纯 JSON。"""
    return "http://%s%s?%s" % (cfg["host"], path, urllib.parse.urlencode(params))


def ensure_agreement(cfg: dict, username: str) -> bool:
    """把门户上那个"本人承诺"的勾替网页点掉。

    这是登录页的拦截逻辑 (Portal.js:1033-1059 与 2876-2881): UserAgreeSwitch
    开着时，未同意最新协议的账号根本发不出认证请求。脚本绕过了页面，
    所以必须自己完成同一次绑定，否则认证要么被拒要么绑不上。

    返回 True 表示已同意 (本来就同意，或这次绑成功)。
    """
    if not cfg.get("agree_protocol", True):
        return True
    latest = _get_json(cfg, _plain_url(cfg, "/v1/srun_portal_agree_new", {"agree_type": "1"}))
    agree_id = (latest.get("data") or {}).get("id")
    if not agree_id:
        return True

    agreed = _get_json(cfg, _plain_url(cfg, "/v1/srun_portal_agrees", {"user_name": username}))
    if agree_id in (agreed.get("data") or []):
        return True

    result = _post_json(
        cfg,
        _plain_url(cfg, "/v1/srun_portal_agree_bind", {}),
        {"agree_id": agree_id, "user_name": username},
    )
    if result.get("code") == 0:
        log("已同意上网承诺 id=%s" % agree_id)
        return True
    log("上网承诺被拒: %s" % result.get("message"))
    return False


def get_challenge(cfg: dict, username: str, ip: str) -> str:
    if not ip:
        raise CampusLinkError("没有有效 IPv4，不能请求 challenge")
    data = _get_json(
        cfg, portal_url(cfg, "/cgi-bin/get_challenge", {"username": username, "ip": ip})
    )
    token = data.get("challenge")
    if not token:
        raise RuntimeError("get_challenge 没有返回 challenge: %s" % data)
    return token


def login(cfg: dict, password: str, ac_id: str | None = None) -> dict:
    username = cfg["username"]
    if not username:
        raise SystemExit("配置里没有用户名。先运行 setpass。")

    # 认证参数里的 IP 一律用当前绑定的本机地址，绝不用门户旧会话的
    # online_ip，也不发空 IP 的 challenge 探测。链路断了会在这里抛
    # CampusLinkError/URLError，由调用方转成 waiting。
    ip = local_ip(cfg)
    if not ip:
        raise CampusLinkError("拿不到目标接口的有效 IPv4，无法认证")

    # 页面上那个必须勾的"本人承诺"。不先绑掉，认证会被拦。
    if not ensure_agreement(cfg, username):
        raise RuntimeError("上网承诺被拒，未发送认证")

    candidates = [ac_id] if ac_id else []
    detected = detect_ac_id(cfg)
    if detected and detected not in candidates:
        candidates.append(detected)
    if cfg.get("ac_id") and cfg["ac_id"] not in candidates:
        candidates.append(cfg["ac_id"])
    for candidate in cfg.get("ac_id_candidates", []):
        if candidate not in candidates:
            candidates.append(candidate)

    last = {}
    for candidate in candidates:
        # 每个候选重新取 DHCP 地址；请求层还会校验参数与实际源地址一致。
        ip, _, detail = campus_binding(cfg)
        if detail or not ip:
            raise CampusLinkError(detail or "目标接口没有有效 IPv4")
        token = get_challenge(cfg, username, ip)
        hmd5 = hmac_md5_hex(password, token)
        info_blob = encode_user_info(
            {
                "username": username,
                "password": password,
                "ip": ip,
                "acid": candidate,
                "enc_ver": "srun_bx1",
            },
            token,
        )
        n, kind = "200", "1"
        chkstr = "".join(
            [
                token + username,
                token + hmd5,
                token + candidate,
                token + ip,
                token + n,
                token + kind,
                token + info_blob,
            ]
        )
        params = {
            "action": "login",
            "username": username,
            "password": "{MD5}" + hmd5,
            "os": "Windows 10",
            "name": "Windows",
            "double_stack": "0",
            "chksum": sha1_hex(chkstr),
            "info": info_blob,
            "ac_id": candidate,
            "ip": ip,
            "n": n,
            "type": kind,
        }
        last = _get_json(cfg, portal_url(cfg, "/cgi-bin/srun_portal", params))
        result = last.get("error", "")
        if result == "ok" or "already_online" in str(last.get("error_msg", "")):
            if cfg.get("ac_id") != candidate:
                cfg["ac_id"] = candidate
                save_config(cfg)
            return last
        log("ac_id=%s 认证被拒: %s / %s" % (candidate, result, last.get("error_msg", "")))
    return last


def logout(cfg: dict) -> dict:
    """MacAuth 门户走 rad_user_dm，签名见 Portal.js:415。"""
    username = cfg["username"]
    online, info = is_online(cfg)
    if not online:
        if info.get("error") == "portal_unreachable":
            raise CampusLinkError(info.get("detail") or "门户不可达，无法注销")
        raise RuntimeError("门户未确认在线，拒绝注销")
    ip = local_ip(cfg)
    if not ip:
        raise CampusLinkError("拿不到目标接口的有效 IPv4，无法注销")
    stamp = str(int(time.time()))
    unbind = "1"
    sign = sha1_hex(stamp + username + ip + unbind + stamp)
    params = {
        "ip": ip,
        "username": username,
        "time": stamp,
        "unbind": unbind,
        "sign": sign,
    }
    return _get_json(cfg, portal_url(cfg, "/cgi-bin/rad_user_dm", params))


def reauth(cfg: dict, password: str) -> dict:
    """会话陈旧时的自愈: 先注销再登录。

    这种状态下直接 login 没用，门户会以 already_online 挡回来，而那条
    不转发的会话仍然挂着。必须先让门户把它丢掉。"""
    logout(cfg)
    # 门户销毁会话不是同步的，紧接着问 challenge 会拿到旧状态。
    time.sleep(2)
    return login(cfg, password)


def login_accepted(result: dict | None) -> bool:
    """门户接受了这次认证 (含 already_online)。不代表外网已通。"""
    result = result or {}
    return result.get("error") == "ok" or "already_online" in str(result.get("error_msg", ""))


# 门户接受认证后网关放行数据面有延迟。2026-09~10 日志里「门户接受认证，但外网
# 仍不可用」9 次，8 次在 35-60 秒后的复查自行恢复，没有一次需要重新认证。
# 这里先短暂复查；仍不通就照旧交给调用方的重试。
SETTLE_TIMEOUT_S = 10
SETTLE_STEP_S = 2


def repair(cfg: dict, password: str, current: dict | None = None) -> dict:
    """online/waiting 不认证；offline 登录；stale 注销后重登并验证外网。"""
    result = None
    try:
        if current is None:
            current = health(cfg)
        if current["state"] in ("online", "waiting"):
            return current
        if current["state"] == "stale":
            result = reauth(cfg, password)
        else:
            result = login(cfg, password)
        # 门户 ok 不代表外网可用，必须重新检查真实数据面。
        final = health(cfg)
        if login_accepted(result):
            deadline = time.monotonic() + SETTLE_TIMEOUT_S
            while final["state"] in ("stale", "offline") and time.monotonic() < deadline:
                time.sleep(SETTLE_STEP_S)
                final = health(cfg)
    except (urllib.error.URLError, OSError, ValueError, RuntimeError) as exc:
        final = _waiting(
            "%s: %s" % (exc.__class__.__name__, exc),
            wifi_ok=bool((current or {}).get("wifi_ok")),
            ip=(current or {}).get("ip_local", ""),
        )
    if result is not None:
        final["result"] = result
    return final


# ------------------------------------------------------------ 无窗口子进程

# pythonw.exe 自己没有控制台，但它每次启动控制台程序 (netsh/tasklist/taskkill)
# 时，Windows 会为那个子进程新建一个控制台窗口。守护每 20 秒轮询一次，
# 于是屏幕上每 20 秒闪一下黑框。CREATE_NO_WINDOW 让子进程干脆不要窗口。
#
# 这个标志只有 Windows 有，取值缺失时退化成 0，不影响别的平台。
_NO_WINDOW = getattr(subprocess, "CREATE_NO_WINDOW", 0x08000000)


def _run_hidden(args: list[str], timeout: int) -> bytes:
    """跑一个控制台程序并拿回 stdout，全程不弹窗。失败返回空字节。"""
    try:
        return subprocess.run(
            args,
            capture_output=True,
            timeout=timeout,
            creationflags=_NO_WINDOW,
        ).stdout
    except (OSError, subprocess.SubprocessError):
        return b""


def _decode_console(raw: bytes) -> str:
    """控制台程序的输出编码跟代码页走，不能硬编码 GBK。

    猜错会静默返回空串，进而误判无线掉线并去动网卡，所以必须按顺序试。
    实测本机是 UTF-8；换台机器可能是 GBK。"""
    for encoding in ("utf-8", "gbk", "mbcs"):
        try:
            return raw.decode(encoding)
        except (UnicodeDecodeError, LookupError):
            continue
    return raw.decode("utf-8", errors="replace")


# ---------------------------------------------------------------- 无线链路


def _netsh(args: list[str]) -> str:
    return _decode_console(_run_hidden(["netsh"] + args, timeout=15))


def _parse_wlan_groups(raw: str) -> list[dict]:
    """把 netsh 输出按接口分组。键名随系统语言变化，所以认 ": " 分隔的
    "键 : 值" 形状，不认固定文案；但 SSID 与状态的值也可能本地化，
    值的匹配仍保留中英两份。"""
    groups = []
    current = None
    for line in raw.splitlines():
        if ":" not in line:
            continue
        key, _, value = line.partition(":")
        key, value = key.strip(), value.strip()
        if not key or not value:
            continue
        # 新接口块从名字行开始，例如 "名称    : WLAN" / "Name : WLAN"。
        if key in ("名称", "Name") and current is not None:
            groups.append(current)
            current = None
        if current is None:
            current = {}
        # 同组内后面的键覆盖前面的，保留该接口最后一次出现。
        current[key] = value
    if current is not None:
        groups.append(current)
    return groups


def _target_wlan_state(cfg: dict) -> dict:
    """netsh 输出里目标接口那一组。空输出或找不到都返回空 dict。"""
    raw = _netsh(["wlan", "show", "interfaces"])
    if not raw:
        return {}
    wanted = (cfg.get("wifi_interface") or "").strip().casefold()
    groups = _parse_wlan_groups(raw)
    if wanted:
        for group in groups:
            name = (group.get("名称") or group.get("Name") or "").strip().casefold()
            if name == wanted:
                return group
        return {}
    # 没配置接口名时，唯一接口或唯一带 SSID 的接口才可作为目标；多接口
    # 情况下不猜系统默认接口，避免误认其他无线接口。
    with_ssid = [g for g in groups if g.get("SSID")]
    if len(groups) == 1:
        return groups[0]
    if len(with_ssid) == 1:
        return with_ssid[0]
    return {}


# netsh 的接口状态值随系统语言变化，中英两份都认；其余 (关联中、断开中…) 是过渡态。
_WLAN_CONNECTED = ("已连接", "connected")
_WLAN_DISCONNECTED = ("已断开连接", "disconnected")


def wlan_connected(cfg: dict, linked: dict | None = None) -> bool:
    """目标无线是否连接 (SSID 与状态都来自目标接口那一组)。

    判定看 SSID 行，不看整段文本里是否出现过配置文件名:
    netsh 会把断开的接口也列出来,子串匹配会把断开当成连上。
    linked 参数允许调用者传入已经解析好的接口组避免重复跑 netsh。"""
    group = linked if linked is not None else _target_wlan_state(cfg)
    if not group:
        return False  # 拿不到输出或找不到目标接口，视为未连接
    ssid = (group.get("SSID") or "").strip()
    state = (group.get("状态") or group.get("State") or "").strip()
    if state not in _WLAN_CONNECTED:
        return False
    wanted = cfg.get("wifi_ssid") or cfg.get("wifi_profile", "")
    # 未指定目标 SSID 时，只要有链路就算连上。
    return not wanted or ssid == wanted.strip()


class _SocketAddress(ctypes.Structure):
    _fields_ = [("lpSockaddr", ctypes.c_void_p), ("iSockaddrLength", ctypes.c_int)]


class _UnicastAddress(ctypes.Structure):
    pass


_UnicastAddressPointer = ctypes.POINTER(_UnicastAddress)
_UnicastAddress._fields_ = [
    ("Length", wintypes.ULONG),
    ("Flags", wintypes.ULONG),
    ("Next", _UnicastAddressPointer),
    ("Address", _SocketAddress),
    ("PrefixOrigin", ctypes.c_int),
    ("SuffixOrigin", ctypes.c_int),
    ("DadState", ctypes.c_int),
    ("ValidLifetime", wintypes.ULONG),
    ("PreferredLifetime", wintypes.ULONG),
    ("LeaseLifetime", wintypes.ULONG),
    ("OnLinkPrefixLength", ctypes.c_ubyte),
]


class _AdapterAddress(ctypes.Structure):
    pass


_AdapterAddressPointer = ctypes.POINTER(_AdapterAddress)
_AdapterAddress._fields_ = [
    ("Length", wintypes.ULONG),
    ("IfIndex", wintypes.ULONG),
    ("Next", _AdapterAddressPointer),
    ("AdapterName", ctypes.c_char_p),
    ("FirstUnicastAddress", _UnicastAddressPointer),
    ("FirstAnycastAddress", ctypes.c_void_p),
    ("FirstMulticastAddress", ctypes.c_void_p),
    ("FirstDnsServerAddress", ctypes.c_void_p),
    ("DnsSuffix", wintypes.LPWSTR),
    ("Description", wintypes.LPWSTR),
    ("FriendlyName", wintypes.LPWSTR),
    ("PhysicalAddress", ctypes.c_ubyte * 8),
    ("PhysicalAddressLength", wintypes.ULONG),
    ("Flags", wintypes.ULONG),
    ("Mtu", wintypes.ULONG),
    ("IfType", wintypes.ULONG),
    ("OperStatus", wintypes.ULONG),
]


def _adapter_ipv4_addresses() -> list[tuple[str, int, str]]:
    """GetAdaptersAddresses(AF_INET) -> (友好名称, IfIndex, 有效 IPv4)。"""
    get_adapters = ctypes.windll.iphlpapi.GetAdaptersAddresses
    get_adapters.argtypes = [
        wintypes.ULONG,
        wintypes.ULONG,
        ctypes.c_void_p,
        _AdapterAddressPointer,
        ctypes.POINTER(wintypes.ULONG),
    ]
    get_adapters.restype = wintypes.ULONG
    size = wintypes.ULONG(15000)
    buffer = ctypes.create_string_buffer(size.value)
    result = get_adapters(2, 0, None, ctypes.cast(buffer, _AdapterAddressPointer), ctypes.byref(size))
    if result == 111:  # ERROR_BUFFER_OVERFLOW
        buffer = ctypes.create_string_buffer(size.value)
        result = get_adapters(2, 0, None, ctypes.cast(buffer, _AdapterAddressPointer), ctypes.byref(size))
    if result != 0:
        raise OSError(result, "GetAdaptersAddresses(AF_INET) failed")

    found = []
    adapter = ctypes.cast(buffer, _AdapterAddressPointer)
    while adapter:
        item = adapter.contents
        if item.OperStatus == 1 and item.IfType == 71 and item.IfIndex:
            address = item.FirstUnicastAddress
            while address:
                unicast = address.contents
                sockaddr = unicast.Address.lpSockaddr
                # 只用 DAD 已通过且未过期的地址，排除 DHCP 过渡态/重复地址。
                if (
                    unicast.DadState == 4
                    and unicast.ValidLifetime > 0
                    and sockaddr
                    and unicast.Address.iSockaddrLength >= 16
                ):
                    raw = ctypes.string_at(sockaddr, 16)
                    if struct.unpack_from("=H", raw)[0] == socket.AF_INET:
                        octets = raw[4:8]
                        if (
                            0 < octets[0] < 224
                            and octets[0] != 127
                            and not (octets[0] == 169 and octets[1] == 254)
                        ):
                            ip = socket.inet_ntoa(octets)
                            found.append((item.FriendlyName or "", int(item.IfIndex), ip))
                address = address.contents.Next
        adapter = item.Next
    return found


def _no_ipv4_detail(cfg: dict) -> str:
    # 无线恢复按这句判定“连着目标却没有 IPv4”，改文案时两边一起变。
    return "目标无线接口 %s 没有有效 IPv4" % cfg.get("wifi_interface")


def campus_binding(cfg: dict, linked=None) -> tuple[str, int, str]:
    """返回目标校园网接口的有效 IPv4 与 ifIndex；不可用时返回原因且不请求。"""
    if isinstance(linked, bool):
        if not linked:
            return "", 0, "未连接目标无线 %s" % (cfg.get("wifi_ssid") or "")
    else:
        group = linked if linked is not None else _target_wlan_state(cfg)
        if not wlan_connected(cfg, linked=group):
            return "", 0, "未连接目标无线 %s" % (cfg.get("wifi_ssid") or "")

    wanted = (cfg.get("wifi_interface") or "").strip().casefold()
    if not wanted:
        return "", 0, "未配置目标无线接口名称"
    try:
        adapters = _adapter_ipv4_addresses()
    except (OSError, AttributeError) as exc:
        return "", 0, "无法枚举网络接口: %s" % exc
    for name, if_index, ip in adapters:
        if name.strip().casefold() == wanted:
            return ip, if_index, ""
    return "", 0, _no_ipv4_detail(cfg)


# ---------------------------------------------------------------- 无线恢复
#
# 守护与「登录 / 修复网络」只在两种局面下动 WLAN，其余一律只等待：
# - 目标接口已断开：先扫描，目标 SSID 在可见列表里才用配置文件连接。
#   校园网定期维护会断开 Campus-WiFi，Windows 通常 1-2 分钟内自己连回；
#   2026-09-06、11-01 两次断开后几个小时没有再试，直到人工连接。
# - 连着目标 SSID 却没有有效 IPv4：对同一配置文件再连一次，重新关联、重走 DHCP。
#   11-01 09:18 漫游后续租失败就卡在这里，重启后立即拿到地址。实测连着时再连
#   一次只断开约 0.6 秒，回到同一 AP、同一 IPv4，门户会话不掉。
# 连着别的网络 (手机热点等)、正在连接、接口不存在或被禁用时不动。用户本次开机
# 手动断开过目标接口时守护不连回；修复按钮 (force=True) 照样连。

WLAN_DOWN_GRACE_S = 30  # 断开后先等 Windows 自己连回
WLAN_RENEW_AFTER_S = 20  # 给正常 DHCP 留出时间；续租不会推迟原有的无线重连
WLAN_NOIP_GRACE_S = 60  # DHCP 正常几秒内完成；也是两次重新连接的最小间隔
# 守护的节奏：(进入该局面后先等多久, 连续重试的退避上限)，秒。
_WLAN_PACE = {"disconnected": (WLAN_DOWN_GRACE_S, 120), "no_ip": (WLAN_NOIP_GRACE_S, 300)}
WLAN_SCAN_SETTLE_S = 4  # WlanScan 是异步的；11-01 断开后实测 1.8 秒内可见网络从 7 个变成 33 个
WLAN_IPV4_WAIT_S = 20  # 发出连接后等关联与 DHCP 的上限
WLAN_STARTUP_BUSY_WAIT_S = 90  # 登录计划任务可能比 WLAN 服务提前近一分钟启动
# WLAN-AutoConfig 事件 8003 的 ReasonCode：2 = 网络被用户断开。守护只发 connect，
# 对同一配置文件再连一次记的是 3 (用户想建立新连接)，不会被当成手动断开。
_USER_DISCONNECT_REASON = "2"
_SSID_LINE = re.compile(r"^[ \t]*SSID[ \t]+\d+[ \t]*:[ \t]*(.*?)[ \t]*$", re.M)
_PROFILE_ENTRY = re.compile(
    r"^[ \t]*(?:所有用户配置文件|当前用户配置文件|All User Profile|Current User Profile)[ \t]*:[ \t]*(.*?)[ \t]*$",
    re.M,
)
_PROFILE_MODE_LINE = re.compile(
    r"^[ \t]*(?:连接模式|Connection mode)[ \t]*:[ \t]*(.*?)[ \t]*$",
    re.M | re.I,
)
_WLAN_MODE_AUTO = ("自动连接", "connect automatically")
_WLAN_MODE_MANUAL = ("手动连接", "connect manually")
_EVENT = re.compile(r"<Event[ >].*?</Event>", re.S)
_EVENT_DATA = re.compile(r"<Data Name='(\w+)'>([^<]*)</Data>")
_GetTickCount64 = _KERNEL32.GetTickCount64
_GetTickCount64.restype = ctypes.c_ulonglong
_last_reassoc = float("-inf")  # 本进程上次对目标配置文件重新连接的时刻 (monotonic)


def _link_kind(cfg: dict, group: dict, linked: bool, detail: str) -> str:
    """waiting 时目标接口的局面。只有 disconnected 与 no_ip 会触发无线恢复。

    missing 找不到接口 (被禁用或 netsh 没有输出)；other 连着别的 SSID；busy 关联或
    断开中；unknown 连着目标但地址枚举出错或接口名没配，不能当作没有 IPv4 去重连。"""
    if not group:
        return "missing"
    if linked:
        return "no_ip" if detail == _no_ipv4_detail(cfg) else "unknown"
    state = (group.get("状态") or group.get("State") or "").strip()
    if state in _WLAN_DISCONNECTED:
        return "disconnected"
    if state in _WLAN_CONNECTED:
        return "other"
    return "busy"


def _pause(stop_event, seconds: float) -> bool:
    """睡 seconds 秒。守护传停止事件，收到停止就提前返回 True；界面传 None。"""
    if stop_event is None:
        time.sleep(seconds)
        return False
    return _sleep_or_stop(stop_event, seconds)


def _user_disconnected(group: dict) -> bool:
    """本次开机以来，目标接口最近一次断开是不是用户手动断开 (8003, ReasonCode 2)。

    开机前的断开不算，重启后 Windows 自己也会自动连。读不到日志按否处理：
    宁可连回，也不让守护因为读不到日志就再也不连。"""
    guid = (group.get("GUID") or "").strip().strip("{}").lower()
    query = "*[System[(EventID=8003) and TimeCreated[timediff(@SystemTime) <= %d]]]" % _GetTickCount64()
    raw = _decode_console(
        _run_hidden(
            [
                "wevtutil", "qe", "Microsoft-Windows-WLAN-AutoConfig/Operational",
                "/q:" + query, "/c:10", "/rd:true", "/f:xml",
            ],
            timeout=15,
        )
    )
    for event in _EVENT.findall(raw):
        data = dict(_EVENT_DATA.findall(event))
        if guid and data.get("InterfaceGuid", "").strip("{}").lower() != guid:
            continue
        return data.get("ReasonCode") == _USER_DISCONNECT_REASON
    return False


def _wlan_connected_automatically(group: dict) -> bool:
    """本次开机以来，目标接口当前连接的 Wi-Fi 是不是 Windows 自动连上的 (8001)。

    只认明确的自动连接；手动连接、事件缺失或无法判定一律返回 False，
    防止把用户手动切过去的手机热点或其他网络抢回校园网。"""
    guid = (group.get("GUID") or "").strip().strip("{}").lower()
    ssid = (group.get("SSID") or "").strip()
    if not ssid:
        return False
    query = "*[System[(EventID=8001) and TimeCreated[timediff(@SystemTime) <= %d]]]" % _GetTickCount64()
    raw = _decode_console(
        _run_hidden(
            [
                "wevtutil", "qe", "Microsoft-Windows-WLAN-AutoConfig/Operational",
                "/q:" + query, "/c:10", "/rd:true", "/f:xml",
            ],
            timeout=15,
        )
    )
    for event in _EVENT.findall(raw):
        data = dict(_EVENT_DATA.findall(event))
        if guid and data.get("InterfaceGuid", "").strip("{}").lower() != guid:
            continue
        if (data.get("SSID") or "").strip() != ssid:
            return False
        mode = (data.get("ConnectionMode") or "").strip().casefold()
        if "手动" in mode or "manual" in mode:
            return False
        return "自动连接" in mode or "automatic" in mode
    return False


def _wlan_profiles(cfg: dict) -> list[str]:
    iface = (cfg.get("wifi_interface") or "").strip()
    if not iface:
        return []
    raw = _netsh(["wlan", "show", "profiles", "interface=%s" % iface])
    return [name.strip() for name in _PROFILE_ENTRY.findall(raw) if name.strip()]


def _wlan_profile_mode(cfg: dict) -> str:
    iface = (cfg.get("wifi_interface") or "").strip()
    profile = (cfg.get("wifi_profile") or "").strip()
    if not iface or not profile:
        return ""
    raw = _netsh(["wlan", "show", "profile", "name=%s" % profile, "interface=%s" % iface])
    match = _PROFILE_MODE_LINE.search(raw)
    if not match:
        return ""
    value = match.group(1).strip().casefold()
    if value in _WLAN_MODE_AUTO:
        return "auto"
    if value in _WLAN_MODE_MANUAL:
        return "manual"
    return ""


def _netsh_exec(args: list[str]) -> tuple[int, str]:
    try:
        done = subprocess.run(["netsh"] + args, capture_output=True, timeout=15, creationflags=_NO_WINDOW)
    except (OSError, subprocess.SubprocessError) as exc:
        return -1, str(exc)
    return done.returncode, _decode_console(done.stdout + done.stderr).strip()


def ensure_wifi_profile_auto(cfg: dict) -> tuple[bool, str]:
    """确保目标无线配置文件在 Windows 中处于「自动连接」且优先级排第一位。

    仅在确实不是自动连接或未置顶时才写回，已满足时不产生修改。"""
    if not cfg.get("wifi_autoconnect", True) or not cfg.get("wifi_profile_auto", True):
        return False, ""
    iface = (cfg.get("wifi_interface") or "").strip()
    profile = (cfg.get("wifi_profile") or "").strip()
    if not iface or not profile:
        return False, ""
    mode = _wlan_profile_mode(cfg)
    profiles = _wlan_profiles(cfg)
    if not mode and profile not in profiles:
        return False, ""

    changes = []
    errors = []
    if mode == "manual":
        code, out = _netsh_exec(
            ["wlan", "set", "profileparameter", "name=%s" % profile, "interface=%s" % iface, "connectionmode=auto"]
        )
        if code == 0:
            changes.append("自动连接")
        else:
            errors.append("设为自动连接失败(%s)" % (out or code))
    if profiles and profile in profiles and profiles[0] != profile:
        code, out = _netsh_exec(
            ["wlan", "set", "profileorder", "name=%s" % profile, "interface=%s" % iface, "priority=1"]
        )
        if code == 0:
            changes.append("优先级置顶")
        else:
            errors.append("置顶优先级失败(%s)" % (out or code))

    parts = []
    if changes:
        parts.append("已将 %s 设为%s" % (profile, "并".join(changes)))
    if errors:
        parts.append("%s 配置调整异常: %s" % (profile, "; ".join(errors)))
    return bool(changes), "；".join(parts)


def _wlan_scan(group: dict) -> bool:
    """让 WLAN 服务立即扫描一轮 (WlanScan)。不扫的话 netsh 列的是旧缓存。"""
    try:
        target = (ctypes.c_ubyte * 16).from_buffer_copy(uuid.UUID(group.get("GUID") or "").bytes_le)
        api = ctypes.WinDLL("wlanapi")
    except (OSError, ValueError):
        return False
    api.WlanOpenHandle.argtypes = [
        wintypes.DWORD, ctypes.c_void_p, ctypes.POINTER(wintypes.DWORD), ctypes.POINTER(wintypes.HANDLE)
    ]
    api.WlanOpenHandle.restype = wintypes.DWORD
    api.WlanScan.argtypes = [wintypes.HANDLE, ctypes.c_void_p, ctypes.c_void_p, ctypes.c_void_p, ctypes.c_void_p]
    api.WlanScan.restype = wintypes.DWORD
    api.WlanCloseHandle.argtypes = [wintypes.HANDLE, ctypes.c_void_p]
    api.WlanCloseHandle.restype = wintypes.DWORD
    version = wintypes.DWORD()
    handle = wintypes.HANDLE()
    if api.WlanOpenHandle(2, None, ctypes.byref(version), ctypes.byref(handle)) != 0:
        return False
    try:
        return api.WlanScan(handle, ctypes.byref(target), None, None, None) == 0
    finally:
        api.WlanCloseHandle(handle, None)


def _visible_ssids(cfg: dict) -> set[str]:
    """目标接口当前可见的 SSID。无线电关闭或接口不存在时 netsh 照样返回 0，这里得到空集。"""
    raw = _netsh(["wlan", "show", "networks", "interface=%s" % cfg.get("wifi_interface")])
    # netsh 行尾是 \r\n，名字要去掉行尾的 \r，否则 "Campus-WiFi\r" 永远对不上 (11-01 实测)。
    return {name.strip() for name in _SSID_LINE.findall(raw) if name.strip()}


def _wlan_connect(cfg: dict) -> tuple[int, str]:
    """用目标配置文件发起连接。netsh 只把请求交给 WLAN 服务，结果要另外等。"""
    args = [
        "netsh", "wlan", "connect",
        "name=%s" % cfg.get("wifi_profile"),
        "ssid=%s" % (cfg.get("wifi_ssid") or cfg.get("wifi_profile")),
        "interface=%s" % cfg.get("wifi_interface"),
    ]
    try:
        done = subprocess.run(args, capture_output=True, timeout=15, creationflags=_NO_WINDOW)
    except (OSError, subprocess.SubprocessError) as exc:
        return -1, str(exc)
    return done.returncode, _decode_console(done.stdout + done.stderr).strip()


def _wait_ipv4(cfg: dict, stop_event) -> str:
    deadline = time.monotonic() + WLAN_IPV4_WAIT_S
    while True:
        ip, _, _ = campus_binding(cfg)
        if ip or time.monotonic() >= deadline or _pause(stop_event, 1):
            return ip


def wlan_recover(
    cfg: dict, force: bool = False, stop_event=None, allow_switch: bool = False
) -> tuple[bool, str]:
    """按本节开头的规则把目标接口带回目标 SSID。返回 (是否发出了连接, 说明)。

    force=False 是守护，尊重本次开机的手动断开；force=True 是用户点了修复。
    allow_switch=True 时才允许在目标 SSID 确实可见的前提下从别的 Wi-Fi 切换过来
    (守护仅在启动首轮且确认当前连接是 Windows 自动连接而非用户手动选择时使用)。"""
    global _last_reassoc
    ssid = (cfg.get("wifi_ssid") or cfg.get("wifi_profile") or "").strip()
    if not ssid or not cfg.get("wifi_profile") or not cfg.get("wifi_interface"):
        return False, "没有配置目标无线或接口，不自动连接"
    group = _target_wlan_state(cfg)
    linked = wlan_connected(cfg, linked=group)
    ip, _, detail = campus_binding(cfg, linked=linked)
    if ip:
        return False, ""
    kind = _link_kind(cfg, group, linked, detail)
    if kind == "no_ip":
        if time.monotonic() - _last_reassoc < WLAN_NOIP_GRACE_S:
            return False, "刚重新连接过 %s，等待分配 IPv4" % ssid
        _last_reassoc = time.monotonic()
        verb = "重新连接"
    elif kind in ("disconnected", "other"):
        other = group.get("SSID") if kind == "other" else None
        if kind == "other" and (not allow_switch or not other):
            return False, f"WLAN 连着 {other or '其他网络'}，不切换到 {ssid}"
        if not force and _user_disconnected(group):
            return False, "WLAN 本次开机被手动断开，守护不自动连回；需要时点「登录 / 修复网络」"
        if other and not force and not _wlan_connected_automatically(group):
            return False, f"WLAN 连着手动选择或来源未知的 {other}，不切换到 {ssid}"
        _wlan_scan(group)
        if _pause(stop_event, WLAN_SCAN_SETTLE_S):
            return False, ""
        if ssid not in _visible_ssids(cfg):
            if other:
                return False, f"WLAN 连着 {other}，未扫描到 {ssid}，保持当前网络"
            return False, f"没有扫描到 {ssid}，继续等待"
        # 扫描耗时数秒，期间手动选热点或断开时，不用过期快照发 connect。
        fresh = _target_wlan_state(cfg)
        if (_link_kind(cfg, fresh, wlan_connected(cfg, linked=fresh), "") != kind
                or fresh.get("GUID") != group.get("GUID") or fresh.get("SSID") != group.get("SSID")
                or (not force and (_user_disconnected(fresh) or (other and not _wlan_connected_automatically(fresh))))):
            return False, "扫描期间无线状态变化，保留当前连接"
        verb = f"从 {other} 切换到" if other else "连接"
    elif kind == "busy":
        return False, "WLAN 正在关联或断开，稍后再看"
    elif kind == "missing":
        return False, "找不到无线接口 %s (可能被禁用)，不处理" % cfg.get("wifi_interface")
    else:
        return False, ""
    code, output = _wlan_connect(cfg)
    if code != 0:
        return True, "%s %s 失败: %s" % (verb, ssid, output or code)
    ip = _wait_ipv4(cfg, stop_event)
    if ip:
        return True, "已%s %s ip=%s" % (verb, ssid, ip)
    if wlan_connected(cfg):
        return True, "已%s %s，%d 秒内还没拿到 IPv4" % (verb, ssid, WLAN_IPV4_WAIT_S)
    return True, "%s %s 没有成功，稍后再试" % (verb, ssid)


def _dhcp_enabled(group: dict) -> bool:
    """仅查询目标网卡，读不到时不主动续租。"""
    try:
        guid = uuid.UUID(group.get("GUID") or "")
        key = rf"SYSTEM\CurrentControlSet\Services\Tcpip\Parameters\Interfaces\{{{guid}}}"
        with winreg.OpenKey(winreg.HKEY_LOCAL_MACHINE, key) as handle:
            return winreg.QueryValueEx(handle, "EnableDHCP")[0] == 1
    except (OSError, ValueError):
        return False


def _renew_campus_ipv4(cfg: dict) -> None:
    """仅守护调用。ipconfig 支持通配符，必须核对实际接口名、SSID 和实时地址。"""
    iface = (cfg.get("wifi_interface") or "").strip()
    target = (cfg.get("wifi_ssid") or cfg.get("wifi_profile") or "").strip()
    if not iface or not target or iface.startswith(("/", "-")) or "*" in iface or "?" in iface:
        return
    group = _target_wlan_state(cfg)
    name = group.get("名称") or group.get("Name") or ""
    if name.casefold() != iface.casefold() or not wlan_connected(cfg, linked=group) or not _dhcp_enabled(group):
        return
    ip, _, detail = campus_binding(cfg, linked=group)
    if ip or detail != _no_ipv4_detail(cfg):
        return
    cmd = Path(os.environ["SystemRoot"]) / "System32" / "ipconfig.exe"
    log("目标无线持续无地址，尝试 DHCP 续租")
    try:
        result = subprocess.run(
            [str(cmd), "/renew", iface], stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL,
            stderr=subprocess.DEVNULL, timeout=8, creationflags=_NO_WINDOW, check=False,
        )
    except subprocess.TimeoutExpired:
        log("DHCP 续租命令超时，继续检查地址")
    except OSError as exc:
        log(f"DHCP 续租命令失败：{type(exc).__name__}")
    else:
        if result.returncode:
            log(f"DHCP 续租命令失败：退出码 {result.returncode}")
    # 即使返回码为 0 也不算成功，以主循环下一次读取的地址和外网探测为准。


class _WlanWatch:
    """守护的无线恢复节奏。同一段故障里先给 Windows 自己恢复的时间，再按退避重试；
    拿到 IPv4、连上别的网络或只剩门户不可达时，这段故障才算结束、从头计。"""

    def __init__(self) -> None:
        self.reset()

    def reset(self) -> None:
        self.kind = ""
        self.tries = 0
        self.due = 0.0
        self.said = ""
        self.renew_at = 0.0
        self.renewed = False

    def step(self, cfg: dict, current: dict, stop_event=None) -> float | None:
        """处理一次健康结果，到点就恢复无线。返回多少秒后该复查，没有待办返回 None。"""
        if current.get("state") != "waiting" or current.get("link") in ("other", "portal"):
            self.reset()
            return None
        kind = current.get("link") or ""
        pace = _WLAN_PACE.get(kind)
        if pace is None or not cfg.get("wifi_autoconnect", True):
            # 关联中、接口不见了等过渡局面：不动，也不清零已有的退避。
            self.kind = kind
            return None
        grace, cap = pace
        now = time.monotonic()
        if kind != self.kind:
            self.kind = kind
            self.due = max(self.due, now + grace)
            if kind == "no_ip":
                self.renew_at = now + WLAN_RENEW_AFTER_S
        if now < self.due:
            if kind != "no_ip":
                return self.due - now
            if not self.renewed and cfg.get("wifi_dhcp_renew", True) and now >= self.renew_at:
                self.renewed = True
                _renew_campus_ipv4(cfg)
                return 0.0
            # DHCP 在退避期间也可能成功。只加快本地复查，不加快重连或认证。
            return min(5.0, self.due - now)
        acted, message = wlan_recover(cfg, stop_event=stop_event)
        if message and message != self.said:
            log(message)
            self.said = message
        self.tries += 1
        self.due = time.monotonic() + min(cap, grace * 2 ** min(self.tries, 6))
        # 发出过连接返回 0：守护马上复查，连上后可能还要门户认证。
        return 0.0 if acted else self.due - time.monotonic()


def _startup_wlan_select(cfg: dict, stop_event) -> None:
    """先等无线服务就绪，再选网。这里只看本地链路，门户与外网由主循环检查一次。"""
    if not cfg.get("wifi_autoconnect", True):
        return
    deadline = time.monotonic() + WLAN_STARTUP_BUSY_WAIT_S
    while True:
        group = _target_wlan_state(cfg)
        linked = wlan_connected(cfg, linked=group)
        kind = _link_kind(cfg, group, linked, "")
        if kind not in ("missing", "busy"):
            break
        if time.monotonic() >= deadline or _sleep_or_stop(stop_event, 2):
            return
    try:
        _, note = ensure_wifi_profile_auto(cfg)
        if note:
            log(note)
    except (OSError, ValueError, RuntimeError) as exc:
        log(f"检查目标无线配置出错: {exc}")

    if linked or (kind == "other" and not cfg.get("wifi_switch_on_startup", True)):
        return
    try:
        _, message = wlan_recover(cfg, stop_event=stop_event, allow_switch=kind == "other")
        if message:
            log(message)
    except (OSError, ValueError, RuntimeError) as exc:
        log(f"启动选网出错: {exc}")


# ---------------------------------------------------------------- 守护

# 单实例、判活与停止都靠内核对象，不靠 PID 文件。PID 文件会残留、被覆盖或
# 指向复用的 PID；旧版按它判活，判错一次就多起一份守护，之后几份守护同时
# 轮询、同一秒各自登录 (2026-10-29 起日志每条事件三连)。
# - 互斥量由守护主线程持有到退出。进程被强杀时内核把它标成 abandoned，
#   下一份守护照样拿得到，不会被死进程卡住。
# - 停止事件手动复位。守护每次睡眠都等它，停止请求立即生效。
# Local\ 是当前登录会话的命名空间，守护和界面都跑在用户自己的会话里。
DAEMON_MUTEX_NAME = "Local\\OMP.CampusNet.Daemon"
STOP_EVENT_NAME = "Local\\OMP.CampusNet.DaemonStop"
# 认领互斥量最多等这么久：界面判活会瞬间拿一下再放，不能把这一下当成另一份守护。
CLAIM_TIMEOUT_MS = 2000
# 停止请求等守护自行退出的上限，超时才按核实过的 PID 强制结束。
STOP_TIMEOUT_S = 20

_SYNCHRONIZE = 0x00100000
_MUTEX_MODIFY_STATE = 0x0001
_EVENT_MODIFY_STATE = 0x0002
_WAIT_OBJECT_0 = 0x00000000
_WAIT_ABANDONED = 0x00000080
_WAIT_TIMEOUT = 0x00000102
_ERROR_FILE_NOT_FOUND = 2

# 独立的 kernel32 实例：use_last_error 才能可靠取到 GetLastError，
# 在这里设 argtypes 也不影响 _KERNEL32 上的其他调用。
_K32 = ctypes.WinDLL("kernel32", use_last_error=True)


def _k32(name: str, restype, *argtypes):
    function = getattr(_K32, name)
    function.restype = restype
    function.argtypes = argtypes
    return function


_CreateMutexW = _k32("CreateMutexW", wintypes.HANDLE, ctypes.c_void_p, wintypes.BOOL, wintypes.LPCWSTR)
_OpenMutexW = _k32("OpenMutexW", wintypes.HANDLE, wintypes.DWORD, wintypes.BOOL, wintypes.LPCWSTR)
_ReleaseMutex = _k32("ReleaseMutex", wintypes.BOOL, wintypes.HANDLE)
_CreateEventW = _k32("CreateEventW", wintypes.HANDLE, ctypes.c_void_p, wintypes.BOOL, wintypes.BOOL, wintypes.LPCWSTR)
_OpenEventW = _k32("OpenEventW", wintypes.HANDLE, wintypes.DWORD, wintypes.BOOL, wintypes.LPCWSTR)
_SetEvent = _k32("SetEvent", wintypes.BOOL, wintypes.HANDLE)
_ResetEvent = _k32("ResetEvent", wintypes.BOOL, wintypes.HANDLE)
_WaitForSingleObject = _k32("WaitForSingleObject", wintypes.DWORD, wintypes.HANDLE, wintypes.DWORD)
_CloseHandle = _k32("CloseHandle", wintypes.BOOL, wintypes.HANDLE)


def write_pid() -> None:
    STATE_DIR.mkdir(parents=True, exist_ok=True)
    PID_PATH.write_text(str(os.getpid()), encoding="ascii")


def clear_pid() -> None:
    try:
        PID_PATH.unlink()
    except OSError:
        pass


def _read_pid_file() -> int | None:
    try:
        return int(PID_PATH.read_text(encoding="ascii").strip())
    except (ValueError, OSError):
        return None


def daemon_pid() -> int | None:
    """核实过命令行的守护 PID，只给强制结束用；判活用 daemon_running()。"""
    pid = _read_pid_file()
    if pid is None:
        return None

    # PID 会复用，不能因为 tasklist 的一行里碰巧出现同一串数字就去杀进程。
    # 只认命令行里明确运行本脚本 daemon 子命令的那个 Python 进程。
    script = str(Path(__file__).resolve()).lower()
    query = (
        "$p=Get-CimInstance Win32_Process -Filter \"ProcessId=%d\" "
        "-ErrorAction SilentlyContinue; if($p){$p.CommandLine}" % pid
    )
    command = _decode_console(
        _run_hidden(["powershell", "-NoProfile", "-Command", query], timeout=10)
    ).strip().lower()
    return pid if script in command and re.search(r"\bdaemon\b", command) else None


def _wait_daemon_exit(timeout_ms: int) -> bool:
    """等守护互斥量空出来。True = 没有存活的守护。"""
    handle = _OpenMutexW(_SYNCHRONIZE | _MUTEX_MODIFY_STATE, False, DAEMON_MUTEX_NAME)
    if not handle:
        # 名字不存在才算没有守护；拒绝访问说明它在，只是打不开。
        return ctypes.get_last_error() == _ERROR_FILE_NOT_FOUND
    try:
        result = _WaitForSingleObject(handle, timeout_ms)
        if result in (_WAIT_OBJECT_0, _WAIT_ABANDONED):
            # 只是看一眼，拿到就放。abandoned = 持有者已死，同样算没在跑。
            _ReleaseMutex(handle)
            return True
        return False
    finally:
        _CloseHandle(handle)


def daemon_running() -> bool:
    """互斥量有活的持有者就是守护在跑。不起子进程，界面线程可直接调用。"""
    return not _wait_daemon_exit(0)


def _claim_daemon_slot():
    """拿到单实例互斥量就返回句柄 (由调用线程持有到退出)，已有守护返回 None。"""
    handle = _CreateMutexW(None, False, DAEMON_MUTEX_NAME)
    if not handle:
        return None
    if _WaitForSingleObject(handle, CLAIM_TIMEOUT_MS) in (_WAIT_OBJECT_0, _WAIT_ABANDONED):
        return handle
    _CloseHandle(handle)
    return None


def _release_daemon_slot(handle) -> None:
    _ReleaseMutex(handle)
    _CloseHandle(handle)


def _sleep_or_stop(event, seconds: float) -> bool:
    """睡 seconds 秒，期间收到停止请求就提前返回 True。

    每片最多 1 秒，控制台下 Ctrl+C 仍能及时生效。"""
    deadline = time.monotonic() + max(0.0, seconds)
    while True:
        remaining = deadline - time.monotonic()
        result = _WaitForSingleObject(event, int(max(0.0, min(remaining, 1.0)) * 1000))
        if result == _WAIT_OBJECT_0:
            return True
        if result != _WAIT_TIMEOUT:
            # 事件不可用就退回普通睡眠，守护照常工作，停止靠超时后的强制结束。
            time.sleep(max(0.0, remaining))
            return False
        if remaining <= 1.0:
            return False


def _detach_stdio() -> None:
    """切断从启动者继承来的标准流。

    守护是长期进程。如果它一直攥着启动者的 stdout 句柄，之后任何
    capture_output 的调用 (比如 stop 命令) 都要等这个管道的所有持有者
    关闭，于是 stop 会一直挂到超时。把三个流指到 NUL 即可解开。
    日志本来就单独写文件，不依赖 stdout。"""
    try:
        null_in = os.open(os.devnull, os.O_RDONLY)
        null_out = os.open(os.devnull, os.O_WRONLY)
    except OSError:
        return
    for target, source in ((0, null_in), (1, null_out), (2, null_out)):
        try:
            os.dup2(source, target)
        except OSError:
            pass


def run_daemon(cfg: dict) -> None:
    # 无窗口启动时没有终端能显示异常，所以缺密码要落进日志，
    # 否则用户只看到守护"启动后立刻不见了"。
    try:
        password = read_password()
    except SystemExit as exc:
        log("守护无法启动: %s" % exc)
        raise
    slot = _claim_daemon_slot()
    if slot is None:
        # 已有守护在跑。不写 PID 文件、不轮询，原来那份不受影响。
        log("已有守护在运行，本次启动退出 pid=%d" % os.getpid())
        return
    stop_event = _CreateEventW(None, True, False, STOP_EVENT_NAME)
    if stop_event:
        # 上一份守护留下的停止信号不能把这一份当场停掉。
        _ResetEvent(stop_event)
    failures = 0
    previous_state = None
    last_reauth = 0.0
    stale_failures = 0
    wlan = _WlanWatch()
    try:
        _detach_stdio()
        write_pid()
        log(
            "守护启动 pid=%d 间隔=%ss 账号=%s 无线恢复=%s"
            % (os.getpid(), cfg["interval"], cfg["username"], "开" if cfg.get("wifi_autoconnect", True) else "关")
        )
        _startup_wlan_select(cfg, stop_event)
        quick_check_until = time.monotonic() + WLAN_NOIP_GRACE_S
        while not _sleep_or_stop(stop_event, 0):
            # 链路不可用 (未连目标 SSID / 无有效 IPv4 / 门户不可达) 时一律 waiting，
            # 不发 challenge/login/logout。WLAN 断开或连着目标却没有 IPv4 时由
            # _WlanWatch 按节奏连回目标 SSID；用户切到手机热点等其他网络时安静等待，
            # 不会把 WLAN 抢回校园网，也不会打断当前连接。
            current = health(cfg)
            state = current["state"]
            info = current["info"]
            try:
                pending = wlan.step(cfg, current, stop_event)
            except (OSError, ValueError, RuntimeError) as exc:
                log("无线恢复出错: %s" % exc)
                pending = None
            if pending == 0.0:
                # 刚发出连接，手里的健康结果已过时；稍等后重新判定，不按旧结果记日志。
                if _sleep_or_stop(stop_event, 1):
                    break
                continue
            if state == "stale":
                stale_failures += 1
            else:
                stale_failures = 0

            if state == "online":
                if previous_state != "online":
                    log(
                        "网络可用 本机ip=%s 门户ip=%s 账号=%s"
                        % (
                            current["ip_local"] or "?",
                            current["ip_portal"] or "?",
                            info.get("user_name", "?"),
                        )
                    )
                previous_state = "online"
                failures = 0
                if _sleep_or_stop(stop_event, cfg["interval"]):
                    break
                continue

            if state == "waiting":
                # 等待不新增认证失败次数，但保留此前失败的退避级别。
                waiting_key = ("waiting", current.get("link"))
                if previous_state != waiting_key:
                    log("链路不可用，等待恢复: %s" % (current.get("detail") or "?"))
                previous_state = waiting_key
                delay = min(cfg["backoff_max"], cfg["interval"] * (2 ** min(failures, 4)))
                # 首次 DHCP 往往只需几秒。加快本地检查，不提前重连、不加快认证重试。
                if current.get("link") in ("busy", "no_ip", "missing") and time.monotonic() < quick_check_until:
                    delay = min(delay, 2)
                if pending is not None:
                    # 无线恢复快到点时提前复查，不让认证退避拖住它。
                    delay = min(delay, max(1.0, pending))
                if _sleep_or_stop(stop_event, delay):
                    break
                continue

            previous_state = state
            try:
                if state == "stale":
                    threshold = max(1, int(cfg.get("stale_probe_failures", 3)))
                    if stale_failures < threshold:
                        log("门户在线但外网探测失败 %d/%d，暂不重建会话" % (stale_failures, threshold))
                        if _sleep_or_stop(stop_event, cfg["interval"]):
                            break
                        continue
                    gap = max(0, int(cfg.get("reauth_min_gap", 180)))
                    remaining = gap - (time.monotonic() - last_reauth)
                    if remaining > 0:
                        log("门户会话在线但外网不通，%ds 后再自愈" % int(remaining))
                        if _sleep_or_stop(stop_event, min(cfg["interval"], max(1, int(remaining)))):
                            break
                        continue
                    log(
                        "门户会话在线但外网不通，本机ip=%s 门户ip=%s，开始重建会话"
                        % (current["ip_local"] or "?", current["ip_portal"] or "?")
                    )
                    last_reauth = time.monotonic()
                else:
                    reason = info.get("error_msg") or info.get("error") or "unknown"
                    log("检测到未认证 (%s)，开始登录" % reason)

                repaired = repair(cfg, password, current=current)
                result = repaired.get("result") or {}

                accepted = login_accepted(result)
                if repaired["state"] == "online":
                    log("重连完成，外网已验证 ip=%s ac_id=%s" % (local_ip(cfg) or "?", cfg["ac_id"]))
                    failures = 0
                    previous_state = "online"
                    if _sleep_or_stop(stop_event, cfg["interval"]):
                        break
                    continue
                if repaired["state"] == "waiting":
                    log("链路不可用，等待恢复: %s" % (repaired.get("detail") or "?"))
                    previous_state = "waiting"
                    stale_failures = 0
                elif accepted:
                    log("门户接受认证，但外网仍不可用")
                else:
                    log("重连被拒: %s / %s" % (result.get("error"), result.get("error_msg")))
            except (urllib.error.URLError, OSError, ValueError, RuntimeError) as exc:
                log("链路不可用，等待恢复: %s" % exc)
                previous_state = "waiting"
                stale_failures = 0

            failures += 1
            delay = min(cfg["backoff_max"], cfg["interval"] * (2 ** min(failures, 4)))
            log("第 %d 次失败，%ds 后重试" % (failures, delay))
            if _sleep_or_stop(stop_event, delay):
                break
        log("守护已停止 pid=%d" % os.getpid())
    except KeyboardInterrupt:
        log("守护收到中断，退出")
    finally:
        # 先删 PID 文件再放互斥量：反过来的话，下一份守护可能刚写好
        # 自己的 PID 就被这里删掉。
        clear_pid()
        if stop_event:
            _CloseHandle(stop_event)
        _release_daemon_slot(slot)


def _request_stop(timeout: float) -> bool:
    """发停止信号并等守护退出。

    守护刚启动时会复位事件，所以等待期间每半秒补发一次。"""
    deadline = time.monotonic() + timeout
    while True:
        event = _OpenEventW(_EVENT_MODIFY_STATE, False, STOP_EVENT_NAME)
        if event:
            _SetEvent(event)
            _CloseHandle(event)
        remaining = deadline - time.monotonic()
        if _wait_daemon_exit(int(max(0.0, min(remaining, 0.5)) * 1000)):
            return True
        if remaining <= 0.5:
            return False


def stop_daemon() -> int:
    """只停本守护进程，不碰网卡、不动其他进程。

    先发停止信号让守护自己收尾；超时才强制结束核实过命令行的 PID。"""
    if not daemon_running():
        return 0
    if _request_stop(STOP_TIMEOUT_S):
        return 0
    pid = daemon_pid()
    if pid is not None:
        _run_hidden(["taskkill", "/PID", str(pid), "/F"], timeout=15)
        if _wait_daemon_exit(5000):
            log("守护未响应停止请求，已强制结束 pid=%d" % pid)
            return 0
    raise RuntimeError("守护没有退出，详见日志: %s" % LOG_PATH)

def cmd_status(cfg: dict) -> int:
    current = health(cfg)
    info = current["info"]
    pid = _read_pid_file() if daemon_running() else None
    labels = {
        "online": "在线",
        "stale": "会话陈旧 - 门户在线但外网不通",
        "offline": "离线",
        "waiting": "等待网络恢复",
    }
    print("门户       : %s" % cfg["host"])
    print("账号       : %s" % (cfg["username"] or "(未设置)"))
    print("网络状态   : %s" % labels[current["state"]])
    print("无线       : %s" % ("已连接 " + cfg["wifi_profile"] if current["wifi_ok"] else "未连接目标无线"))
    print("外网探测   : %s" % ("可用" if current["internet_ok"] else "不可用"))
    if current["state"] == "waiting":
        print("等待原因   : %s" % (current.get("detail") or "?"))
    if current["portal_ok"]:
        print("在线 IP    : %s" % (current["ip_portal"] or "?"))
        print("本机 IP    : %s" % (current["ip_local"] or "?"))
        print("套餐       : %s" % info.get("products_name", "?"))
        print("在线设备数 : %s" % info.get("online_device_total", "?"))
        used = info.get("sum_bytes")
        if isinstance(used, (int, float)):
            print("累计流量   : %.2f GB" % (used / 1000 ** 3))
    else:
        print("门户返回   : %s" % (info.get("error_msg") or info.get("error") or "?"))
    print("守护进程   : %s" % (("运行中 pid=%s" % (pid or "?")) if daemon_running() else "未运行"))
    print("密码       : %s" % ("已保存" if SECRET_PATH.exists() else "未保存"))
    print("ac_id      : %s" % cfg["ac_id"])
    print("日志       : %s" % LOG_PATH)
    return 0 if current["state"] == "online" else 1


def cmd_login(cfg: dict) -> int:
    _, profile_note = ensure_wifi_profile_auto(cfg)
    if profile_note:
        print(profile_note)
    current = health(cfg)
    if current["state"] == "waiting":
        # 手动修复：WLAN 断开、连着其他网络 (且目标可见) 或无 IPv4 时主动连回目标无线。
        acted, note = wlan_recover(cfg, force=True, allow_switch=True)
        if note:
            print(note)
        if acted:
            current = health(cfg)
    if current["state"] == "online":
        print("已经在线且外网可用，无需登录")
        return 0
    if current["state"] == "waiting":
        print("等待网络恢复: %s" % (current.get("detail") or "校园网链路暂不可达"))
        return 1
    password = read_password()
    result = repair(cfg, password, current=current)
    if result.get("state") == "online":
        log("手动登录成功 ip=%s ac_id=%s" % (result.get("ip_local") or "?", cfg["ac_id"]))
        print("登录成功，外网已验证")
        return 0
    if result.get("state") == "waiting":
        detail = result.get("detail") or "校园网链路暂不可达"
        print("等待网络恢复: %s" % detail)
        return 1
    response = result.get("result") or {}
    log("手动登录失败或外网未通: %s / %s" % (response.get("error"), response.get("error_msg")))
    print("门户返回: %s / %s" % (response.get("error"), response.get("error_msg")))
    print("登录未确认外网可用，请刷新状态")
    return 1


def cmd_logout(cfg: dict) -> int:
    # 断链时门户本来就不可达，不发注销请求。
    current = health(cfg)
    if current["state"] == "waiting":
        print("等待网络恢复，未发送注销: %s" % (current.get("detail") or "?"))
        return 1
    result = logout(cfg)
    ok = result.get("error") == "ok"
    log("手动注销: %s / %s" % (result.get("error"), result.get("error_msg", "")))
    print("注销%s: %s" % ("成功" if ok else "失败", result.get("error_msg") or result.get("error")))
    return 0 if ok else 1


def cmd_setpass(cfg: dict) -> int:
    import getpass

    current = cfg.get("username", "")
    prompt = "用户名" + (" [%s]" % current if current else "") + ": "
    entered = input(prompt).strip()
    username = entered or current
    if not username:
        print("用户名不能为空")
        return 1
    password = getpass.getpass("密码 (输入时不显示): ")
    if not password:
        print("密码不能为空")
        return 1
    cfg["username"] = username
    save_config(cfg)
    write_password(password)
    print("已保存。密码经 Windows DPAPI 加密，只有当前用户能解开。")

    print("立即验证一次登录...")
    current_health = health(cfg)
    if current_health["state"] == "online":
        print("当前已在线且外网可用，凭据留待掉线时使用。")
        return 0
    result = repair(cfg, password, current=current_health)
    if result.get("state") == "online":
        print("验证成功，已登录且外网可用。")
        return 0
    if result.get("state") == "waiting":
        print("等待网络恢复: %s" % (result.get("detail") or "校园网链路暂不可达"))
        return 1
    response = result.get("result") or {}
    print("验证失败或外网未通: %s / %s" % (response.get("error"), response.get("error_msg")))
    return 1


def main() -> int:
    if sys.platform != "win32":
        print("本脚本只在 Windows 上使用")
        return 2
    # 菜单批处理以 UTF-8 存盘并 chcp 65001，所以这里也输出 UTF-8。
    #
    # 不要照着 GetACP 走: 这台机器 GetACP 是 936，但控制台输出代码页
    # 是 65001 (系统开了 UTF-8 全球语言支持)，按 936 输出会变乱码。
    try:
        sys.stdout.reconfigure(encoding="utf-8", errors="replace")
        sys.stderr.reconfigure(encoding="utf-8", errors="replace")
    except (AttributeError, ValueError):
        pass

    parser = argparse.ArgumentParser(description="校园网 (深澜 Srun) 自动重连")
    parser.add_argument(
        "command",
        choices=["status", "login", "logout", "daemon", "stop", "setpass", "selftest"],
    )
    args = parser.parse_args()

    cfg = load_config()
    if not CONFIG_PATH.exists():
        save_config(cfg)

    if args.command == "status":
        return cmd_status(cfg)
    if args.command == "login":
        return cmd_login(cfg)
    if args.command == "logout":
        return cmd_logout(cfg)
    if args.command == "daemon":
        run_daemon(cfg)
        return 0
    if args.command == "stop":
        try:
            return stop_daemon()
        except RuntimeError as exc:
            print(exc)
            return 1
    if args.command == "setpass":
        return cmd_setpass(cfg)
    if args.command == "selftest":
        return selftest(cfg)
    return 2


def selftest(cfg: dict) -> int:
    """离线自检: 加密原语与门户接口连通性，不提交任何认证。"""
    failures = 0

    # 1. base64 变体: 用门户字母表解回标准值。
    import base64 as _b64

    std = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/"
    for sample in (b"", b"a", b"ab", b"abc", b"abcd", bytes(range(256))):
        got = b64_srun(sample)
        expect = _b64.b64encode(sample).decode("ascii").translate(
            str.maketrans(std, _B64_ALPHA)
        )
        if got != expect:
            print("FAIL base64 %r" % sample)
            failures += 1
    print("PASS base64 变体与标准分组一致 (仅字母表不同)")

    # 2. XXTEA: 空串短路，长度前缀，输出长度符合 4*(n+1)。
    if xxtea_encrypt("", "key") != b"":
        print("FAIL xxtea 空串")
        failures += 1
    blob = xxtea_encrypt('{"a":"b"}', "0123456789abcdef")
    if len(blob) % 4 != 0 or len(blob) != 4 * (len(_pack('{"a":"b"}', True))):
        print("FAIL xxtea 长度 %d" % len(blob))
        failures += 1
    if xxtea_encrypt("same", "k1") == xxtea_encrypt("same", "k2"):
        print("FAIL xxtea 密钥未参与运算")
        failures += 1
    print("PASS xxtea 长度前缀与密钥敏感性")

    # 3. HMAC-MD5 方向: token 必须是 key。
    token = "abc"
    if hmac_md5_hex("pw", token) != hmac.new(b"abc", b"pw", hashlib.md5).hexdigest():
        print("FAIL hmac 方向")
        failures += 1
    if hmac_md5_hex("pw", token) == hmac.new(b"pw", b"abc", hashlib.md5).hexdigest():
        print("FAIL hmac 参数写反")
        failures += 1
    print("PASS hmac-md5 以 token 为密钥")

    # 4. info 前缀。
    encoded = encode_user_info({"username": "u", "enc_ver": "srun_bx1"}, "tok")
    if not encoded.startswith("{SRBX1}"):
        print("FAIL info 前缀")
        failures += 1
    print("PASS info 前缀 {SRBX1}")

    # 5. 门户可达性与 challenge 接口 (只读,不提交认证)。
    #    链路不可用时不发任何请求,直接报告 waiting。
    ip, if_index, detail = campus_binding(cfg)
    if detail or not ip:
        print("SKIP 校园网链路不可用: %s" % (detail or "无有效 IPv4"))
    else:
        print("INFO 绑定接口 %s ifIndex=%d 本机 IPv4=%s" % (cfg.get("wifi_interface"), if_index, ip))
        try:
            # 先确认门户可达；10051 等传输错误时不再请求 challenge。
            info = user_info(cfg)
            data = _get_json(
                cfg,
                portal_url(cfg, "/cgi-bin/get_challenge", {"username": cfg["username"] or "probe", "ip": ip}),
            )
            if data.get("challenge"):
                print("PASS 门户 challenge 接口可达 (%s)" % data.get("srun_ver", "?"))
            else:
                print("FAIL challenge 无返回: %s" % data)
                failures += 1
            print(
                "INFO 当前认证状态: %s (%s)"
                % ("在线" if info.get("error") == "ok" else "离线", info.get("error_msg") or info.get("error"))
            )
        except (urllib.error.URLError, OSError, ValueError) as exc:
            print("FAIL 门户不可达: %s" % exc)
            failures += 1

    print("---- %s ----" % ("全部通过" if failures == 0 else "%d 项失败" % failures))
    return 0 if failures == 0 else 1


if __name__ == "__main__":
    raise SystemExit(main())
