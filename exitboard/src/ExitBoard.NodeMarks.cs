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
                    ApplyLiveGroups(Safe.GetBool(reply.Data, "ok") ? Safe.GetArray(reply.Data, "groups") : new object[0]);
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
    }
}
