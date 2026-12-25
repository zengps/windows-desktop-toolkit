import sys
import unittest
from pathlib import Path
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
import srun


CFG = dict(srun.DEFAULT_CONFIG, wifi_interface="WLAN", wifi_ssid="Campus-WiFi", wifi_profile="Campus-WiFi")
GUID = "00000000-0000-4000-8000-000000000042"
ON_TARGET = {"Name": "WLAN", "GUID": GUID, "State": "connected", "SSID": "Campus-WiFi"}
DOWN = {"Name": "WLAN", "GUID": GUID, "State": "disconnected"}
HOTSPOT = {"Name": "WLAN", "GUID": GUID, "State": "connected", "SSID": "OtherWiFi"}
CAMPUS_IP = [("WLAN", 6, "192.0.2.15")]


class LinkKindTests(unittest.TestCase):
    """health() 给 waiting 标出目标接口的局面；无线恢复只认 disconnected 与 no_ip。"""

    def link(self, group, addresses, cfg=CFG):
        with (
            patch.object(srun, "_target_wlan_state", return_value=group),
            patch.object(srun, "_adapter_ipv4_addresses", return_value=addresses),
            patch.object(srun, "internet_ok", side_effect=AssertionError("must not probe")),
            patch.object(srun, "is_online", side_effect=AssertionError("must not contact portal")),
        ):
            current = srun.health(cfg)
        self.assertEqual(current["state"], "waiting")
        return current["link"]

    def test_waiting_cases_are_told_apart(self):
        self.assertEqual(self.link(DOWN, []), "disconnected")
        self.assertEqual(self.link(ON_TARGET, []), "no_ip")
        # 连着手机热点并拿到了地址，仍是别的网络，不能当成没有 IPv4 去重连。
        self.assertEqual(self.link(HOTSPOT, [("WLAN", 6, "192.168.43.25")]), "other")
        self.assertEqual(self.link(dict(DOWN, State="associating"), []), "busy")
        self.assertEqual(self.link({}, []), "missing")

    def test_ip_lost_during_portal_probe_enters_dhcp_recovery_without_an_extra_poll(self):
        with (
            patch.object(srun, "_target_wlan_state", return_value=ON_TARGET),
            patch.object(srun, "_adapter_ipv4_addresses", side_effect=[CAMPUS_IP, []]),
            patch.object(srun, "internet_ok", return_value=False),
            patch.object(srun, "is_online", return_value=(False, {"error": "portal_unreachable"})),
        ):
            current = srun.health(CFG)
        self.assertEqual((current["state"], current["link"], current["ip_local"]), ("waiting", "no_ip", ""))

    def test_unconfigured_interface_never_counts_as_missing_ipv4(self):
        # 接口名没配时拿不到地址是配置问题；当成 no_ip 会反复重连一条好好的链路。
        self.assertEqual(self.link(ON_TARGET, CAMPUS_IP, cfg=dict(CFG, wifi_interface="")), "unknown")


class WlanRecoverTests(unittest.TestCase):
    """真实的判定逻辑；netsh、WlanScan、事件日志与时钟换成假的。"""

    def setUp(self):
        self.now = 1000.0
        self.state = {"group": dict(DOWN), "addresses": [], "visible": set()}
        self.lease = list(CAMPUS_IP)
        self.connects = []
        patcher = patch.multiple(
            srun,
            _target_wlan_state=lambda cfg: dict(self.state["group"]),
            _adapter_ipv4_addresses=lambda: list(self.state["addresses"]),
            _visible_ssids=lambda cfg: set(self.state["visible"]),
            _wlan_connect=self.fake_connect,
            _wlan_scan=lambda group: True,
            _user_disconnected=lambda group: False,
            _wlan_connected_automatically=lambda group: False,
            _pause=self.fake_pause,
            _last_reassoc=float("-inf"),
        )
        patcher.start()
        self.addCleanup(patcher.stop)
        clock = patch.object(srun.time, "monotonic", side_effect=lambda: self.now)
        clock.start()
        self.addCleanup(clock.stop)

    def fake_pause(self, stop_event, seconds):
        self.now += seconds
        return False

    def fake_connect(self, cfg):
        # 关联成功；DHCP 给不给地址由 self.lease 决定。
        self.connects.append(self.state["group"].get("State"))
        self.state["group"] = dict(ON_TARGET)
        self.state["addresses"] = list(self.lease)
        return 0, "ok"

    def test_never_switches_away_from_another_network(self):
        self.state["group"] = dict(HOTSPOT)
        self.state["addresses"] = [("WLAN", 6, "192.168.43.25")]
        self.state["visible"] = {"Campus-WiFi", "OtherWiFi"}
        acted, note = srun.wlan_recover(CFG, force=True)
        self.assertFalse(acted)
        self.assertEqual(self.connects, [])
        self.assertIn("OtherWiFi", note)

    def test_connects_only_once_the_target_is_visible(self):
        acted, _ = srun.wlan_recover(CFG)
        self.assertFalse(acted)
        self.assertEqual(self.connects, [])
        self.state["visible"] = {"Campus-WiFi", "OtherWiFi"}
        acted, note = srun.wlan_recover(CFG)
        self.assertTrue(acted)
        self.assertEqual(self.connects, ["disconnected"])
        self.assertIn("192.0.2.15", note)

    def test_daemon_respects_a_manual_disconnect_but_the_repair_button_does_not(self):
        self.state["visible"] = {"Campus-WiFi"}
        with patch.object(srun, "_user_disconnected", return_value=True):
            acted, note = srun.wlan_recover(CFG)
            self.assertFalse(acted)
            self.assertEqual(self.connects, [])
            self.assertIn("手动断开", note)
            acted, _ = srun.wlan_recover(CFG, force=True)
        self.assertTrue(acted)
        self.assertEqual(self.connects, ["disconnected"])

    def test_missing_ipv4_reassociates_at_most_once_a_minute(self):
        # 界面每个 interval 都重试修复；DHCP 一直不回时不能每次都断一下线。
        self.state["group"] = dict(ON_TARGET)
        self.lease = []
        acted, note = srun.wlan_recover(CFG, force=True)
        self.assertTrue(acted)
        self.assertIn("没拿到 IPv4", note)
        acted, _ = srun.wlan_recover(CFG, force=True)
        self.assertFalse(acted)
        self.now += srun.WLAN_NOIP_GRACE_S
        acted, _ = srun.wlan_recover(CFG, force=True)
        self.assertTrue(acted)
        self.assertEqual(self.connects, ["connected", "connected"])

    def test_startup_switch_moves_only_from_autoconnected_wifi_when_target_visible(self):
        self.state["group"] = dict(HOTSPOT)
        self.state["addresses"] = [("WLAN", 6, "192.168.43.25")]
        self.state["visible"] = {"Campus-WiFi", "OtherWiFi"}

        # 用户手动连上的其他 Wi-Fi，即使 allow_switch=True 守护也不切走。
        acted, note = srun.wlan_recover(CFG, force=False, allow_switch=True)
        self.assertFalse(acted)
        self.assertEqual(self.connects, [])
        self.assertIn("手动选择", note)

        # Windows 自动连上的其他 Wi-Fi，但不在校园 (目标不可见) 时保持原网不断开。
        self.state["visible"] = {"OtherWiFi"}
        with patch.object(srun, "_wlan_connected_automatically", return_value=True):
            acted, note = srun.wlan_recover(CFG, force=False, allow_switch=True)
            self.assertFalse(acted)
            self.assertEqual(self.connects, [])
            self.assertIn("保持当前网络", note)

            # 本次开机手动断开过目标接口时也不自动切回。
            self.state["visible"] = {"Campus-WiFi", "OtherWiFi"}
            with patch.object(srun, "_user_disconnected", return_value=True):
                acted, _ = srun.wlan_recover(CFG, force=False, allow_switch=True)
                self.assertFalse(acted)
                self.assertEqual(self.connects, [])

            # Windows 自动连上了其他 Wi-Fi 且目标可见：允许切回一次。
            acted, note = srun.wlan_recover(CFG, force=False, allow_switch=True)
            self.assertTrue(acted)
            self.assertEqual(self.connects, ["connected"])
            self.assertIn("从 OtherWiFi 切换到 Campus-WiFi", note)

    def test_manual_hotspot_selection_during_scan_wins(self):
        self.state["visible"] = {"Campus-WiFi", "OtherWiFi"}
        with patch.object(srun, "_target_wlan_state", side_effect=[DOWN, HOTSPOT]):
            acted, _ = srun.wlan_recover(CFG)
        self.assertFalse(acted)
        self.assertEqual(self.connects, [])

    def test_manual_repair_switches_only_when_target_is_visible(self):
        self.state["group"] = dict(HOTSPOT)
        self.state["addresses"] = [("WLAN", 6, "192.168.43.25")]
        self.state["visible"] = {"OtherWiFi"}
        acted, note = srun.wlan_recover(CFG, force=True, allow_switch=True)
        self.assertFalse(acted)
        self.assertEqual(self.connects, [])
        self.assertIn("保持当前网络", note)

        self.state["visible"] = {"Campus-WiFi", "OtherWiFi"}
        acted, note = srun.wlan_recover(CFG, force=True, allow_switch=True)
        self.assertTrue(acted)
        self.assertEqual(self.connects, ["connected"])
        self.assertIn("192.0.2.15", note)


# 11-01 实测的 netsh 输出：行尾是 \r\n，键名中英混排，隐藏网络的 SSID 为空。
NETSH_NETWORKS = (
    " \r\n接口名称 : WLAN \r\n当前有 3 个网络可见。 \r\n\r\n"
    "SSID 1 : 409_5G\r\n    Network type            : 结构\r\n    身份验证                : WPA2 - 个人\r\n\r\n"
    "SSID 2 : \r\n    Network type            : 结构\r\n    身份验证                : WPA2 - 个人\r\n\r\n"
    "SSID 3 : Campus-WiFi\r\n    Network type            : 结构\r\n    身份验证                : 开放式\r\n"
)


class VisibleSsidTests(unittest.TestCase):
    def test_parses_real_netsh_output(self):
        # 行尾的 \r 留在名字里时，Campus-WiFi 明明可见也判成“没有扫描到”，断开后一直不连。
        with patch.object(srun, "_netsh", return_value=NETSH_NETWORKS):
            self.assertEqual(srun._visible_ssids(CFG), {"409_5G", "Campus-WiFi"})


def event(guid, reason):
    return (
        "<Event xmlns='http://schemas.microsoft.com/win/2004/08/events/event'><System><EventID>8003</EventID>"
        "</System><EventData><Data Name='InterfaceGuid'>{%s}</Data><Data Name='ProfileName'>Campus-WiFi</Data>"
        "<Data Name='Reason'>网络被用户断开。</Data><Data Name='ReasonCode'>%s</Data></EventData></Event>"
        % (guid, reason)
    )


class ManualDisconnectTests(unittest.TestCase):
    """wevtutil /rd:true 新的在前；只看目标接口最近一次断开。"""

    def user_disconnected(self, *events):
        with patch.object(srun, "_run_hidden", return_value="".join(events).encode("utf-8")):
            return srun._user_disconnected(DOWN)

    def test_latest_disconnect_of_the_target_interface_decides(self):
        other = "00000000-0000-0000-0000-000000000001"
        self.assertTrue(self.user_disconnected(event(other, 0), event(GUID, 2)))
        self.assertFalse(self.user_disconnected(event(GUID, 0), event(GUID, 2)))
        self.assertFalse(self.user_disconnected(event(GUID, 3)))
        self.assertFalse(self.user_disconnected())


def waiting(link):
    return {"state": "waiting", "link": link}


class WatchPacingTests(unittest.TestCase):
    """守护节奏：先给 Windows 时间，再退避；同一段故障里来回抖动不重新计时。"""

    def setUp(self):
        self.now = 1000.0
        self.calls = []
        patcher = patch.multiple(srun, wlan_recover=self.fake_recover, log=lambda message: None)
        patcher.start()
        self.addCleanup(patcher.stop)
        clock = patch.object(srun.time, "monotonic", side_effect=lambda: self.now)
        clock.start()
        self.addCleanup(clock.stop)
        self.watch = srun._WlanWatch()

    def fake_recover(self, cfg, force=False, stop_event=None):
        self.calls.append(self.now)
        return False, "没有扫描到 Campus-WiFi，继续等待"

    def step(self, current, cfg=CFG):
        return self.watch.step(cfg, current)

    def test_long_outage_backs_off_and_flapping_does_not_restart_it(self):
        self.assertEqual(self.step(waiting("disconnected")), srun.WLAN_DOWN_GRACE_S)
        self.now += srun.WLAN_DOWN_GRACE_S
        self.step(waiting("disconnected"))
        self.assertEqual(self.calls, [1030.0])
        # Windows 自己在试，接口在关联中与断开之间来回；退避不能因此清零或推后重来。
        self.now += 10
        self.assertIsNone(self.step(waiting("busy")))
        self.assertGreater(self.step(waiting("disconnected")), 0)
        self.now = 1090.0
        self.step(waiting("disconnected"))
        self.now += 60
        self.step(waiting("disconnected"))
        self.now += 60
        self.step(waiting("disconnected"))
        self.assertEqual(self.calls, [1030.0, 1090.0, 1210.0])

    def test_other_network_or_portal_wait_ends_the_episode(self):
        self.step(waiting("disconnected"))
        self.now += srun.WLAN_DOWN_GRACE_S
        self.step(waiting("disconnected"))
        for current in (waiting("other"), waiting("portal"), {"state": "online", "link": "ok"}):
            self.assertIsNone(self.step(current))
            # 新的一段故障重新从等 Windows 开始，不继承上一段的退避。
            self.assertEqual(self.step(waiting("disconnected")), srun.WLAN_DOWN_GRACE_S)
        self.assertEqual(len(self.calls), 1)

    def test_missing_ipv4_renews_once_then_reassociates_on_original_deadline(self):
        with (
            patch.object(srun, "_target_wlan_state", return_value=ON_TARGET),
            patch.object(srun, "_adapter_ipv4_addresses", return_value=[]),
            patch.object(srun, "_dhcp_enabled", return_value=True),
            patch.object(srun.subprocess, "run", side_effect=srun.subprocess.TimeoutExpired("ipconfig", 8)) as run,
        ):
            self.step(waiting("no_ip"))
            self.now += srun.WLAN_RENEW_AFTER_S - 1
            self.step(waiting("no_ip"))
            run.assert_not_called()
            self.now += 1
            self.assertEqual(self.step(waiting("no_ip")), 0.0)
            self.assertEqual(run.call_args.args[0][1:], ["/renew", "WLAN"])
            self.now = 1000 + srun.WLAN_NOIP_GRACE_S - 1
            self.step(waiting("no_ip"))
            self.assertEqual(self.calls, [])
            self.now += 1
            self.step(waiting("no_ip"))
            self.assertEqual(self.calls, [self.now])
            self.now += 30
            self.step(waiting("no_ip"))
            run.assert_called_once()

    def test_never_renew_on_hotspot_static_address_or_late_lease(self):
        with patch.object(srun.subprocess, "run") as run:
            for group, addresses, dhcp, cfg in (
                (HOTSPOT, [], True, CFG), (ON_TARGET, [], False, CFG), (ON_TARGET, CAMPUS_IP, True, CFG),
                (ON_TARGET, [], True, dict(CFG, wifi_dhcp_renew=False)),
                (dict(ON_TARGET, Name="W*"), [], True, dict(CFG, wifi_interface="W*")),
                (ON_TARGET, [], True, dict(CFG, wifi_autoconnect=False)),
            ):
                with (
                    patch.object(srun, "_target_wlan_state", return_value=group),
                    patch.object(srun, "_adapter_ipv4_addresses", return_value=addresses),
                    patch.object(srun, "_dhcp_enabled", return_value=dhcp),
                ):
                    self.step({"state": "online"})
                    self.step(waiting("no_ip"), cfg)
                    self.now += srun.WLAN_RENEW_AFTER_S
                    self.step(waiting("no_ip"), cfg)
                    run.assert_not_called()

    def test_new_outage_gets_one_renew_even_if_previous_command_returned_success(self):
        with (
            patch.object(srun, "_target_wlan_state", return_value=ON_TARGET),
            patch.object(srun, "_adapter_ipv4_addresses", return_value=[]),
            patch.object(srun, "_dhcp_enabled", return_value=True),
            patch.object(srun.subprocess, "run", return_value=srun.subprocess.CompletedProcess([], 0)) as run,
        ):
            for attempt in (1, 2):
                self.step(waiting("no_ip"))
                self.now += srun.WLAN_RENEW_AFTER_S
                self.step(waiting("no_ip"))
                self.now += 5
                self.assertGreater(self.step(waiting("no_ip")), 0)
                self.assertEqual(run.call_count, attempt)
                self.step({"state": "online"})
        self.assertEqual(self.calls, [])

    def test_switch_off_leaves_wlan_alone(self):
        off = dict(CFG, wifi_autoconnect=False)
        for _ in range(3):
            self.assertIsNone(self.step(waiting("disconnected"), cfg=off))
            self.now += 600
        self.assertEqual(self.calls, [])


def connect_event(guid, ssid, mode):
    return (
        "<Event xmlns='http://schemas.microsoft.com/win/2004/08/events/event'><System><EventID>8001</EventID>"
        "</System><EventData><Data Name='InterfaceGuid'>{%s}</Data><Data Name='SSID'>%s</Data>"
        "<Data Name='ConnectionMode'>%s</Data></EventData></Event>"
        % (guid, ssid, mode)
    )


class AutoConnectDetectionTests(unittest.TestCase):
    def is_auto(self, group, *events):
        with patch.object(srun, "_run_hidden", return_value="".join(events).encode("utf-8")):
            return srun._wlan_connected_automatically(group)

    def test_detects_chinese_and_english_auto_vs_manual_connect(self):
        self.assertTrue(self.is_auto(HOTSPOT, connect_event(GUID, "OtherWiFi", "使用配置文件自动连接")))
        self.assertTrue(self.is_auto(HOTSPOT, connect_event(GUID, "OtherWiFi", "Automatic connection with a profile")))
        self.assertFalse(self.is_auto(HOTSPOT, connect_event(GUID, "OtherWiFi", "使用配置文件手动连接")))
        self.assertFalse(self.is_auto(HOTSPOT, connect_event(GUID, "OtherWiFi", "Manual connection with a profile")))
        self.assertFalse(self.is_auto(HOTSPOT, connect_event(GUID, "other", "使用配置文件自动连接")))
        self.assertFalse(self.is_auto(HOTSPOT))


class ProfilePriorityTests(unittest.TestCase):
    PROFILES_ZH = (
        "接口 WLAN 上的配置文件:\r\n"
        "    所有用户配置文件 : 哥哥\r\n"
        "    所有用户配置文件 : Campus-WiFi\r\n"
    )
    PROFILE_MANUAL_ZH = "    名称 : Campus-WiFi\r\n        连接模式 : 手动连接\r\n"
    PROFILE_AUTO_EN = "    Name : Campus-WiFi\r\n        Connection mode : Connect automatically\r\n"

    def test_sets_auto_and_priority_only_when_needed(self):
        execs = []

        def fake_netsh(args):
            if args[:3] == ["wlan", "show", "profiles"]:
                return self.PROFILES_ZH
            return self.PROFILE_MANUAL_ZH

        def fake_exec(args):
            execs.append(args)
            return 0, "ok"

        with (
            patch.object(srun, "_netsh", side_effect=fake_netsh),
            patch.object(srun, "_netsh_exec", side_effect=fake_exec),
        ):
            changed, note = srun.ensure_wifi_profile_auto(CFG)
        self.assertTrue(changed)
        self.assertIn("自动连接", note)
        self.assertIn("优先级置顶", note)
        self.assertEqual(
            execs,
            [
                ["wlan", "set", "profileparameter", "name=Campus-WiFi", "interface=WLAN", "connectionmode=auto"],
                ["wlan", "set", "profileorder", "name=Campus-WiFi", "interface=WLAN", "priority=1"],
            ],
        )

    def test_noop_when_already_auto_and_first(self):
        def fake_netsh(args):
            if args[:3] == ["wlan", "show", "profiles"]:
                return "    All User Profile : Campus-WiFi\r\n    All User Profile : 哥哥\r\n"
            return self.PROFILE_AUTO_EN

        with (
            patch.object(srun, "_netsh", side_effect=fake_netsh),
            patch.object(srun, "_netsh_exec", side_effect=AssertionError("must not mutate")) as exec_mock,
        ):
            changed, note = srun.ensure_wifi_profile_auto(CFG)
        self.assertFalse(changed)
        self.assertEqual(note, "")
        exec_mock.assert_not_called()

    def test_respects_profile_auto_switch(self):
        with patch.object(srun, "_netsh", side_effect=AssertionError("must not query")):
            self.assertEqual(srun.ensure_wifi_profile_auto(dict(CFG, wifi_profile_auto=False)), (False, ""))
            self.assertEqual(srun.ensure_wifi_profile_auto(dict(CFG, wifi_autoconnect=False)), (False, ""))


class StartupSelectTests(unittest.TestCase):
    def test_startup_selects_immediately_for_disconnected_and_autoconnected_other(self):
        calls = []

        def fake_recover(cfg, force=False, stop_event=None, allow_switch=False):
            calls.append((force, allow_switch))
            return True, "ok"

        with (
            patch.object(srun, "ensure_wifi_profile_auto", return_value=(False, "")),
            patch.object(srun, "_target_wlan_state", side_effect=[{}, dict(DOWN, State="associating"), DOWN]),
            patch.object(srun, "wlan_recover", side_effect=fake_recover),
            patch.object(srun, "_sleep_or_stop", return_value=False),
            patch.object(srun, "log"),
        ):
            srun._startup_wlan_select(CFG, None)
        self.assertEqual(calls, [(False, False)])

        calls.clear()
        with (
            patch.object(srun, "ensure_wifi_profile_auto", return_value=(False, "")),
            patch.object(srun, "_target_wlan_state", return_value=HOTSPOT),
            patch.object(srun, "wlan_recover", side_effect=fake_recover),
            patch.object(srun, "_sleep_or_stop", return_value=False),
            patch.object(srun, "log"),
        ):
            srun._startup_wlan_select(CFG, None)
        self.assertEqual(calls, [(False, True)])

    def test_early_logon_wait_is_interruptible_and_does_not_touch_wifi(self):
        with (
            patch.object(srun, "_target_wlan_state", return_value={}),
            patch.object(srun, "_sleep_or_stop", return_value=True),
            patch.object(srun, "ensure_wifi_profile_auto") as configure,
            patch.object(srun, "wlan_recover") as recover,
        ):
            srun._startup_wlan_select(CFG, None)
        configure.assert_not_called()
        recover.assert_not_called()


if __name__ == "__main__":
    unittest.main()
