import os
import sys
import tempfile
import time
import unittest
from datetime import UTC, datetime
from pathlib import Path
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
import boot_trace as bt


class TraceTests(unittest.TestCase):
    def setUp(self):
        work = tempfile.TemporaryDirectory()
        self.addCleanup(work.cleanup)
        self.root = Path(work.name)
        self.start = int(time.time())
        self.source = self.root / 'test-source.log'
        self.cfg = dict(bt.srun.DEFAULT_CONFIG, username='private-account')
        self.group = {'State': 'disconnected', 'GUID': 'test-adapter'}
        for change in (
            patch.object(bt, 'read_config', return_value=self.cfg),
            patch.object(bt.psutil, 'boot_time', return_value=self.start - 40),
            patch.object(bt, 'services', return_value='守护=未运行 Clash=已启动 7897=监听'),
            patch.object(bt, 'proxy_state', return_value='本机7897'),
            patch.object(bt.srun, 'LOG_PATH', self.source),
            patch.object(bt.srun, '_target_wlan_state', return_value=self.group),
            patch.object(bt.srun, '_adapter_ipv4_addresses', return_value=[]),
            patch.object(bt.srun, '_wlan_profiles', return_value=['Campus-WiFi']),
            patch.object(bt.srun, '_wlan_profile_mode', return_value='auto'),
            patch.object(bt.srun, '_visible_ssids', return_value=set()),
            patch.object(bt.srun, '_run_hidden', side_effect=AssertionError('no system commands')),
            patch.object(bt.srun, 'read_password', side_effect=AssertionError('no secrets')),
            patch.object(bt.srun, '_open_url', side_effect=AssertionError('no probes')),
        ):
            change.start()
            self.addCleanup(change.stop)

    def test_reboot_replays_previous_disconnect_and_prelogin_association(self):
        old = self.root / 'campus-previous.log'
        old.write_text('上一轮', encoding='utf-8')
        os.utime(old, (self.start - 1800, self.start - 1800))
        trace = bt.Trace(self.root, self.start)
        self.assertLess(trace.since, self.start - 1800)

        def raw(when, event_id, record_id, fields=''):
            dt = datetime.fromtimestamp(when, UTC).isoformat()
            return (f'<Event xmlns="http://schemas.microsoft.com/win/2004/08/events/event"><System>'
                    f'<EventID>{event_id}</EventID><EventRecordID>{record_id}</EventRecordID>'
                    f'<TimeCreated SystemTime="{dt}"/></System><EventData>'
                    f'<Data Name="InterfaceGuid">{{test-adapter}}</Data>{fields}</EventData></Event>')

        wlan_events = [raw(self.start - 5, 8001, 13, '<Data Name="SSID">Campus-WiFi</Data><Data Name="ConnectionMode">使用配置文件自动连接</Data>'),
                       raw(self.start - 6, 8000, 12, '<Data Name="SSID">Campus-WiFi</Data>'),
                       raw(self.start - 1799, 8003, 11, '<Data Name="SSID">Campus-WiFi</Data><Data Name="ReasonCode">2</Data>')]
        with (
            patch.object(bt.evt, 'EvtQuery', return_value='handle'),
            patch.object(bt.evt, 'EvtNext', side_effect=[
                wlan_events, [],
                [raw(self.start - 3, 4042, 2, '<Data Name="Family">1</Data><Data Name="Capability">2</Data>'),
                 raw(self.start - 4, 4042, 1, '<Data Name="Family">0</Data><Data Name="CapabilityChangeReason">1</Data>')], [],
                [raw(self.start - 40, 27, 1)], [],
                [raw(self.start - 4, 1003, 1, '<Data Name="StatusCode">121</Data><Data Name="HWAddress">private-mac</Data>')], [],
            ]),
            patch.object(bt.evt, 'EvtRender', side_effect=lambda event, _: event),
        ):
            trace.collect()
        timeline = trace.path.read_text(encoding='utf-8-sig')
        self.assertLess(timeline.index('用户断开'), timeline.index('Windows 启动'))
        self.assertLess(timeline.index('Windows 启动'), timeline.index('已连接 Campus-WiFi (自动)'))
        self.assertIn('[回溯][无线]', timeline)
        self.assertIn('状态码=121 超时', timeline)
        self.assertNotIn('private-mac', timeline)
        summary = (self.root / '最新诊断.txt').read_text(encoding='utf-8-sig')
        self.assertIn('无地址', summary)
        self.assertIn('IPv6=Internet', summary)
        self.assertIn('守护=未运行', timeline)
        self.assertIn('未连接', timeline)
        self.assertEqual(old.read_text(encoding='utf-8'), '上一轮')

    def test_missing_event_access_then_portal_failure_and_recovery_without_secrets(self):
        trace = bt.Trace(self.root, self.start)
        with patch.object(bt, 'windows_events', side_effect=PermissionError('secret-text')):
            trace.collect()
        self.group.update(State='connected', SSID='Campus-WiFi')
        self.source.write_bytes((f'{bt.stamp(self.start)[:19]} 守护启动 账号=private-account\n'
                                 f'{bt.stamp(self.start)[:19]} 链路不可用，等待恢复: 门户不可达: WinError 10051 ?token=private-key\n'
                                 f'{bt.stamp(self.start)[:19]} 检测到未认证').encode())
        with patch.object(bt, 'windows_events', return_value=(1, [])):
            trace.collect()
            self.assertNotIn('开始登录', trace.path.read_text(encoding='utf-8-sig'))
            with self.source.open('ab') as stream:
                stream.write((f' (not_online_error)，开始登录\n{bt.stamp(self.start + 1)[:19]} 重连完成，外网已验证 ip=10.10.10.10\n').encode())
            trace.collect()
            trace.collect()
        timeline = trace.path.read_text(encoding='utf-8-sig')
        self.assertIn('PermissionError', timeline)
        self.assertIn('等待有效 IPv4', timeline)
        self.assertIn('等待认证门户 (WinError 10051)', timeline)
        self.assertEqual(timeline.count('开始登录'), 1)
        self.assertEqual(timeline.count('自动认证完成'), 1)
        report = (self.root / '最新诊断.txt').read_text(encoding='utf-8-sig')
        self.assertIn('外网验证通过', report)
        self.assertNotIn('PermissionError', report)
        for private in ('secret-text', 'private-key', 'private-account', '10.10.10.10'):
            self.assertNotIn(private, timeline + report)

    def test_old_dhcp_failure_is_kept_in_history_but_not_in_next_boot_summary(self):
        trace = bt.Trace(self.root, self.start)
        trace.append([(self.start - 80, 'DHCP', '上轮续租失败'),
                      (self.start - 20, '无线', '已连接 Campus-WiFi'),
                      (self.start - 5, '守护', bt.daemon_stage('目标无线持续无地址，尝试 DHCP 续租'))])
        summary = (self.root / '最新诊断.txt').read_text(encoding='utf-8-sig')
        self.assertIn('上轮续租失败', trace.path.read_text(encoding='utf-8-sig'))
        self.assertNotIn('上轮续租失败', summary)
        self.assertIn('尝试 DHCP 续租', summary)
        self.assertIn('已连接 Campus-WiFi', summary)

    def test_wrong_network_is_distinguished_without_copying_personal_ssid(self):
        other = {'SSID': 'Private-Hotspot', 'InterfaceGuid': 'test-adapter', 'ConnectionMode': 'Manual connection'}
        description = bt.event_text(bt.WLAN, 8001, other, 'test-adapter', 'Campus-WiFi')
        self.assertIn('其他 Wi-Fi', description)
        self.assertIn('手动', description)
        self.assertNotIn(other['SSID'], description)
        self.assertEqual(bt.event_text(bt.WLAN, 8001, other, 'different', 'Campus-WiFi'), '')


if __name__ == '__main__':
    unittest.main()
