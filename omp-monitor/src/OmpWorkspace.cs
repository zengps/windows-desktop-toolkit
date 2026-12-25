using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows.Forms;

// Qiaomu Design / IBM Carbon: native controls, continuous surfaces and explicit scope.
internal sealed partial class MonitorPage
{
    private const int ColSource = 0, ColPid = 1, ColStatus = 2, ColModel = 3, ColContext = 4;
    private static readonly Color QInk = SystemInformation.HighContrast ? SystemColors.WindowText : Color.FromArgb(24, 34, 48);
    private static readonly Color QMuted = SystemInformation.HighContrast ? SystemColors.WindowText : Color.FromArgb(82, 96, 113);
    private static readonly Color QPage = SystemInformation.HighContrast ? SystemColors.Window : Color.FromArgb(243, 245, 248);
    private static readonly Color QSurface = SystemColors.Window;
    private static readonly Color QBorder = SystemInformation.HighContrast ? SystemColors.WindowFrame : Color.FromArgb(217, 223, 231);
    private static readonly Color QBlue = SystemInformation.HighContrast ? SystemColors.Highlight : Color.FromArgb(36, 87, 167);
    private static readonly Color QBlueHover = SystemInformation.HighContrast ? SystemColors.Highlight : Color.FromArgb(27, 70, 140);
    private static readonly Color QSelected = SystemInformation.HighContrast ? SystemColors.Highlight : Color.FromArgb(231, 239, 251);
    private static readonly Color QSelectedInk = SystemInformation.HighContrast ? SystemColors.HighlightText : QInk;
    private static readonly Color QRail = SystemInformation.HighContrast ? SystemColors.Control : Color.FromArgb(24, 34, 48);
    private static readonly Color QRailInk = SystemInformation.HighContrast ? SystemColors.ControlText : Color.FromArgb(240, 243, 246);
    private static readonly Color QRailMuted = SystemInformation.HighContrast ? SystemColors.ControlText : Color.FromArgb(194, 204, 217);
    private static readonly Color QNavSelected = SystemInformation.HighContrast ? SystemColors.Highlight : Color.FromArgb(51, 65, 85);
    private static readonly Color QError = SystemInformation.HighContrast ? SystemColors.WindowText : Color.FromArgb(159, 56, 45);
    private static readonly Color QRunning = SystemInformation.HighContrast ? SystemColors.WindowText : Color.FromArgb(22, 89, 68);
    private static readonly Color QWaiting = SystemInformation.HighContrast ? SystemColors.WindowText : Color.FromArgb(146, 91, 14);
    private static readonly Color QSearch = SystemInformation.HighContrast ? SystemColors.Control : Color.FromArgb(230, 235, 242);
    private static readonly Color QHover = SystemInformation.HighContrast ? SystemColors.ControlLight : Color.FromArgb(219, 230, 247);
    private static readonly Color QPressed = SystemInformation.HighContrast ? SystemColors.ControlDark : Color.FromArgb(200, 218, 244);
    private static readonly Color QTrackOff = SystemInformation.HighContrast ? SystemColors.ControlDark : Color.FromArgb(182, 193, 207);
    private enum WorkspaceIcon { None, Sessions, Ledger, Settings, Refresh, Pause, Play, Stop, Search, Clear, Details, Copy, Locate, Back, Logon }
    private readonly ToolTip workspaceTips = new ToolTip { AutoPopDelay = 15000, InitialDelay = 500, ReshowDelay = 100 };
    private readonly List<Font> workspaceFonts = new List<Font>();
    private readonly Dictionary<Button, Size> workspaceButtonSizes = new Dictionary<Button, Size>();
    private readonly Control[] workspaceLastFocus = new Control[3];
    private Label sessionTotal, runningTotal, attentionTotal, selectionId, selectionState, workspaceHeading, ledgerSelection;
    private Label workspaceMonitorBadge, workspaceServiceState, workspaceRefreshState, ledgerHealth, ledgerEmptyTitle, ledgerEmptyText;
    private Control workspaceLedgerEmpty;
    private Button attentionJump, copyDetailButton, ledgerSessionButton, monitorSummary, judgeSummary, fieldButton;
    private readonly RadioButton[] ledgerOptions = new RadioButton[2];
    private readonly RadioButton[] sourceOptions = new RadioButton[3];
    private int sourceFilter; // 0 = 全部, 1 = 桌面 OMP, 2 = Orca
    private WorkspaceToggle desktopRescueToggle, orcaRescueToggle, judgeToggle;
    private WorkspaceStepper consecutiveStepper, hourlyStepper;
    private Label policyStatusLabel;
    private OmpMonitor.Program.RescuePolicy appliedPolicy;
    private bool policyLoaded, policySaving, policyDirty, policyApplying, policyLoadFailed;
    private WorkspaceTextPane detailPane, fieldPane;
    private bool compactColumns, showingFields;
    private SessionRow displayedFields;
    private string filterReturnKey;
    private int filterReturnColumn;
    private Control[] workspaceViews;
    private Button[] workspaceNavigation;
    private SessionRow[] overviewSnapshot;
    private bool overviewReady;
    private int workspaceView = -1;
    private string ledgerFocusedName, ledgerFocusedModel, workspaceCopiedKey, workspaceCopiedDetail;
    private int ledgerFocusedColumn;
    private Action workspaceFit;
    private Action<bool> workspaceHeadFit;

    // Borderless GDI+ pill switch: avoids boxy WinForms CheckBox chrome while keeping full keyboard/a11y support.
    private sealed class WorkspaceToggle : Control
    {
        private bool isChecked, hovered;
        internal event EventHandler CheckedChanged;

        internal WorkspaceToggle(string accessibleName)
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.Selectable, true);
            AccessibleName = accessibleName;
            AccessibleRole = AccessibleRole.CheckButton;
            Cursor = Cursors.Hand;
            Size = new Size(44, 24);
            Margin = Padding.Empty;
        }

        internal bool Checked
        {
            get { return isChecked; }
            set
            {
                if (isChecked == value) return;
                isChecked = value;
                AccessibleDescription = isChecked ? "已开启" : "已关闭";
                Invalidate();
            }
        }

        private void Toggle()
        {
            if (!Enabled) return;
            Checked = !Checked;
            if (CheckedChanged != null) CheckedChanged(this, EventArgs.Empty);
        }

        protected override void OnClick(EventArgs e) { base.OnClick(e); Focus(); Toggle(); }
        protected override void OnKeyDown(KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Space || e.KeyCode == Keys.Enter) { Toggle(); e.SuppressKeyPress = true; }
            base.OnKeyDown(e);
        }
        protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); hovered = true; Invalidate(); }
        protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); hovered = false; Invalidate(); }
        protected override void OnGotFocus(EventArgs e) { base.OnGotFocus(e); Invalidate(); }
        protected override void OnLostFocus(EventArgs e) { base.OnLostFocus(e); Invalidate(); }
        protected override void OnEnabledChanged(EventArgs e) { base.OnEnabledChanged(e); Invalidate(); }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            int pad = Math.Max(2, DeviceDpi * 2 / 96);
            int h = Height - pad * 2;
            int w = Width - pad * 2;
            if (h < 8 || w < h) return;
            Color track = !Enabled ? QBorder : isChecked ? (hovered ? QBlueHover : QBlue) : (hovered ? QMuted : QTrackOff);
            using (var path = new GraphicsPath()) {
                path.AddArc(pad, pad, h, h, 90, 180);
                path.AddArc(pad + w - h, pad, h, h, 270, 180);
                path.CloseFigure();
                using (var brush = new SolidBrush(track)) g.FillPath(brush, path);
            }
            int inset = Math.Max(3, DeviceDpi * 3 / 96);
            int d = h - inset * 2;
            int x = isChecked ? (pad + w - inset - d) : (pad + inset);
            using (var brush = new SolidBrush(QSurface)) g.FillEllipse(brush, x, pad + inset, d, d);
            if (Focused) DrawWorkspaceFocus(g, this);
        }
    }

    // Inline flat numeric stepper (- value +): replaces clunky NumericUpDown / ComboBox boxes.
    private sealed class WorkspaceStepper : TableLayoutPanel
    {
        private readonly Button minus, plus;
        private readonly Label readout;
        private readonly int minVal, maxVal;
        private int currentVal;
        internal event EventHandler ValueChanged;

        internal WorkspaceStepper(string name, int min, int max, int initial, Font numericFont, string unit)
        {
            minVal = min; maxVal = max; currentVal = initial;
            ColumnCount = 4; RowCount = 1; AutoSize = true; AutoSizeMode = AutoSizeMode.GrowAndShrink;
            Margin = Padding.Empty; BackColor = QPage;
            for (int i = 0; i < 4; i++) ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            RowStyles.Add(new RowStyle(SizeType.AutoSize));
            minus = StepButton("−", "减少" + name);
            readout = new Label { Text = initial.ToString(CultureInfo.InvariantCulture), Font = numericFont, ForeColor = QInk,
                BackColor = QSearch, AutoSize = false, Size = new Size(44, 30), TextAlign = ContentAlignment.MiddleCenter,
                Margin = Padding.Empty, UseMnemonic = false, AccessibleName = name };
            plus = StepButton("+", "增加" + name);
            var unitLabel = new Label { Text = unit, ForeColor = QMuted, AutoSize = true, Anchor = AnchorStyles.Left,
                Margin = new Padding(8, 0, 0, 0), UseMnemonic = false };
            minus.Click += delegate { SetValue(currentVal - 1, true); };
            plus.Click += delegate { SetValue(currentVal + 1, true); };
            Controls.Add(minus, 0, 0); Controls.Add(readout, 1, 0); Controls.Add(plus, 2, 0); Controls.Add(unitLabel, 3, 0);
            SyncButtons();
        }

        private static Button StepButton(string glyph, string accessibleName)
        {
            var b = new Button { Text = glyph, AccessibleName = accessibleName, AutoSize = false, Size = new Size(30, 30),
                FlatStyle = FlatStyle.Flat, BackColor = QSearch, ForeColor = QInk, Margin = Padding.Empty,
                UseMnemonic = false, Cursor = Cursors.Hand };
            b.FlatAppearance.BorderSize = 0;
            b.FlatAppearance.MouseOverBackColor = QHover;
            b.FlatAppearance.MouseDownBackColor = QPressed;
            return b;
        }

        internal int Value
        {
            get { return currentVal; }
            set { SetValue(value, false); }
        }

        internal void ScaleParts(float scale)
        {
            int btn = (int)(30 * scale);
            minus.Size = plus.Size = new Size(btn, btn);
            readout.Size = new Size((int)(44 * scale), btn);
        }

        private void SetValue(int next, bool userTriggered)
        {
            int clamped = Math.Max(minVal, Math.Min(maxVal, next));
            if (clamped == currentVal) { SyncButtons(); return; }
            currentVal = clamped;
            readout.Text = currentVal.ToString(CultureInfo.InvariantCulture);
            SyncButtons();
            if (userTriggered && ValueChanged != null) ValueChanged(this, EventArgs.Empty);
        }

        private void SyncButtons()
        {
            minus.Enabled = Enabled && currentVal > minVal;
            plus.Enabled = Enabled && currentVal < maxVal;
        }

        protected override void OnEnabledChanged(EventArgs e)
        {
            base.OnEnabledChanged(e);
            SyncButtons();
            readout.ForeColor = Enabled ? QInk : SystemColors.GrayText;
        }
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SendMessage(IntPtr handle, int message, IntPtr parameter, string text);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SendMessage(IntPtr handle, int message, IntPtr parameter, IntPtr value);

    // Keep the native EDIT control for selection, accessibility and keyboard navigation.
    // The right inset doubles as a drag target; it never takes width from the text on overflow.
    private sealed class WorkspaceTextPane : Panel
    {
        private const int GetLineCount = 0xBA, GetFirstVisibleLine = 0xCE, LineScroll = 0xB6;
        internal readonly TextBox Editor;
        private int first, lines, page, wheelDelta, grab = -1;
        private bool hot;

        internal WorkspaceTextPane(TextBox editor)
        {
            Editor = editor;
            Dock = DockStyle.Fill; Margin = Padding.Empty; Padding = new Padding(0, 0, 12, 0);
            DoubleBuffered = true; BackColor = QSurface;
            editor.Multiline = true; editor.ReadOnly = true; editor.WordWrap = true; editor.ScrollBars = ScrollBars.None;
            editor.Visible = true; editor.HideSelection = false; editor.BorderStyle = BorderStyle.None;
            editor.Dock = DockStyle.Fill; editor.Margin = Padding.Empty; editor.BackColor = QSurface; editor.ForeColor = QInk;
            editor.HandleCreated += Sync; editor.TextChanged += Sync; editor.SizeChanged += Sync; editor.FontChanged += Sync;
            editor.VisibleChanged += Sync; editor.KeyUp += Sync; editor.MouseUp += Sync; editor.GotFocus += Sync;
            editor.LostFocus += delegate { Invalidate(); };
            editor.MouseMove += delegate(object sender, MouseEventArgs e) { if (e.Button == MouseButtons.Left) Sync(sender, e); };
            editor.MouseWheel += Wheel; MouseWheel += Wheel;
            editor.KeyDown += delegate(object sender, KeyEventArgs e) {
                if (e.Modifiers != Keys.None || (e.KeyCode != Keys.PageDown && e.KeyCode != Keys.PageUp)) return;
                MoveTo(first + (e.KeyCode == Keys.PageDown ? 1 : -1) * Math.Max(1, page - 1));
                e.SuppressKeyPress = true;
            };
            Controls.Add(editor);
        }

        private int Query(int message) { return SendMessage(Editor.Handle, message, IntPtr.Zero, IntPtr.Zero).ToInt32(); }
        private void Sync(object sender, EventArgs e)
        {
            if (!Editor.IsHandleCreated || !Editor.Visible || Editor.ClientSize.Height == 0) return;
            lines = Query(GetLineCount); first = Query(GetFirstVisibleLine);
            int next = lines > 1 ? Editor.GetFirstCharIndexFromLine(1) : -1;
            int height = next < 0 ? 0 : Editor.GetPositionFromCharIndex(next).Y - Editor.GetPositionFromCharIndex(0).Y;
            page = Math.Max(1, Editor.ClientSize.Height / (height > 0 ? height : Editor.Font.Height));
            if (first > Math.Max(0, lines - page)) MoveTo(lines - page);
            Invalidate();
        }

        private void MoveTo(int line)
        {
            int target = Math.Max(0, Math.Min(lines - page, line));
            if (target == first || !Editor.IsHandleCreated) return;
            SendMessage(Editor.Handle, LineScroll, IntPtr.Zero, new IntPtr(target - first));
            first = Query(GetFirstVisibleLine); Invalidate();
        }

        private void Wheel(object sender, MouseEventArgs e)
        {
            var handled = e as HandledMouseEventArgs;
            if (handled != null) handled.Handled = true;
            wheelDelta += e.Delta;
            int step = SystemInformation.MouseWheelScrollLines;
            MoveTo(first - (wheelDelta / 120) * (step < 0 ? page : step));
            wheelDelta %= 120;
        }

        private Rectangle Thumb()
        {
            if (lines <= page || Height <= 0) return Rectangle.Empty;
            int height = Math.Min(Height, Math.Max(20 * DeviceDpi / 96, (int)((long)Height * page / lines)));
            int top = (int)((long)(Height - height) * first / (lines - page));
            return new Rectangle(Width - Padding.Right, top, Padding.Right, height);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            if (Editor.Focused) {
                using (var brush = new SolidBrush(QBlue)) e.Graphics.FillRectangle(brush, 0, 0, Width - Padding.Right, Padding.Top);
            }
            var thumb = Thumb(); if (thumb.IsEmpty) return;
            int width = Math.Max(2, (hot || grab >= 0 ? 6 : 4) * DeviceDpi / 96);
            int x = thumb.Left + thumb.Width / 2;
            Color color = grab >= 0 ? QBlue : hot || SystemInformation.HighContrast ? QMuted : Color.FromArgb(145, 159, 178);
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            using (var pen = new Pen(color, width)) {
                pen.StartCap = pen.EndCap = LineCap.Round;
                e.Graphics.DrawLine(pen, x, thumb.Top + width / 2, x, thumb.Bottom - width / 2);
            }
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            var thumb = Thumb(); if (e.Button != MouseButtons.Left || thumb.IsEmpty) return;
            if (thumb.Contains(e.Location)) { grab = e.Y - thumb.Top; Capture = true; Invalidate(); }
            else MoveTo(first + (e.Y < thumb.Top ? -page : page));
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            var thumb = Thumb();
            if (grab >= 0 && Height > thumb.Height)
                MoveTo((int)Math.Round((e.Y - grab) * (double)(lines - page) / (Height - thumb.Height)));
            bool over = thumb.Contains(e.Location);
            if (hot != over) { hot = over; Invalidate(); }
        }

        protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); hot = false; Invalidate(); }
        protected override void OnMouseUp(MouseEventArgs e) { base.OnMouseUp(e); Capture = false; }
        protected override void OnMouseCaptureChanged(EventArgs e) { base.OnMouseCaptureChanged(e); if (!Capture) { grab = -1; Invalidate(); } }
    }

    private Font WorkspaceFont(string family, float size, FontStyle style = FontStyle.Regular)
    {
        var font = new Font(family, size, style);
        workspaceFonts.Add(font);
        return font;
    }

    private static Label WorkspaceLabel(string text, Font font, Color color)
    {
        return new Label { Text = text, Font = font, ForeColor = color, AutoSize = true,
            UseMnemonic = false, Margin = Padding.Empty, Anchor = AnchorStyles.Left };
    }

    private static TableLayoutPanel WorkspaceStack(int count, int fillRow)
    {
        var panel = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = count, Margin = Padding.Empty };
        panel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        for (int i = 0; i < count; i++) panel.RowStyles.Add(new RowStyle(i == fillRow ? SizeType.Percent : SizeType.AutoSize, i == fillRow ? 100 : 0));
        return panel;
    }

    private void StyleWorkspaceButton(Button button, int width, WorkspaceIcon icon)
    {
        button.AutoSize = false;
        button.MinimumSize = new Size(width, 34);
        button.Size = new Size(width == 0 ? 144 : width, 34);
        button.BackColor = QPage; button.ForeColor = QBlue;
        button.FlatStyle = FlatStyle.Flat; button.FlatAppearance.BorderSize = 0;
        button.TextAlign = icon == WorkspaceIcon.None ? ContentAlignment.MiddleCenter : ContentAlignment.MiddleLeft;
        button.Padding = icon == WorkspaceIcon.None ? Padding.Empty : new Padding(32, 0, 4, 0);
        button.Margin = new Padding(4, 0, 0, 0);
        button.FlatAppearance.MouseOverBackColor = QHover;
        button.FlatAppearance.MouseDownBackColor = QPressed;
        button.UseMnemonic = false;
        workspaceButtonSizes.Add(button, new Size(width, 34));
        button.Paint += delegate(object sender, PaintEventArgs e) {
            var actual = icon;
            if (icon == WorkspaceIcon.Pause && button.Text == "恢复刷新") actual = WorkspaceIcon.Play;
            if (actual != WorkspaceIcon.None) DrawWorkspaceIcon(e.Graphics, button, actual);
            if (button.Focused) DrawWorkspaceFocus(e.Graphics, button);
        };
    }

    private static void DrawWorkspaceFocus(Graphics graphics, Control control)
    {
        var bounds = Rectangle.Inflate(control.ClientRectangle, -3, -3);
        using (var pen = new Pen(control.ForeColor) { DashStyle = DashStyle.Dot }) graphics.DrawRectangle(pen, bounds);
    }

    private void DrawWorkspaceIcon(Graphics graphics, Control button, WorkspaceIcon icon)
    {
        float scale = DeviceDpi / 96F;
        var state = graphics.Save();
        graphics.TranslateTransform(11 * scale, (button.ClientSize.Height - 16 * scale) / 2F);
        graphics.ScaleTransform(scale, scale);
        graphics.SmoothingMode = SmoothingMode.AntiAlias;
        Color ink = button.Enabled ? button.ForeColor : SystemColors.GrayText;
        using (var pen = new Pen(ink, 1.4F))
        {
            pen.StartCap = pen.EndCap = LineCap.Round;
            if (icon == WorkspaceIcon.Sessions) {
                graphics.DrawRectangle(pen, 1, 2, 14, 12); graphics.DrawLine(pen, 1, 6, 15, 6);
                graphics.DrawLine(pen, 5, 6, 5, 14); graphics.DrawLine(pen, 8, 10, 12, 10);
            } else if (icon == WorkspaceIcon.Ledger) {
                graphics.DrawLine(pen, 2, 14, 14, 14); graphics.DrawLine(pen, 4, 10, 4, 14);
                graphics.DrawLine(pen, 8, 6, 8, 14); graphics.DrawLine(pen, 12, 2, 12, 14);
            } else if (icon == WorkspaceIcon.Settings) {
                graphics.DrawLine(pen, 2, 4, 14, 4); graphics.DrawLine(pen, 2, 12, 14, 12);
                graphics.DrawRectangle(pen, 5, 2, 3, 4); graphics.DrawRectangle(pen, 10, 10, 3, 4);
            } else if (icon == WorkspaceIcon.Refresh) {
                graphics.DrawArc(pen, 2, 2, 12, 12, 35, 285);
                graphics.DrawLine(pen, 10, 1, 14, 2); graphics.DrawLine(pen, 14, 2, 13, 6);
            } else if (icon == WorkspaceIcon.Pause) {
                graphics.DrawRectangle(pen, 3, 2, 3, 12); graphics.DrawRectangle(pen, 10, 2, 3, 12);
            } else if (icon == WorkspaceIcon.Play) {
                graphics.DrawLine(pen, 4, 2, 13, 8); graphics.DrawLine(pen, 13, 8, 4, 14); graphics.DrawLine(pen, 4, 14, 4, 2);
            } else if (icon == WorkspaceIcon.Stop) {
                graphics.DrawRectangle(pen, 3, 3, 10, 10);
            } else if (icon == WorkspaceIcon.Search) {
                graphics.DrawEllipse(pen, 1, 1, 10, 10); graphics.DrawLine(pen, 10, 10, 15, 15);
            } else if (icon == WorkspaceIcon.Clear) {
                graphics.DrawLine(pen, 4, 4, 12, 12); graphics.DrawLine(pen, 12, 4, 4, 12);
            } else if (icon == WorkspaceIcon.Details) {
                bool open = button.Text.StartsWith("收起", StringComparison.Ordinal);
                graphics.DrawLine(pen, 3, open ? 10 : 6, 8, open ? 5 : 11); graphics.DrawLine(pen, 8, open ? 5 : 11, 13, open ? 10 : 6);
            } else if (icon == WorkspaceIcon.Copy) {
                graphics.DrawRectangle(pen, 5, 5, 9, 10); graphics.DrawLine(pen, 11, 2, 2, 2); graphics.DrawLine(pen, 2, 2, 2, 12);
            } else if (icon == WorkspaceIcon.Locate) {
                graphics.DrawEllipse(pen, 3, 3, 10, 10); graphics.DrawLine(pen, 8, 0, 8, 5);
                graphics.DrawLine(pen, 8, 11, 8, 16); graphics.DrawLine(pen, 0, 8, 5, 8); graphics.DrawLine(pen, 11, 8, 16, 8);
            } else if (icon == WorkspaceIcon.Back) {
                graphics.DrawLine(pen, 7, 3, 2, 8); graphics.DrawLine(pen, 2, 8, 7, 13); graphics.DrawLine(pen, 2, 8, 14, 8);
            } else if (icon == WorkspaceIcon.Logon) {
                graphics.DrawLine(pen, 9, 2, 14, 2); graphics.DrawLine(pen, 14, 2, 14, 14); graphics.DrawLine(pen, 14, 14, 9, 14);
                graphics.DrawLine(pen, 1, 8, 10, 8); graphics.DrawLine(pen, 6, 4, 10, 8); graphics.DrawLine(pen, 10, 8, 6, 12);
            }
        }
        graphics.Restore(state);
    }

    private static int SessionColumnMinimum(string name)
    {
        return name == "来源" ? 56 : name == "PID" ? 66 : name == "状态" ? 92 : name == "工作目录" ? 122 : name == "任务" ? 146
            : name == "上下文" ? 78 : name == "监工" ? 122 : name == "裁判" ? 84 : 68;
    }

    partial void FilterWorkspaceRows(List<SessionRow> visible)
    {
        if (sourceFilter == 1) visible.RemoveAll(r => r.Cells.Length <= ColSource || r.Cells[ColSource] != "OMP");
        else if (sourceFilter == 2) visible.RemoveAll(r => r.Cells.Length <= ColSource || r.Cells[ColSource] != "Orca");
    }

    private void FitSessionColumns()
    {
        if (grid.ClientSize.Width == 0) return;
        bool compact = grid.ClientSize.Width < 860 * DeviceDpi / 96;
        if (compact == compactColumns) return;
        compactColumns = compact;
        // Only these two columns migrate. The shared row binder owns model/task visibility.
        if (compact && grid.CurrentCell != null && (grid.CurrentCell.OwningColumn.Name == "监工" || grid.CurrentCell.OwningColumn.Name == "裁判"))
            grid.CurrentCell = grid.CurrentRow.Cells[0];
        grid.Columns["监工"].Visible = grid.Columns["裁判"].Visible = !compact;
        if (hasSnapshot) UpdateWorkspaceSummary(Selected());
    }

    private Button SummarySort(string name, int width, Font font)
    {
        var button = Btn(name); StyleWorkspaceButton(button, width, WorkspaceIcon.None);
        button.Font = font; button.BackColor = QSurface; button.ForeColor = QMuted; button.Margin = Padding.Empty;
        button.AutoEllipsis = true; button.Visible = false; button.AccessibleDescription = "按" + name + "排序，再次激活反向排序";
        button.Click += delegate { SortBy(grid.Columns[name].Index); };
        return button;
    }

    private void SetSummarySort(Button button, string name, SessionRow selected)
    {
        button.Visible = compactColumns && selected != null;
        if (!compactColumns || selected == null) return;
        int column = grid.Columns[name].Index;
        string value = selected.Cells[column];
        button.Text = name + " " + (String.IsNullOrEmpty(value) ? "—" : value)
            + (sortColumn == column ? sortDescending ? " ↓" : " ↑" : "");
        button.ForeColor = sortColumn == column ? QBlue : QMuted;
        workspaceTips.SetToolTip(button, button.Text + " · 单击按" + grid.Columns[column].HeaderText + "排序");
    }

    private void UpdateWorkspaceSummary(SessionRow selected)
    {
        selectionId.Text = selected == null ? "会话详情" : selected.Cells[ColSource] + " · PID " + selected.Cells[ColPid];
        if (selected == null) selectionState.Text = rows.Length == 0 ? "暂无会话" : "无匹配结果，可切换来源或清空筛选";
        else {
            string context = "上下文 " + (String.IsNullOrEmpty(selected.Cells[ColContext]) ? "—" : selected.Cells[ColContext]);
            string model = selected.Cells[ColModel];
            // Keep a single inline separator so GDI AutoEllipsis never collapses a line break onto the prior token.
            selectionState.Text = selected.Cells[ColStatus] + " · " + context
                + (String.IsNullOrEmpty(model) ? "" : " · " + model);
        }
        selectionState.ForeColor = selected != null && WorkspaceAttention(selected.Cells[ColStatus]) ? QError
            : selected != null && WorkspaceWaiting(selected.Cells[ColStatus]) ? QWaiting : QMuted;
        workspaceTips.SetToolTip(selectionState, selectionState.Text);
        SetSummarySort(monitorSummary, "监工", selected); SetSummarySort(judgeSummary, "裁判", selected);
        fieldButton.Visible = copyDetailButton.Visible = selected != null;
        if (selected == null) showingFields = false;
        fieldButton.Text = showingFields ? "返回详情" : "全部字段";
        if (showingFields && !ReferenceEquals(selected, displayedFields)) {
            var text = new System.Text.StringBuilder();
            foreach (DataGridViewColumn column in grid.Columns) {
                if (text.Length > 0) text.AppendLine();
                string value = selected.Cells[column.Index];
                text.Append(column.HeaderText).Append("：").Append(String.IsNullOrEmpty(value) ? "—" : value);
            }
            string full = text.ToString();
            if (fieldPane.Editor.Text != full) fieldPane.Editor.Text = full;
            displayedFields = selected;
        }
        fieldPane.Visible = showingFields; detailPane.Visible = !showingFields;
        // Either reader can be hidden by a view switch; the splitter still works for empty/error text.
        more.Enabled = true;
    }

    private static bool WorkspaceAttention(string value)
    {
        return value == "报错" || value == "屏幕不可读" || value == "屏幕无正文" || value == "无控制台"
            || value == "需处理" || value == "异常中断" || value == "身份冲突";
    }

    private static bool WorkspaceRunning(string value)
    {
        return value == "运行中" || value == "自动重试中" || value == "压缩上下文";
    }

    private static bool WorkspaceWaiting(string value)
    {
        return value == "等待授权" || value == "等待回答" || value == "等待确认计划" || value == "等待操作";
    }

    private void SwitchWorkspaceView(int index)
    {
        if (workspaceView == index) return;
        if (workspaceView >= 0 && workspaceViews[workspaceView].ContainsFocus) {
            Control focused = ActiveControl;
            var container = focused as ContainerControl;
            while (container != null && container.ActiveControl != null) { focused = container.ActiveControl; container = focused as ContainerControl; }
            workspaceLastFocus[workspaceView] = focused;
        }
        workspaceView = index;
        for (int i = 0; i < workspaceViews.Length; i++) {
            workspaceViews[i].Visible = i == index;
            workspaceNavigation[i].BackColor = i == index ? QNavSelected : QRail;
            workspaceNavigation[i].ForeColor = SystemInformation.HighContrast && i == index ? SystemColors.HighlightText : QRailInk;
            workspaceNavigation[i].AccessibleDescription = (i == index ? "当前页面；" : "切换页面；") + "Alt+" + (i + 1);
            workspaceNavigation[i].FlatAppearance.MouseOverBackColor = SystemInformation.HighContrast && i != index ? SystemColors.ControlLight : QNavSelected;
            workspaceNavigation[i].FlatAppearance.MouseDownBackColor = SystemInformation.HighContrast ? SystemColors.ControlDark : Color.FromArgb(69, 86, 110);
        }
        workspaceViews[index].BringToFront();
        workspaceHeading.Text = workspaceNavigation[index].Text;
        listTitle.Visible = index == 0;
        if (index == 2 && (!policyLoaded || policyLoadFailed)) RefreshPolicyAsync();
        if (workspaceFit != null) workspaceFit();
    }

    private async void RefreshPolicyAsync()
    {
        if (policySaving || desktopRescueToggle == null) return;
        try {
            var policy = await Task.Run(delegate { return OmpMonitor.Program.LoadRescuePolicy(); });
            if (IsDisposed || Disposing) return;
            appliedPolicy = policy;
            ApplyPolicyValues(policy);
            policyLoaded = true;
            policyLoadFailed = false;
            SetPolicyControlsEnabled(true);
            policyStatusLabel.Text = "更改后即时写入配置，后台监工下轮自动生效（无需重启）。";
            policyStatusLabel.ForeColor = QMuted;
        } catch (Exception ex) {
            if (IsDisposed || Disposing) return;
            policyLoadFailed = true;
            SetPolicyControlsEnabled(false);
            policyStatusLabel.Text = "读取救援策略失败：" + PolicyErrorText(ex);
            policyStatusLabel.ForeColor = QError;
        }
    }

    // A failed node child prints a multi-line stack; the settings page has one
    // status line, so keep the actionable first line and cap its length.
    private static string PolicyErrorText(Exception error)
    {
        string text = error == null ? "" : (error.Message ?? "");
        int cut = text.IndexOfAny(new char[] { '\r', '\n' });
        if (cut >= 0) text = text.Substring(0, cut);
        text = text.Trim();
        return text.Length > 160 ? text.Substring(0, 157) + "…" : text;
    }

    private void SetPolicyControlsEnabled(bool enabled)
    {
        if (desktopRescueToggle == null) return;
        desktopRescueToggle.Enabled = orcaRescueToggle.Enabled = judgeToggle.Enabled = enabled;
        consecutiveStepper.Enabled = hourlyStepper.Enabled = enabled;
    }

    // Applying a loaded or saved policy must not look like a user edit: each
    // Checked/Value assignment would otherwise schedule another complete save.
    private void ApplyPolicyValues(OmpMonitor.Program.RescuePolicy policy)
    {
        if (policy == null || desktopRescueToggle == null) return;
        policyApplying = true;
        try
        {
            desktopRescueToggle.Checked = policy.DesktopRescueEnabled;
            orcaRescueToggle.Checked = policy.OrcaRescueEnabled;
            judgeToggle.Checked = policy.JudgeEnabled;
            consecutiveStepper.Value = policy.MaxConsecutive;
            hourlyStepper.Value = policy.MaxSendsPerWindow;
        }
        finally { policyApplying = false; }
    }

    private async void SavePolicyAsync()
    {
        if (!policyLoaded || desktopRescueToggle == null) return;
        if (policySaving) { policyDirty = true; return; }
        policySaving = true;
        policyStatusLabel.Text = "正在保存策略…";
        policyStatusLabel.ForeColor = QMuted;
        try {
            do {
                policyDirty = false;
                bool desktop = desktopRescueToggle.Checked;
                bool orca = orcaRescueToggle.Checked;
                bool judge = judgeToggle.Checked;
                int consecutive = consecutiveStepper.Value;
                int hourly = hourlyStepper.Value;
                var saved = await Task.Run(delegate {
                    return OmpMonitor.Program.SaveRescuePolicy(desktop, orca, judge, consecutive, hourly);
                });
                if (IsDisposed || Disposing) return;
                appliedPolicy = saved;
                if (!policyDirty) {
                    ApplyPolicyValues(saved);
                    policyStatusLabel.Text = "已保存 · 后台监工将在下轮自动生效（" + DateTime.Now.ToString("HH:mm:ss") + "）";
                    policyStatusLabel.ForeColor = QRunning;
                }
            } while (policyDirty);
        } catch (Exception ex) {
            if (IsDisposed || Disposing) return;
            // The controls still showed the values the user picked. Put the
            // last confirmed policy back so the page cannot imply a save that
            // never reached config.json.
            ApplyPolicyValues(appliedPolicy);
            policyStatusLabel.Text = "保存失败：" + PolicyErrorText(ex);
            policyStatusLabel.ForeColor = QError;
        } finally {
            policySaving = false;
        }
    }

    private void FocusWorkspaceView()
    {
        var previous = workspaceLastFocus[workspaceView];
        if (previous != null && previous.CanFocus) previous.Focus();
        else if (workspaceView == 0) grid.Focus();
        else if (workspaceView == 1) {
            var option = ledgerOptions[scope.SelectedIndex];
            if (option.CanFocus) option.Focus(); else if (comparison.CanFocus) comparison.Focus(); else workspaceNavigation[1].Focus();
        }
        else if (start.CanFocus) start.Focus();
        else if (stop.CanFocus) stop.Focus();
    }

    private void RestoreWorkspaceLedgerFocus()
    {
        if (comparison.CurrentCell != null || comparison.Rows.Count == 0) return;
        foreach (DataGridViewRow row in comparison.Rows) {
            if (Convert.ToString(row.Cells[0].Value) != ledgerFocusedName || Convert.ToString(row.Cells[1].Value) != ledgerFocusedModel) continue;
            comparison.CurrentCell = row.Cells[ledgerFocusedColumn];
            return;
        }
        comparison.CurrentCell = comparison.Rows[0].Cells[0];
    }

    private void RevealWorkspaceCell(DataGridViewCell target)
    {
        if (grid.CurrentCell != target) grid.CurrentCell = target;
        // Re-selecting the same result does not make DataGridView scroll it back into view.
        if (grid.Visible && !target.Displayed) grid.FirstDisplayedScrollingRowIndex = target.RowIndex;
    }

    private void LocateWorkspaceAttention()
    {
        int count = grid.Rows.Count;
        int origin = grid.CurrentRow == null ? -1 : grid.CurrentRow.Index;
        for (int offset = 1; offset <= count; offset++) {
            var candidate = grid.Rows[(origin + offset) % count];
            if (!WorkspaceAttention(Convert.ToString(candidate.Cells[ColStatus].Value))) continue;
            RevealWorkspaceCell(candidate.Cells[ColSource]);
            grid.Focus();
            return;
        }
    }

    private void UpdateWorkspaceMonitorPresentation()
    {
        string text = monitor.Text;
        bool problem = text.IndexOf("无法", StringComparison.Ordinal) >= 0 || text.IndexOf("多个", StringComparison.Ordinal) >= 0
            || text.IndexOf("过期", StringComparison.Ordinal) >= 0 || text.IndexOf("异常", StringComparison.Ordinal) >= 0
            || text.IndexOf("无效", StringComparison.Ordinal) >= 0 || text.IndexOf("不可用", StringComparison.Ordinal) >= 0;
        string badge = text.StartsWith("正在启动", StringComparison.Ordinal) ? "正在启动"
            : text.StartsWith("正在停止", StringComparison.Ordinal) ? "正在停止"
            : acting || desired.HasValue ? "正在确认" : current == null ? "状态未确认" : current.Running ? "监工运行中" : "监工未运行";
        workspaceMonitorBadge.Text = badge;
        workspaceMonitorBadge.ForeColor = problem ? QError : current != null && current.Running && !acting && !desired.HasValue ? QRunning : QMuted;
        workspaceServiceState.Text = text;
        workspaceServiceState.ForeColor = monitor.ForeColor = problem ? QError : QMuted;
        workspaceTips.SetToolTip(monitor, text);
        workspaceTips.SetToolTip(workspaceMonitorBadge, text);
        workspaceTips.SetToolTip(workspaceServiceState, text);
        // SetButtons is the sole authority on whether an operation is safe.
        start.Visible = start.Enabled; stop.Visible = stop.Enabled;
    }

    private void PresentFirstRead()
    {
        bool failed = !loading && stamp.Text.StartsWith("刷新失败", StringComparison.Ordinal);
        selectionState.Text = failed ? "读取失败，可按 F5 重试" : "正在读取会话…";
        selectionState.ForeColor = failed ? QError : QMuted;
        workspaceTips.SetToolTip(selectionState, selectionState.Text);
        // The footer may ellipsize a long error. Keep its full text readable and selectable.
        detail.Text = failed ? stamp.Text : "正在读取会话，完成后显示详情。";
        ledgerEmptyTitle.Text = failed ? "裁判统计尚未读取" : "正在读取裁判统计…";
        ledgerEmptyText.Text = failed ? "会话读取失败。可点击刷新重试，错误信息见窗口底部。" : "正在读取会话，完成后显示统计。";
        grid.Invalidate();
    }

    private void UpdateWorkspaceRefreshPresentation()
    {
        bool held = pause.Text == "恢复刷新";
        pause.BackColor = held ? QSelected : QPage;
        pause.ForeColor = held ? QSelectedInk : QBlue;
        pause.AccessibleDescription = held ? "页面自动刷新已暂停；后台监工继续运行。激活以恢复刷新。" : "暂停页面自动刷新；后台监工继续运行。";
        refresh.Text = refresh.Enabled ? "刷新" : "读取中";
        workspaceRefreshState.Text = !refresh.Enabled ? "正在读取会话…" : held ? "自动刷新已暂停" : "自动刷新";
        workspaceRefreshState.ForeColor = held ? QBlue : QMuted;
        if (!hasSnapshot) PresentFirstRead();
        pause.Invalidate();
    }

    partial void SelectionPresented(SessionRow selected)
    {
        // ApplyRows has now rebound the unfiltered snapshot. Never restore by row number or PID.
        if (filterReturnKey != null && String.IsNullOrWhiteSpace(filter.Text)) {
            string key = filterReturnKey; filterReturnKey = null;
            foreach (DataGridViewRow row in grid.Rows) {
                if (((SessionRow)row.Tag).Key != key) continue;
                var target = row.Cells[grid.Columns[filterReturnColumn].Visible ? filterReturnColumn : 0];
                bool changed = grid.CurrentCell != target;
                RevealWorkspaceCell(target);
                if (changed) return; // CurrentCellChanged has already presented the restored session.
                break;
            }
        }
        if (!ReferenceEquals(overviewSnapshot, rows) || overviewReady != hasSnapshot) {
            overviewSnapshot = rows; overviewReady = hasSnapshot;
            int running = 0, attention = 0, desktopCount = 0, orcaCount = 0;
            foreach (var row in rows) {
                if (WorkspaceRunning(row.Cells[ColStatus])) running++;
                if (WorkspaceAttention(row.Cells[ColStatus])) attention++;
                if (row.Cells[ColSource] == "Orca") orcaCount++; else desktopCount++;
            }
            sessionTotal.Text = hasSnapshot ? rows.Length.ToString() : "—";
            runningTotal.Text = hasSnapshot ? running.ToString() : "—";
            attentionTotal.Text = hasSnapshot ? attention.ToString() : "—";
            runningTotal.ForeColor = running > 0 ? QRunning : QInk;
            attentionTotal.ForeColor = attention > 0 ? QError : QInk;
            if (sourceOptions[0] != null) {
                workspaceTips.SetToolTip(sourceOptions[0], "显示全部会话（当前 " + rows.Length + "）");
                workspaceTips.SetToolTip(sourceOptions[1], "仅显示桌面终端 OMP 会话（当前 " + desktopCount + "）");
                workspaceTips.SetToolTip(sourceOptions[2], "仅显示 Orca 原生 OMP 聊天（当前 " + orcaCount + "）");
            }
        }
        UpdateWorkspaceSummary(selected);
        copyDetailButton.Enabled = selected != null && detail.TextLength > 0;
        copyDetailButton.Text = selected != null && selected.Key == workspaceCopiedKey && detail.Text == workspaceCopiedDetail ? "已复制详情" : "复制详情";
        bool attentionVisible = false;
        foreach (DataGridViewRow row in grid.Rows) if (WorkspaceAttention(Convert.ToString(row.Cells[ColStatus].Value))) { attentionVisible = true; break; }
        attentionJump.Enabled = attentionVisible;
        ledgerSelection.Text = selected == null ? "未选择会话" : selected.Cells[ColSource] + " · PID " + selected.Cells[ColPid] + " · " + selected.Cells[ColStatus];
        ledgerSessionButton.Enabled = selected != null;
        workspaceLedgerEmpty.Visible = comparison.Rows.Count == 0;
        if (!hasSnapshot) PresentFirstRead();
        else {
            ledgerEmptyTitle.Text = rows.Length == 0 ? "暂无会话" : scope.SelectedIndex == 1 && selected == null ? "请选择一个会话" : "暂无可显示的裁判调用";
            ledgerEmptyText.Text = period.Text;
        }
        long failures = 0, unresolved = 0;
        foreach (DataGridViewRow row in comparison.Rows) {
            failures += Convert.ToInt64(row.Cells[4].Value);
            unresolved += Convert.ToInt64(row.Cells[5].Value);
        }
        ledgerHealth.Text = comparison.Rows.Count == 0 ? "" : "失败 " + failures.ToString("N0") + " · 未结算 " + unresolved.ToString("N0");
        ledgerHealth.ForeColor = failures > 0 ? QError : QMuted;
        workspaceTips.SetToolTip(period, period.Text);
        // The shared ledger measures up to four rows. Its independent view can use the full surface.
        comparison.Parent.PerformLayout();
        if (comparison.ContainsFocus) RestoreWorkspaceLedgerFocus();
    }

    partial void CreatePresentation(ref bool created, DesktopStartup startup)
    {
        created = true;
        Font = WorkspaceFont("Microsoft YaHei UI", 10);
        var headingFont = WorkspaceFont("Microsoft YaHei UI", 22);
        var sectionFont = WorkspaceFont("Microsoft YaHei UI", 12);
        var smallFont = WorkspaceFont("Microsoft YaHei UI", 9);
        var numericFont = WorkspaceFont("Consolas", 16);
        var identityFont = WorkspaceFont("Consolas", 12);
        var cellNumericFont = WorkspaceFont("Consolas", 10);
        var brandFont = WorkspaceFont("Consolas", 25, FontStyle.Bold);
        BackColor = QPage; ForeColor = QInk;
        ClientSize = new Size(1180, 760); MinimumSize = new Size(850, 580);
        KeyPreview = true;

        var shell = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, Margin = Padding.Empty };
        shell.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 184));
        shell.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        shell.RowStyles.Add(new RowStyle(SizeType.Percent, 100)); Controls.Add(shell);
        var rail = WorkspaceStack(5, 3); rail.BackColor = QRail; rail.Padding = new Padding(16, 24, 16, 20);
        shell.Controls.Add(rail, 0, 0);
        var brand = WorkspaceLabel("omp", brandFont, QRailInk); brand.Margin = new Padding(12, 0, 0, 0); rail.Controls.Add(brand, 0, 0);
        var product = WorkspaceLabel("监工与救援", Font, QRailMuted); product.Margin = new Padding(12, 4, 0, 24); rail.Controls.Add(product, 0, 1);
        var navigation = WorkspaceStack(3, -1); navigation.AutoSize = true; navigation.Dock = DockStyle.Top;
        workspaceNavigation = new Button[3];
        string[] pages = { "实时会话", "裁判统计", "监工设置" };
        WorkspaceIcon[] pageIcons = { WorkspaceIcon.Sessions, WorkspaceIcon.Ledger, WorkspaceIcon.Settings };
        for (int i = 0; i < pages.Length; i++) {
            int destination = i;
            var button = Btn(pages[i]); StyleWorkspaceButton(button, 0, pageIcons[i]);
            button.Dock = DockStyle.Fill; button.Height = 48; button.Margin = new Padding(0, 0, 0, 8);
            button.FlatAppearance.BorderSize = 0;
            button.FlatAppearance.MouseOverBackColor = QNavSelected; button.FlatAppearance.MouseDownBackColor = QNavSelected;
            workspaceButtonSizes[button] = new Size(0, 48);
            button.AccessibleName = pages[i]; button.TabIndex = i;
            workspaceTips.SetToolTip(button, pages[i] + " · Alt+" + (i + 1));
            button.Click += delegate { SwitchWorkspaceView(destination); };
            workspaceNavigation[i] = button; navigation.Controls.Add(button, 0, i);
        }
        rail.Controls.Add(navigation, 0, 2);
        var railFoot = WorkspaceStack(3, -1); railFoot.AutoSize = true; railFoot.Dock = DockStyle.Bottom; railFoot.Padding = new Padding(12, 0, 0, 0);
        var closeHint = WorkspaceLabel("关闭窗口\r\n监工继续运行", smallFont, QRailMuted); closeHint.Margin = new Padding(0, 0, 0, 20); railFoot.Controls.Add(closeHint, 0, 0);
        railFoot.Controls.Add(WorkspaceLabel("Qiaomu Design", smallFont, QRailMuted), 0, 1);
        railFoot.Controls.Add(WorkspaceLabel("IBM Carbon", smallFont, QRailMuted), 0, 2); rail.Controls.Add(railFoot, 0, 4);

        var main = WorkspaceStack(3, 1); main.Padding = new Padding(24, 20, 24, 12); shell.Controls.Add(main, 1, 0);
        var header = WorkspaceStack(2, -1); header.AutoSize = true; header.Dock = DockStyle.Top; header.Margin = new Padding(0, 0, 0, 8);
        var headingLine = Line(3);
        workspaceHeading = WorkspaceLabel("实时会话", headingFont, QInk); headingLine.Controls.Add(workspaceHeading, 0, 0);
        StyleWorkspaceButton(pause, 112, WorkspaceIcon.Pause); StyleWorkspaceButton(refresh, 92, WorkspaceIcon.Refresh);
        headingLine.Controls.Add(pause, 1, 0); headingLine.Controls.Add(refresh, 2, 0); header.Controls.Add(headingLine, 0, 0);
        var monitorLine = Line(2); monitorLine.Margin = new Padding(0, 2, 0, 0); monitorLine.AutoSize = false; monitorLine.Height = 24;
        monitorLine.ColumnStyles.Clear(); monitorLine.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize)); monitorLine.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        workspaceMonitorBadge = WorkspaceLabel("状态未确认", smallFont, QMuted); workspaceMonitorBadge.Margin = new Padding(0, 0, 16, 0);
        monitor.AutoSize = false; monitor.AutoEllipsis = true; monitor.Dock = DockStyle.Fill; monitor.TextAlign = ContentAlignment.MiddleLeft;
        monitor.Font = smallFont; monitor.ForeColor = QMuted; monitor.Margin = Padding.Empty;
        monitorLine.Controls.Add(workspaceMonitorBadge, 0, 0); monitorLine.Controls.Add(monitor, 1, 0); header.Controls.Add(monitorLine, 0, 1); main.Controls.Add(header, 0, 0);
        workspaceTips.SetToolTip(pause, "暂停或恢复会话自动刷新；后台监工继续运行。");
        workspaceTips.SetToolTip(refresh, "立即读取会话和监工状态（F5）；保持当前暂停状态。");
        var deck = new Panel { Dock = DockStyle.Fill, Margin = Padding.Empty }; main.Controls.Add(deck, 0, 1);

        var sessions = WorkspaceStack(3, 2);
        var overview = Line(takeover == null ? 7 : 9);
        overview.ColumnStyles.Clear();
        for (int i = 0; i < overview.ColumnCount; i++) overview.ColumnStyles.Add(new ColumnStyle(i == 6 ? SizeType.Percent : SizeType.AutoSize, i == 6 ? 100 : 0));
        var metrics = new Label[3]; string[] metricNames = { "全部会话", "运行中", "状态异常" };
        for (int i = 0; i < metricNames.Length; i++) {
            var name = WorkspaceLabel(metricNames[i], smallFont, QMuted);
            metrics[i] = WorkspaceLabel("—", numericFont, QInk); metrics[i].Margin = new Padding(5, 0, 24, 0);
            overview.Controls.Add(name, 2 * i, 0); overview.Controls.Add(metrics[i], 2 * i + 1, 0);
            workspaceTips.SetToolTip(name, i == 2 ? "全部快照中的报错、屏幕不可读、屏幕无正文、无控制台、需处理、异常中断或身份冲突；不随筛选改变。" : "全部会话快照；不随筛选改变。");
        }
        string[] sourceCaptions = { "全部", "桌面 OMP", "Orca" };
        string[] sourceNames = { "SourceFilterAll", "SourceFilterDesktop", "SourceFilterOrca" };
        for (int i = 0; i < sourceOptions.Length; i++) {
            int idx = i;
            var tab = new RadioButton { Name = sourceNames[i], Text = sourceCaptions[i], AccessibleName = "按来源筛选：" + sourceCaptions[i],
                Appearance = Appearance.Button, FlatStyle = FlatStyle.Flat, AutoSize = true, Checked = i == 0,
                BackColor = QPage, ForeColor = i == 0 ? QBlue : QMuted, TextAlign = ContentAlignment.MiddleCenter,
                Margin = new Padding(i == 0 ? 0 : 4, 0, 0, 0), Padding = new Padding(10, 4, 10, 6), Cursor = Cursors.Hand,
                Anchor = AnchorStyles.Right };
            tab.FlatAppearance.BorderSize = 0; tab.FlatAppearance.CheckedBackColor = QPage;
            tab.FlatAppearance.MouseOverBackColor = QHover; tab.FlatAppearance.MouseDownBackColor = QPressed;
            tab.CheckedChanged += delegate {
                if (!tab.Checked) return;
                sourceFilter = idx;
                for (int k = 0; k < sourceOptions.Length; k++) {
                    sourceOptions[k].ForeColor = k == idx ? QBlue : QMuted;
                    sourceOptions[k].Invalidate();
                }
                ApplyRows();
            };
            tab.Paint += delegate(object sender, PaintEventArgs e) {
                if (tab.Checked) {
                    int h = Math.Max(2, DeviceDpi * 2 / 96);
                    using (var brush = new SolidBrush(QBlue)) e.Graphics.FillRectangle(brush, 0, tab.Height - h, tab.Width, h);
                }
                if (tab.Focused) DrawWorkspaceFocus(e.Graphics, tab);
            };
            sourceOptions[i] = tab;
        }
        if (takeover != null) {
            StyleWorkspaceButton(copy, 104, WorkspaceIcon.Copy); StyleWorkspaceButton(rescue, 112, WorkspaceIcon.Locate);
            overview.Controls.Add(copy, 7, 0); overview.Controls.Add(rescue, 8, 0);
        }

        sessionTotal = metrics[0]; runningTotal = metrics[1]; attentionTotal = metrics[2]; sessions.Controls.Add(overview, 0, 0);
        var tools = Line(6); tools.Margin = new Padding(0, 0, 0, 8);
        var search = Line(3); search.Dock = DockStyle.Fill; search.BackColor = QSearch;
        search.ColumnStyles.Clear(); search.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        search.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100)); search.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        var glass = new Panel { Size = new Size(36, 36), Margin = Padding.Empty, ForeColor = QMuted, Cursor = Cursors.IBeam };
        glass.Paint += delegate(object sender, PaintEventArgs e) { DrawWorkspaceIcon(e.Graphics, glass, WorkspaceIcon.Search); };
        glass.Click += delegate { filter.Focus(); }; search.Click += delegate { filter.Focus(); };
        filter.Anchor = AnchorStyles.Left | AnchorStyles.Right; filter.Margin = new Padding(0, 0, 8, 0); filter.BorderStyle = BorderStyle.None;
        filter.Name = "SessionFilter"; filter.BackColor = QSearch; filter.ForeColor = QInk; filter.TabIndex = 0;
        filter.AccessibleDescription = "按来源、PID、状态、模型、目录或任务筛选。Ctrl+F 聚焦，Esc 清空并回到原会话；统计始终来自全部快照。";
        filter.HandleCreated += delegate { SendMessage(filter.Handle, 0x1501, new IntPtr(1), "筛选来源、PID、状态、模型、目录或任务"); };
        var clear = Btn("清空"); StyleWorkspaceButton(clear, 76, WorkspaceIcon.Clear);
        clear.Name = "ClearSessionFilter"; clear.AccessibleName = "清空筛选"; clear.BackColor = QSearch; clear.Visible = false; clear.TabIndex = 1;
        clear.Click += delegate { filter.Focus(); filter.Clear(); };
        workspaceTips.SetToolTip(clear, "清空筛选，返回原会话（Esc）");
        filter.TextChanged += delegate {
            if (filterReturnKey == null && !String.IsNullOrWhiteSpace(filter.Text)) {
                var original = Selected();
                if (original != null) { filterReturnKey = original.Key; filterReturnColumn = grid.CurrentCell.ColumnIndex; }
            }
            clear.Visible = filter.TextLength > 0;
        };
        search.Controls.Add(glass, 0, 0); search.Controls.Add(filter, 1, 0); search.Controls.Add(clear, 2, 0);
        EventHandler searchState = delegate {
            bool hover = search.IsHandleCreated && search.ClientRectangle.Contains(search.PointToClient(MousePosition));
            Color fill = search.ContainsFocus ? QSurface : hover ? QHover : QSearch;
            search.BackColor = filter.BackColor = clear.BackColor = fill;
            glass.ForeColor = search.ContainsFocus ? QBlue : QMuted;
            search.Invalidate();
        };
        foreach (Control part in new Control[] { search, glass, filter, clear }) {
            part.MouseEnter += searchState; part.MouseLeave += searchState; part.GotFocus += searchState; part.LostFocus += searchState;
        }
        search.Paint += delegate(object sender, PaintEventArgs e) {
            if (!search.ContainsFocus) return;
            using (var pen = new Pen(QBlue, Math.Max(2, 2 * DeviceDpi / 96))) e.Graphics.DrawLine(pen, 0, search.Height - 1, search.Width, search.Height - 1);
        };
        attentionJump = Btn("定位异常"); StyleWorkspaceButton(attentionJump, 112, WorkspaceIcon.Locate); attentionJump.Enabled = false; attentionJump.TabIndex = 2;
        attentionJump.Click += delegate { LocateWorkspaceAttention(); };
        workspaceTips.SetToolTip(attentionJump, "在当前筛选结果中依次定位报错或屏幕不可读的会话；不改变筛选。");
        StyleWorkspaceButton(more, 112, WorkspaceIcon.Details); more.Text = "收起详情"; more.TabIndex = 3;
        tools.Controls.Add(search, 0, 0);
        for (int i = 0; i < sourceOptions.Length; i++) tools.Controls.Add(sourceOptions[i], i + 1, 0);
        tools.Controls.Add(attentionJump, 4, 0); tools.Controls.Add(more, 5, 0); sessions.Controls.Add(tools, 0, 1);

        var split = new SplitContainer { Dock = DockStyle.Fill, Orientation = Orientation.Horizontal, Margin = Padding.Empty,
            BackColor = QPage, Size = new Size(800, 400), SplitterWidth = 6, Panel1MinSize = 100, Panel2MinSize = 96, SplitterDistance = 254, TabStop = true };
        split.AccessibleName = "会话列表与详情分隔条"; split.Panel1.Controls.Add(grid); sessions.Controls.Add(split, 0, 2);
        var selectedPane = WorkspaceStack(2, 1); selectedPane.BackColor = QSurface; selectedPane.Padding = new Padding(12, 4, 0, 8);
        var selectedHead = Line(6); selectedHead.Margin = new Padding(0, 0, 8, 4);
        selectedHead.RowCount = 2; selectedHead.RowStyles.Clear();
        selectedHead.RowStyles.Add(new RowStyle(SizeType.AutoSize)); selectedHead.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        selectedHead.ColumnStyles.Clear(); selectedHead.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize)); selectedHead.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        for (int i = 2; i < selectedHead.ColumnCount; i++) selectedHead.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        selectionId = WorkspaceLabel("会话详情", identityFont, QInk); selectionId.Margin = new Padding(0, 0, 10, 0);
        selectionState = WorkspaceLabel("选择会话查看详情", smallFont, QMuted); selectionState.AutoSize = false; selectionState.AutoEllipsis = true; selectionState.Dock = DockStyle.Fill; selectionState.TextAlign = ContentAlignment.MiddleLeft;
        monitorSummary = SummarySort("监工", 96, smallFont); judgeSummary = SummarySort("裁判", 72, smallFont);
        fieldButton = Btn("全部字段"); StyleWorkspaceButton(fieldButton, 120, WorkspaceIcon.Sessions); fieldButton.BackColor = QSurface;
        fieldButton.Name = "SessionFields";
        fieldButton.Click += delegate { showingFields = !showingFields; UpdateWorkspaceSummary(Selected()); };
        workspaceTips.SetToolTip(fieldButton, "在完整会话字段与原始详情之间切换；F6 进入正文。");
        copyDetailButton = Btn("复制详情"); StyleWorkspaceButton(copyDetailButton, 128, WorkspaceIcon.Copy); copyDetailButton.Enabled = false;
        copyDetailButton.BackColor = QSurface;
        copyDetailButton.Click += delegate {
            var selected = Selected();
            if (selected == null || detail.TextLength == 0) return;
            TryUserAction(delegate {
                Clipboard.SetText(detail.Text);
                workspaceCopiedKey = selected.Key; workspaceCopiedDetail = detail.Text; copyDetailButton.Text = "已复制详情";
            }, "复制失败");
        };
        selectedHead.Controls.Add(selectionId, 0, 0); selectedHead.Controls.Add(selectionState, 1, 0);
        selectedHead.Controls.Add(monitorSummary, 2, 0); selectedHead.Controls.Add(judgeSummary, 3, 0);
        selectedHead.Controls.Add(fieldButton, 4, 0); selectedHead.Controls.Add(copyDetailButton, 5, 0);
        // In a narrow window the selected-session summary and the four actions
        // cannot share one line: the summary wraps into the buttons. Move the
        // actions to their own row so both stay readable and clickable.
        workspaceHeadFit = delegate(bool narrow)
        {
            selectedHead.SuspendLayout();
            if (narrow) {
                selectedHead.SetColumnSpan(selectionState, 5);
                // The second line can use the space under the PID, even for a long status.
                selectedHead.SetCellPosition(monitorSummary, new TableLayoutPanelCellPosition(0, 1));
                selectedHead.SetColumnSpan(monitorSummary, 3);
                monitorSummary.Anchor = AnchorStyles.Right;
                selectedHead.SetCellPosition(judgeSummary, new TableLayoutPanelCellPosition(3, 1));
                selectedHead.SetCellPosition(fieldButton, new TableLayoutPanelCellPosition(4, 1));
                selectedHead.SetCellPosition(copyDetailButton, new TableLayoutPanelCellPosition(5, 1));
                monitorSummary.Margin = judgeSummary.Margin = new Padding(0, 4, 4, 0);
                fieldButton.Margin = copyDetailButton.Margin = new Padding(4, 4, 0, 0);
            } else {
                selectedHead.SetColumnSpan(selectionState, 1);
                selectedHead.SetColumnSpan(monitorSummary, 1);
                selectedHead.SetCellPosition(monitorSummary, new TableLayoutPanelCellPosition(2, 0));
                monitorSummary.Anchor = AnchorStyles.Top | AnchorStyles.Left;
                selectedHead.SetCellPosition(judgeSummary, new TableLayoutPanelCellPosition(3, 0));
                selectedHead.SetCellPosition(fieldButton, new TableLayoutPanelCellPosition(4, 0));
                selectedHead.SetCellPosition(copyDetailButton, new TableLayoutPanelCellPosition(5, 0));
                monitorSummary.Margin = judgeSummary.Margin = Padding.Empty;
                fieldButton.Margin = copyDetailButton.Margin = new Padding(4, 0, 0, 0);
            }
            selectedHead.ResumeLayout(true);
        };
        selectedPane.Controls.Add(selectedHead, 0, 0);
        var readingArea = new Panel { Dock = DockStyle.Fill, Margin = Padding.Empty };
        detailPane = new WorkspaceTextPane(detail);
        fieldPane = new WorkspaceTextPane(new TextBox { AccessibleName = "所选会话全部字段" }) { Visible = false };
        readingArea.Controls.Add(detailPane); readingArea.Controls.Add(fieldPane);
        selectedPane.Controls.Add(readingArea, 0, 1); split.Panel2.Controls.Add(selectedPane);
        listTitle.Font = smallFont; listTitle.ForeColor = QMuted; listTitle.Margin = new Padding(0, 0, 20, 0);
        bool showDetails = true;
        more.Click += delegate {
            showDetails = !showDetails;
            if (!showDetails && split.Panel2.ContainsFocus) grid.Focus();
            split.Panel2Collapsed = !showDetails; more.Text = showDetails ? "收起详情" : "展开详情";
            more.AccessibleDescription = (showDetails ? "详情已展开" : "详情已收起") + "；Ctrl+D 切换";
        };
        workspaceTips.SetToolTip(more, "展开或收起所选会话详情（Ctrl+D）；可拖动分隔条调整高度。");
        workspaceTips.SetToolTip(copyDetailButton, "复制当前所选会话的完整详情。");

        var statistics = WorkspaceStack(4, 2);
        var scopeLine = Line(4); scopeLine.Padding = new Padding(0, 0, 0, 8); scopeLine.AccessibleName = "裁判统计范围";
        scopeLine.ColumnStyles.Clear(); scopeLine.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize)); scopeLine.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        scopeLine.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100)); scopeLine.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        // The shared ledger still owns scope.SelectedIndex and its enabled state. Only the two radios are presented.
        scope.Visible = false; scope.TabStop = false;
        for (int i = 0; i < ledgerOptions.Length; i++) {
            int index = i;
            string caption = scope.Items[i].ToString();
            var option = new RadioButton { Name = i == 0 ? "JudgeScopeAll" : "JudgeScopeSelected", Text = caption, AccessibleName = caption,
                Appearance = Appearance.Button, FlatStyle = FlatStyle.Flat, AutoSize = true, TabIndex = i,
                Checked = scope.SelectedIndex == i, Enabled = scope.Enabled, BackColor = QPage,
                ForeColor = scope.SelectedIndex == i ? QBlue : QMuted, TextAlign = ContentAlignment.MiddleCenter,
                Margin = new Padding(0, 0, 8, 0), Padding = new Padding(12, 5, 12, 7) };
            option.FlatAppearance.BorderSize = 0; option.FlatAppearance.CheckedBackColor = QPage;
            option.FlatAppearance.MouseOverBackColor = QHover; option.FlatAppearance.MouseDownBackColor = QPressed;
            option.CheckedChanged += delegate { if (option.Checked && scope.SelectedIndex != index) scope.SelectedIndex = index; };
            option.Paint += delegate(object sender, PaintEventArgs e) {
                if (option.Checked) {
                    int h = Math.Max(2, DeviceDpi * 2 / 96);
                    using (var brush = new SolidBrush(QBlue)) e.Graphics.FillRectangle(brush, 0, option.Height - h, option.Width, h);
                }
                if (option.Focused) DrawWorkspaceFocus(e.Graphics, option);
            };
            ledgerOptions[i] = option; scopeLine.Controls.Add(option, i, 0);
        }
        ledgerSelection = WorkspaceLabel("未选择会话", smallFont, QMuted); ledgerSelection.AutoSize = false; ledgerSelection.AutoEllipsis = true;
        ledgerSelection.Dock = DockStyle.Fill; ledgerSelection.TextAlign = ContentAlignment.MiddleLeft; ledgerSelection.Margin = new Padding(12, 0, 0, 0); ledgerSelection.Visible = scope.SelectedIndex == 1;
        ledgerSessionButton = Btn("查看会话"); StyleWorkspaceButton(ledgerSessionButton, 112, WorkspaceIcon.Back); ledgerSessionButton.Visible = scope.SelectedIndex == 1;
        ledgerSessionButton.Click += delegate { SwitchWorkspaceView(0); grid.Focus(); };
        scope.EnabledChanged += delegate { foreach (var option in ledgerOptions) option.Enabled = scope.Enabled; };
        scope.SelectedIndexChanged += delegate {
            for (int i = 0; i < ledgerOptions.Length; i++) {
                ledgerOptions[i].Checked = scope.SelectedIndex == i;
                ledgerOptions[i].ForeColor = ledgerOptions[i].Checked ? QBlue : QMuted;
            }
            ledgerSelection.Visible = ledgerSessionButton.Visible = scope.SelectedIndex == 1;
            SelectionPresented(Selected());
        };
        scopeLine.Controls.Add(ledgerSelection, 2, 0); scopeLine.Controls.Add(ledgerSessionButton, 3, 0);
        statistics.Controls.Add(scopeLine, 0, 0);
        var ledgerCaption = Line(2); ledgerCaption.Padding = new Padding(0, 0, 0, 12); ledgerCaption.AutoSize = false; ledgerCaption.Height = 40;
        period.AutoSize = false; period.AutoEllipsis = true; period.Dock = DockStyle.Fill; period.TextAlign = ContentAlignment.MiddleLeft; period.Font = smallFont; period.ForeColor = QMuted; period.Margin = Padding.Empty;
        ledgerHealth = WorkspaceLabel("", smallFont, QMuted); ledgerHealth.Margin = new Padding(16, 0, 0, 0);
        ledgerCaption.Controls.Add(period, 0, 0); ledgerCaption.Controls.Add(ledgerHealth, 1, 0); statistics.Controls.Add(ledgerCaption, 0, 1);
        var ledgerStage = new Panel { Dock = DockStyle.Fill, Margin = Padding.Empty, BackColor = QSurface };
        var ledger = (TableLayoutPanel)BuildComparison(); ledger.Dock = DockStyle.Fill; ledger.AutoSize = false;
        ledger.RowStyles.Clear(); ledger.RowStyles.Add(new RowStyle(SizeType.Percent, 100)); comparison.Dock = DockStyle.Fill;
        comparison.TabStop = true; comparison.AccessibleDescription = "当前统计范围的精确调用账本；用方向键阅读各项计数。";
        comparison.DefaultCellStyle.WrapMode = DataGridViewTriState.True;
        ledgerStage.Controls.Add(ledger);
        var ledgerEmpty = WorkspaceStack(3, 2); ledgerEmpty.BackColor = QSurface; ledgerEmpty.Padding = new Padding(24, 24, 24, 24);
        ledgerEmptyTitle = WorkspaceLabel("正在读取裁判统计…", sectionFont, QInk); ledgerEmptyTitle.Margin = new Padding(0, 0, 0, 8);
        ledgerEmptyText = WorkspaceLabel("", smallFont, QMuted); ledgerEmptyText.AutoSize = false; ledgerEmptyText.Dock = DockStyle.Top; ledgerEmptyText.Height = 72;
        ledgerEmpty.Controls.Add(ledgerEmptyTitle, 0, 0); ledgerEmpty.Controls.Add(ledgerEmptyText, 0, 1);
        workspaceLedgerEmpty = ledgerEmpty; ledgerStage.Controls.Add(ledgerEmpty); ledgerEmpty.BringToFront(); statistics.Controls.Add(ledgerStage, 0, 2);
        var ledgerNote = WorkspaceLabel("仅统计精确调用账本；历史确认记录见会话详情。", smallFont, QMuted);
        ledgerNote.Margin = new Padding(0, 12, 0, 0); statistics.Controls.Add(ledgerNote, 0, 3);
        comparison.CellEnter += delegate(object sender, DataGridViewCellEventArgs e) {
            if (e.RowIndex < 0) return;
            ledgerFocusedName = Convert.ToString(comparison.Rows[e.RowIndex].Cells[0].Value);
            ledgerFocusedModel = Convert.ToString(comparison.Rows[e.RowIndex].Cells[1].Value); ledgerFocusedColumn = e.ColumnIndex;
        };
        comparison.Enter += delegate { RestoreWorkspaceLedgerFocus(); };

        var settings = new Panel { Dock = DockStyle.Fill, AutoScroll = true, Margin = Padding.Empty };
        var settingContent = WorkspaceStack(4, -1); settingContent.Dock = DockStyle.Top; settingContent.AutoSize = true;
        settings.Controls.Add(settingContent);
        var service = WorkspaceStack(3, -1); service.AutoSize = true; service.Dock = DockStyle.Top; service.Margin = new Padding(0, 8, 0, 24);
        var serviceHead = Line(3); serviceHead.Controls.Add(WorkspaceLabel("后台监工", sectionFont, QInk), 0, 0);
        StyleWorkspaceButton(start, 116, WorkspaceIcon.Play); StyleWorkspaceButton(stop, 116, WorkspaceIcon.Stop);
        foreach (var action in new[] { start, stop }) {
            action.BackColor = QBlue; action.ForeColor = SystemInformation.HighContrast ? SystemColors.HighlightText : Color.White;
            action.FlatAppearance.MouseOverBackColor = QBlueHover;
            action.FlatAppearance.MouseDownBackColor = SystemInformation.HighContrast ? SystemColors.Highlight : Color.FromArgb(19, 53, 107);
        }
        serviceHead.Controls.Add(start, 1, 0); serviceHead.Controls.Add(stop, 2, 0); service.Controls.Add(serviceHead, 0, 0);
        workspaceServiceState = WorkspaceLabel(monitor.Text, Font, QInk); workspaceServiceState.Margin = new Padding(0, 8, 0, 6);
        service.Controls.Add(workspaceServiceState, 0, 1);
        var serviceHint = WorkspaceLabel("启停只作用于后台监工，现有 omp 与 Orca 会话继续保留。", smallFont, QMuted); service.Controls.Add(serviceHint, 0, 2);
        settingContent.Controls.Add(service, 0, 0);

        var policySection = WorkspaceStack(7, -1); policySection.AutoSize = true; policySection.Dock = DockStyle.Top;
        policySection.Padding = new Padding(0, 20, 0, 20); policySection.Margin = Padding.Empty;
        policySection.Paint += delegate(object sender, PaintEventArgs e) { using (var pen = new Pen(QBorder)) e.Graphics.DrawLine(pen, 0, 0, policySection.Width, 0); };
        var policyHead = WorkspaceLabel("救援策略", sectionFont, QInk); policyHead.Margin = new Padding(0, 0, 0, 12);
        policySection.Controls.Add(policyHead, 0, 0);
        var policyHints = new List<Label>();
        Func<string, string, Control, Control> makePolicyRow = delegate(string titleText, string descText, Control control) {
            var row = Line(2); row.Margin = new Padding(0, 0, 0, 14);
            var textCol = WorkspaceStack(2, -1); textCol.AutoSize = true; textCol.Dock = DockStyle.Fill; textCol.Margin = new Padding(0, 0, 16, 0);
            var lbl = WorkspaceLabel(titleText, Font, QInk);
            var sub = WorkspaceLabel(descText, smallFont, QMuted); sub.Margin = new Padding(0, 2, 0, 0);
            policyHints.Add(sub);
            textCol.Controls.Add(lbl, 0, 0); textCol.Controls.Add(sub, 0, 1);
            control.Anchor = AnchorStyles.Right;
            row.Controls.Add(textCol, 0, 0); row.Controls.Add(control, 1, 0);
            return row;
        };
        desktopRescueToggle = new WorkspaceToggle("桌面 OMP 自动救援") { Name = "DesktopRescueToggle", Enabled = false };
        orcaRescueToggle = new WorkspaceToggle("Orca 自动救援") { Name = "OrcaRescueToggle", Enabled = false };
        judgeToggle = new WorkspaceToggle("AI 裁判复核") { Name = "JudgeToggle", Enabled = false };
        consecutiveStepper = new WorkspaceStepper("连续救援上限", 1, 20, 3, cellNumericFont, "次") { Name = "MaxConsecutiveStepper", Enabled = false };
        hourlyStepper = new WorkspaceStepper("每小时救援上限", 1, 100, 12, cellNumericFont, "次 / 小时") { Name = "MaxHourlyStepper", Enabled = false };
        desktopRescueToggle.CheckedChanged += delegate { if (!policyApplying) SavePolicyAsync(); };
        orcaRescueToggle.CheckedChanged += delegate { if (!policyApplying) SavePolicyAsync(); };
        judgeToggle.CheckedChanged += delegate { if (!policyApplying) SavePolicyAsync(); };
        consecutiveStepper.ValueChanged += delegate { if (!policyApplying) SavePolicyAsync(); };
        hourlyStepper.ValueChanged += delegate { if (!policyApplying) SavePolicyAsync(); };
        policySection.Controls.Add(makePolicyRow("桌面 OMP 自动救援", "桌面终端 OMP 会话断流稳定后，自动向控制台发送 continue。", desktopRescueToggle), 0, 1);
        policySection.Controls.Add(makePolicyRow("Orca 自动救援", "Orca 原生 OMP 聊天（ACP）断流稳定后，通过官方 agent send 补发 continue 并核验回执；关闭时仅观察展示。", orcaRescueToggle), 0, 2);
        policySection.Controls.Add(makePolicyRow("AI 裁判复核", "无明确报错但疑似中途截断时，调用本机裁判链复核再决定是否补发。", judgeToggle), 0, 3);
        policySection.Controls.Add(makePolicyRow("连续救援上限", "同一静止画面或同一轮次状态最多连续补发次数，防止死循环。", consecutiveStepper), 0, 4);
        policySection.Controls.Add(makePolicyRow("每小时救援上限", "单个会话 60 分钟滚动窗口内允许补发的最大次数。", hourlyStepper), 0, 5);
        policyStatusLabel = WorkspaceLabel("正在读取救援策略…", smallFont, QMuted); policyStatusLabel.Margin = new Padding(0, 2, 0, 0);
        policyHints.Add(policyStatusLabel);
        policySection.Controls.Add(policyStatusLabel, 0, 6);
        settingContent.Controls.Add(policySection, 0, 1);

        reg.ColumnCount = 1; reg.RowCount = 2; reg.ColumnStyles.Clear(); reg.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        reg.RowStyles.Clear(); for (int i = 0; i < 2; i++) reg.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        reg.Padding = new Padding(0, 20, 0, 0); reg.Margin = Padding.Empty; reg.Dock = DockStyle.Top;
        reg.Paint += delegate(object sender, PaintEventArgs e) { using (var pen = new Pen(QBorder)) e.Graphics.DrawLine(pen, 0, 0, reg.Width, 0); };
        var registrationHead = Line(2); registrationHead.Controls.Add(WorkspaceLabel("Windows 登录自启", sectionFont, QInk), 0, 0);
        var regButton = Btn("开启自启"); StyleWorkspaceButton(regButton, 136, WorkspaceIcon.Logon); regButton.Margin = Padding.Empty;
        registrationHead.Controls.Add(regButton, 1, 0); reg.Controls.Add(registrationHead, 0, 0);
        var regText = WorkspaceLabel("", Font, QMuted); regText.Margin = new Padding(0, 8, 0, 6);
        reg.Controls.Add(regText, 0, 1); startup.Bind(regText, regButton); settingContent.Controls.Add(reg, 0, 2);
        var settingsNote = WorkspaceLabel("登录自启只修改启动登记，不会立即启停监工。", smallFont, QMuted); settingContent.Controls.Add(settingsNote, 0, 3);
        workspaceTips.SetToolTip(stop, "仅停止固定身份的后台监工；不结束会话。");
        workspaceTips.SetToolTip(regButton, "只修改 Windows 登录自启登记；不改变当前监工状态。");
        regText.TextChanged += delegate { workspaceTips.SetToolTip(regText, regText.Text); regText.ForeColor = regText.Text.IndexOf("读取失败", StringComparison.Ordinal) >= 0 ? QError : QMuted; };
        workspaceTips.SetToolTip(regText, regText.Text); regText.ForeColor = regText.Text.IndexOf("读取失败", StringComparison.Ordinal) >= 0 ? QError : QMuted;

        grid.CurrentCellChanged += delegate { if (!changingRows) ShowDetail(); };
        workspaceViews = new Control[] { sessions, statistics, settings };
        foreach (var view in workspaceViews) { view.Visible = false; deck.Controls.Add(view); }
        SwitchWorkspaceView(0);
        KeyDown += delegate(object sender, KeyEventArgs e) {
            if (e.Alt && e.KeyCode >= Keys.D1 && e.KeyCode <= Keys.D3) { SwitchWorkspaceView(e.KeyCode - Keys.D1); FocusWorkspaceView(); e.SuppressKeyPress = true; }
            else if (e.Control && e.KeyCode == Keys.F) { SwitchWorkspaceView(0); filter.Focus(); filter.SelectAll(); e.SuppressKeyPress = true; }
            else if (e.KeyCode == Keys.F5 && !e.Control && !e.Alt) { if (refresh.Enabled) refresh.PerformClick(); e.SuppressKeyPress = true; }
            else if (workspaceView == 0 && e.Control && e.KeyCode == Keys.D) { if (more.Enabled) more.PerformClick(); e.SuppressKeyPress = true; }
            else if (workspaceView == 0 && e.KeyCode == Keys.F6) {
                var editor = showingFields ? fieldPane.Editor : detail;
                if (editor.Focused) grid.Focus(); else { if (!showDetails && more.Enabled) more.PerformClick(); if (showDetails) editor.Focus(); }
                e.SuppressKeyPress = true;
            } else if (e.KeyCode == Keys.Escape && filter.Focused && filter.TextLength > 0) { filter.Clear(); e.SuppressKeyPress = true; }
        };

        foreach (var table in new[] { grid, comparison }) {
            table.ScrollBars = ScrollBars.Vertical; table.BackgroundColor = QSurface; table.GridColor = QBorder;
            table.DefaultCellStyle.BackColor = QSurface; table.DefaultCellStyle.ForeColor = QInk;
            table.ColumnHeadersDefaultCellStyle.Font = smallFont;
            table.DefaultCellStyle.SelectionBackColor = QSelected; table.DefaultCellStyle.SelectionForeColor = QSelectedInk;
            table.ColumnHeadersDefaultCellStyle.BackColor = QPage; table.ColumnHeadersDefaultCellStyle.ForeColor = QMuted;
            table.ColumnHeadersDefaultCellStyle.SelectionBackColor = QPage; table.ColumnHeadersDefaultCellStyle.SelectionForeColor = QMuted;
        }
        grid.TabIndex = 0; grid.AccessibleDescription = "方向键阅读，Ctrl+空格按当前列排序。窄窗可在所选摘要中按监工或裁判排序；全部字段可换行阅读。";
        string[] order = { "来源", "PID", "状态", "工作目录", "任务", "模型", "上下文", "监工", "裁判" };
        for (int i = 0; i < order.Length; i++) grid.Columns[order[i]].DisplayIndex = i;
        foreach (DataGridViewColumn column in grid.Columns) {
            // Seed FillWeight once. DataGridView updates it on a user's column drag.
            column.MinimumWidth = SessionColumnMinimum(column.Name);
            column.FillWeight = column.Name == "工作目录" ? 176 : column.Name == "任务" ? 216 : column.Name == "监工" ? 132 : column.Name == "模型" ? 86 : column.MinimumWidth;
            if (column.Name == "PID" || column.Name == "上下文" || column.Name == "裁判") column.DefaultCellStyle.Font = cellNumericFont;
            if (column.Name == "上下文" || column.Name == "裁判") {
                column.DefaultCellStyle.Alignment = DataGridViewContentAlignment.MiddleRight; column.HeaderCell.Style.Alignment = DataGridViewContentAlignment.MiddleRight;
            }
        }
        foreach (DataGridViewColumn column in comparison.Columns) {
            var alignment = column.Index < 2 ? DataGridViewContentAlignment.MiddleLeft : DataGridViewContentAlignment.MiddleRight;
            column.HeaderCell.Style.Alignment = alignment; column.DefaultCellStyle.Alignment = alignment;
            if (column.Index >= 2) column.DefaultCellStyle.Font = cellNumericFont;
        }
        grid.ClientSizeChanged += delegate { FitSessionColumns(); };
        foreach (DataGridViewColumn column in grid.Columns) column.HeaderCell.ToolTipText = "按" + column.HeaderText + "排序 · Ctrl+空格";
        Action<int, Color> highlightHeader = delegate(int index, Color color) {
            var style = grid.Columns[index].HeaderCell.Style;
            style.BackColor = style.SelectionBackColor = color;
        };
        grid.CellMouseEnter += delegate(object sender, DataGridViewCellEventArgs e) { if (e.RowIndex == -1 && e.ColumnIndex >= 0) highlightHeader(e.ColumnIndex, QHover); };
        grid.CellMouseLeave += delegate(object sender, DataGridViewCellEventArgs e) { if (e.RowIndex == -1 && e.ColumnIndex >= 0) highlightHeader(e.ColumnIndex, Color.Empty); };
        grid.CellMouseDown += delegate(object sender, DataGridViewCellMouseEventArgs e) { if (e.RowIndex == -1 && e.ColumnIndex >= 0) highlightHeader(e.ColumnIndex, QPressed); };
        grid.CellMouseUp += delegate(object sender, DataGridViewCellMouseEventArgs e) { if (e.RowIndex == -1 && e.ColumnIndex >= 0) highlightHeader(e.ColumnIndex, QHover); };
        grid.CellFormatting += delegate(object sender, DataGridViewCellFormattingEventArgs e) {
            if (e.RowIndex < 0) return;
            string colName = grid.Columns[e.ColumnIndex].Name;
            string value = Convert.ToString(e.Value);
            if (colName == "来源") {
                Color color = value == "Orca" ? QBlue : QMuted;
                e.CellStyle.ForeColor = color; if (!SystemInformation.HighContrast) e.CellStyle.SelectionForeColor = color;
                return;
            }
            if (colName != "状态") return;
            Color statusColor = WorkspaceRunning(value) ? QRunning : WorkspaceAttention(value) ? QError : WorkspaceWaiting(value) ? QWaiting : QMuted;
            e.CellStyle.ForeColor = statusColor; if (!SystemInformation.HighContrast) e.CellStyle.SelectionForeColor = statusColor;
        };
        comparison.CellFormatting += delegate(object sender, DataGridViewCellFormattingEventArgs e) {
            if (e.RowIndex < 0 || e.ColumnIndex < 2 || e.Value == null) return;
            long value = Convert.ToInt64(e.Value); e.Value = value.ToString("N0"); e.FormattingApplied = true;
            Color color = value == 0 ? QMuted : e.ColumnIndex == 4 ? QError : e.ColumnIndex == 5 ? QBlue : QInk;
            e.CellStyle.ForeColor = color; if (!SystemInformation.HighContrast) e.CellStyle.SelectionForeColor = color;
        };

        var footer = Line(3); footer.AutoSize = false; footer.Height = 34;
        footer.ColumnStyles.Clear(); footer.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        footer.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100)); footer.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        stamp.ForeColor = QMuted; stamp.Font = smallFont; stamp.AutoSize = false; stamp.AutoEllipsis = true; stamp.Dock = DockStyle.Fill;
        stamp.TextAlign = ContentAlignment.MiddleLeft; stamp.Margin = Padding.Empty;
        workspaceRefreshState = WorkspaceLabel("自动刷新", smallFont, QMuted); workspaceRefreshState.Margin = new Padding(16, 0, 0, 0);
        footer.Controls.Add(listTitle, 0, 0); footer.Controls.Add(stamp, 1, 0); footer.Controls.Add(workspaceRefreshState, 2, 0); main.Controls.Add(footer, 0, 2);
        stamp.TextChanged += delegate {
            bool failed = stamp.Text.StartsWith("刷新失败", StringComparison.Ordinal);
            stamp.ForeColor = failed ? QError : QMuted; workspaceTips.SetToolTip(stamp, stamp.Text);
        };
        grid.Paint += delegate(object sender, PaintEventArgs e) {
            if (grid.RowCount != 0 || hasSnapshot || loading || !stamp.Text.StartsWith("刷新失败", StringComparison.Ordinal)) return;
            var bounds = grid.ClientRectangle; bounds.Y += grid.ColumnHeadersHeight; bounds.Height -= grid.ColumnHeadersHeight;
            using (var brush = new SolidBrush(QSurface)) e.Graphics.FillRectangle(brush, bounds);
            TextRenderer.DrawText(e.Graphics, "会话读取失败，请刷新重试。", Font, bounds, QError,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
        };
        monitor.TextChanged += delegate { UpdateWorkspaceMonitorPresentation(); };
        start.EnabledChanged += delegate { UpdateWorkspaceMonitorPresentation(); }; stop.EnabledChanged += delegate { UpdateWorkspaceMonitorPresentation(); };
        pause.TextChanged += delegate { UpdateWorkspaceRefreshPresentation(); }; refresh.EnabledChanged += delegate { UpdateWorkspaceRefreshPresentation(); };
        UpdateWorkspaceMonitorPresentation(); UpdateWorkspaceRefreshPresentation();

        bool splitPlaced = false;
        Action fitWorkspace = delegate {
            float scale = DeviceDpi / 96F;
            bool narrow = ClientSize.Width / scale < 1050;
            bool shortWindow = ClientSize.Height / scale < 680;
            if (workspaceHeadFit != null) workspaceHeadFit(narrow);
            if (filter.IsHandleCreated) SendMessage(filter.Handle, 0x1501, new IntPtr(1),
                narrow ? "筛选会话（Ctrl+F）" : "筛选来源、PID、状态、模型、目录或任务");
            shell.SuspendLayout();
            shell.ColumnStyles[0].Width = (narrow ? 148 : 172) * scale;
            rail.Padding = new Padding((int)(12 * scale), (int)(20 * scale), (int)(12 * scale), (int)(16 * scale));
            main.Padding = new Padding((int)((narrow ? 16 : 24) * scale), (int)((shortWindow ? 10 : 16) * scale), (int)((narrow ? 16 : 24) * scale), (int)(4 * scale));
            header.Margin = new Padding(0, 0, 0, (int)((shortWindow ? 6 : 10) * scale));
            overview.Margin = new Padding(0, 0, 0, (int)(8 * scale));
            glass.Size = new Size((int)(36 * scale), (int)(36 * scale));
            detailPane.Padding = fieldPane.Padding = new Padding(0, (int)(2 * scale), (int)(12 * scale), 0);
            selectionState.MinimumSize = new Size(0, smallFont.Height + 2);
            foreach (var pair in workspaceButtonSizes) {
                int width = (int)((narrow && pair.Key == monitorSummary ? 176 : pair.Value.Width) * scale);
                pair.Key.MinimumSize = new Size(width, (int)(pair.Value.Height * scale));
                if (width > 0) pair.Key.Width = width;
                pair.Key.Height = (int)(pair.Value.Height * scale);
                if (pair.Key != monitorSummary && pair.Key != judgeSummary) pair.Key.Padding = new Padding((int)(32 * scale), 0, (int)(4 * scale), 0);
            }
            for (int i = 0; i < sourceOptions.Length; i++) {
                sourceOptions[i].Padding = new Padding((int)(10 * scale), (int)(4 * scale), (int)(10 * scale), (int)(6 * scale));
            }
            foreach (var table in new[] { grid, comparison }) {
                // Keep the native scroll range, wheel, keys and draggable thumb on both grids.
                foreach (Control child in table.Controls) if (child is VScrollBar) child.Width = (int)(10 * scale);
                int side = (int)(5 * scale), top = (int)(4 * scale), head = (int)(6 * scale);
                table.DefaultCellStyle.Padding = new Padding(side, top, side, top);
                table.ColumnHeadersDefaultCellStyle.Padding = new Padding(side, head, side, head);
                foreach (DataGridViewColumn column in table.Columns) {
                    int minimum = table == grid ? SessionColumnMinimum(column.Name) : column.Index == 0 ? 92 : column.Index == 1 ? 112 : 72;
                    int pixels = (int)Math.Ceiling(minimum * scale);
                    if (column.MinimumWidth != pixels) column.MinimumWidth = pixels;
                }
            }
            int settingWidth = Math.Max(1, settings.ClientSize.Width - SystemInformation.VerticalScrollBarWidth);
            workspaceServiceState.MaximumSize = serviceHint.MaximumSize = regText.MaximumSize = new Size(settingWidth, 0);
            settingsNote.MaximumSize = new Size(settingWidth, 0);
            int policyTextWidth = Math.Max(120, settingWidth - (int)(170 * scale));
            foreach (var hint in policyHints) hint.MaximumSize = new Size(policyTextWidth, 0);
            if (desktopRescueToggle != null) {
                var toggleSize = new Size((int)(44 * scale), (int)(24 * scale));
                desktopRescueToggle.Size = orcaRescueToggle.Size = judgeToggle.Size = toggleSize;
                consecutiveStepper.ScaleParts(scale);
                hourlyStepper.ScaleParts(scale);
            }
            ledgerNote.MaximumSize = new Size(Math.Max(1, statistics.ClientSize.Width), 0);
            monitorLine.Height = (int)(24 * scale); ledgerCaption.Height = (int)(36 * scale); footer.Height = (int)(34 * scale);
            split.SplitterWidth = Math.Max(4, (int)(6 * scale));
            // The narrow summary stacks its actions on a second row, so the
            // detail panel needs that extra height to keep readable text.
            int detailTarget = narrow ? (shortWindow ? 168 : 188) : (shortWindow ? 126 : 164);
            split.Panel1MinSize = (int)((shortWindow ? 86 : 100) * scale);
            split.Panel2MinSize = (int)((narrow ? (shortWindow ? 148 : 168) : (shortWindow ? 96 : 108)) * scale);
            shell.ResumeLayout(true);
            FitSessionColumns();
            int maxSplit = split.Height - split.Panel2MinSize - split.SplitterWidth;
            if (!splitPlaced && maxSplit >= split.Panel1MinSize) {
                split.SplitterDistance = Math.Max(split.Panel1MinSize, Math.Min(maxSplit, split.Height - (int)(detailTarget * scale)));
                splitPlaced = true;
            } else if (splitPlaced && maxSplit >= split.Panel1MinSize && split.SplitterDistance > maxSplit) {
                split.SplitterDistance = maxSplit;
            }
            comparison.Parent.PerformLayout();
        };
        workspaceFit = fitWorkspace;
        // Settings are loaded when that view is first opened, not on every
        // window open: no worker process while the page sits on sessions.
        Shown += delegate { fitWorkspace(); }; Resize += delegate { if (IsHandleCreated && WindowState != FormWindowState.Minimized) fitWorkspace(); };
        DpiChanged += delegate { fitWorkspace(); Invalidate(true); };
        Disposed += delegate { scope.Dispose(); workspaceTips.Dispose(); foreach (var font in workspaceFonts) font.Dispose(); };
    }
}
