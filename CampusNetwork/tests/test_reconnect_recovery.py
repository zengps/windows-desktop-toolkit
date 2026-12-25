import sys
import unittest
from pathlib import Path
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
import srun


OFFLINE = {
    "state": "offline",
    "wifi_ok": True,
    "portal_ok": False,
    "internet_ok": False,
    "ip_local": "192.0.2.15",
    "ip_portal": "",
    "info": {"error": "not_online_error"},
    "detail": "",
}


class CampusRepairTests(unittest.TestCase):
    def setUp(self):
        self.cfg = dict(srun.DEFAULT_CONFIG)

    def test_unavailable_wifi_waits_without_probing_or_authenticating(self):
        with (
            patch.object(srun, "_target_wlan_state", return_value={"Name": "WLAN", "State": "disconnected"}),
            patch.object(srun, "wlan_connected", return_value=False),
            patch.object(srun, "campus_binding", return_value=("", 0, "not connected")),
            patch.object(srun, "internet_ok", side_effect=AssertionError("must not probe")) as internet,
            patch.object(srun, "is_online", side_effect=AssertionError("must not contact portal")) as portal,
            patch.object(srun, "login", side_effect=AssertionError("must not login")) as login,
            patch.object(srun, "reauth", side_effect=AssertionError("must not logout or reauth")) as reauth,
        ):
            current = srun.health(self.cfg)
            repaired = srun.repair(self.cfg, "unused", current=current)

        self.assertEqual(current["state"], "waiting")
        self.assertEqual(repaired, current)
        internet.assert_not_called()
        portal.assert_not_called()
        login.assert_not_called()
        reauth.assert_not_called()

    def test_portal_10051_waits_and_never_starts_authentication(self):
        with (
            patch.object(srun, "_target_wlan_state", return_value={"Name": "WLAN", "State": "connected", "SSID": "Campus-WiFi"}),
            patch.object(srun, "wlan_connected", return_value=True),
            patch.object(srun, "campus_binding", return_value=("192.0.2.15", 6, "")),
            patch.object(srun, "internet_ok", return_value=False),
            patch.object(
                srun,
                "is_online",
                return_value=(False, {"error": "portal_unreachable", "detail": "WinError 10051"}),
            ),
            patch.object(srun, "login", side_effect=AssertionError("must not login")) as login,
            patch.object(srun, "reauth", side_effect=AssertionError("must not logout or reauth")) as reauth,
        ):
            current = srun.health(self.cfg)
            repaired = srun.repair(self.cfg, "unused", current=current)

        self.assertEqual(current["state"], "waiting")
        self.assertEqual(current["ip_local"], "192.0.2.15")
        self.assertIn("10051", current["detail"])
        self.assertEqual(repaired, current)
        login.assert_not_called()
        reauth.assert_not_called()

    def test_stale_repair_reauthenticates_then_verifies_health(self):
        stale = {
            "state": "stale",
            "wifi_ok": True,
            "portal_ok": True,
            "internet_ok": False,
            "ip_local": "192.0.2.15",
            "ip_portal": "192.0.2.15",
            "info": {},
            "detail": "",
        }
        online = dict(stale, state="online", internet_ok=True, ip_portal="")
        result = {"error": "ok"}
        with (
            patch.object(srun, "reauth", return_value=result) as reauth,
            patch.object(srun, "health", return_value=online) as health,
            patch.object(srun, "login", side_effect=AssertionError("stale must use reauth")) as login,
        ):
            repaired = srun.repair(self.cfg, "unused", current=stale)

        reauth.assert_called_once_with(self.cfg, "unused")
        health.assert_called_once_with(self.cfg)
        login.assert_not_called()
        self.assertEqual(repaired["state"], "online")
        self.assertIs(repaired["result"], result)

    def test_accepted_login_waits_for_the_gateway_before_judging(self):
        # 门户接受认证后网关稍后才放行；这段延迟不能报成登录失败。
        offline = dict(OFFLINE)
        stale = dict(OFFLINE, state="stale", portal_ok=True)
        online = dict(OFFLINE, state="online", portal_ok=True, internet_ok=True)
        with (
            patch.object(srun, "login", return_value={"error": "ok"}),
            patch.object(srun, "health", side_effect=[stale, stale, online]),
            patch.object(srun.time, "sleep"),
            patch.object(srun, "reauth", side_effect=AssertionError("settling must not reauthenticate")),
        ):
            repaired = srun.repair(self.cfg, "unused", current=offline)

        self.assertEqual(repaired["state"], "online")

    def test_rejected_login_reports_without_waiting(self):
        offline = dict(OFFLINE)
        with (
            patch.object(srun, "login", return_value={"error": "login_error", "error_msg": "E2531"}),
            patch.object(srun, "health", return_value=dict(OFFLINE)),
            patch.object(srun.time, "sleep", side_effect=AssertionError("a rejected login must not wait")),
        ):
            repaired = srun.repair(self.cfg, "unused", current=offline)

        self.assertEqual(repaired["state"], "offline")
        self.assertEqual(repaired["result"]["error"], "login_error")


if __name__ == "__main__":
    unittest.main()
