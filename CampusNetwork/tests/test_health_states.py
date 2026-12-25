import sys
import unittest
from pathlib import Path
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
import srun


def binding(target="192.0.2.15"):
    return [
        ("WLAN", 6, "192.0.2.15"),
        ("utun8", 19, "198.51.100.21"),
        ("以太网", 13, "192.168.7.2"),
    ] if target else []


class CampusHealthTests(unittest.TestCase):
    def setUp(self):
        self.cfg = dict(srun.DEFAULT_CONFIG, wifi_interface="WLAN", wifi_ssid="Campus-WiFi")

    def health(self, addresses, internet, portal):
        with (
            patch.object(srun, "_target_wlan_state", return_value={"Name": "WLAN", "State": "connected", "SSID": "Campus-WiFi"}),
            patch.object(srun, "_adapter_ipv4_addresses", return_value=addresses),
            patch.object(srun, "internet_ok", return_value=internet),
            patch.object(srun, "is_online", return_value=portal),
        ):
            return srun.health(self.cfg)

    def test_online_ignores_other_adapters(self):
        result = self.health(binding(), True, (False, {"error": "portal_unreachable", "detail": "x"}))
        self.assertEqual(result["state"], "online")
        self.assertEqual(result["ip_local"], "192.0.2.15")

    def test_portal_unreachable_without_internet_waits(self):
        result = self.health(binding(), False, (False, {"error": "portal_unreachable", "detail": "WinError 10051"}))
        self.assertEqual(result["state"], "waiting")
        self.assertIn("10051", result["detail"])

    def test_reachable_unauthorised_portal_is_offline(self):
        result = self.health(binding(), False, (False, {"error": "portal_unauthenticated"}))
        self.assertEqual(result["state"], "offline")

    def test_online_portal_without_internet_is_stale(self):
        result = self.health(binding(), False, (True, {"error": "ok", "online_ip": "192.0.2.15"}))
        self.assertEqual(result["state"], "stale")
        self.assertEqual(result["ip_portal"], "192.0.2.15")

    def test_missing_target_address_waits_without_requests(self):
        with (
            patch.object(srun, "_target_wlan_state", return_value={"Name": "WLAN", "State": "connected", "SSID": "Campus-WiFi"}),
            patch.object(srun, "_adapter_ipv4_addresses", return_value=[]),
            patch.object(srun, "internet_ok", side_effect=AssertionError("must not probe")) as internet,
            patch.object(srun, "is_online", side_effect=AssertionError("must not contact portal")) as portal,
        ):
            result = srun.health(self.cfg)
        self.assertEqual(result["state"], "waiting")
        internet.assert_not_called()
        portal.assert_not_called()