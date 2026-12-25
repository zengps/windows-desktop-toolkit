using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Forms;

internal sealed class MonitorState
{
    internal readonly bool Running;
    internal readonly string Text;
    internal MonitorState(bool running, string text) { Running = running; Text = text; }
}

internal sealed class SessionRow
{
    public string Key { get; set; }
    public string Detail { get; set; }
    public string CopyId { get; set; }
    public string[] Cells { get; set; }
    public JudgeWindow Judge { get; set; }
}

// Only the exact ledger belongs in the comparison. Old log confirmations stay in Detail.
internal sealed class JudgeWindow
{
    public bool Available { get; set; }
    public string Since { get; set; }
    public JudgeCount[] Judges { get; set; }
}

internal sealed class JudgeCount
{
    public string Name { get; set; }
    public string Model { get; set; }
    public long? Calls { get; set; }
    public long? Successes { get; set; }
    public long? Failures { get; set; }
    public long? Unresolved { get; set; }
}

// The adapters own process identity, session discovery and monitor policy. This form
// owns presentation, including independent single-flight polls for state and sessions.
internal sealed partial class MonitorPage : Form
{
    private sealed class SessionGrid : DataGridView { public SessionGrid() { DoubleBuffered = true; } }
    private static readonly Color Ink = SystemInformation.HighContrast ? SystemColors.WindowText : Color.FromArgb(30, 41, 59);
    private static readonly Color Muted = SystemInformation.HighContrast ? SystemColors.WindowText : Color.FromArgb(71, 85, 105);
    private static readonly Color Accent = SystemInformation.HighContrast ? SystemColors.Highlight : Color.FromArgb(17, 94, 89);
    private static readonly Color AccentInk = SystemInformation.HighContrast ? SystemColors.HighlightText : Color.White;
    private static readonly Color Canvas = SystemInformation.HighContrast ? SystemColors.Window : Color.FromArgb(244, 247, 249);
    private static readonly Color Surface = SystemColors.Window;
    private static readonly Color Rule = SystemInformation.HighContrast ? SystemColors.WindowFrame : Color.FromArgb(215, 225, 229);
    private static readonly Color Alert = SystemInformation.HighContrast ? Ink : Color.FromArgb(159, 57, 34);
    private readonly Func<MonitorState> probe;
    private readonly Action startAction, stopAction;
    private readonly Func<SessionRow[]> load;
    private readonly Action<SessionRow> takeover;
    private readonly Label monitor = Caption("读取监工状态…"), listTitle = Caption("会话"), stamp = Caption("正在读取会话…");
    private readonly TextBox filter = new TextBox(), detail = new TextBox();
    private readonly Button start = Btn("启动监工"), stop = Btn("停止监工"), refresh = Btn("刷新"), copy = Btn("复制 ID"), rescue = Btn("接管会话");
    private readonly Button pause = Btn("暂停刷新");
    private readonly TableLayoutPanel reg = Line(2);
    private readonly Button more = Btn("展开详情");
    private readonly ComboBox scope = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, AccessibleName = "裁判统计范围", Width = 135, Anchor = AnchorStyles.Right };
    private readonly SessionGrid comparison = new SessionGrid();
    private readonly Label period = Caption("");
    private bool hasSnapshot;
    private SessionRow[] judgedRows;
    private SessionRow judgedSelection;
    private int lastScope = -1;
    private readonly SessionGrid grid = new SessionGrid();
    private readonly Timer timer = new Timer { Interval = 500 };
    private MonitorState current;
    private SessionRow[] rows = new SessionRow[0];
    private DateTime nextState, nextLoad, deadline;
    private bool loading, probing, acting, changingRows, sortDescending, paused, closeWhenIdle;
    private bool? desired;
    private int sortColumn = -1, epoch;

    private static Label Caption(string text) { return new Label { Text = text, AutoSize = true, Anchor = AnchorStyles.Left, ForeColor = Ink, Margin = new Padding(0, 3, 12, 3), UseMnemonic = false }; }
    private static Button Btn(string text) {
        var button = new Button { Text = text, AutoSize = true, MinimumSize = new Size(72, 31), Anchor = AnchorStyles.Right,
            FlatStyle = FlatStyle.Flat, BackColor = Surface, ForeColor = Ink, Margin = new Padding(5, 2, 0, 2) };
        button.FlatAppearance.BorderColor = Rule; return button;
    }
    private static TableLayoutPanel Line(int count)
    {
        var p = new TableLayoutPanel { ColumnCount = count, RowCount = 1, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Dock = DockStyle.Top, Margin = Padding.Empty };
        for (int i = 0; i < count; i++) p.ColumnStyles.Add(new ColumnStyle(i == 0 ? SizeType.Percent : SizeType.AutoSize, i == 0 ? 100 : 0));
        return p;
    }

    private void FormatGrid(DataGridView g) {
        g.ReadOnly = true; g.MultiSelect = false; g.AllowUserToAddRows = g.AllowUserToDeleteRows = g.AllowUserToResizeRows = false;
        g.RowHeadersVisible = false; g.SelectionMode = DataGridViewSelectionMode.FullRowSelect;
        g.BackgroundColor = Surface; g.BorderStyle = BorderStyle.None; g.CellBorderStyle = DataGridViewCellBorderStyle.SingleHorizontal;
        g.GridColor = Rule; g.EnableHeadersVisualStyles = false; g.ColumnHeadersBorderStyle = DataGridViewHeaderBorderStyle.None;
        var head = g.ColumnHeadersDefaultCellStyle; head.BackColor = Canvas; head.ForeColor = Muted; head.SelectionBackColor = Canvas; head.SelectionForeColor = Muted;
        head.Padding = new Padding(5, 4, 5, 4); head.WrapMode = DataGridViewTriState.False; g.ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.AutoSize;
        var cell = g.DefaultCellStyle; cell.SelectionBackColor = Accent; cell.SelectionForeColor = AccentInk; cell.BackColor = Surface; cell.ForeColor = Ink;
        g.AutoSizeRowsMode = DataGridViewAutoSizeRowsMode.AllCellsExceptHeaders; cell.Padding = new Padding(5, 4, 5, 4);
        g.AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill;
    }

    private Control BuildComparison() {
        var body = new TableLayoutPanel { ColumnCount = 1, RowCount = 1, Dock = DockStyle.Top, AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink, Margin = Padding.Empty, BackColor = Surface };
        body.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        comparison.AccessibleName = "分裁判调用统计"; comparison.Dock = DockStyle.Top; comparison.Margin = Padding.Empty;
        FormatGrid(comparison);
        comparison.ScrollBars = ScrollBars.Vertical;
        comparison.DefaultCellStyle.SelectionBackColor = Surface;
        comparison.DefaultCellStyle.SelectionForeColor = Ink;
        comparison.TabStop = false;
        comparison.AllowUserToResizeColumns = false;
        foreach (string h in new string[] { "裁判", "请求模型", "调用", "成功", "失败", "未结算" }) {
            int weight = h == "裁判" ? 120 : h == "请求模型" ? 150 : 95;
            int min = h == "裁判" || h == "请求模型" ? 80 : 58;
            var col = new DataGridViewTextBoxColumn { Name = h, HeaderText = h, FillWeight = weight,
                MinimumWidth = min, SortMode = DataGridViewColumnSortMode.NotSortable };
            if (comparison.Columns.Count >= 2) col.AutoSizeMode = DataGridViewAutoSizeColumnMode.None;
            col.HeaderCell.Style.Alignment = DataGridViewContentAlignment.MiddleCenter;
            col.DefaultCellStyle.Alignment = DataGridViewContentAlignment.MiddleCenter;
            comparison.Columns.Add(col);
        }
        // Give all four counts one width; only the two text columns absorb rounding and scrollbar space.
        comparison.ClientSizeChanged += delegate {
            int width = Math.Max(comparison.Columns[2].MinimumWidth, comparison.ClientSize.Width * 95 / 650);
            for (int i = 2; i < 6; i++) if (comparison.Columns[i].Width != width) comparison.Columns[i].Width = width;
        };
        body.Controls.Add(comparison, 0, 0);
        return body;
    }

    private void UpdateJudges(SessionRow selected) {
        bool one = scope.SelectedIndex == 1;
        if (ReferenceEquals(judgedRows, rows) && lastScope == scope.SelectedIndex && (!one || ReferenceEquals(selected, judgedSelection))) return;
        judgedRows = rows; lastScope = scope.SelectedIndex; judgedSelection = selected;
        var subset = one ? (selected == null ? new SessionRow[0] : new SessionRow[] { selected }) : rows;
        var windows = subset.Where(r => r.Judge != null && r.Judge.Available && r.Judge.Judges != null &&
            r.Judge.Judges.All(j => j != null && j.Calls.HasValue && j.Successes.HasValue && j.Failures.HasValue && j.Unresolved.HasValue))
            .Select(r => r.Judge).ToArray();
        int known = windows.Length;
        bool partial = known < subset.Length;
        var groups = windows.SelectMany(w => w.Judges).GroupBy(j => new { j.Name, j.Model });
        long sum = 0;
        int index = 0;
        foreach (var group in groups) {
            long calls = group.Sum(j => j.Calls.Value);
            long successes = group.Sum(j => j.Successes.Value);
            long failures = group.Sum(j => j.Failures.Value);
            long unresolved = group.Sum(j => j.Unresolved.Value);
            sum += calls;
            if (index >= comparison.Rows.Count) comparison.Rows.Add();
            var row = comparison.Rows[index++];
            object[] values = { group.Key.Name, String.IsNullOrEmpty(group.Key.Model) ? "未配置" : group.Key.Model,
                calls, successes, failures, unresolved };
            for (int i = 0; i < values.Length; i++)
                if (!object.Equals(row.Cells[i].Value, values[i])) row.Cells[i].Value = values[i];
            row.Cells[4].Style.ForeColor = failures > 0 ? Alert : Muted;
        }
        while (comparison.Rows.Count > index) comparison.Rows.RemoveAt(comparison.Rows.Count - 1);
        comparison.ClearSelection();
        comparison.CurrentCell = null;

        // Measure the visible grid, not the unscaled row template. Only lists
        // longer than four rows need a scrollbar; shorter ones end at the last row.
        comparison.Parent.Visible = index > 0;
        if (index > 0) {
            int height = comparison.ColumnHeadersHeight;
            for (int i = 0; i < Math.Min(index, 4); i++) height += comparison.Rows[i].Height;
            comparison.Height = height;
        }
        scope.Enabled = rows.Length > 0;

        if (!hasSnapshot) period.Text = "正在读取…";
        else if (subset.Length == 0) period.Text = one ? "请选择会话" : "暂无会话";
        else if (known == 0) period.Text = "统计不可用 · 0 / " + subset.Length + " 个会话";
        else {
            DateTime since;
            string origin = DateTime.TryParse(windows[0].Since, CultureInfo.InvariantCulture,
                DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out since)
                ? " · 自 " + since.ToLocalTime().ToString("yyyy-MM-dd") + " 起" : "";
            string group = one ? "选中会话" : partial ? ("已统计 " + known + " / " + subset.Length + " 个会话") : ("全部 " + subset.Length + " 个会话");
            period.Text = group + " · 累计 " + sum.ToString("N0") + " 次"
                + (index == 0 ? " · 暂无裁判调用" : origin);
        }
    }


    partial void CreatePresentation(ref bool created, DesktopStartup startup);
    partial void SelectionPresented(SessionRow selected);
    partial void FilterWorkspaceRows(List<SessionRow> visible);

    private void PrepareSessionGrid(string[] headers) {
        grid.AccessibleName = "会话列表"; grid.Dock = DockStyle.Fill; grid.Margin = Padding.Empty;
        grid.Paint += delegate(object sender, PaintEventArgs e) {
            if (grid.RowCount != 0) return;
            var bounds = grid.ClientRectangle; int head = grid.ColumnHeadersHeight;
            bounds.Y += head; bounds.Height -= head;
            string message = rows.Length > 0 ? "没有符合筛选条件的会话" : loading ? "正在读取会话…" : "暂无会话";
            TextRenderer.DrawText(e.Graphics, message, Font, bounds, Muted, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
        };
        FormatGrid(grid);
        foreach (var h in headers) {
            bool wide = h.Contains("目录") || h.Contains("任务") || h.Contains("名称") || h == "监工" || h == "最后活动";
            grid.Columns.Add(new DataGridViewTextBoxColumn { Name = h, HeaderText = h == "裁判" ? "裁判调用" : h, Visible = h != "会话 ID", MinimumWidth = 46, FillWeight = wide ? 145 : 64, SortMode = DataGridViewColumnSortMode.Programmatic });
        }
    }

    private void CreateDefaultPresentation(DesktopStartup startup) {
        var page = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 7, Padding = new Padding(16, 12, 16, 10) };
        page.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        for (int i = 0; i < 7; i++) page.RowStyles.Add(new RowStyle(i == 4 ? SizeType.Percent : i == 6 ? SizeType.Absolute : SizeType.AutoSize, i == 4 ? 100 : 0));
        Controls.Add(page);
        var service = Line(4); service.Padding = new Padding(10, 5, 9, 5); service.BackColor = Surface;
        monitor.Dock = DockStyle.Fill; monitor.AutoSize = false; monitor.TextAlign = ContentAlignment.MiddleLeft; monitor.AutoEllipsis = true;
        monitor.Font = new Font(Font, FontStyle.Bold);
        service.Controls.Add(monitor, 0, 0); service.Controls.Add(start, 1, 0); service.Controls.Add(stop, 2, 0);
        reg.BackColor = Surface; reg.Margin = new Padding(14,0,0,0); var regText = Caption(""); regText.ForeColor = Muted; regText.Margin = new Padding(0,0,3,0);
        var regButton = Btn("开启自启"); reg.Controls.Add(regText, 0, 0); reg.Controls.Add(regButton, 1, 0); service.Controls.Add(reg, 3, 0); page.Controls.Add(service, 0, 0); startup.Bind(regText, regButton);
        var sectionFont = new Font(Font.FontFamily, 13, FontStyle.Bold);
        var sectionPadding = new Padding(0, 10, 0, 6);
        var judgeHead = Line(3); judgeHead.Padding = sectionPadding; var heading = Caption("裁判统计"); heading.Font = sectionFont;
        judgeHead.Controls.Add(heading, 0, 0); period.ForeColor = Muted; judgeHead.Controls.Add(period, 1, 0);
        judgeHead.Controls.Add(scope, 2, 0);
        page.Controls.Add(judgeHead, 0, 1); page.Controls.Add(BuildComparison(), 0, 2);
        var bar = Line(5); bar.Padding = sectionPadding; listTitle.Font = sectionFont; bar.Controls.Add(listTitle, 0, 0);
        bar.Controls.Add(Caption("筛选"), 1, 0); filter.Anchor = AnchorStyles.Right; filter.Width = 168; bar.Controls.Add(filter, 2, 0); bar.Controls.Add(pause, 3, 0); bar.Controls.Add(refresh, 4, 0); page.Controls.Add(bar, 0, 3);
        page.Controls.Add(grid, 0, 4);
        var actions = Line(takeover == null ? 2 : 4); actions.Padding = new Padding(0, 6, 0, 2); stamp.ForeColor = Muted;
        actions.Controls.Add(stamp, 0, 0); actions.Controls.Add(more, 1, 0); if (takeover != null) { actions.Controls.Add(copy, 2, 0); actions.Controls.Add(rescue, 3, 0); }
        page.Controls.Add(actions, 0, 5);
        detail.Visible = false; page.Controls.Add(detail, 0, 6);
        more.Click += delegate { bool show = !detail.Visible; page.SuspendLayout(); detail.Visible = show; page.RowStyles[6].SizeType = show ? SizeType.Percent : SizeType.Absolute; page.RowStyles[6].Height = show ? 42 : 0; more.Text = show ? "收起详情" : "展开详情"; page.ResumeLayout(true); };
    }

    internal MonitorPage(string title, DesktopStartup startup, Func<MonitorState> state, Action startMonitor, Action stopMonitor,
        string[] headers, Func<SessionRow[]> loadRows, Action<SessionRow> take) {
        probe = state; startAction = startMonitor; stopAction = stopMonitor; load = loadRows; takeover = take;
        SuspendLayout(); Text = title; Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
        AutoScaleDimensions = new SizeF(96, 96); AutoScaleMode = AutoScaleMode.Dpi;
        Font = new Font("Microsoft YaHei UI", 9.5F); BackColor = Canvas; ForeColor = Ink;
        StartPosition = FormStartPosition.CenterScreen; ClientSize = new Size(985, 618); MinimumSize = new Size(750, 505);
        start.Enabled = stop.Enabled = false;
        filter.AccessibleName = "筛选会话";
        detail.AccessibleName = "选中会话详情"; detail.Dock = DockStyle.Fill; detail.Margin = Padding.Empty; detail.Multiline = true; detail.ReadOnly = true; detail.BackColor = Surface; detail.ForeColor = Ink; detail.ScrollBars = ScrollBars.Vertical;
        scope.Items.AddRange(new object[] {"全部会话汇总", "仅选中会话"}); scope.SelectedIndex = 0;
        scope.SelectedIndexChanged += delegate { UpdateJudges(Selected()); };
        PrepareSessionGrid(headers);
        bool created = false;
        CreatePresentation(ref created, startup);
        if (!created) CreateDefaultPresentation(startup);
        filter.TextChanged += delegate { ApplyRows(); };
        grid.ColumnHeaderMouseClick += delegate(object sender, DataGridViewCellMouseEventArgs e) { SortBy(e.ColumnIndex); };
        grid.KeyDown += delegate(object sender, KeyEventArgs e) { if (e.Control && e.KeyCode == Keys.Space && grid.CurrentCell != null) { SortBy(grid.CurrentCell.ColumnIndex); e.SuppressKeyPress = true; } };
        grid.SelectionChanged += delegate { if (!changingRows) ShowDetail(); };
        refresh.Click += delegate { if (!loading) ReadRows(); nextState = DateTime.MinValue; Poll(); };
        pause.Click += delegate { paused = !paused; pause.Text = paused ? "恢复刷新" : "暂停刷新"; if (!paused) { nextLoad = DateTime.MinValue; Poll(); } };
        start.Click += delegate { Change(true); }; stop.Click += delegate { Change(false); };
        copy.Click += delegate { var row = Selected(); if (row != null) TryUserAction(delegate { Clipboard.SetText(row.CopyId); }, "复制失败"); };
        rescue.Click += delegate { var row = Selected(); if (row != null) TryUserAction(delegate { take(row); }, "接管失败"); };
        // Presentation is complete before the first poll or selection update.
        ShowDetail(); timer.Tick += delegate { Poll(); };
        Shown += delegate { var area = Screen.FromControl(this).WorkingArea; if (Width > area.Width || Height > area.Height) Bounds = area; Poll(); timer.Start(); };
        Resize += delegate { if (WindowState != FormWindowState.Minimized) Poll(); };
        FormClosing += delegate(object sender, FormClosingEventArgs e) {
            if (acting && e.CloseReason == CloseReason.UserClosing) { e.Cancel = true; closeWhenIdle = true; monitor.Text = "正在完成启停操作，完成后自动关闭页面…"; }
        };
        FormClosed += delegate { timer.Dispose(); }; ResumeLayout(true);
    }

    private void SortBy(int column) {
        if (column < 0) return;
        if (sortColumn >= 0) grid.Columns[sortColumn].HeaderCell.SortGlyphDirection = SortOrder.None;
        sortDescending = sortColumn == column && !sortDescending; sortColumn = column;
        grid.Columns[column].HeaderCell.SortGlyphDirection = sortDescending ? SortOrder.Descending : SortOrder.Ascending; ApplyRows();
    }
    private SessionRow Selected() { return grid.CurrentRow == null ? null : grid.CurrentRow.Tag as SessionRow; }
    private void ShowDetail() {
        var row = Selected(); string text = row == null ? (rows.Length == 0 ? "暂无会话详情。" : "没有符合筛选条件的会话。") : row.Detail;
        text = (text ?? "").Replace("\r\n", "\n").Replace("\n", "\r\n"); if (detail.Text != text) detail.Text = text;
        copy.Enabled = row != null && !string.IsNullOrEmpty(row.CopyId); rescue.Enabled = copy.Enabled; more.Enabled = row != null || detail.Visible;
        UpdateJudges(row);
        SelectionPresented(row);
    }
    private static int CompareCell(string a, string b) {
        double x, y; if (double.TryParse((a ?? "").TrimEnd('%'), out x) && double.TryParse((b ?? "").TrimEnd('%'), out y)) return x.CompareTo(y);
        return StringComparer.CurrentCultureIgnoreCase.Compare(a, b);
    }
    private void ApplyRows() {
        string q = filter.Text.Trim(); var visible = rows.Where(r => q.Length == 0 || r.Cells.Any(v => v != null && v.IndexOf(q, StringComparison.CurrentCultureIgnoreCase) >= 0) || (!string.IsNullOrEmpty(r.CopyId) && r.CopyId.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0)).ToList();
        FilterWorkspaceRows(visible);
        if (sortColumn >= 0) visible.Sort(delegate(SessionRow a, SessionRow b) { int n = CompareCell(a.Cells[sortColumn], b.Cells[sortColumn]); return n == 0 ? StringComparer.Ordinal.Compare(a.Key, b.Key) : sortDescending ? -n : n; });
        changingRows = true;
        try {
            var before = Selected(); int oldTop = grid.FirstDisplayedScrollingRowIndex;
            if (grid.Columns.Contains("模型")) foreach (string col in new string[] { "模型", "任务" }) {
                int c = grid.Columns[col].Index; grid.Columns[c].Visible = rows.Any(r => !String.IsNullOrWhiteSpace(r.Cells[c]));
            }
            bool same = grid.Rows.Count == visible.Count;
            for (int i = 0; same && i < visible.Count; i++) same = ((SessionRow)grid.Rows[i].Tag).Key == visible[i].Key;
            if (!same) grid.Rows.Clear();
            int selected = -1;
            for (int i = 0; i < visible.Count; i++) {
                var item = visible[i]; if (!same) grid.Rows.Add(item.Cells);
                var gr = grid.Rows[i]; gr.Tag = item;
                if (same) for (int j = 0; j < item.Cells.Length; j++) if (!object.Equals(gr.Cells[j].Value, item.Cells[j])) gr.Cells[j].Value = item.Cells[j];
                if (before != null && item.Key == before.Key) selected = i;
            }
            if (!same && visible.Count > 0) { grid.CurrentCell = grid.Rows[Math.Max(selected, 0)].Cells[0]; if (oldTop >= 0) grid.FirstDisplayedScrollingRowIndex = Math.Min(oldTop, visible.Count - 1); }
        } finally { changingRows = false; }
        listTitle.Text = "会话列表  ·  " + (visible.Count == rows.Length && q.Length == 0 ? rows.Length.ToString() : visible.Count + " / " + rows.Length);
        ShowDetail();
    }
    private void TryUserAction(Action action, string title) { try { action(); } catch (Exception ex) { MessageBox.Show(this, ex.Message, title, MessageBoxButtons.OK, MessageBoxIcon.Warning); } }
    private bool ClosedPage { get { return Disposing || IsDisposed || !IsHandleCreated; } }
    private void Poll() {
        if (ClosedPage || !Visible || WindowState == FormWindowState.Minimized) return;
        if (!acting && !probing && DateTime.UtcNow >= nextState) ReadState();
        if (!paused && !loading && DateTime.UtcNow >= nextLoad) ReadRows();
    }
    private async void ReadState() {
        probing = true; int sampleEpoch = epoch;
        try {
            var result = await Task.Run(probe); if (ClosedPage || epoch != sampleEpoch) return;
            current = result;
            if (desired.HasValue && desired.Value != result.Running && DateTime.UtcNow < deadline) return;
            if (desired.HasValue && desired.Value != result.Running) MessageBox.Show(this, "未确认监工状态已改变。请检查监工日志后重试。", "监工状态", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            desired = null; monitor.Text = result.Text;
        } catch (Exception ex) { if (!ClosedPage && epoch == sampleEpoch) { current = null; desired = null; monitor.Text = "无法读取监工状态：" + ex.Message; } }
        finally { probing = false; nextState = DateTime.UtcNow.AddSeconds(1.5); if (!ClosedPage) SetButtons(); }
    }
    private async void ReadRows() {
        loading = true; refresh.Enabled = false;
        try {
            var snapshot = await Task.Run(load); if (ClosedPage) return;
            rows = snapshot; hasSnapshot = true; ApplyRows(); stamp.Text = "更新于 " + DateTime.Now.ToString("HH:mm:ss");
        } catch (Exception ex) { if (!ClosedPage) stamp.Text = "刷新失败" + (rows.Length > 0 ? "（保留上次结果）" : "") + "：" + ex.Message; }
        finally { loading = false; nextLoad = DateTime.UtcNow.AddSeconds(2); if (!ClosedPage) { refresh.Enabled = true; if (grid.RowCount == 0) grid.Invalidate(); } }
    }
    private void SetButtons() {
        bool ready = current != null && !acting && !desired.HasValue; start.Enabled = ready && !current.Running; stop.Enabled = ready && current.Running;
    }
    private async void Change(bool run) {
        if (acting || desired.HasValue || current == null || current.Running == run) return;
        epoch++; acting = true; reg.Enabled = false; SetButtons(); monitor.Text = run ? "正在启动监工…" : "正在停止监工…";
        try {
            await Task.Run(run ? startAction : stopAction); if (ClosedPage) return;
            desired = run; deadline = DateTime.UtcNow.AddSeconds(run ? 60 : 15);
        } catch (Exception ex) { if (!ClosedPage) MessageBox.Show(this, ex.Message, run ? "启动失败" : "停止失败", MessageBoxButtons.OK, MessageBoxIcon.Warning); }
        finally { acting = false; nextState = DateTime.MinValue; if (!ClosedPage) { reg.Enabled = true; if (closeWhenIdle) Close(); else { SetButtons(); Poll(); } } }
    }
    // Worker thread only. Drain both pipes concurrently, including on a noisy failure.
    internal static string Run(string exe, string args, string cwd, int timeoutMs) {
        var utf8 = new UTF8Encoding(false);
        var info = new ProcessStartInfo(exe, args) { WorkingDirectory = cwd, UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = utf8, StandardErrorEncoding = utf8 };
        using (var p = Process.Start(info)) {
            var stdout = p.StandardOutput.ReadToEndAsync(); var stderr = p.StandardError.ReadToEndAsync();
            if (!p.WaitForExit(timeoutMs)) { try { p.Kill(); } catch (InvalidOperationException) { } throw new TimeoutException("读取超时：" + System.IO.Path.GetFileName(exe)); }
            if (!Task.WaitAll(new Task[] {stdout, stderr}, 2500)) throw new TimeoutException("输出管道未关闭");
            if (p.ExitCode != 0) { string msg = stderr.Result.Trim(); if (msg.Length == 0) msg = stdout.Result.Trim(); if (msg.Length > 350) msg = msg.Substring(0, 350); throw new InvalidOperationException(System.IO.Path.GetFileName(exe) + " (" + p.ExitCode + ") " + msg); }
            return stdout.Result;
        }
    }
}
