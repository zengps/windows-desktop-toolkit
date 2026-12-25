import sys
import tempfile
import threading
import time
import unittest
import uuid
from pathlib import Path
from unittest.mock import DEFAULT, patch

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
import srun


ONLINE = {
    "state": "online",
    "wifi_ok": True,
    "portal_ok": True,
    "internet_ok": True,
    "ip_local": "192.0.2.15",
    "ip_portal": "192.0.2.15",
    "info": {"error": "ok", "user_name": "test"},
    "detail": "",
}


def wait_until(predicate, timeout=5.0):
    deadline = time.monotonic() + timeout
    while time.monotonic() < deadline:
        if predicate():
            return True
        time.sleep(0.02)
    return predicate()


class DaemonInstanceTests(unittest.TestCase):
    """真实的命名互斥量与事件；名字带随机后缀，不碰本机正在运行的守护。"""

    def setUp(self):
        tag = uuid.uuid4().hex
        self.tmp = tempfile.TemporaryDirectory()
        self.addCleanup(self.tmp.cleanup)
        state = Path(self.tmp.name)
        patcher = patch.multiple(
            srun,
            DAEMON_MUTEX_NAME="Local\\CampusNetTest.Daemon." + tag,
            STOP_EVENT_NAME="Local\\CampusNetTest.Stop." + tag,
            CLAIM_TIMEOUT_MS=200,
            STATE_DIR=state,
            PID_PATH=state / "daemon.pid",
            LOG_PATH=state / "campus-net.log",
            read_password=lambda: "unused",
            _detach_stdio=DEFAULT,
            log=DEFAULT,
        )
        patcher.start()
        self.addCleanup(patcher.stop)
        self.cfg = dict(srun.DEFAULT_CONFIG, username="test", interval=60, wifi_profile_auto=False)
        self.enterContext(patch.object(srun, "_target_wlan_state", return_value={"State": "connected", "SSID": "Campus-WiFi"}))

    def abandon_slot(self):
        """模拟被强杀的守护：线程拿到互斥量后不释放就退出。"""
        claimed = []
        owner = threading.Thread(target=lambda: claimed.append(srun._claim_daemon_slot()))
        owner.start()
        owner.join(5)
        self.assertTrue(claimed and claimed[0])
        self.addCleanup(srun._CloseHandle, claimed[0])

    def test_second_daemon_exits_and_stop_ends_the_first_without_taskkill(self):
        pollers = []

        def health(_cfg):
            pollers.append(threading.current_thread().name)
            return ONLINE

        with (
            patch.object(srun, "health", side_effect=health),
            patch.object(srun, "_run_hidden", side_effect=AssertionError("graceful stop must not shell out")),
        ):
            first = threading.Thread(target=srun.run_daemon, args=(self.cfg,), name="first", daemon=True)
            first.start()
            self.assertTrue(wait_until(lambda: "first" in pollers))
            self.assertTrue(srun.daemon_running())

            second = threading.Thread(target=srun.run_daemon, args=(self.cfg,), name="second", daemon=True)
            second.start()
            second.join(5)
            self.assertFalse(second.is_alive())
            self.assertNotIn("second", pollers)
            self.assertTrue(first.is_alive())
            self.assertTrue(srun.PID_PATH.exists())

            # interval=60：线程 5 秒内结束只能是停止信号打断了睡眠。
            self.assertEqual(srun.stop_daemon(), 0)
            first.join(5)

        self.assertFalse(first.is_alive())
        self.assertFalse(srun.daemon_running())
        self.assertFalse(srun.PID_PATH.exists())

    def test_login_waits_for_ipv4_then_authenticates_on_first_offline_result(self):
        offline = dict(ONLINE, state="offline", info={"error": "not_online_error"}, portal_ok=False, internet_ok=False)
        waiting = srun._waiting("DHCP", wifi_ok=True, link="no_ip")
        with (
            patch.object(srun, "health", side_effect=[waiting, offline]) as health,
            patch.object(srun, "repair", return_value=ONLINE) as repair,
            patch.object(srun, "local_ip", return_value=ONLINE["ip_local"]),
            patch.object(srun, "_sleep_or_stop", side_effect=lambda _, seconds: seconds >= 60) as pause,
            patch.object(srun, "_wlan_connect", side_effect=AssertionError("DHCP still in progress")),
        ):
            srun.run_daemon(self.cfg)
        self.assertEqual(health.call_count, 2)
        self.assertIn(2, [call.args[1] for call in pause.call_args_list])
        repair.assert_called_once_with(self.cfg, "unused", current=offline)

    def test_boot_with_expired_login_and_no_ip_does_not_login_until_lease_arrives(self):
        now = [1000.0]
        lease = []
        authenticated = []

        def pause(_, seconds):
            now[0] += seconds
            return bool(authenticated) or now[0] > 1100

        def renew(*args, **kwargs):
            self.assertFalse(authenticated)
            lease.append(("WLAN", 6, ONLINE["ip_local"]))
            return srun.subprocess.CompletedProcess(args, 0)

        def login(cfg, password):
            self.assertTrue(lease)
            authenticated.append(True)
            return {"error": "ok"}

        with (
            patch.object(srun.time, "monotonic", side_effect=lambda: now[0]),
            patch.object(srun, "_sleep_or_stop", side_effect=pause),
            patch.object(srun, "_target_wlan_state", return_value={"Name": "WLAN", "State": "connected", "SSID": "Campus-WiFi"}),
            patch.object(srun, "_adapter_ipv4_addresses", return_value=lease),
            patch.object(srun, "_dhcp_enabled", return_value=True),
            patch.object(srun.subprocess, "run", side_effect=renew) as command,
            patch.object(srun, "internet_ok", side_effect=lambda _: bool(authenticated)),
            patch.object(srun, "is_online", side_effect=[(False, {"error": "not_online_error"}), (True, ONLINE["info"])]),
            patch.object(srun, "login", side_effect=login),
            patch.object(srun, "reauth", side_effect=AssertionError("do not log out")),
            patch.object(srun, "_wlan_connect", side_effect=AssertionError("must not disconnect")),
        ):
            srun.run_daemon(self.cfg)
        command.assert_called_once()
        self.assertEqual(authenticated, [True])
        self.assertTrue(any("外网已验证" in call.args[0] for call in srun.log.call_args_list))

    def test_slot_abandoned_by_a_killed_daemon_is_reclaimable_and_not_running(self):
        self.abandon_slot()
        handle = srun._claim_daemon_slot()
        self.assertTrue(handle)
        srun._release_daemon_slot(handle)

        self.abandon_slot()
        self.assertTrue(wait_until(lambda: not srun.daemon_running()))


if __name__ == "__main__":
    unittest.main()
