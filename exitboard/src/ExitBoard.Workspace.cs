using System;
using System.Collections;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.Windows.Forms;

namespace ExitBoard
{
    internal sealed partial class MainForm
    {
        private sealed class ExitCard : Panel
        {
            public ListView Members;
            public Label Heading, CountLabel;
            public string DisplayName, Now;
            public int Port;
            public bool PendingPublish;
        }

        private Button addExitButton;
        private bool CanAddExit { get { return Config.IsNewUi && !busy && draftSaved && !draftSavePending && draftRevision.Length > 0; } }

        private static bool ReadExitRows(Dictionary<string, object> data, string key, out object[] exits)
        {
            exits = null;
            object value;
            if (data == null || !data.TryGetValue(key, out value) || !(value is IList)) return false;
            exits = Safe.GetArray(data, key);
            foreach (object row in exits) if (!(row is IList)) return false;
            return true;
        }

        private bool MatchesDraft(object[] exits)
        {
            if (exits.Length != draft.Count) return false;
            for (int i = 0; i < exits.Length; i++) {
                IList row = (IList)exits[i];
                if (row.Count != draft[i].Count) return false;
                for (int j = 0; j < row.Count; j++) if (row[j] as string != draft[i][j]) return false;
            }
            return true;
        }

        // Only add or remove the tail. Existing cards keep their handles, scroll position,
        // drop handlers and stable zero-based backend indices, even across an odd last row.
        private void MatchPoolCount(int count)
        {
            if (cards.Count == count) return;
            poolGrid.SuspendLayout();
            try {
                if (selectedPool >= count) selectedPool = -1;
                while (cards.Count > count) {
                    int i = cards.Count - 1;
                    ExitCard card = cards[i]; cards.RemoveAt(i);
                    columnWeights.Remove(card.Members);
                    poolGrid.Controls.Remove(card); card.Dispose();
                }
                int rows = (count + 1) / 2;
                while (poolGrid.RowStyles.Count > rows) poolGrid.RowStyles.RemoveAt(poolGrid.RowStyles.Count - 1);
                poolGrid.RowCount = rows;
                while (poolGrid.RowStyles.Count < rows) poolGrid.RowStyles.Add(new RowStyle(SizeType.Absolute, 1));
                while (cards.Count < count) {
                    int i = cards.Count;
                    ExitCard card = PoolBox(i); cards.Add(card);
                    poolGrid.Controls.Add(card, i % 2, i / 2);
                }
            } finally { poolGrid.ResumeLayout(); }
        }

        private void AddExit()
        {
            if (!CanAddExit) return;
            int before = draft.Count;
            RunCommand("exit-add", new Dictionary<string, object> { { "expected_revision", draftRevision } }, delegate(Dictionary<string, object> data) {
                // Never manufacture a local card (or port). The same state used by refresh,
                // drag/drop and publish is the acknowledgement for this operation too.
                HandleState(data);
                if (cards.Count <= before) return;
                ExitCard added = cards[cards.Count - 1];
                poolScroll.ScrollControlIntoView(added);
                AppendLog(added.DisplayName + " 已加入草稿；从节点库拖入节点后可发布。");
            }, "正在新增草稿出口");
        }

        private TabControl workspace;
        private TabPage subscriptionsPage;
        private Panel subscriptions;
        private Label sourceStatus, sourceTotal;
        private Button importSource, reloadSources;
        private bool sourcesPending, compactSources;
        private readonly List<Dictionary<string, object>> sourceRows = new List<Dictionary<string, object>>();
        private readonly List<Control> sourceActions = new List<Control>();
        private const string SourceHint = "重读列表只查看本地记录。「刷新」会下载单条订阅，不会发布出口。";

        private Control BuildWorkspace(Control board, Control toolbar)
        {
            workspace = new TabControl { Dock = DockStyle.Fill, Padding = new Point(Px(18), Px(4)), AccessibleName = "工作页", DrawMode = TabDrawMode.OwnerDrawFixed, SizeMode = TabSizeMode.Fixed, ItemSize = new Size(Px(136), Px(42)) };
            TabPage arrangement = new TabPage("出口编排") { BackColor = Back, Padding = new Padding(Px(3)) };
            arrangement.Controls.Add(board); arrangement.Controls.Add(toolbar);
            subscriptionsPage = new TabPage("订阅") { BackColor = Back, Padding = new Padding(Px(12)) };
            BuildSubscriptionsPage();
            workspace.TabPages.Add(arrangement); workspace.TabPages.Add(subscriptionsPage);
            workspace.DrawItem += DrawWorkspaceTab;
            workspace.SelectedIndexChanged += delegate {
                sourcesPending = workspace.SelectedTab == subscriptionsPage;
                LoadPendingSources();
            };
            return workspace;
        }

        private void DrawWorkspaceTab(object sender, DrawItemEventArgs e)
        {
            bool selected = (e.State & DrawItemState.Selected) == DrawItemState.Selected;
            Rectangle bounds = e.Bounds;
            Color fill = selected ? Surface : PanelBack;
            Color ink = selected ? Accent : Muted;
            using (SolidBrush brush = new SolidBrush(fill)) e.Graphics.FillRectangle(brush, bounds);
            using (Pen border = new Pen(Line)) e.Graphics.DrawRectangle(border, bounds.Left, bounds.Top, bounds.Width - 1, bounds.Height - 1);
            if (selected) using (SolidBrush marker = new SolidBrush(Accent)) e.Graphics.FillRectangle(marker, bounds.Left + Px(1), bounds.Bottom - Px(3), bounds.Width - Px(2), Px(3));
            using (Font font = Ink.Ui(12f, selected ? FontStyle.Bold : FontStyle.Regular))
                TextRenderer.DrawText(e.Graphics, workspace.TabPages[e.Index].Text, font, bounds, ink, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis);
        }

        private Button SourceButton(string text, int width, Color ink, EventHandler click)
        {
            Button button = MakeButton(text, click);
            button.AutoSize = false; button.Size = new Size(Px(width), Font.Height + Px(18));
            button.FlatAppearance.BorderSize = 0;
            button.FlatAppearance.MouseOverBackColor = ink == Bad ? Ink.BadBack : PanelBack;
            button.ForeColor = ink; button.Cursor = Cursors.Hand;
            button.Padding = button.Margin = Padding.Empty;
            return button;
        }

        private Label SourceText(string text, Color ink)
        {
            return new Label { Text = text, ForeColor = ink, UseMnemonic = false, Dock = DockStyle.Fill,
                AutoEllipsis = true, TextAlign = ContentAlignment.MiddleLeft, Margin = Padding.Empty };
        }

        private void BuildSubscriptionsPage()
        {
            sourceTotal = SourceText("已导入订阅", TextColor);
            sourceTotal.Font = poolPrimaryFont;
            sourceStatus = SourceText(SourceHint, Muted);
            reloadSources = SourceButton("重读列表", 100, Accent, delegate {
                SetSourceStatus(SourceHint, false); sourcesPending = true; LoadPendingSources();
            });
            reloadSources.BackColor = Back;
            importSource = SourceButton("导入订阅", 112, Surface, delegate { EditSource(null, ""); });
            MakePrimary(importSource);
            importSource.Margin = new Padding(Px(8), 0, 0, 0);
            var actions = Flow(new Control[] { reloadSources, importSource }, DockStyle.None);
            actions.Anchor = AnchorStyles.Right;
            var head = new TableLayoutPanel { Dock = DockStyle.Top, ColumnCount = 2, RowCount = 2,
                Height = Font.Height * 2 + Px(40), Padding = new Padding(Px(6), Px(6), 0, Px(14)) };
            head.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            head.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            head.RowStyles.Add(new RowStyle(SizeType.Percent, 55));
            head.RowStyles.Add(new RowStyle(SizeType.Percent, 45));
            head.Controls.Add(sourceTotal, 0, 0); head.Controls.Add(sourceStatus, 0, 1);
            head.Controls.Add(actions, 1, 0); head.SetRowSpan(actions, 2);
            subscriptions = new Panel { Dock = DockStyle.Fill, AutoScroll = true, BackColor = Surface,
                AccessibleName = "已导入订阅", Margin = Padding.Empty };
            subscriptions.SizeChanged += delegate {
                if (sourceRows.Count > 0 && compactSources != (subscriptions.Width < Px(960))) LayoutSources();
            };
            subscriptionsPage.Controls.Add(subscriptions); subscriptionsPage.Controls.Add(head);
        }

        private void SetSourceBusy(bool value)
        {
            if (subscriptions == null) return;
            importSource.Enabled = reloadSources.Enabled = !value;
            foreach (Control actions in sourceActions) actions.Enabled = !value;
        }

        private void SetSourceStatus(string message, bool error)
        {
            sourceStatus.ForeColor = error ? Bad : Muted;
            sourceStatus.Text = message;
            tips.SetToolTip(sourceStatus, message);
        }

        private void LoadPendingSources()
        {
            if (!sourcesPending || busy || latencyClosing || IsDisposed || workspace.SelectedTab != subscriptionsPage) return;
            sourcesPending = false;
            RunCommand("sources", Empty(), delegate(Dictionary<string, object> data) {
                RenderSources(data);
            }, "正在读取订阅列表");
        }

        // Give single-line native fields padding without making the private URL multiline.
        private TextBox SourceField(Form editor, string caption, int top, int width, bool secret)
        {
            var label = SourceText(caption, TextColor);
            label.Dock = DockStyle.None; label.SetBounds(Px(24), top, width, Font.Height + Px(4));
            var frame = new Panel { BackColor = Surface, Padding = new Padding(Px(10), Px(9), Px(10), Px(9)) };
            var field = new TextBox { BorderStyle = BorderStyle.None, Dock = DockStyle.Top, AccessibleName = caption,
                UseSystemPasswordChar = secret, MaxLength = secret ? 32767 : 100, Font = Font };
            frame.SetBounds(Px(24), label.Bottom + Px(6), width, field.PreferredHeight + frame.Padding.Vertical);
            frame.Paint += delegate(object sender, PaintEventArgs e) {
                using (var pen = new Pen(field.Focused ? Accent : Line, field.Focused ? Px(2) : 1))
                    e.Graphics.DrawRectangle(pen, 0, 0, frame.Width - 1, frame.Height - 1);
            };
            field.GotFocus += delegate { frame.Invalidate(); };
            field.LostFocus += delegate { frame.Invalidate(); };
            frame.Click += delegate { field.Focus(); };
            frame.Controls.Add(field); editor.Controls.Add(label); editor.Controls.Add(frame);
            return field;
        }

        private void EditSource(string id, string previousName)
        {
            if (busy) return;
            bool adding = id == null, saving = false;
            using (var editor = new Form { Text = adding ? "导入订阅" : "重命名订阅", Font = Font,
                BackColor = Surface, FormBorderStyle = FormBorderStyle.FixedDialog, StartPosition = FormStartPosition.CenterParent,
                ShowInTaskbar = false, MinimizeBox = false, MaximizeBox = false, AutoScaleMode = AutoScaleMode.None }) {
                int pad = Px(24), width = Px(448), top = Px(20);
                TextBox url = null;
                string help = adding ? "链接会隐藏显示，不写入桌面日志。" : "只更改本地名称，节点和检测记录不变。";
                var hint = SourceText(help, Muted);
                if (adding) {
                    url = SourceField(editor, "订阅链接", top, width - Px(84), true);
                    url.HandleCreated += delegate { Native.SetCueBanner(url, "粘贴 HTTP(S) 订阅链接"); };
                    Button paste = SourceButton("粘贴", 76, Accent, delegate {
                        try {
                            string text = Clipboard.GetText().Trim();
                            if (text.Length > 0) { url.Text = text; url.Focus(); return; }
                        } catch (System.Runtime.InteropServices.ExternalException) { }
                        hint.Text = "未读到剪贴板文本，请在链接框中按 Ctrl+V。"; hint.ForeColor = Bad;
                    });
                    paste.BackColor = SurfaceAlt; paste.Location = new Point(pad + width - paste.Width, url.Parent.Top);
                    editor.Controls.Add(paste); top = url.Parent.Bottom + Px(16);
                }
                TextBox alias = SourceField(editor, adding ? "订阅名称（可选）" : "订阅名称", top, width, false);
                alias.Text = previousName;
                EventHandler clearError = delegate { if (hint.ForeColor == Bad) { hint.Text = help; hint.ForeColor = Muted; } };
                alias.TextChanged += clearError;
                if (adding) {
                    url.TextChanged += clearError;
                    alias.HandleCreated += delegate { Native.SetCueBanner(alias, "留空使用域名"); };
                }
                hint.Dock = DockStyle.None; hint.TextAlign = ContentAlignment.TopLeft;
                hint.SetBounds(pad, alias.Parent.Bottom + Px(10), width, Font.Height * 2 + Px(6));
                var cancel = SourceButton("取消", 84, TextColor, null);
                cancel.DialogResult = DialogResult.Cancel;
                var save = SourceButton(adding ? "导入" : "保存", 96, Surface, null); MakePrimary(save);
                save.Location = new Point(pad + width - save.Width, hint.Bottom + Px(8));
                cancel.Location = new Point(save.Left - cancel.Width - Px(8), save.Top);
                editor.ClientSize = new Size(width + pad * 2, save.Bottom + Px(20));
                editor.Controls.Add(hint); editor.Controls.Add(cancel); editor.Controls.Add(save);
                editor.CancelButton = cancel; editor.AcceptButton = save;
                editor.Shown += delegate { if (adding) url.Focus(); else { alias.Focus(); alias.SelectAll(); } };
                editor.FormClosing += delegate(object sender, FormClosingEventArgs args) { args.Cancel = saving; };
                save.Click += delegate {
                    hint.ForeColor = Bad;
                    if (busy) { hint.Text = "正在同步数据，请稍后再试。"; return; }
                    string name = alias.Text.Trim();
                    var payload = new Dictionary<string, object>();
                    if (adding) {
                        Uri uri;
                        string link = url.Text.Trim();
                        if (!Uri.TryCreate(link, UriKind.Absolute, out uri) || string.IsNullOrEmpty(uri.Host)
                            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)) {
                            hint.Text = "请输入完整的 HTTP(S) 订阅链接。"; url.Focus(); return;
                        }
                        payload["url"] = link; // Backend.Run sends this only through stdin.
                    } else {
                        if (name.Length == 0) { hint.Text = "请输入订阅名称。"; alias.Focus(); return; }
                        if (name == previousName) { editor.Close(); return; }
                        payload["id"] = id;
                    }
                    if (name.Contains("://")) { hint.Text = "名称不能是链接。"; alias.Focus(); return; }
                    payload["name"] = name;
                    saving = true; editor.Enabled = false;
                    hint.ForeColor = Muted; hint.Text = adding ? "正在导入订阅…" : "正在保存名称…";
                    RunCommand(adding ? "source-add" : "source-rename", payload, delegate(Dictionary<string, object> data) {
                        saving = false; editor.Close();
                        AfterSourceChange(data, adding ? "订阅已导入" : "订阅已重命名", adding ? null : previousName);
                    }, delegate {
                        saving = false; editor.Enabled = true; hint.ForeColor = Bad; hint.Text = sourceStatus.Text;
                    }, hint.Text);
                };
                try { editor.ShowDialog(this); }
                finally { if (url != null) { url.Clear(); url.ClearUndo(); } }
            }
        }

        private void DeleteSource(string id, string name, string host, int count)
        {
            if (busy) return;
            if (!draftSaved || draftSavePending) { SetSourceStatus("请等出口草稿保存成功后再删除订阅。", true); return; }
            string detail = host.Length > 0 && host != name ? host + "  ·  " : "";
            string question = "删除订阅「" + name + "」？\r\n" + detail + count + " 个节点\r\n\r\n"
                + "只移除新出口台面的订阅链接和本地缓存，不会向服务商退订。\r\n草稿或已发布出口仍在使用时，不会删除。";
            if (MessageBox.Show(this, question, "删除订阅", MessageBoxButtons.OKCancel,
                    MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.OK) return;
            RunCommand("source-delete", new Dictionary<string, object> { { "id", id }, { "confirm", true } },
                delegate(Dictionary<string, object> data) { AfterSourceChange(data, "订阅已删除", name); }, "正在核对出口并删除订阅");
        }

        private void RefreshSource(string id)
        {
            if (busy) return;
            RunCommand("source-refresh", new Dictionary<string, object> { { "id", id } }, delegate(Dictionary<string, object> data) {
                AfterSourceChange(data, "订阅已刷新");
            }, delegate {
                // The backend retains the last good cache and records the refresh error on the row.
                sourcesPending = true; LoadPendingSources();
            }, "正在刷新所选订阅");
        }

        private void AfterSourceChange(Dictionary<string, object> data, string message, string previousName = null)
        {
            if (!RenderSources(data)) return;
            string warning = Safe.GetString(data, "warning");
            SetSourceStatus(message + "。" + (warning.Length > 0 ? warning : "运行出口未改变。"), warning.Length > 0);
            AppendLog(message);
            var request = new Dictionary<string, object>();
            if (previousName != null) request["reconcile"] = false;
            RunCommand("state", request, delegate(Dictionary<string, object> state) {
                string preferred = null;
                if (previousName != null && previousName == SelectedName(airport, AllAirports)) {
                    string renamed = Safe.GetString(Safe.GetDict(data, "source"), "name");
                    preferred = renamed.Length > 0 ? renamed : AllAirports;
                }
                HandleState(state, preferred);
            }, delegate { SetSourceStatus(message + "，但节点库同步失败，请在出口编排中点击「刷新」。", true); }, "正在更新节点库");
        }

        private void ShowSourceError(string command, Dictionary<string, object> data)
        {
            string action = command == "source-add" ? "导入订阅" : command == "source-refresh" ? "刷新订阅"
                : command == "source-rename" ? "重命名订阅" : command == "source-delete" ? "删除订阅" : "读取订阅";
            // Only the fixed operation name goes to the log. Business reasons stay in the UI.
            string detail = Safe.RedactLinks(Safe.JoinArray(data, "errors"));
            if (detail.Length == 0) detail = "未收到有效结果，请检查后台后重试。";
            SetSourceStatus(action + "失败：" + detail, true); AppendLog(action + "失败");
        }


        private static long? SourceNumber(Dictionary<string, object> row, string key)
        {
            object value; long n;
            if (!row.TryGetValue(key, out value) || value == null || !long.TryParse(Convert.ToString(value, CultureInfo.InvariantCulture), NumberStyles.Integer, CultureInfo.InvariantCulture, out n) || n < 0) return null;
            return n;
        }

        private static string FormatBytes(long bytes)
        {
            string[] units = { "B", "KiB", "MiB", "GiB", "TiB", "PiB" };
            decimal amount = bytes; int i = 0;
            while (amount >= 1024m && i < units.Length - 1) { amount /= 1024m; i++; }
            return amount.ToString("0.##", CultureInfo.InvariantCulture) + " " + units[i];
        }

        private static string FormatTraffic(Dictionary<string, object> row)
        {
            long? used = SourceNumber(row, "used_bytes"), total = SourceNumber(row, "total_bytes");
            if (used.HasValue && total.HasValue) return FormatBytes(used.Value) + " / " + FormatBytes(total.Value);
            if (used.HasValue) return "已用 " + FormatBytes(used.Value);
            return total.HasValue ? "总量 " + FormatBytes(total.Value) : "";
        }

        private static string FormatExpiry(Dictionary<string, object> row)
        {
            long? seconds = SourceNumber(row, "expire");
            if (!seconds.HasValue || seconds.Value == 0 || seconds.Value > 253402300799L) return "";
            return DateTimeOffset.FromUnixTimeSeconds(seconds.Value).ToLocalTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        }

        private static string FormatUpdated(Dictionary<string, object> row)
        {
            DateTimeOffset stamp;
            return DateTimeOffset.TryParse(Safe.GetString(row, "updated"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out stamp)
                ? stamp.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) : "未记录";
        }

        private bool RenderSources(Dictionary<string, object> data)
        {
            object raw;
            if (!data.TryGetValue("sources", out raw) || !(raw is IList)) {
                SetSourceStatus("未取得订阅列表，请重读列表。", true); return false;
            }
            int count = 0;
            sourceRows.Clear();
            foreach (object value in (IList)raw) {
                var row = value as Dictionary<string, object>;
                if (Safe.GetString(row, "id").Length == 0) continue;
                sourceRows.Add(row); count += Safe.GetInt(row, "node_count");
            }
            sourceTotal.Text = sourceRows.Count + " 个订阅   ·   " + count + " 个节点";
            LayoutSources();
            return true;
        }

        private void LayoutSources()
        {
            int offset = -subscriptions.AutoScrollPosition.Y;
            compactSources = subscriptions.Width < Px(960);
            subscriptions.SuspendLayout();
            try {
                subscriptions.AutoScrollPosition = Point.Empty;
                sourceActions.Clear();
                while (subscriptions.Controls.Count > 0) subscriptions.Controls[0].Dispose();
                if (sourceRows.Count == 0) {
                    var empty = SourceText("还没有订阅。点击右上角「导入订阅」添加第一个链接。", Muted);
                    empty.TextAlign = ContentAlignment.MiddleCenter;
                    subscriptions.Controls.Add(empty); return;
                }
                var table = new TableLayoutPanel { Dock = DockStyle.Top, Margin = Padding.Empty, BackColor = Surface,
                    ColumnCount = compactSources ? 2 : 6, RowCount = 0, Height = 0 };
                table.SuspendLayout();
                if (compactSources) table.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
                else foreach (int weight in new int[] { 29, 10, 24, 16, 21 })
                    table.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, weight));
                table.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, Px(220)));
                if (!compactSources) {
                    int header = AddSourceLine(table, Font.Height + Px(22));
                    string[] columns = { "订阅名称", "节点数", "已用 / 总流量", "到期日期", "最近更新", "操作" };
                    for (int i = 0; i < columns.Length; i++) {
                        Label title = SourceText(columns[i], Ink.AccentDark);
                        title.BackColor = PanelBack;
                        if (i == 0) title.Padding = new Padding(Px(20), 0, 0, 0);
                        if (i == 5) title.TextAlign = ContentAlignment.MiddleCenter;
                        table.Controls.Add(title, i, header);
                    }
                }
                foreach (var row in sourceRows) AddSourceRow(table, row);
                table.ResumeLayout(false);
                subscriptions.Controls.Add(table);
            } finally { subscriptions.ResumeLayout(true); }
            subscriptions.AutoScrollPosition = new Point(0, offset);
            SetSourceBusy(busy);
        }

        private static int AddSourceLine(TableLayoutPanel table, int height)
        {
            table.RowStyles.Add(new RowStyle(SizeType.Absolute, height));
            table.Height += height;
            return table.RowCount++;
        }

        private void AddSourceRow(TableLayoutPanel table, Dictionary<string, object> row)
        {
            string id = Safe.GetString(row, "id"), name = Safe.GetString(row, "name"), host = Safe.GetString(row, "host");
            if (name.Length == 0) name = host.Length > 0 ? host : "订阅";
            int count = Safe.GetInt(row, "node_count");
            string quota = FormatTraffic(row), expiry = FormatExpiry(row), updated = FormatUpdated(row);
            bool failed = Safe.GetString(row, "error").Length > 0;
            int height = cardHeadingFont.Height + Px(compactSources ? 9 : 16);
            int line = AddSourceLine(table, height);
            AddSourceLine(table, height);
            var title = SourceText(name, TextColor); title.Font = cardHeadingFont;
            title.Padding = new Padding(Px(20), 0, Px(12), 0);
            table.Controls.Add(title, 0, line);
            if (host.Length > 0 && host != name) {
                // Keep long names on the same baseline as short ones: reserve one line for ellipsis.
                title.Padding = new Padding(Px(20), height - cardHeadingFont.Height - Px(2), Px(12), 0);
                var domain = SourceText(host, Muted); domain.Padding = new Padding(Px(20), Px(3), Px(12), 0);
                domain.TextAlign = ContentAlignment.TopLeft; table.Controls.Add(domain, 0, line + 1);
            } else table.SetRowSpan(title, 2);

            var refresh = SourceButton("刷新", 62, Accent, delegate { RefreshSource(id); });
            var rename = SourceButton("重命名", 78, Accent, delegate { EditSource(id, name); });
            var delete = SourceButton("删除", 60, Bad, delegate { DeleteSource(id, name, host, count); });
            var actions = Flow(new Control[] { refresh, rename, delete }, DockStyle.None);
            actions.BackColor = Surface; actions.Anchor = AnchorStyles.None;
            foreach (Control button in actions.Controls) button.AccessibleName = button.Text + "订阅：" + name;
            sourceActions.Add(actions); table.Controls.Add(actions, table.ColumnCount - 1, line); table.SetRowSpan(actions, 2);

            if (compactSources) {
                string sync = count + " 个节点    ·    " + (failed ? "刷新失败，保留缓存    ·    " : "") + "最近更新  " + updated;
                string detail = (quota.Length > 0 ? "流量  " + quota : "未提供流量")
                    + (expiry.Length > 0 ? "    ·    " + expiry + " 到期" : "");
                Label status = SourceText(sync, failed ? Bad : TextColor), traffic = SourceText(detail, Muted);
                status.Padding = new Padding(Px(20), 0, 0, 0); traffic.Padding = new Padding(Px(20), 0, 0, Px(6));
                table.Controls.Add(status, 0, AddSourceLine(table, height)); table.SetColumnSpan(status, 2);
                table.Controls.Add(traffic, 0, AddSourceLine(table, height + Px(6))); table.SetColumnSpan(traffic, 2);
            } else {
                string[] values = { count.ToString(), quota, expiry, updated };
                for (int i = 0; i < values.Length; i++) {
                    bool missing = values[i].Length == 0;
                    Label cell = SourceText(missing ? "—" : values[i], missing ? Muted : TextColor);
                    table.Controls.Add(cell, i + 1, line);
                    if (i == 3 && failed) {
                        cell.TextAlign = ContentAlignment.BottomLeft;
                        var failure = SourceText("刷新失败，保留缓存", Bad);
                        failure.TextAlign = ContentAlignment.TopLeft; table.Controls.Add(failure, i + 1, line + 1);
                    } else table.SetRowSpan(cell, 2);
                }
            }
            var divider = new Panel { BackColor = Back, Dock = DockStyle.Fill, Margin = Padding.Empty };
            table.Controls.Add(divider, 0, AddSourceLine(table, Px(1))); table.SetColumnSpan(divider, table.ColumnCount);
        }
    }
}
