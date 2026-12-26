using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.Threading;
using System.Windows.Forms;

namespace ExitBoard
{
    internal sealed partial class MainForm
    {
        // Membership is by label; collision is by eligible measured IP and counts slots.
        // Keep the two indices independent: an unmeasured member is still assigned,
        // and an unassigned node with the same address is still a collision.
        private sealed class DraftMember
        {
            public string Ip;
            public readonly List<string> Places = new List<string>();
        }
        private readonly Dictionary<string, DraftMember> assigned = new Dictionary<string, DraftMember>(StringComparer.Ordinal);
        private readonly Dictionary<string, List<string>> ipSlots = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        private int unknownIpSlots;

        // Saved evidence only: a queued or running re-test keeps the node's last confirmed IP in
        // the comparison until its result arrives, so other rows' statuses do not flip back and forth.
        private string ComparableIp(string label)
        {
            NodeInfo n;
            return nodes.TryGetValue(label, out n) ? ConfirmedIp(n) : "";
        }

        private void IndexDraftSlots()
        {
            assigned.Clear(); ipSlots.Clear(); unknownIpSlots = 0;
            for (int i = 0; i < draft.Count; i++) {
                for (int j = 0; j < draft[i].Count; j++) {
                    string label = draft[i][j];
                    DraftMember member;
                    if (!assigned.TryGetValue(label, out member)) {
                        member = new DraftMember { Ip = ComparableIp(label) }; assigned.Add(label, member);
                    }
                    string place = cards[i].DisplayName + "#" + (j + 1).ToString(CultureInfo.InvariantCulture);
                    member.Places.Add(place);
                    if (member.Ip.Length == 0) { unknownIpSlots++; continue; }
                    List<string> places;
                    if (!ipSlots.TryGetValue(member.Ip, out places)) { places = new List<string>(); ipSlots.Add(member.Ip, places); }
                    places.Add(place);
                }
            }
        }

        // Only a draft member acquiring/losing/changing evidence affects other rows.
        private bool UpdateDraftEvidence(IEnumerable<string> changed)
        {
            foreach (string label in changed ?? assigned.Keys) {
                DraftMember member;
                if (assigned.TryGetValue(label, out member) && member.Ip != ComparableIp(label)) {
                    IndexDraftSlots(); return true;
                }
            }
            return false;
        }

        private string IpCaption(NodeInfo n, out IpMark mark)
        {
            string verdict = IpStatusText(n);
            if (verdict != "已测") {
                mark = verdict.EndsWith("失败", StringComparison.Ordinal) ? IpMark.Failed : IpMark.Unknown;
                return verdict;
            }
            List<string> slots;
            if (ipSlots.TryGetValue(n.Egress, out slots)) {
                // A candidate previews ONE additional slot; a member is already counted.
                int count = slots.Count + (assigned.ContainsKey(n.Label) ? 0 : 1);
                if (count > 1) { mark = IpMark.Shared; return "重复×" + count.ToString(CultureInfo.InvariantCulture); }
            }
            mark = IpMark.Unique; return unknownIpSlots == 0 ? "唯一" : "已知唯一";
        }

        private enum NodeRole { Assigned, Serving }
        private const string AddedText = "已加入", ServingText = "使用中";
        private static void SetNodeTitle(ListViewItem item, NodeInfo n, NodeRole? role)
        {
            string name = n == null ? "" : n.Display;
            SetCell(item, NodeNameColumn, !role.HasValue ? name : (role == NodeRole.Serving ? ServingText : AddedText) + " · " + name, role);
        }

        private void SetMemberRole(ListViewItem item, NodeInfo n, string now)
        {
            bool serving = !string.IsNullOrEmpty(now) && now == (item.Tag as string);
            item.BackColor = serving ? Ink.NowBack : Color.Empty;
            SetNodeTitle(item, n, serving ? (NodeRole?)NodeRole.Serving : null);
        }

        private int nodeBadgeWidth;
        private void DrawNodeRole(DrawListViewSubItemEventArgs e, Rectangle cell, NodeRole role, Color nameInk)
        {
            if (cell.Width <= 0 || cell.Height <= Px(2)) return;
            bool serving = role == NodeRole.Serving;
            string text = serving ? ServingText : AddedText;
            TextFormatFlags flags = TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding;
            if (nodeBadgeWidth == 0) nodeBadgeWidth = TextRenderer.MeasureText(e.Graphics, text, e.Item.Font, Size.Empty, flags).Width + Px(7);
            if (cell.Width < nodeBadgeWidth) text = serving ? "现用" : "已加";
            int height = Math.Min(cell.Height - Px(2), e.Item.Font.Height + Px(2));
            Rectangle badge = new Rectangle(cell.X, cell.Y + (cell.Height - height) / 2, Math.Min(cell.Width, nodeBadgeWidth), height);
            using (SolidBrush b = new SolidBrush(serving ? Ink.NowInk : PanelBack)) e.Graphics.FillRectangle(b, badge);
            TextRenderer.DrawText(e.Graphics, text, e.Item.Font, badge, serving ? Color.White : Ink.AccentDark, flags | TextFormatFlags.HorizontalCenter);
            int left = badge.Right + Px(4);
            NodeInfo n;
            if (left < cell.Right && nodes.TryGetValue((string)e.Item.Tag, out n))
                TextRenderer.DrawText(e.Graphics, n.Display, e.Item.Font, Rectangle.FromLTRB(left, cell.Top, cell.Right, cell.Bottom), nameInk, flags | TextFormatFlags.EndEllipsis);
        }

        // A full state refresh updates both the card metadata and selections. Between
        // edits/publishes we only need the local core's group picks, not the inventory.
        private const int LiveIntervalSeconds = 15;
        private int liveGeneration;
        private bool liveReadPending;
        private DateTime liveDue = DateTime.MaxValue;
        private static string GroupId(int index) { return "exit-" + (index + 1).ToString("D2", CultureInfo.InvariantCulture); }

        private static Dictionary<string, Dictionary<string, object>> IndexGroups(object[] groups)
        {
            var map = new Dictionary<string, Dictionary<string, object>>(StringComparer.Ordinal);
            foreach (object value in groups) {
                var row = value as Dictionary<string, object>;
                string key = Safe.GetString(row, "group");
                if (key.Length > 0) map[key] = map.ContainsKey(key) ? null : row;
            }
            return map;
        }

        private void PollLiveIfDue()
        {
            if (liveReadPending || latencyClosing || latencyClosePending || cards.Count == 0 || !Visible || WindowState == FormWindowState.Minimized
                || (workspace != null && workspace.SelectedIndex != 0) || DateTime.UtcNow < liveDue) return;
            liveReadPending = true;
            int generation = liveGeneration;
            ThreadPool.QueueUserWorkItem(delegate {
                BackendResult reply = new Backend().Run("live-groups", Empty(), null);
                PostLatency(delegate {
                    liveReadPending = false;
                    if (generation != liveGeneration) return; // a newer full state already won
                    bool ok = Safe.GetBool(reply.Data, "ok");
                    // live-groups also carries the trial (new instance): a refused
                    // read still reports it, and a pending trial that just expired
                    // needs a full state refresh to show the rollback result.
                    if (reply.Data != null && reply.Data.ContainsKey("trial")) AdoptTrial(Safe.GetDict(reply.Data, "trial"));
                    if (ok) ApplyLiveGroups(Safe.GetArray(reply.Data, "groups"));
                    liveDue = DateTime.UtcNow.AddSeconds(LiveIntervalSeconds);
                });
            });
        }

        private void UpdateCardHeading(ExitCard card, int index)
        {
            int port = card.Port > 0 ? card.Port : (Config.IsNewUi ? 0 : 18081 + index);
            NodeInfo current;
            string state = card.PendingPublish ? "待发布" : string.IsNullOrEmpty(card.Now) ? "现用未知"
                : draft[index].Contains(card.Now) ? "" : nodes.TryGetValue(card.Now, out current) && current.Display.Length > 0
                ? "现用 " + current.Display + "（不在草稿）" : "现用节点不在草稿";
            card.Heading.Text = card.DisplayName + (port > 0 ? "   " + port.ToString(CultureInfo.InvariantCulture) : "")
                + (state.Length > 0 ? "   ·   " + state : "");
        }

        private void ApplyLiveGroups(object[] groups)
        {
            var map = IndexGroups(groups);
            for (int i = 0; i < cards.Count; i++) {
                ExitCard card = cards[i];
                Dictionary<string, object> row;
                bool published = map.TryGetValue(GroupId(i), out row) && card.Port > 0 && Safe.GetInt(row, "port") == card.Port;
                string now = published ? Safe.GetString(row, "now") : "";
                if (card.Now == now && !(published && card.PendingPublish)) continue;
                if (published) card.PendingPublish = false;
                string previous = card.Now; card.Now = now;
                UpdateCardHeading(card, i);
                foreach (ListViewItem item in card.Members.Items) {
                    string label = item.Tag as string; NodeInfo n;
                    if (label == null || (label != previous && label != now)) continue;
                    nodes.TryGetValue(label, out n);
                    SetMemberRole(item, n, now); SetNodeIp(item, n, true);
                }
            }
        }

        // ------------------------------------------------------------------
        // Timed trial on the new instance: {phase:'idle'} or a record with
        // id, remaining seconds, Unix deadline, safe message and seconds.
        // The backend owns the timer and the rollback; the window only shows the
        // state and sends confirm / rollback with the trial id.
        // ------------------------------------------------------------------
        private sealed class TrialState
        {
            public string Phase = "idle";
            public string Id = "";
            public string Message = "";
            public int Remaining;
            public int Seconds;
            public int SecondsAtSync;
            public DateTime SyncedAt = DateTime.MinValue;
        }
        private TrialState trial = new TrialState();
        private Panel trialBar;
        private Label trialHead, trialDetail;
        private Button trialConfirmButton, trialRollbackButton;
        private bool hasPublished, trialCloseNoted, trialRefreshPending;
        // A finished trial found in state when the window opens is old news:
        // log it, don't keep its bar on screen until the next publish.
        private string trialDismissedId = "";
        private Backend trialBackend;
        private bool trialCheckPending, trialStatusForced;
        private DateTime trialCheckDue = DateTime.MaxValue, trialHideAt = DateTime.MaxValue;
        private string lastTrialTick = "";

        private static TrialState ParseTrial(Dictionary<string, object> d)
        {
            TrialState t = new TrialState();
            string phase = Safe.GetString(d, "phase");
            if (d == null || (phase != "preparing" && phase != "pending" && phase != "confirmed" && phase != "rolled_back"
                && phase != "rollback_failed" && phase != "conflict")) return t;
            t.Phase = phase;
            t.Id = Safe.GetString(d, "id");
            t.Message = Safe.GetString(d, "message");
            t.Seconds = Safe.GetInt(d, "seconds");
            t.Remaining = Math.Max(0, Safe.GetInt(d, "remaining"));
            // A record without an id cannot be confirmed or rolled back; show nothing.
            if (t.Id.Length == 0 && (phase == "preparing" || phase == "pending" || phase == "rollback_failed"))
                return new TrialState();
            t.SyncedAt = DateTime.UtcNow;
            // remaining is the backend's elapsed-time truth, so the local
            // countdown ticks from it without trusting this PC's clock. A
            // pending record without sec/remaining is incomplete: show nothing.
            if (t.Phase == "pending")
            {
                if (t.Seconds <= 0 && t.Remaining <= 0) return new TrialState();
            }
            t.SecondsAtSync = t.Remaining;
            return t;
        }
        private void AdoptTrial(Dictionary<string, object> d)
        {
            if (d == null) { TrialRecheckLater(); return; }
            AdoptTrialState(ParseTrial(d), false);
        }
        private void AdoptTrialState(TrialState next, bool quiet)
        {
            if (!Config.IsNewUi) return;
            string previous = trial.Phase, previousId = trial.Id;
            bool sameTrial = previousId.Length > 0 && previousId == next.Id;
            bool phaseStarted = previous == "pending" && next.Phase == "rolled_back";
            bool brief = next.Phase == "confirmed" || next.Phase == "rolled_back";
            // A brief outcome found in state when the window opens is old news:
            // log it, don't leave its bar on screen until the next publish.
            if (quiet && brief && previous == "idle") trialDismissedId = next.Id;
            if (!brief)
            {
                if (trialDismissedId.Length > 0 && trialDismissedId == next.Id) trialDismissedId = "";
                trialHideAt = DateTime.MaxValue;
            }
            else if (next.Id != trialDismissedId && !(sameTrial && previous == next.Phase)) trialHideAt = DateTime.UtcNow.AddSeconds(8);
            trial = next;
            lastTrialTick = "";
            trialCloseNoted = (next.Phase == "preparing" || next.Phase == "pending") && trialCloseNoted && sameTrial;
            // Poll faster while the backend is still settling than while the
            // countdown merely runs (a resync also guards against a lost watcher).
            int quietSeconds = next.Phase == "preparing" ? 2 : (next.Phase == "rollback_failed" ? 5 : 3);
            // Only the first zero answer triggers an immediate re-read; later
            // identical zero answers wait like any other resync.
            trialCheckDue = next.Phase == "pending" && next.Remaining <= 0 && !(sameTrial && previous == "pending")
                ? DateTime.UtcNow : DateTime.UtcNow.AddSeconds(quietSeconds);
            RenderTrial();
            UpdateButtons();
            if (trial.Phase == previous && sameTrial) return;
            if (quiet && brief && previous == "idle") return;
            if (trial.Phase == "pending")
            {
                trialRefreshPending = false;
                AppendLog("试发布等待确认，剩余 " + trial.Remaining.ToString(CultureInfo.InvariantCulture) + " 秒；超时自动回退。");
            }
            else if (trial.Phase == "idle" && !quiet && (previous == "preparing" || previous == "pending"))
            {
                // A trial answered idle right after it started: either it was
                // never recorded or another window already confirmed it.
                AppendLog("试发布已结束，正在读取当前出口");
                RefreshInventoryAfterTrial();
            }
            else if (trial.Phase == "preparing") AppendLog("试发布正在上线，稍候显示计时。");
            else if (trial.Phase == "confirmed") { AppendLog("已保留本次发布"); trialCloseNoted = false; }
            else if (trial.Phase == "rolled_back")
            {
                AppendLog("已回退到旧出口（" + (trial.Message.Length > 0 ? trial.Message : "恢复旧配置") + "）");
                trialCloseNoted = false; trialRefreshPending = false;
                // A state reply already carries the rolled-back groups; every
                // other source must follow up so the cards show what is serving.
                if (!quiet && (phaseStarted || previous == "rollback_failed")) RefreshInventoryAfterTrial();
            }
            else if (trial.Phase == "rollback_failed") { AppendLog("回退未确认：" + trial.Message); trialCloseNoted = false; }
            else if (trial.Phase == "conflict") { AppendLog("试发布冲突：" + trial.Message); trialCloseNoted = false; trialRefreshPending = false; if (!quiet && previous != "idle") RefreshInventoryAfterTrial(); }
            else if (trial.Phase == "idle" && !quiet && (previous == "pending" || previous == "preparing" || previous == "rollback_failed"))
            {
                // The backend no longer knows this trial; what is serving is unknown.
                AppendLog("试发布已结束，正在读取当前出口");
                RefreshInventoryAfterTrial();
            }
        }
        // The trial is over in the backend: a plain state refresh now shows the
        // exits that are actually listening, and its trial field is authoritative.
        private void RefreshInventoryAfterTrial()
        {
            if (!Config.IsNewUi || latencyClosing || IsDisposed || !IsHandleCreated) return;
            if (busy || latencyClosePending || trialBackend != null) { trialRefreshPending = true; return; }
            trialRefreshPending = false;
            RunCommand("state", Empty(), HandleState, ReloadTestState, "正在刷新出口状态");
        }
        private int TrialSecondsNow()
        {
            if (trial.Phase != "pending") return Math.Max(0, trial.Remaining);
            if (trial.SyncedAt == DateTime.MinValue) return trial.Remaining;
            double elapsed = (DateTime.UtcNow - trial.SyncedAt).TotalSeconds;
            return Math.Max(0, (int)Math.Ceiling(trial.SecondsAtSync - elapsed));
        }
        private bool TrialBlocksPublish
        {
            get
            {
                if (!Config.IsNewUi || trial == null) return false;
                return trial.Phase == "preparing" || trial.Phase == "pending"
                    || trial.Phase == "rollback_failed" || trial.Phase == "conflict";
            }
        }
        // A write refused with only an error (no trial) must not blank the trial;
        // ask the backend for the authoritative state instead.
        private void AdoptTrialReply(Dictionary<string, object> data)
        {
            Dictionary<string, object> reply = Safe.GetDict(data, "trial");
            if (reply != null) { AdoptTrial(reply); return; }
            TrialRecheckLater();
        }
        private static string TrialClock(int seconds)
        {
            if (seconds < 0) seconds = 0;
            return (seconds / 60).ToString("D2", CultureInfo.InvariantCulture) + ":" + (seconds % 60).ToString("D2", CultureInfo.InvariantCulture);
        }
        private Panel BuildTrialBar()
        {
            int barHeight = Font.Height * 2 + Px(30);
            Panel bar = new Panel { Dock = DockStyle.Bottom, Height = barHeight, BackColor = Ink.WarnBack,
                Padding = new Padding(Px(12), Px(6), Px(12), Px(6)), Visible = false, AccessibleName = "试发布状态" };
            trialHead = new Label { Dock = DockStyle.Fill, AutoEllipsis = true, UseMnemonic = false, TextAlign = ContentAlignment.MiddleLeft,
                ForeColor = TextColor, Font = cardHeadingFont };
            trialDetail = new Label { Dock = DockStyle.Fill, AutoEllipsis = true, UseMnemonic = false, TextAlign = ContentAlignment.MiddleLeft, ForeColor = Muted };
            TableLayoutPanel text = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2, Margin = Padding.Empty, BackColor = Color.Transparent };
            text.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            text.RowStyles.Add(new RowStyle(SizeType.Percent, 55));
            text.RowStyles.Add(new RowStyle(SizeType.Percent, 45));
            text.Controls.Add(trialHead, 0, 0); text.Controls.Add(trialDetail, 0, 1);
            trialRollbackButton = MakeButton("立即回退", delegate { TrialRollback(); });
            trialConfirmButton = MakeButton("保留本次发布", delegate { TrialConfirm(); });
            MakePrimary(trialConfirmButton);
            // MakePrimary leaves light ink when disabled; once the countdown ends
            // the button must still read as "unavailable", not vanish.
            trialConfirmButton.EnabledChanged += delegate { trialConfirmButton.ForeColor = trialConfirmButton.Enabled ? Surface : Muted; };
            foreach (Button b in new Button[] { trialRollbackButton, trialConfirmButton })
            {
                b.AutoSize = false; b.Font = poolActionFont;
                b.Height = barHeight - bar.Padding.Vertical - Px(6);
                b.Margin = new Padding(Px(6), Px(3), 0, Px(3));
                // The retry label is longer than the first one; reserve for both.
                b.Width = TextRenderer.MeasureText("保留本次发布", b.Font, Size.Empty, TextFormatFlags.SingleLine).Width + Px(30);
            }
            FlowLayoutPanel actions = new FlowLayoutPanel { Dock = DockStyle.Right, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
                FlowDirection = FlowDirection.LeftToRight, WrapContents = false, BackColor = Color.Transparent, Margin = Padding.Empty };
            actions.Controls.Add(trialRollbackButton); actions.Controls.Add(trialConfirmButton);
            bar.Controls.Add(text); bar.Controls.Add(actions);
            tips.SetToolTip(trialConfirmButton, "保留本次试发布；超过确认时限后不能再保留，会自动回退。");
            tips.SetToolTip(trialRollbackButton, "立即恢复旧配置并回读旧出口。");
            return bar;
        }
        private void RenderTrial()
        {
            if (trialBar == null || trialHead == null || !Config.IsNewUi) return;
            TrialState t = trial;
            bool brief = t.Phase == "confirmed" || t.Phase == "rolled_back";
            bool visible = t.Phase != "idle" && !(brief && t.Id.Length > 0 && t.Id == trialDismissedId)
                && !(brief && DateTime.UtcNow >= trialHideAt);
            if (trialBar.Visible != visible) trialBar.Visible = visible;
            if (!visible) return;
            // The backend's safe message wins; fixed captions only fill the gap.
            string message = t.Message.Length > 0 ? t.Message : "";
            switch (t.Phase)
            {
                case "preparing":
                    trialBar.BackColor = Ink.WarnBack; trialHead.ForeColor = TextColor;
                    trialHead.Text = "试发布正在上线";
                    trialDetail.Text = message.Length > 0 ? message : "稍候显示确认计时；超时未保留会自动回退。";
                    break;
                case "pending":
                    trialBar.BackColor = Ink.WarnBack; trialHead.ForeColor = Warn;
                    int left = TrialSecondsNow();
                    trialHead.Text = "试发布待确认 · 剩余 " + TrialClock(left);
                    trialDetail.Text = left > 0 ? TrialCountdownDetail() : "倒计时已结束，正在自动回退并读取结果…";
                    break;
                case "confirmed":
                    trialBar.BackColor = Ink.GoodBack; trialHead.ForeColor = Good;
                    trialHead.Text = "已保留本次发布";
                    trialDetail.Text = message.Length > 0 ? message : "不会自动回退。";
                    break;
                case "rolled_back":
                    trialBar.BackColor = Ink.BadBack; trialHead.ForeColor = Bad;
                    trialHead.Text = "已回退到旧出口";
                    trialDetail.Text = message.Length > 0 ? message : "已恢复旧配置并回读旧出口。";
                    break;
                case "rollback_failed":
                    trialBar.BackColor = Ink.BadBack; trialHead.ForeColor = Bad;
                    trialHead.Text = "回退未确认";
                    trialDetail.Text = (message.Length > 0 ? message : "旧配置未确认生效") + " · 可点「重试回退」。";
                    break;
                case "conflict":
                    trialBar.BackColor = Ink.BadBack; trialHead.ForeColor = Bad;
                    trialHead.Text = "试发布冲突，未覆盖外部修改";
                    trialDetail.Text = message.Length > 0 ? message : "运行文件在试发布期间被其他操作修改；旧配置回滚副本仍保留。";
                    break;
            }
            trialConfirmButton.Visible = t.Phase == "pending";
            trialRollbackButton.Visible = t.Phase == "pending" || t.Phase == "rollback_failed";
            trialRollbackButton.Text = t.Phase == "rollback_failed" ? "重试回退" : "立即回退";
            tips.SetToolTip(trialDetail, trialDetail.Text ?? "");
        }
        private static string TrialCountdownDetail()
        {
            return "请检查业务是否正常。未确认会自动回退，关闭窗口不影响计时。";
        }
        private void TrialConfirm()
        {
            if (busy || trial == null || trial.Phase != "pending" || TrialSecondsNow() <= 0) return;
            string id = trial.Id;
            trialConfirmButton.Enabled = false;
            RunCommand("trial-confirm", new Dictionary<string, object> { { "trial_id", id } }, delegate(Dictionary<string, object> d) {
                AdoptTrialReply(d);
                if (trial.Phase == "confirmed") RunCommand("state", Empty(), HandleState, ReloadTestState, "正在核对发布结果");
            }, TrialRecheckLater, "正在保留本次发布", delegate(Dictionary<string, object> data) {
                // A refusal carries the trial state (expired, already rolled back, changed files).
                AdoptTrialReply(data);
            });
        }
        private void TrialRollback()
        {
            if (busy || trial == null || (trial.Phase != "pending" && trial.Phase != "rollback_failed")) return;
            string id = trial.Id;
            if (trial.Phase == "pending") {
                string question = "立即回退到旧出口？\r\n将恢复旧配置并回读旧出口，使用当前出口的连接会中断。";
                if (MessageBox.Show(this, question, "立即回退", MessageBoxButtons.OKCancel, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.OK) return;
            }
            trialRollbackButton.Enabled = false;
            RunCommand("trial-rollback", new Dictionary<string, object> { { "trial_id", id } }, delegate(Dictionary<string, object> d) {
                // rolled_back/conflict adopt triggers the inventory refresh.
                AdoptTrialReply(d);
            }, TrialRecheckLater, "正在回退到旧配置", delegate(Dictionary<string, object> data) {
                AdoptTrialReply(data);
            });
        }
        // A write that died without a reply (timeout, crash) says nothing about
        // the trial; ask the backend instead of guessing.
        private void TrialRecheckLater()
        {
            trialStatusForced = true;
            trialCheckDue = DateTime.UtcNow.AddSeconds(1);
        }
        // The page may be reopened during a trial, or a trial may expire while
        // this window stays open. The countdown is local; the backend is the truth
        // (state and live-groups carry the trial, and a read-only status command
        // fills the gap). Checks are never concurrent with another backend call.
        private void PollTrial()
        {
            if (!Config.IsNewUi || latencyClosing || latencyClosePending || IsDisposed || !IsHandleCreated || !Visible) return;
            bool active = trial.Phase == "preparing" || trial.Phase == "pending" || trial.Phase == "rollback_failed";
            // A forced read also runs from idle: a write with no reply may have
            // left a trial the window has not heard about yet.
            if (!active && !trialStatusForced) return;
            if (trialCheckPending || busy || trialBackend != null || DateTime.UtcNow < trialCheckDue) return;
            if (batchBackend != null) return;
            trialCheckPending = true;
            trialStatusForced = false;
            Backend backend = new Backend(); trialBackend = backend;
            ThreadPool.QueueUserWorkItem(delegate {
                BackendResult reply = backend.Run("trial-status", Empty(), null);
                PostLatency(delegate {
                    trialCheckPending = false;
                    if (trialBackend == backend) trialBackend = null;
                    if (!Config.IsNewUi || latencyClosing || IsDisposed) return;
                    if (reply.Data == null || busy) { TrialRecheckLater(); return; }
                    // Adopt only a trial-shaped answer; a refused read keeps the
                    // last known state so the countdown does not blank.
                    Dictionary<string, object> answer = Safe.GetDict(reply.Data, "trial");
                    if (answer != null) AdoptTrial(answer);
                    trialCheckDue = DateTime.UtcNow.AddSeconds(trial.Phase == "rollback_failed" ? 5 : (trial.Phase == "pending" && TrialSecondsNow() > 0 ? 5 : 2));
                });
            });
        }
        private void TickTrial()
        {
            if (!Config.IsNewUi || trialBar == null) return;
            if (trial.Phase == "preparing" || trial.Phase == "pending" || trial.Phase == "rollback_failed" || trialStatusForced) PollTrial();
            if ((trial.Phase == "confirmed" || trial.Phase == "rolled_back") && trialBar.Visible && DateTime.UtcNow >= trialHideAt)
            {
                // A brief outcome stays long enough to read, then folds into the log.
                trialDismissedId = trial.Id; RenderTrial();
            }
            if (trial.Phase != "pending" || !trialBar.Visible) return;
            int left = TrialSecondsNow();
            string shown = TrialClock(left);
            if (shown != lastTrialTick)
            {
                lastTrialTick = shown;
                trialHead.Text = "试发布待确认 · 剩余 " + shown;
                trialDetail.Text = left > 0 ? TrialCountdownDetail() : "倒计时已结束，正在自动回退并读取结果…";
                tips.SetToolTip(trialDetail, trialDetail.Text ?? "");
                // The countdown just ran out: ask the backend for the final state
                // now instead of waiting for the next quiet resync.
                if (left == 0) trialCheckDue = DateTime.MinValue;
            }
            if (trialConfirmButton != null && trialConfirmButton.Enabled != (!busy && left > 0))
                trialConfirmButton.Enabled = !busy && left > 0;
        }
    }
}
