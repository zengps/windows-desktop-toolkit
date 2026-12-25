using System;
using System.Collections.Generic;
using System.Globalization;
using System.Windows.Forms;

namespace ExitBoard
{
    internal sealed partial class MainForm
    {
        private enum ProbePhase { Waiting, Running, Done, Interrupted, NotRun, Failed }
        private sealed class NodeProbe
        {
            public string Airport, Key, StartedAt, Detail = "", SampleAt = "";
            public ProbePhase Phase;
            public bool LatencyOnly;
        }
        private sealed class ProbeRound
        {
            public readonly Dictionary<string, NodeProbe> Entries = new Dictionary<string, NodeProbe>(StringComparer.Ordinal);
            public int Completed, Misses;
            public bool Closed;
            public bool LatencyOnly;
        }
        private readonly Dictionary<string, NodeProbe> visibleProbes = new Dictionary<string, NodeProbe>(StringComparer.Ordinal);
        private ProbeRound latencyChecks;

        private ProbeRound BeginProbeRound(IEnumerable<string> labels, bool latencyOnly = false)
        {
            ProbeRound round = new ProbeRound { LatencyOnly = latencyOnly };
            string started = DateTimeOffset.UtcNow.ToString("o", CultureInfo.InvariantCulture);
            foreach (string label in labels) {
                NodeInfo n;
                if (!nodes.TryGetValue(label, out n)) continue;
                NodeProbe probe = new NodeProbe { Airport = n.Airport, Key = n.Key, StartedAt = started, Phase = ProbePhase.Waiting, LatencyOnly = latencyOnly };
                round.Entries[label] = probe; visibleProbes[label] = probe;
            }
            RefreshProbeCells(round.Entries.Keys);
            return round;
        }
        private NodeProbe CurrentProbe(NodeInfo n)
        {
            NodeProbe probe;
            if (!visibleProbes.TryGetValue(n.Label, out probe) || probe.Airport != n.Airport || probe.Key != n.Key) return null;
            // A final state reread can recover a result committed just before cancellation.
            string doneStamp = probe.LatencyOnly ? n.LatencyAt : n.CheckAt;
            if ((probe.Phase == ProbePhase.Interrupted || probe.Phase == ProbePhase.NotRun || probe.Phase == ProbePhase.Failed)
                && doneStamp.Length > 0 && StampAtLeast(doneStamp, probe.StartedAt)) return null;
            return probe;
        }
        private string ProbeLatencyText(NodeInfo n)
        {
            NodeProbe probe = CurrentProbe(n);
            if (probe != null && (probe.LatencyOnly || (Config.IsNewUi && n.LatencyAt.Length == 0 && n.MeasuredAt.Length == 0 && n.Median <= 0))) {
                switch (probe.Phase) {
                    case ProbePhase.Waiting: return DisplayLatency(n) > 0 ? LatencyText(n) : "排队";
                    case ProbePhase.Running: return "测速中";
                    case ProbePhase.Interrupted: return DisplayLatency(n) > 0 ? LatencyText(n) : "中断";
                    case ProbePhase.NotRun: return LatencyText(n);
                    case ProbePhase.Failed: return "失败";
                }
            }
            return LatencyText(n);
        }

        private string ProbeLabel(NodeInfo n)
        {
            NodeProbe probe = CurrentProbe(n);
            if (probe != null && !probe.LatencyOnly) {
                switch (probe.Phase) {
                    case ProbePhase.Waiting: return "IP 待测";
                    case ProbePhase.Running: return "IP 检测中";
                    case ProbePhase.Interrupted: return "已中断";
                    case ProbePhase.NotRun: return "本轮未测";
                    case ProbePhase.Failed: return "检测失败";
                }
            }
            if (n.UnifiedDelay && NewestIsLatency(n) && n.Egress.Length == 0 && n.EgressAt.Length == 0
                && n.LatencyAt != n.CheckAt && StampAtLeast(n.LatencyAt, n.CheckAt)) return "IP 未测";
            switch (n.CheckStatus) {
                case "ip_failed": return "IP 失败";
                case "connection_failed": return "连接失败";
                case "error": return "检测失败";
            }
            // Old failed connection observations are still failures, not untested IP requests.
            if (n.Egress.Length == 0 && n.EgressAt.Length == 0 && DisplayLatency(n) <= 0
                && (n.LatencyAt.Length > 0 || n.MeasuredAt.Length > 0 || n.HasConnectionSamples)) return "连接失败";
            if (n.Egress.Length == 0 && n.EgressAt.Length == 0 && n.EgressSkippedAt.Length == 0) {
                if (!n.Present || n.Stale) return "不参测";
                if (DisplayLatency(n) > 0) return "仅有延迟";
            }
            return "";
        }
        private string ProbeDetail(NodeInfo n)
        {
            NodeProbe probe = CurrentProbe(n);
            if (probe == null || probe.Phase == ProbePhase.Done) return "";
            if (probe.Phase == ProbePhase.Waiting) return probe.LatencyOnly ? "已加入本轮快速测延迟队列，尚未轮到；不是测试失败。" : "已加入本轮队列，尚未轮到；不是测试失败。";
            if (probe.Phase == ProbePhase.Running) return probe.LatencyOnly ? "正在并发测此节点延迟；不查询出口 IP。" : "正在检测此节点；下方如有地址，是上次结果。";
            if (probe.Phase == ProbePhase.NotRun) return probe.Detail.Length > 0 ? probe.Detail : "本轮在轮到此节点之前已停止。";
            return probe.Detail.Length > 0 ? probe.Detail : "本次检测被中断，尚未取得完整结果。";
        }
        private void RefreshProbeCells(ICollection<string> labels = null)
        {
            if (library == null) return;
            bool peersChanged = UpdateDraftEvidence(labels);
            if (peersChanged) labels = null;
            // Phase changes rewrite only the affected cells; rows keep their order until the round ends.
            foreach (ListViewItem item in library.Items) {
                string label = item.Tag as string; NodeInfo n;
                if (label != null && (labels == null || labels.Contains(label)) && nodes.TryGetValue(label, out n)) SetMeasuredCells(item, n, false);
            }
            if (sortColumn == IpStatusColumn) librarySortPending = true;
            foreach (ExitCard card in cards)
                foreach (ListViewItem item in card.Members.Items) {
                    string label = item.Tag as string; NodeInfo n;
                    if (label != null && (labels == null || labels.Contains(label)) && nodes.TryGetValue(label, out n)) SetMeasuredCells(item, n, true);
                }
            if (peersChanged) ApplyStats();
        }
        private void HandleProbeEvent(ProbeRound round, Dictionary<string, object> message)
        {
            if (round == null || round.Closed) return;
            Dictionary<string, object> row = Safe.GetDict(message, "node");
            string label = Safe.GetString(row, "label");
            NodeProbe probe, visible; NodeInfo n;
            if (!round.Entries.TryGetValue(label, out probe) || !visibleProbes.TryGetValue(label, out visible) || probe != visible
                || !nodes.TryGetValue(label, out n) || probe.Airport != n.Airport || probe.Key != n.Key
                || probe.Airport != Safe.GetString(row, "airport") || probe.Key != Safe.GetString(row, "key")) return;
            if (probe.Phase == ProbePhase.Done) return; // Final JSON repeats already-streamed results.
            string phase = Safe.GetString(message, "phase");
            if (phase == "running") {
                probe.Phase = ProbePhase.Running;
                RefreshProbeCells(new string[] { label });
            } else if (phase == "result") {
                // A fast-latency round completes on a persisted latency stamp; paired rounds need check/IP evidence.
                if (round.LatencyOnly) {
                    probe.SampleAt = Safe.GetString(row, "latency_at");
                    if (probe.SampleAt.Length == 0) return;
                    if (!Safe.GetBool(row, "unified_delay")) probe.SampleAt = "";
                    if (Safe.GetInt(row, "latency_ms") <= 0) round.Misses++;
                } else if ((Safe.GetString(row, "check_at").Length == 0 || Safe.GetString(row, "check_status").Length == 0)
                    && Safe.GetString(row, "egress_at").Length == 0 && Safe.GetString(row, "egress_skipped_at").Length == 0) return;

                probe.Phase = ProbePhase.Done; round.Completed++;
                MergeLatencyResults(new Dictionary<string, object> { { "results", new object[] { row } } });
            } else return;
            string progress = ProbeProgress(round, "检测中");
            if (round == latencyChecks) latencyStatus.Text = progress;
            else ShowProgress(progress);
        }
        private void HandleProbeReply(ProbeRound round, Dictionary<string, object> data, IEnumerable<string> requested)
        {
            if (round == null || round.Closed) return;
            if (data != null)
                foreach (object value in Safe.GetArray(data, "results")) {
                    Dictionary<string, object> row = value as Dictionary<string, object>;
                    if (row != null) HandleProbeEvent(round, new Dictionary<string, object> { { "phase", "result" }, { "node", row } });
                }
            bool failed = data == null || !Safe.GetBool(data, "ok");
            List<string> unfinished = new List<string>();
            foreach (string label in requested) {
                NodeProbe p;
                if (!round.Entries.TryGetValue(label, out p) || p.Phase == ProbePhase.Done) continue;
                p.Phase = failed && p.Phase == ProbePhase.Waiting ? ProbePhase.NotRun : ProbePhase.Failed;
                p.Detail = failed ? "本轮停止：" + (data == null ? "后端没有返回有效结果" : Safe.JoinArray(data, "errors")) : "本次检测没有返回此节点的结果。";
                unfinished.Add(label);
            }
            if (unfinished.Count > 0) RefreshProbeCells(unfinished);
        }
        private void FinishProbeRound(ProbeRound round, bool cancelled)
        {
            if (round == null || round.Closed) return;
            round.Closed = true;
            foreach (NodeProbe probe in round.Entries.Values) {
                if (probe.Phase == ProbePhase.Waiting) probe.Phase = ProbePhase.NotRun;
                else if (probe.Phase == ProbePhase.Running) {
                    probe.Phase = cancelled ? ProbePhase.Interrupted : ProbePhase.Failed;
                    probe.Detail = cancelled ? "用户停止了本轮检测；尚未完成，不等同于节点失败。" : "本轮检测中断，未取得完整结果。";
                }
            }
            RefreshProbeCells(round.Entries.Keys);
            SettleLibraryOrder();
        }
        private string ProbeProgress(ProbeRound round, string prefix)
        {
            if (round == null) return prefix;
            if (round == latencyChecks && Config.IsNewUi) {
                if (prefix == "检测中") {
                    if (quickOnly) prefix = "快测";
                    else if (round.LatencyOnly) prefix = latencyAutomatic ? "全库延迟" : "延迟";
                    else prefix = latencyAutomatic ? "全库 IP" : "查 IP";
                }
                return prefix + " " + round.Completed + "/" + round.Entries.Count
                    + (round.Misses > 0 ? " · 无应答 " + round.Misses : "");
            }
            int waiting = 0;
            foreach (NodeProbe p in round.Entries.Values) if (p.Phase == ProbePhase.Waiting) waiting++;
            return prefix + " 已完成 " + round.Completed.ToString(CultureInfo.InvariantCulture) + "/" + round.Entries.Count.ToString(CultureInfo.InvariantCulture)
                + (waiting > 0 ? " · 待测 " + waiting.ToString(CultureInfo.InvariantCulture) : "");
        }
    }
}
