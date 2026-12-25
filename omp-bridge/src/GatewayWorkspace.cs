using System;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Text;
using System.Windows.Forms;

namespace OmpBridge
{
    internal sealed partial class MainForm
    {
        private Label _observedUpstream, _observedListener, _observedActive, _observedSource;
        private TextBox _gatewayTechnical;
        private CheckBox _gatewayTechnicalToggle;
        private Label _routeDestination, _routeSample, _routeInFlight;
        private Label _routePreview;
        private TargetCard[] _gatewayCards;
        private Target _previewTarget;
        private Label _gatewayTargetName, _gatewayTargetEndpoint, _gatewayTargetNote;
        private Label _gatewaySwitchReason, _gatewayRestartReason;
        private Button _switchSelected;

        private Control BuildGatewayStatus()
        {
            var sheet = GatewayStack("GatewaySettings", 3, Skin.Bg);
            sheet.Padding = new Padding(0, 0, 0, Dpi.S(12));
            var observation = GatewayStack("GatewayObservation", 6, Skin.Card);
            observation.Controls.Add(WithIcon(Heading("本次探测"), Glyph.Route, Skin.Observed), 0, 0);
            _observedSource = WrappedCaption("GatewayObservationSource", "尚未探测。可在左侧重新探测。", Skin.InkSoft);
            observation.Controls.Add(_observedSource, 0, 1);
            var facts = Grid("GatewayObservationFacts", 4, 2);
            facts.AutoSize = true; facts.AutoSizeMode = AutoSizeMode.GrowAndShrink;
            facts.BackColor = Skin.Report; facts.Margin = new Padding(0, Dpi.S(8), 0, Dpi.S(10));
            facts.RowStyles.Add(new RowStyle(SizeType.AutoSize)); facts.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            for (int i = 0; i < 4; ++i) Col(facts, 0);
            GatewayMetric(facts, 0, "本机入口", "GatewayObservedEndpoint", Config.Endpoint);
            _observedUpstream = GatewayMetric(facts, 1, "上游地址", "GatewayObservedUpstream", "未知");
            _observedListener = GatewayMetric(facts, 2, "监听进程", "GatewayObservedListener", "未知");
            _observedActive = GatewayMetric(facts, 3, "在途请求", "GatewayObservedActive", "未知");
            int columns = 0;
            facts.ClientSizeChanged += delegate {
                int count = facts.ClientSize.Width < Dpi.S(780) ? 2 : 4;
                if (columns == count) return;
                columns = count;
                facts.SuspendLayout();
                for (int i = 0; i < facts.Controls.Count; ++i) {
                    Control metric = facts.Controls[i];
                    facts.SetColumnSpan(metric, 4 / count);
                    facts.SetCellPosition(metric, new TableLayoutPanelCellPosition((i % count) * (4 / count), i / count));
                    metric.Margin = new Padding(i % count == 0 ? 0 : 1, i < count ? 0 : 1, 0, 0);
                }
                facts.ResumeLayout(true);
            };
            observation.Controls.Add(facts, 0, 2);
            _detail = WrappedCaption("GatewayDetail", "只读本机状态。", Skin.InkSoft);
            observation.Controls.Add(_detail, 0, 3);
            _gatewayTechnicalToggle = new CheckBox { Name = "GatewayTechnicalToggle", Text = "展开技术详情",
                AccessibleName = "展开或收起桥接技术详情", Appearance = Appearance.Button,
                MinimumSize = new Size(Dpi.S(144), Dpi.S(ActionHeight)), Size = new Size(Dpi.S(144), Dpi.S(ActionHeight)),
                Margin = new Padding(0, Dpi.S(4), 0, 0), FlatStyle = FlatStyle.Flat, TextAlign = ContentAlignment.MiddleCenter,
                BackColor = Skin.Card, ForeColor = Skin.Ink };
            _gatewayTechnicalToggle.FlatAppearance.BorderSize = 0;
            _gatewayTechnicalToggle.ForeColor = Skin.Accent;
            _gatewayTechnicalToggle.Cursor = Cursors.Hand;
            _gatewayTechnicalToggle.FlatAppearance.MouseOverBackColor = Skin.Hover;
            _gatewayTechnicalToggle.FlatAppearance.MouseDownBackColor = Skin.Tint;
            _gatewayTechnicalToggle.FlatAppearance.CheckedBackColor = Skin.Tint;
            ActionIcon(_gatewayTechnicalToggle, Glyph.Log);
            _gatewayTechnical = new TextBox { Name = "GatewayTechnicalDetails", AccessibleName = "本次探测技术详情，可复制",
                Dock = DockStyle.Top, Multiline = true, ReadOnly = true, WordWrap = true,
                ScrollBars = ScrollBars.None, BorderStyle = BorderStyle.None,
                BackColor = Skin.Bg, ForeColor = Skin.Ink, Margin = new Padding(0, Dpi.S(8), 0, 0),
                Text = "尚未探测。", Visible = false };
            // Use the page's one scrolling surface for long commands, not a second nested viewport.
            _gatewayTechnical.TextChanged += FitGatewayDetails;
            _gatewayTechnical.ClientSizeChanged += FitGatewayDetails;
            _gatewayTechnical.VisibleChanged += FitGatewayDetails;
            _gatewayTechnicalToggle.CheckedChanged += delegate
            {
                _gatewayTechnical.Visible = _gatewayTechnicalToggle.Checked;
                _gatewayTechnicalToggle.Text = _gatewayTechnicalToggle.Checked ? "收起技术详情" : "展开技术详情";
            };
            observation.Controls.Add(_gatewayTechnicalToggle, 0, 4); observation.Controls.Add(_gatewayTechnical, 0, 5);
            sheet.Controls.Add(observation, 0, 0);

            _startupToggle = ActionButton("DesktopStartupToggle", "自启设置", Glyph.Power); GatewayFixedAction(_startupToggle, 144);
            _startupToggle.BackColor = Skin.Tint; _startupToggle.ForeColor = Skin.Accent;
            TableLayoutPanel startup;
            sheet.Controls.Add(GatewayActionStrip("LogonRegistration", 3, Skin.Card, _startupToggle, 144, out startup), 0, 1);
            startup.Controls.Add(WithIcon(Heading("登录自启"), Glyph.Power, Skin.Accent), 0, 0);
            _startupStatus = WrappedCaption("DesktopStartupStatus", "正在读取登录自启登记…", Skin.Ink);
            startup.Controls.Add(_startupStatus, 0, 1);
            startup.Controls.Add(WrappedCaption("DesktopStartupNote", "登录 Windows 后，只在入口空闲时启动 AxonHub 桥，不会替换或停止已有桥。", Skin.InkSoft), 0, 2);
            _startup = new DesktopStartup("omp桥接-AxonHub", Path.Combine(Config.AppRoot, @"bin\OmpBridge.exe"), "--ensure axonhub", Config.AppRoot);
            _startup.Bind(_startupStatus, _startupToggle);

            _history = new HistorySwitch { Name = "HistoryCompatibility", Text = "旧对话兼容", Dock = DockStyle.Fill,
                AccessibleName = "切换旧对话兼容", CheckAlign = ContentAlignment.MiddleRight,
                TextAlign = ContentAlignment.MiddleRight, MinimumSize = new Size(0, Dpi.S(ActionHeight)),
                Margin = Padding.Empty, ForeColor = Skin.Ink, Enabled = false };
            _history.CheckedChanged += History_Changed;
            TableLayoutPanel history;
            sheet.Controls.Add(GatewayActionStrip("GatewayHistorySettings", 3, Skin.Card, _history, 224, out history), 0, 2);
            history.Controls.Add(WithIcon(Heading("历史兼容"), Glyph.Clock, Skin.Accent), 0, 0);
            _historyNote = WrappedCaption("HistoryCompatibilityNote", "更改设置不重启桥。", Skin.InkSoft);
            _historyStatus = WrappedCaption("HistoryCompatibilityStatus", "尚未探测，未确认加载状态。", Skin.InkSoft);
            history.Controls.Add(_historyNote, 0, 1); history.Controls.Add(_historyStatus, 0, 2);

            var viewport = new Panel { Name = "GatewayStatusWorkspace", Dock = DockStyle.Fill, AutoScroll = true, Margin = Padding.Empty };
            viewport.Controls.Add(sheet); return viewport;
        }

        private void FitGatewayDetails(object sender, EventArgs args)
        {
            if (!_gatewayTechnical.Visible || _gatewayTechnical.ClientSize.Width < Dpi.S(120)) return;
            int last = _gatewayTechnical.GetLineFromCharIndex(_gatewayTechnical.TextLength);
            int height = (last + 1) * _gatewayTechnical.Font.Height + Dpi.S(10);
            if (_gatewayTechnical.Height != height) _gatewayTechnical.Height = height;
        }

        private sealed class HistorySwitch : CheckBox
        {
            private bool hot;
            protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); hot = true; Invalidate(); }
            protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); hot = false; Invalidate(); }
            public HistorySwitch()
            {
                DoubleBuffered = true; ResizeRedraw = true; Cursor = Cursors.Hand;
                SetStyle(ControlStyles.UserPaint, true);
            }
            protected override void OnPaint(PaintEventArgs e)
            {
                if (SystemInformation.HighContrast) { base.OnPaint(e); return; }
                var g = e.Graphics;
                g.Clear(Parent.BackColor);
                int h = Dpi.S(22), w = Dpi.S(40), pad = Dpi.S(3);
                int x = Width - w - Dpi.S(5), y = (Height - h) / 2;
                bool managed = !Enabled && Text.Contains("渠道管理");
                if (!managed) {
                    Color track = !Enabled ? Skin.Border : hot ? (Capture ? Skin.Rail : Skin.RailSelected) : Checked ? Skin.Accent : Skin.InkSoft;
                    Skin.Surface(g, new Rectangle(x,y,w,h), h, track, track, 0);
                    Skin.Surface(g, new Rectangle(Checked ? x+w-h+pad : x+pad,y+pad,h-2*pad,h-2*pad), h, Skin.Card, Skin.Card, 0);
                }
                TextRenderer.DrawText(g,Text,Font,new Rectangle(0,0,managed ? Width : x-Dpi.S(10),Height),
                    Enabled ? Skin.Ink : Skin.InkSoft, Skin.Line | TextFormatFlags.Right);
                if (Focused && ShowFocusCues) ControlPaint.DrawFocusRectangle(g,Rectangle.Inflate(ClientRectangle,-2,-2));
            }
        }

        // A real radio control for each target keeps mouse, Space and accessibility
        // semantics; its entire painted rectangle is one preview-only hit area.
        private sealed class TargetCard : RadioButton
        {
            private readonly Font _captionFont, _badgeFont;
            private bool _current, _hover;
            public Action<Keys> MoveChoice;
            public bool Current { get { return _current; } set { if (_current == value) return; _current = value; Describe(); Invalidate(); } }

            public TargetCard(Target target)
            {
                Name = "GatewayCard_" + target.Id; Tag = target; Text = target.Label;
                Appearance = Appearance.Button; AutoSize = false; TextAlign = ContentAlignment.MiddleLeft; Cursor = Cursors.Hand;
                AccessibleName = target.Label; Font = new Font(Skin.UiFont, 14f, FontStyle.Bold);
                _captionFont = new Font(Skin.UiFont, 10f); _badgeFont = new Font(Skin.UiFont, 9f, FontStyle.Bold);
                SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
                string family = target.IsAxo ? "axo" : target.Id;
                string path = Path.Combine(Config.AppRoot, "assets", "gateways", family + ".png");
                if (File.Exists(path)) using (Image original = Image.FromFile(path)) Image = new Bitmap(original);
                Describe();
            }
            private void Describe() { AccessibleDescription = ((Target)Tag).Endpoint + (_current ? "。当前正在使用。" : "。") + "选择只预览，不切换。"; }
            protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); _hover = true; Invalidate(); }
            protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); _hover = false; Invalidate(); }
            protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
            {
                if (keyData == Keys.Left || keyData == Keys.Right || keyData == Keys.Up || keyData == Keys.Down || keyData == Keys.Home || keyData == Keys.End)
                { MoveChoice(keyData); return true; }
                return base.ProcessCmdKey(ref msg, keyData);
            }
            protected override void OnPaint(PaintEventArgs e)
            {
                bool hc = SystemInformation.HighContrast;
                Color paper = hc ? (Checked ? SystemColors.Highlight : SystemColors.Window) : Checked ? Skin.Tint : _hover ? Skin.Hover : Skin.Card;
                Color ink = hc ? (Checked ? SystemColors.HighlightText : SystemColors.WindowText) : Skin.Ink;
                Color accent = hc ? ink : Skin.Accent;
                Color secondary = hc ? ink : Skin.InkSoft;
                e.Graphics.Clear(hc ? SystemColors.Window : Skin.Bg);
                Skin.Surface(e.Graphics, ClientRectangle, Dpi.S(14), paper, accent, hc ? 1 : 0);
                int pad = Dpi.S(16), logo = Dpi.S(40), top = pad + Math.Max(0, (Height - NaturalHeight) / 2);
                if (Image != null) {
                    e.Graphics.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                    e.Graphics.DrawImage(Image, new Rectangle(pad, top, logo, logo));
                }
                int right = Width - pad, center = top + logo / 2;
                if (Checked) right -= Skin.PaintSelection(e.Graphics, _badgeFont, right, center, accent) + Dpi.S(10);
                if (_current) Skin.PaintStatus(e.Graphics, "当前使用", _badgeFont, right, center,
                    hc ? ink : Skin.Observed, hc ? paper : Skin.Observation, Glyph.Route);
                int titleY = top + logo + Dpi.S(8), titleH = Font.Height + Dpi.S(2);
                TextRenderer.DrawText(e.Graphics, Text, Font, new Rectangle(pad, titleY, Width - 2 * pad, titleH), ink, Skin.Line);
                TextRenderer.DrawText(e.Graphics, ((Target)Tag).Endpoint, _captionFont,
                    new Rectangle(pad, titleY + titleH + Dpi.S(3), Width - 2 * pad, _captionFont.Height + Dpi.S(2)), secondary, Skin.Line);
                if (Focused && ShowFocusCues) ControlPaint.DrawFocusRectangle(e.Graphics, Rectangle.Inflate(ClientRectangle,-Dpi.S(4),-Dpi.S(4)),ink,paper);
            }
            public int NaturalHeight { get { return Dpi.S(88) + Font.Height + _captionFont.Height; } }
            protected override void Dispose(bool disposing)
            {
                if(disposing) { if(Image != null) Image.Dispose(); _captionFont.Dispose(); _badgeFont.Dispose(); Font.Dispose(); }
                base.Dispose(disposing);
            }
        }

        private Control BuildTargetCards()
        {
            var scroll = new FlowLayoutPanel { Name = "GatewayTargets", AccessibleName = "选择网关目标", AutoScroll = true, Dock = DockStyle.Fill,
                FlowDirection = FlowDirection.LeftToRight, WrapContents = true, Margin = Padding.Empty, BackColor = Skin.Bg, TabIndex = 0 };
            _gatewayCards = new TargetCard[Config.Targets.Length]; int columns = 1;
            for (int i = 0; i < _gatewayCards.Length; ++i)
            {
                int index = i; Target target = Config.Targets[i]; var card = new TargetCard(target) { TabIndex = i };
                card.CheckedChanged += delegate { if (card.Checked) { _previewTarget = target; RenderGatewaySelection(); } };
                card.MoveChoice = delegate(Keys key) {
                    int next = key == Keys.Home ? 0 : key == Keys.End ? _gatewayCards.Length-1 : index +
                        (key == Keys.Right ? 1 : key == Keys.Left ? -1 : key == Keys.Up ? -columns : columns);
                    if (next < 0 || next >= _gatewayCards.Length) return;
                    _gatewayCards[next].Focus(); _gatewayCards[next].Checked = true; scroll.ScrollControlIntoView(_gatewayCards[next]);
                };
                _tips.SetToolTip(card,target.Label + "\r\n" + target.Endpoint + "\r\n" + target.Note);
                _gatewayCards[i] = card; scroll.Controls.Add(card);
            }
            bool queued = false;
            Action fit = delegate {
                if (queued || !scroll.Visible || !scroll.IsHandleCreated) return;
                queued = true;
                scroll.BeginInvoke((MethodInvoker)delegate {
                    queued = false;
                    if (!scroll.Visible || scroll.IsDisposed || scroll.Width < Dpi.S(100)) return;
                    // Determine the column count with a stable gutter. Only spend that width when the rows need scrolling.
                    int gap = Dpi.S(12), w = scroll.Width - SystemInformation.VerticalScrollBarWidth;
                    columns = w >= Dpi.S(820) ? 3 : w >= Dpi.S(520) ? 2 : 1;
                    int rows = (_gatewayCards.Length + columns - 1) / columns;
                    int room = (scroll.Height - (rows - 1) * gap) / rows, natural = _gatewayCards[0].NaturalHeight;
                    int height = Math.Max(natural, Math.Min(natural + Dpi.S(24), room));
                    // On the first layout after widening, the old scrollbar can still be present.
                    // Never let implicit wrapping split a keyboard row while the gutter is settling.
                    int cells = Math.Min(scroll.ClientSize.Width, room >= natural ? scroll.Width : w) - (columns - 1) * gap;
                    scroll.SuspendLayout();
                    for (int i = 0; i < _gatewayCards.Length; i++) {
                        int col = i % columns;
                        _gatewayCards[i].Margin = new Padding(0, 0, col == columns - 1 ? 0 : gap, i / columns == rows - 1 ? 0 : gap);
                        _gatewayCards[i].Size = new Size(Math.Max(1, cells * (col + 1) / columns - cells * col / columns), height);
                        scroll.SetFlowBreak(_gatewayCards[i], col == columns - 1);
                    }
                    scroll.ResumeLayout(true);
                });
            };
            scroll.ClientSizeChanged += delegate { fit(); }; scroll.VisibleChanged += delegate { fit(); };
            scroll.HandleCreated += delegate { fit(); }; Shown += delegate { fit(); };
            fit(); return scroll;
        }

        private Control BuildGatewayTargets()
        {
            var page = Grid("GatewaySwitchWorkspace", 1, 4); Col(page, 0);
            const int summaryHeight = 78, catalogHeight = 40;
            Row(page, summaryHeight); Row(page, catalogHeight); Row(page, 0); Row(page, 172);
            var route = Grid("GatewayRouteStrip", 5, 2);
            route.BackColor = Skin.Card; route.Padding = new Padding(Dpi.S(16), Dpi.S(9), Dpi.S(16), Dpi.S(9));
            Col(route, 0); Col(route, 32); Col(route, 0); Col(route, 32); Col(route, 108); Row(route, 24); Row(route, 0);
            for (int i = 1; i <= 3; i += 2) {
                var rule = new Panel { BackColor = Skin.Border, Anchor = AnchorStyles.Top | AnchorStyles.Bottom,
                    Width = Math.Max(1, Dpi.S(1)), Margin = new Padding(0, Dpi.S(5), 0, Dpi.S(5)) };
                route.Controls.Add(rule, i, 0); route.SetRowSpan(rule, 2);
            }
            _routeSample = WithIcon(Caption("GatewayRouteObservation", "当前上游 · 尚未探测", Skin.Observed), Glyph.Route, Skin.Observed);
            _routeDestination = Heading("未知"); _routeDestination.Name = "GatewayRouteDestination";
            route.Controls.Add(_routeSample, 0, 0); route.Controls.Add(_routeDestination, 0, 1);
            route.Controls.Add(WithIcon(Caption(null, "所选目标 · 仅预览", Skin.Accent), Glyph.Check, Skin.Accent), 2, 0);
            _routePreview = Heading("尚未选择"); _routePreview.Name = "GatewayRoutePreview"; _routePreview.ForeColor = Skin.Accent;
            route.Controls.Add(_routePreview, 2, 1);
            route.Controls.Add(WithIcon(Caption(null, "在途请求", Skin.InkSoft), Glyph.Clock, Skin.InkSoft), 4, 0);
            _routeInFlight = Heading("未知"); _routeInFlight.Name = "GatewayRouteActive";
            route.Controls.Add(_routeInFlight, 4, 1);
            page.Controls.Add(route, 0, 0);

            var browse = Grid("GatewayBrowseHeader", 2, 1); Col(browse, 0); Col(browse, 200); Row(browse, 0);
            var catalog = Caption("GatewayTargetBrowseHint", "可选网关", Skin.Ink);
            catalog.Font = new Font(Skin.UiFont, 10f, FontStyle.Bold);
            var keys = Caption(null, "方向键移动 · 空格选择", Skin.InkSoft); keys.TextAlign = ContentAlignment.MiddleRight;
            browse.Controls.Add(catalog, 0, 0); browse.Controls.Add(keys, 1, 0);
            page.Controls.Add(browse, 0, 1);
            page.Controls.Add(BuildTargetCards(), 0, 2);

            _switchSelected = ActionButton("SwitchSelectedTarget", "切换", Glyph.Forward, true); GatewayFixedAction(_switchSelected, 160);
            _switchSelected.Enabled = false; _switchSelected.Click += Switch_Click;
            var dock = new ActionDock(page, 3, summaryHeight + catalogHeight + 148, "GatewayActionDock", "GatewayTargetActions", Skin.Bg);
            Panel preview = DockGroup(dock.Paper, "GatewayTargetPreview", Skin.Card);
            _gatewayTargetName = WithIcon(DockLabel(preview, "GatewayTargetName", "未选择切换目标", Skin.Ink, 12f, true), Glyph.Route, Skin.Accent);
            _gatewayTargetEndpoint = DockLabel(preview, "GatewayTargetEndpoint", "选择候选目标后，地址在这里显示。", Skin.Accent, 9.5f, false);
            _gatewayTargetNote = DockLabel(preview, "GatewayTargetNote", "浏览列表不会影响当前桥。", Skin.InkSoft, 9f, false);
            _gatewaySwitchReason = DockLabel(preview, "GatewaySwitchReason", "选择目标后点击切换，将立即执行；结果见下方状态与日志。", Skin.Ink, 9f, true);
            preview.Controls.Add(_switchSelected);

            _restart = ActionButton("RestartCurrentBridge", "重新启动当前桥", Glyph.Refresh); GatewayFixedAction(_restart, 160);
            _restart.ForeColor = Skin.Red; _restart.Enabled = false; _restart.Click += Restart_Click;
            _restart.BackColor = Skin.Negative;
            _restart.FlatAppearance.MouseOverBackColor = Color.FromArgb(252, 225, 219);
            _restart.FlatAppearance.MouseDownBackColor = Color.FromArgb(249, 218, 211);
            Panel restart = DockGroup(dock.Paper, "GatewayRestartSection", Skin.Warm);
            var restartTitle = WithIcon(DockLabel(restart, null, "重启当前桥", Skin.Amber, 10.5f, true), Glyph.Warning, Skin.Amber);
            var warning = DockLabel(restart, "GatewayRestartWarning", "上游保持不变；在途请求可能中断。", Skin.Ink, 9f, false);
            _gatewayRestartReason = DockLabel(restart, "GatewayRestartReason", "尚未探测。", Skin.InkSoft, 9f, false);
            restart.Controls.Add(_restart);
            _switchSelected.Anchor = _restart.Anchor = AnchorStyles.Top | AnchorStyles.Left;
            dock.Bind(delegate(int w) {
                int p = Dpi.S(16), g = Dpi.S(5), bw = Math.Max(_switchSelected.Width, _restart.Width), ah = Dpi.S(ActionHeight);
                int tw = Math.Max(1, w - 3 * p - bw), y = p, indent = _gatewayTargetName.Padding.Left;
                int title = TextRenderer.MeasureText(_gatewayTargetName.Text, _gatewayTargetName.Font).Width + indent + g;
                int endpoint = TextRenderer.MeasureText(_gatewayTargetEndpoint.Text, _gatewayTargetEndpoint.Font).Width;
                if (title + endpoint + g <= tw) {
                    int nameH = PlaceText(_gatewayTargetName, p, y, title);
                    int addressH = PlaceText(_gatewayTargetEndpoint, p + title + g, y, tw - title - g);
                    _gatewayTargetEndpoint.Top += Math.Max(0, (nameH - addressH) / 2);
                    y += Math.Max(nameH, addressH) + g;
                } else {
                    y += PlaceText(_gatewayTargetName, p, y, tw) + g;
                    y += PlaceText(_gatewayTargetEndpoint, p + indent, y, tw - indent) + g;
                }
                y += PlaceText(_gatewayTargetNote, p + indent, y, tw - indent) + g;
                y += PlaceText(_gatewaySwitchReason, p + indent, y, tw - indent);
                int h = Math.Max(y + p, 2 * p + ah);
                preview.SetBounds(0, 0, w, h); _switchSelected.SetBounds(w - p - bw, (h - ah) / 2, bw, ah);
                y = p; y += PlaceText(restartTitle, p, y, tw) + g;
                y += PlaceText(warning, p + indent, y, tw - indent) + g;
                y += PlaceText(_gatewayRestartReason, p + indent, y, tw - indent);
                int rh = Math.Max(y + p, 2 * p + ah);
                restart.SetBounds(0, h + 2 * g, w, rh); _restart.SetBounds(w - p - bw, (rh - ah) / 2, bw, ah);
                return h + 2 * g + rh;
            });
            return page;
        }

        private static void GatewayFixedAction(Button button, int width)
        {
            button.Dock = DockStyle.None;
            var size = new Size(Math.Max(Dpi.S(width), TextRenderer.MeasureText(button.Text, button.Font).Width + button.Padding.Horizontal + Dpi.S(16)), Dpi.S(ActionHeight));
            button.MinimumSize = size;
            button.Anchor = AnchorStyles.Right;
            button.Margin = Padding.Empty;
            button.Size = size;
            button.MaximumSize = size;
        }

        private static TableLayoutPanel GatewayStack(string name, int rows, Color fill)
        {
            var stack = Grid(name, 1, rows); Col(stack, 0);
            stack.AutoSize = true; stack.AutoSizeMode = AutoSizeMode.GrowAndShrink; stack.Dock = DockStyle.Top;
            stack.Padding = Space(16); stack.BackColor = fill;
            for (int i = 0; i < rows; ++i) stack.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            WrapLabels(stack); return stack;
        }

        private static Label GatewayMetric(TableLayoutPanel grid, int column, string title, string name, string value)
        {
            var metric = GatewayStack(name + "Metric", 2, Skin.Report);
            metric.Padding = new Padding(Dpi.S(12), Dpi.S(8), Dpi.S(12), Dpi.S(8)); metric.Dock = DockStyle.Fill;
            var caption = WrappedCaption(null, title, Skin.Observed); caption.Font = new Font(Skin.UiFont, 9f, FontStyle.Bold);
            metric.Controls.Add(caption, 0, 0);
            var content = WrappedCaption(name, value, Skin.Ink); metric.Controls.Add(content, 0, 1);
            grid.Controls.Add(metric, column, 0); return content;
        }

        private static TableLayoutPanel GatewayActionStrip(string name, int rows, Color fill, Control button, int width, out TableLayoutPanel text)
        {
            var strip = Grid(name, 2, 1); Col(strip, 0);
            strip.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, Math.Max(Dpi.S(width), button.MinimumSize.Width)));
            strip.RowStyles.Add(new RowStyle(SizeType.AutoSize)); strip.AutoSize = true; strip.AutoSizeMode = AutoSizeMode.GrowAndShrink;
            strip.BackColor = fill; strip.Padding = Space(16); strip.Margin = new Padding(0, Dpi.S(12), 0, 0);
            text = GatewayStack(name + "Text", rows, fill); text.Padding = new Padding(0, 0, Dpi.S(12), 0);
            strip.Controls.Add(text, 0, 0); strip.Controls.Add(button, 1, 0); return strip;
        }

        private void Render(Snapshot s)
        {
            _last = s;
            SetRouteSnapshot(s);
            _observedSource.Text = "最近探测 " + _probeTime + " · 来源：本机 TCP 监听表、进程命令行与 /health。";
            if (!String.IsNullOrEmpty(s.UpstreamEndpoint))
                _observedUpstream.Text = s.UpstreamEndpoint + "\r\n/health 上报的转发地址";
            else if (s.Which != null)
                _observedUpstream.Text = s.Which.Label + " · " + s.Which.Endpoint + "\r\n"
                    + (s.Answered ? "按 /health 标识匹配的配置地址" : "按进程识别；未获得 /health 有效应答");
            else
                _observedUpstream.Text = String.IsNullOrEmpty(s.Token) ? "未知 / 未识别上游" : "未知标识：" + s.Token;
            _observedListener.Text = s.TableFailed ? "未知 / TCP 监听表读取失败"
                : s.ListenerPid > 0 ? s.ListenerPid.ToString(CultureInfo.InvariantCulture)
                    + (String.IsNullOrEmpty(s.ListenerImage) ? " · 映像名未知" : " · " + s.ListenerImage)
                    + (s.ListenerCount > 1 ? "\r\n共 " + s.ListenerCount.ToString(CultureInfo.InvariantCulture) + " 个监听进程" : "")
                : s.State == PortState.Free ? "未监听 / 本次 TCP 表未发现监听者" : "未知 / 无法确认监听者";
            _observedActive.Text = s.ActiveRequestsText + (s.State == PortState.OurBridge && s.ActiveRequests.HasValue
                ? "\r\n/health 瞬时读数；为 0 也不保证停桥安全" : "\r\n未获得可用读数，不等于 0");
            _observedActive.ForeColor = s.State == PortState.OurBridge && s.ActiveRequests.HasValue && s.ActiveRequests.Value == 0
                ? Skin.Ink : Skin.Amber;

            StringBuilder errors = new StringBuilder();
            GatewayError(errors, "探测错误", s.Error);
            GatewayError(errors, "AXO 配置错误", s.AxoConfigurationError);
            GatewayError(errors, "历史兼容状态", s.HistoryCompatibilityError);
            if (!String.Equals(s.HistoryCompatibilityErrorRaw, s.HistoryCompatibilityError, StringComparison.Ordinal))
                GatewayError(errors, "桥报告原文", s.HistoryCompatibilityErrorRaw);
            _detail.Text = errors.Length != 0 ? errors.ToString() : s.State == PortState.UnknownOccupant
                ? s.Describe() : "仅观察本机桥；未向上游发送模型请求。";
            _detail.ForeColor = errors.Length != 0 || s.State == PortState.UnknownOccupant ? Skin.Red : Skin.InkSoft;
            _tips.SetToolTip(_detail, _detail.Text);

            StringBuilder technical = new StringBuilder();
            technical.AppendLine("本次判断：" + s.Describe());
            technical.AppendLine("本机入口：" + s.Endpoint);
            technical.AppendLine("TCP 监听表：" + (s.TableFailed ? "读取失败" : "已读取"));
            technical.AppendLine("/health：" + (s.Answered ? "HTTP 200，JSON 对象" : s.Connected ? "有连接应答，但无有效健康 JSON" : "未获得连接应答"));
            technical.AppendLine("上游标识：" + (String.IsNullOrEmpty(s.Token) ? "未报告" : s.Token));
            technical.AppendLine("桥脚本候选数：" + s.Candidates.ToString(CultureInfo.InvariantCulture));
            technical.AppendLine("识别的脚本进程 PID：" + (s.Pid > 0 ? s.Pid.ToString(CultureInfo.InvariantCulture) : "未识别"));
            technical.AppendLine("命令行：");
            technical.AppendLine(String.IsNullOrEmpty(s.CommandLine) ? "未读取到" : s.CommandLine);
            if (errors.Length != 0) technical.AppendLine().Append(errors.ToString());
            _gatewayTechnical.Text = technical.ToString();
            RenderHistory(s);
            foreach (TargetCard card in _gatewayCards) card.Current = GatewayIsCurrent((Target)card.Tag, s);
            UpdateGatewayActions();
            _routeSample.Text = "当前上游 · " + _probeTime;
            _routeDestination.Text = _state.Text;
            _routeInFlight.Text = s.ActiveRequestsText;
            _routeInFlight.ForeColor = !s.ActiveRequests.HasValue || s.ActiveRequests.Value > 0 ? Skin.Amber : Skin.Ink;
            _tips.SetToolTip(_routeDestination, _routeDestination.Text);
            _tips.SetToolTip(_routeInFlight, "探测时的读数，未知不等于零；为零也不保证停桥安全。");
        }

        private static void GatewayError(StringBuilder errors, string label, string value)
        {
            if (String.IsNullOrEmpty(value)) return;
            if (errors.Length != 0) errors.AppendLine();
            errors.Append(label).Append("：").Append(value);
        }

        private static bool GatewayIsCurrent(Target target, Snapshot s)
        {
            return target != null && s != null && s.State == PortState.OurBridge && s.Which == target && s.ScriptTarget == target;
        }

        private void RenderGatewaySelection()
        {
            Target target = _previewTarget;
            _routePreview.Text = target == null ? "尚未选择" : target.Label;
            _gatewayTargetName.Text = target == null ? "未选择切换目标" : target.Label;
            _gatewayTargetEndpoint.Text = target == null ? "选择候选目标后，地址在这里显示。" : target.Endpoint;
            _gatewayTargetNote.Text = target == null ? "浏览列表不会影响当前桥。" : target.Note;
            _switchSelected.Tag = target;
            UpdateGatewayActions();
        }

        private void UpdateGatewayActions()
        {
            Target target = (Target)_switchSelected.Tag;
            string reason = _busy ? "正在探测或执行操作。可以浏览目标，但暂不能切换。"
                : _last == null ? "尚未探测，可在左侧重新探测。"
                : target == null ? "请先选择一个目标；浏览目录不会改变当前桥。"
                : GatewayIsCurrent(target, _last) ? "所选目标就是当前桥，无需切换。若要重新加载，请使用下方的重启。"
                : _last.State != PortState.Free ? _last.StopRefusal() : null;
            _switchSelected.Enabled = reason == null;
            bool needsCaution = reason == null && _last.State == PortState.OurBridge && (!_last.ActiveRequests.HasValue || _last.ActiveRequests.Value > 0);
            _gatewaySwitchReason.Text = reason ?? (_last.State == PortState.Free
                ? "端口空闲。点击切换将直接启动所选网关的入口桥。"
                : !_last.ActiveRequests.HasValue ? "在途数量未知。点击切换会直接执行，可能中断其他会话的请求。"
                : _last.ActiveRequests.Value > 0 ? "探测时有 " + _last.ActiveRequestsText + " 个在途请求。点击切换会直接执行，建议等请求结束后再切。"
                : "探测时在途为 0。点击切换会直接执行，影响所有经过此桥的会话。");
            _gatewaySwitchReason.ForeColor = needsCaution ? Skin.Amber : reason == null ? Skin.Ink : Skin.InkSoft;
            string restartReason = _busy ? "正在探测或执行操作，暂不能重启。"
                : _last == null ? "尚未探测，不能确认当前桥是否可安全重启。" : _last.RestartRefusal();
            _restart.Enabled = restartReason == null;
            _gatewayRestartReason.Text = restartReason ?? "重启对象：" + _last.ScriptTarget.Label + " · 探测时在途：" + _last.ActiveRequestsText;
            _gatewayRestartReason.ForeColor = restartReason == null ? Skin.Ink : Skin.InkSoft;
        }

        private void SetBusy(bool busy)
        {
            _busy = busy;
            _refresh.Enabled = !busy;
            _history.Enabled = !busy && _last != null && _historyConfigError == null
                && !(_last.Which != null && _last.Which.IsAxo);
            UpdateGatewayActions();
            if (busy)
                _observedSource.Text = _last == null ? "正在探测 · 尚无已完成的观察结果。"
                    : "正在探测或执行操作 · 下方暂保留上一次观察，不是新的读回结果。";
            if (busy) _routeSample.Text = _last == null ? "当前上游 · 正在探测…" : "上次探测 · " + _probeTime;
        }
    }
}
