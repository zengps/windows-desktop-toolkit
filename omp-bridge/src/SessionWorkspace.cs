using System;
using System.Drawing;
using System.Globalization;
using System.Windows.Forms;

namespace OmpBridge
{
    internal sealed partial class MainForm
    {
        private Panel _sessionOperations, _sessionModelPick, _sessionRecoverySection, _sessionReceiptSection;
        private Label _sessionEmptyHint, _sessionRecoveryHint, _sessionDraftState, _sessionModelHint, _sessionReceiptTitle;
        private Button _sessionSearchClear, _sessionRecover;
        private ChoiceStrip _sessionStateFilter;
        private bool _resettingFilters;
        private bool HasSessionFilter { get { return _sessionSearch.TextLength != 0 || _sessionStateFilter.SelectedIndex > 0; } }

        private void ResetSessionFilters()
        {
            _resettingFilters = true;
            try { _sessionSearch.Clear(); _sessionStateFilter.SelectOption(0); }
            finally { _resettingFilters = false; }
            ReconcileChoices(); _sessionSearch.Focus();
        }
        private bool _sessionRosterRead, _sessionRecoveryClearsSearch;

        private Control BuildModeArea()
        {
            TableLayoutPanel body = Grid("BridgeWorkbench", 1, 3);
            body.BackColor = Skin.Bg;
            Col(body, 0); Row(body, ActionRow); Row(body, 0); Row(body, 96);
            body.Controls.Add(BuildSessionToolbar(), 0, 0);
            body.Controls.Add(BuildSessionList(), 0, 1);

            BuildSessionDetail(new ActionDock(body, 2, ActionRow + 148, "FrontdeskModePanel", "SessionConsole", Skin.Card));
            return body;
        }

        // Each row is one tab stop. Keep the same radio controls through heartbeats so a
        // late status read cannot dismiss input or turn a disappearing model into another.
        private sealed class ChoiceStrip : Panel
        {
            private sealed class Option : RadioButton
            {
                private readonly ChoiceStrip strip;
                private readonly int index;
                private bool hot;
                internal Option(ChoiceStrip group, int i, string label)
                {
                    strip = group; index = i;
                    Name = group.Name + "_" + label;
                    Text = label; AccessibleName = group.AccessibleName + "：" + label;
                    Appearance = Appearance.Button; AutoCheck = false; AutoSize = false;
                    TabIndex = i; TabStop = false; Cursor = Cursors.Hand;
                    FlatStyle = FlatStyle.Flat; FlatAppearance.BorderSize = 0;
                    SetStyle(ControlStyles.ResizeRedraw | ControlStyles.OptimizedDoubleBuffer, true);
                }
                protected override void OnClick(EventArgs e) { strip.SelectOption(index); base.OnClick(e); }
                protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); hot = true; Invalidate(); }
                protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); hot = false; Invalidate(); }
                protected override bool ProcessCmdKey(ref Message msg, Keys keys)
                {
                    int step = keys == Keys.Left || keys == Keys.Up || keys == Keys.End ? -1 : 1;
                    if (keys != Keys.Left && keys != Keys.Right && keys != Keys.Up && keys != Keys.Down &&
                        keys != Keys.Home && keys != Keys.End) return base.ProcessCmdKey(ref msg, keys);
                    int next = keys == Keys.Home ? 0 : keys == Keys.End ? strip.options.Length - 1 : index + step;
                    for (; next >= 0 && next < strip.options.Length; next += step)
                    {
                        Option target = strip.options[next];
                        if (!target.CanFocus) continue;
                        target.Focus(); strip.SelectOption(next); break;
                    }
                    return true;
                }
                protected override void OnPaint(PaintEventArgs e)
                {
                    Graphics g = e.Graphics;
                    bool hc = SystemInformation.HighContrast;
                    Color bg = hc ? SystemColors.Window : strip.BackColor;
                    Color ink = hc ? SystemColors.WindowText : Checked ? Skin.Accent : Skin.InkSoft;
                    Color face = Checked && strip.models ? Skin.Accent : hot && Capture ? Skin.Tint : hot ? Skin.Bg : bg;
                    if (hc) face = Checked ? SystemColors.Highlight : bg;
                    if (Checked && (strip.models || hc)) ink = hc ? SystemColors.HighlightText : Color.White;
                    g.Clear(bg);
                    Rectangle r = Rectangle.Inflate(ClientRectangle, -Dpi.S(2), -Dpi.S(2));
                    if (face != bg) Skin.Surface(g, r, Dpi.S(9), face, face, 0);
                    if (Checked && !strip.models) {
                        int w = Dpi.S(28);
                        using (var brush = new SolidBrush(ink)) g.FillRectangle(brush, (Width-w)/2, Height-Dpi.S(4), w, Dpi.S(3));
                    }
                    TextRenderer.DrawText(g, Text, Font, r, ink, Skin.Line | TextFormatFlags.HorizontalCenter);
                    if (Focused && ShowFocusCues) ControlPaint.DrawFocusRectangle(g, Rectangle.Inflate(r,-3,-3), ink, face);
                }
            }

            private readonly Option[] options;
            private readonly bool models;
            private int mask = -1;
            public int SelectedIndex { get; private set; }
            public bool HasOptions { get { return mask != 0; } }
            public string Model { get { return SelectedIndex < 0 ? null : Selectors[SelectedIndex]; } }
            public event EventHandler SelectionChanged;
            public ChoiceStrip(string name, string label, string[] names, bool isModel)
            {
                Name = name; AccessibleName = label; AccessibleRole = AccessibleRole.Grouping;
                models = isModel; Margin = Padding.Empty; TabStop = false;
                BackColor = isModel ? Skin.Report : Skin.Card;
                Font = new Font(Skin.UiFont, 10.5f, FontStyle.Bold);
                options = new Option[names.Length];
                for (int i = 0; i < names.Length; i++) Controls.Add(options[i] = new Option(this, i, names[i]));
                Bind(isModel ? 0 : (1 << names.Length) - 1, isModel ? -1 : 0);
            }
            public void SelectOption(int index)
            {
                if (SelectedIndex == index || (mask & (1 << index)) == 0) return;
                Bind(mask, index);
                if (SelectionChanged != null) SelectionChanged(this, EventArgs.Empty);
            }
            // Catalog and selection refresh together, without producing a user edit.
            public void Bind(int available, int index)
            {
                if (index >= 0 && (available & (1 << index)) == 0) index = -1;
                if (mask == available && SelectedIndex == index) return;
                bool layout = mask != available;
                mask = available; SelectedIndex = index;
                int tab = index;
                for (int i = 0; i < options.Length; ++i) {
                    bool show = (mask & (1 << i)) != 0;
                    if (show && tab < 0) tab = i;
                    if (layout) options[i].Visible = show;
                    options[i].Checked = i == index;
                    options[i].TabStop = i == tab;
                }
                if (layout) FitOptions();
            }
            protected override void OnSizeChanged(EventArgs e) { base.OnSizeChanged(e); FitOptions(); }
            private void FitOptions()
            {
                if (options == null || mask <= 0) return;
                int count = 0, pos = 0;
                for (int n = mask; n != 0; n >>= 1) count += n & 1;
                for (int i = 0; i < options.Length; ++i) {
                    if ((mask & (1 << i)) == 0) continue;
                    int x = pos * Width / count;
                    options[i].SetBounds(x, 0, ++pos * Width / count - x, Height);
                }
            }
            protected override void Dispose(bool disposing) { if (disposing) Font.Dispose(); base.Dispose(disposing); }
        }

        [System.Runtime.InteropServices.DllImport("user32.dll", CharSet=System.Runtime.InteropServices.CharSet.Unicode)]
        private static extern IntPtr SendMessage(IntPtr handle, int message, IntPtr parameter, string text);

        private sealed class SearchSurface : Panel
        {
            private readonly TextBox input;
            internal SearchSurface(TextBox search)
            {
                input = search; DoubleBuffered = true; ResizeRedraw = true;
                Cursor = Cursors.IBeam; Dock = DockStyle.Fill; Margin = new Padding(Dpi.S(12),Dpi.S(7),Dpi.S(8),Dpi.S(7));
                input.BackColor = SystemInformation.HighContrast ? SystemColors.Window : Skin.Bg;
                input.ForeColor = SystemInformation.HighContrast ? SystemColors.WindowText : Skin.Ink;
                input.GotFocus += delegate { Invalidate(); }; input.LostFocus += delegate { Invalidate(); };
                input.HandleCreated += delegate { SetHint(); };
                Controls.Add(input);
            }
            private void SetHint()
            {
                if (input.IsHandleCreated) SendMessage(input.Handle, 0x1501, new IntPtr(1),
                    Width >= Dpi.S(324) ? "搜索标题、项目、PID 或 ID    Ctrl+F" : "搜索会话");
            }
            protected override void OnSizeChanged(EventArgs e)
            {
                base.OnSizeChanged(e);
                if (input == null) return;
                int left = Dpi.S(36);
                input.SetBounds(left, (Height - input.PreferredHeight) / 2, Math.Max(1, Width - left - Dpi.S(12)), input.PreferredHeight);
                SetHint();
            }
            protected override void OnClick(EventArgs e) { input.Focus(); base.OnClick(e); }
            protected override void OnPaint(PaintEventArgs e)
            {
                var g = e.Graphics;
                bool hc = SystemInformation.HighContrast;
                Color ink = hc ? SystemColors.WindowText : input.Focused ? Skin.Accent : Skin.InkSoft;
                Skin.Surface(g, ClientRectangle, Dpi.S(12), input.BackColor, ink, input.Focused || hc ? Dpi.S(1) : 0);
                Skin.DrawGlyph(g, Glyph.Search, ink, Dpi.S(12), Height / 2, Dpi.S(16));
            }
        }

        private Control BuildSessionToolbar()
        {
            TableLayoutPanel bar = Grid("SessionSearchBar", 4, 1);
            bar.BackColor = Skin.Card; bar.TabIndex = 0;
            bar.Padding = new Padding(Dpi.S(10), 0, Dpi.S(14), 0);
            Col(bar, 192); Col(bar, 0); Col(bar, 62); Col(bar, 92); Row(bar, 0);
            _sessionStateFilter = new ChoiceStrip("SessionStateFilter", "按会话忙闲筛选", new[] { "全部", "空闲", "忙碌" }, false)
                { TabIndex = 0, Dock = DockStyle.Fill };
            _sessionSearch = new TextBox { Name = "SessionSearch", AccessibleName = "搜索会话标题、项目、PID 或 ID",
                BorderStyle = BorderStyle.None, Font = new Font(Skin.UiFont, 10.5f), Margin = Padding.Empty, TabIndex = 0 };
            var search = new SearchSurface(_sessionSearch) { TabIndex = 1 };
            _tips.SetToolTip(_sessionSearch, "按标题、项目、PID 或 ID 搜索。Ctrl+F 定位，↓ 进入结果，Esc 清空。");
            _sessionSearchClear = ActionButton("ClearSessionSearch", "重置");
            _sessionSearchClear.MinimumSize = new Size(Dpi.S(56), Dpi.S(ActionHeight));
            _sessionSearchClear.Margin = new Padding(0, Dpi.S(4), 0, Dpi.S(4));
            _sessionSearchClear.ForeColor = Skin.Accent;
            _sessionSearchClear.AccessibleName = "重置搜索和状态筛选"; _sessionSearchClear.TabIndex = 2;
            _sessionSearchClear.Click += delegate { ResetSessionFilters(); };
            EventHandler filterChanged = delegate {
                if (_resettingFilters) return;
                _sessionSearchClear.Enabled = HasSessionFilter;
                if (_sessionRosterRead) ReconcileChoices();
            };
            _sessionSearch.TextChanged += filterChanged; _sessionStateFilter.SelectionChanged += filterChanged;
            _sessionSearch.KeyDown += delegate(object sender, KeyEventArgs e)
            {
                if (e.KeyCode == Keys.Down && _sessions.Items.Count != 0)
                {
                    // This explicit Down keystroke, not a scan or a filter change, may pick row one.
                    ListViewItem row = _sessions.SelectedItems.Count == 0 ? _sessions.Items[0] : _sessions.SelectedItems[0];
                    _sessions.Focus(); row.Selected = true; row.Focused = true; row.EnsureVisible();
                }
                else if (e.KeyCode == Keys.Escape && _sessionSearch.TextLength != 0) _sessionSearch.Clear();
                else return;
                e.Handled = true; e.SuppressKeyPress = true;
            };
            bar.Controls.Add(_sessionStateFilter, 0, 0); bar.Controls.Add(search, 1, 0); bar.Controls.Add(_sessionSearchClear, 2, 0);
            _sessionListStatus = Caption("SessionListStatus", "正在读取会话心跳…", Skin.InkSoft);
            _sessionListStatus.Font = _sessionMetaFont; _sessionListStatus.TextAlign = ContentAlignment.MiddleRight;
            _sessionListStatus.Margin = new Padding(Dpi.S(8), 0, 0, 0);
            _sessionListStatus.TextChanged += delegate { _sessionRosterRead = true; };
            bar.Controls.Add(_sessionListStatus, 3, 0);
            return bar;
        }

        // Keep the native list's scrolling, single selection and accessibility peers, but
        // draw each item as one full-width card, with no column headers or cell targets.
        private sealed class SessionCardView : ListView
        {
            private readonly Font _meta = new Font(Skin.UiFont, 11f);
            private readonly Font _stateFont = new Font(Skin.UiFont, 10f, FontStyle.Bold);
            private ListViewItem _hover;
            public SessionCardView()
            {
                DoubleBuffered = true; OwnerDraw = true; Font = new Font(Skin.UiFont, 14f, FontStyle.Bold);
                BackColor = Skin.Card; View = View.Details; BorderStyle = BorderStyle.None; Cursor = Cursors.Hand;
                HeaderStyle = ColumnHeaderStyle.None; FullRowSelect = true; HideSelection = false; MultiSelect = false;
                Columns.Add("会话");
                var metric = new ImageList { ImageSize = new Size(1, Math.Min(256, Math.Max(Dpi.S(84), Font.Height + _meta.Height + Dpi.S(36)))) };
                SmallImageList = metric; Disposed += delegate { metric.Dispose(); };
                ClientSizeChanged += delegate {
                    // The native vertical scrollbar appears after the first layout pass and
                    // can leave a horizontal one behind when the detail panel shrinks the
                    // list. Re-apply the column width once the client size has settled.
                    FitColumn();
                    if (IsHandleCreated) BeginInvoke((MethodInvoker)delegate { if (!IsDisposed) FitColumn(); });
                };
            }
            private void FitColumn()
            {
                if (Columns.Count == 0 || ClientSize.Width <= 0) return;
                // Never exceed the client width: a column wider than it (even by the 2px
                // inset this used to subtract) turns on the native horizontal scrollbar.
                int target = Math.Max(1, ClientSize.Width);
                if (Columns[0].Width == target)
                {
                    // The native list only recomputes its scrollbars on an actual width
                    // change, so nudge one pixel and back when it is already flush.
                    Columns[0].Width = Math.Max(1, target - 1);
                }
                Columns[0].Width = target;
            }
            private void SetHover(ListViewItem item)
            {
                if (item == _hover) return;
                if (_hover != null && _hover.ListView == this) Invalidate(_hover.Bounds);
                _hover = item;
                if (item != null) Invalidate(item.Bounds);
            }
            protected override void OnMouseMove(MouseEventArgs e) { base.OnMouseMove(e); SetHover(GetItemAt(e.X, e.Y)); }
            protected override void OnMouseLeave(EventArgs e) { SetHover(null); base.OnMouseLeave(e); }
            protected override void OnMouseWheel(MouseEventArgs e) { SetHover(null); base.OnMouseWheel(e); }
            protected override void OnDrawSubItem(DrawListViewSubItemEventArgs e) { if (e.ColumnIndex == 0) PaintCard(e.Graphics, e.Item); }

            private void DrawFact(Graphics g, Glyph icon, string value, Color ink, int x, int y, int width)
            {
                int lead = Dpi.S(22);
                if (width <= lead) return;
                Skin.DrawGlyph(g, icon, ink, x, y + _meta.Height / 2, Dpi.S(16));
                TextRenderer.DrawText(g, value, _meta, new Rectangle(x + lead, y, width - lead, _meta.Height), ink, Skin.Line);
            }
            private void PaintCard(Graphics graphics, ListViewItem item)
            {
                var session = item.Tag as FrontdeskSession; if (session == null) return;
                bool selected = item.Selected, hc = SystemInformation.HighContrast;
                var slot = item.Bounds; slot.Width = Math.Min(slot.Width, ClientSize.Width - slot.X);
                Color floor = hc ? SystemColors.Window : Skin.Card;
                using(var bg = new SolidBrush(floor)) graphics.FillRectangle(bg,slot);
                var card = Rectangle.Inflate(slot, -Dpi.S(6), -Dpi.S(4));
                if (card.Width <= 0 || card.Height <= 0) return;
                bool hover = item == _hover;
                Color face = hc ? (selected ? SystemColors.Highlight : SystemColors.Window) : selected ? Skin.Tint : hover ? Skin.Hover : Skin.Card;
                Color ink = hc ? (selected ? SystemColors.HighlightText : SystemColors.WindowText) : Skin.Ink;
                Color secondary = hc ? ink : Skin.InkSoft;
                if (selected || hover) Skin.Surface(graphics, card, Dpi.S(12), face, ink, 0);
                int inset = Dpi.S(12), gap = Dpi.S(6), center = card.Top + card.Height / 2;
                int top = card.Top + Math.Max(Dpi.S(4), (card.Height - Font.Height - _meta.Height - gap) / 2);
                bool fresh = SessionFresh(session);
                string status = !fresh ? "状态未知" : session.Busy ? "忙碌" : "空闲";
                int x = card.Left + inset, right = card.Right - inset;
                right -= Skin.PaintStatus(graphics, status, _stateFont, right, center,
                    hc ? ink : !fresh ? Skin.InkSoft : session.Busy ? Skin.Amber : Skin.Green,
                    hc ? face : !fresh ? Skin.Bg : session.Busy ? Skin.Warm : Skin.Positive,
                    !fresh ? Glyph.Unknown : session.Busy ? Glyph.Clock : Glyph.Dot) + Dpi.S(14);
                if (selected) right -= Skin.PaintSelection(graphics, _stateFont, right, center, hc ? ink : Skin.Accent) + Dpi.S(14);
                TextRenderer.DrawText(graphics, SessionTitle(session), Font,
                    new Rectangle(x, top, Math.Max(1, right - x), Font.Height), ink, Skin.Line);

                // A long project must not push the mode or the model off the right edge.
                string project = session.ProjectName, mode = fresh ? session.ModeText : "模式未知";
                string model = !fresh || String.IsNullOrEmpty(session.FrontendModel) ? "未知" : session.FrontendModel;
                int metaY = top + Font.Height + gap, space = Dpi.S(18);
                int modeWidth = Dpi.S(24) + Skin.TextWidth(graphics, mode, _meta);
                int flexible = Math.Max(0, right - x - modeWidth - 2 * space);
                int projectWidth = Math.Min(Dpi.S(24) + Skin.TextWidth(graphics, project, _meta), flexible * 45 / 100);
                DrawFact(graphics, Glyph.Folder, project, secondary, x, metaY, projectWidth);
                x += projectWidth + space;
                bool front = fresh && session.Enabled;
                DrawFact(graphics, front ? Glyph.Conversation : Glyph.Window, mode,
                    front && !hc ? Skin.Observed : secondary, x, metaY, Math.Min(modeWidth, right - x));
                x += modeWidth + space;
                DrawFact(graphics, Glyph.Layers, model, secondary, x, metaY, right - x);
                if (Focused && item.Focused && ShowFocusCues) ControlPaint.DrawFocusRectangle(graphics,Rectangle.Inflate(card,-Dpi.S(4),-Dpi.S(4)),ink,face);
            }
            protected override void Dispose(bool disposing)
            { if(disposing){ _meta.Dispose(); _stateFont.Dispose(); Font.Dispose(); } base.Dispose(disposing); }
        }

        private Control BuildSessionList()
        {
            Panel roster = new Panel { Name = "SessionRoster", Dock = DockStyle.Fill, Margin = Padding.Empty, TabIndex = 1 };
            _sessions = new SessionCardView { Name = "FrontdeskSessionSelector", AccessibleName = "OMP 会话卡片",
                AccessibleDescription = "整张卡片均可选择；上下键切换。完整标题、状态及操作在下方。",
                ShowItemToolTips = true, Dock = DockStyle.Fill, ForeColor = Skin.Ink, Margin = Padding.Empty, TabIndex = 0 };
            _sessions.SelectedIndexChanged += delegate
            {
                if (_reconciling) return;
                FrontdeskSession session = _sessions.SelectedItems.Count == 1 ? _sessions.SelectedItems[0].Tag as FrontdeskSession : null;
                // A filtered/removed row is not a request to discard its target or its receipt.
                if (session == null && _selectedKey != null && !_sessions.Items.ContainsKey(_selectedKey)) return;
                _selectedKey = session == null ? null : session.StatusKey;
                _selectedSnapshot = session;
                RenderMode();
            };
            _sessionEmptyHint = Caption("SessionRosterEmpty", "正在读取会话心跳…", Skin.InkSoft);
            _sessionEmptyHint.AutoEllipsis = false; _sessionEmptyHint.Dock = DockStyle.Fill;
            _sessionEmptyHint.TextAlign = ContentAlignment.MiddleCenter; _sessionEmptyHint.BackColor = Skin.Card;
            roster.Controls.Add(_sessions); roster.Controls.Add(_sessionEmptyHint); _sessionEmptyHint.BringToFront();
            return roster;
        }

        private void BuildSessionDetail(ActionDock dock)
        {
            Panel paper = dock.Paper;
            Panel summary = DockGroup(paper, "SessionTargetSummary", Skin.Report);
            _sessionTitle = WithIcon(DockLabel(summary, "SelectedSessionTitle", "选择要操作的会话", Skin.Ink, 12f, true), Glyph.Conversation, Skin.Accent);
            _sessionIdentity = DockLabel(summary, "SelectedSessionIdentity", "", Skin.InkSoft, 9f, false);
            _actual = DockLabel(summary, "FrontdeskActual", "正在读取会话心跳…", Skin.Ink, 9.5f, false);

            _sessionRecoverySection = DockGroup(paper, "SessionRecovery", Skin.Card);
            _sessionRecoveryHint = DockLabel(_sessionRecoverySection, "SessionRecoveryHint", "", Skin.InkSoft, 9f, false);
            _sessionRecover = ActionButton("RecoverSessionSelection", "重新读取会话"); _sessionRecover.Dock = DockStyle.None;
            _sessionRecover.Click += delegate {
                if (_sessionRecoveryClearsSearch) ResetSessionFilters();
                else { ScanSessions(); RenderMode(); }
            };
            _sessionRecoverySection.Controls.Add(_sessionRecover);

            _sessionOperations = DockGroup(paper, "SessionOperationGroups", Skin.Card);
            Label modeHeading = WithIcon(DockLabel(_sessionOperations, "SessionWorkingModeHeading", "工作方式", Skin.Ink, 10f, true), Glyph.Settings, Skin.Accent);
            Label modeHint = DockLabel(_sessionOperations, "SessionWorkingModeHint", "切换模式不会应用模型草稿。", Skin.InkSoft, 9f, false);
            _normal = ModeButton("FrontdeskNormal", "正常模式", false);
            _front = ModeButton("FrontdeskFront", "沟通前台", true);
            _normal.Dock = _front.Dock = DockStyle.None; _normal.TabIndex = 0; _front.TabIndex = 1;
            _sessionOperations.Controls.Add(_normal); _sessionOperations.Controls.Add(_front);
            Label modelHeading = WithIcon(DockLabel(_sessionOperations, "SessionModelDraftHeading", "模型草稿", Skin.Ink, 10f, true), Glyph.Layers, Skin.Accent);
            _sessionDraftState = DockLabel(_sessionOperations, "SessionModelDraftState", "", Skin.InkSoft, 9f, true);
            _sessionModelPick = DockGroup(_sessionOperations, "FrontdeskModelSelection", Skin.Card); _sessionModelPick.TabIndex = 2;
            var frontCaption = DockLabel(_sessionModelPick, null, "前台", Skin.Ink, 9f, true);
            var backCaption = DockLabel(_sessionModelPick, null, "后台", Skin.Ink, 9f, true);
            _frontendModel = new ChoiceStrip("FrontendModelSelector", "前台模型", ModelFamilies, true) { TabIndex = 0 };
            _backendModel = new ChoiceStrip("BackendModelSelector", "后台模型", ModelFamilies, true) { TabIndex = 1 };
            _frontendModel.SelectionChanged += delegate { SaveModelDraft(true); RenderSessionDraft(); };
            _backendModel.SelectionChanged += delegate { SaveModelDraft(false); RenderSessionDraft(); };
            _sessionModelPick.Controls.Add(_frontendModel); _sessionModelPick.Controls.Add(_backendModel);
            _saveModels = ActionButton("SaveFrontdeskModels", "应用模型", Glyph.Check, true); _saveModels.Dock = DockStyle.None; _saveModels.TabIndex = 2;
            _saveModels.AccessibleName = "应用该会话的前台和后台模型，不切换工作方式";
            _saveModels.Click += delegate { RequestModels(); }; _saveModels.Leave += delegate { PostUi(RenderMode); };
            _sessionModelPick.Controls.Add(_saveModels);
            _sessionModelHint = DockLabel(_sessionOperations, "ModelSelectionHint", "", Skin.InkSoft, 9f, false);
            _sessionReceiptSection = DockGroup(paper, "SessionReceipt", Skin.Bg);
            _sessionReceiptTitle = DockLabel(_sessionReceiptSection, "SessionReceiptHeading", "本会话回执", Skin.Ink, 9.5f, true);
            _receipt = DockLabel(_sessionReceiptSection, "FrontdeskStatus", "尚未提交操作。", Skin.InkSoft, 9.5f, false);

            int modeWidth = Math.Max(Dpi.S(122), TextRenderer.MeasureText("沟通前台 · 当前", _front.Font).Width + Dpi.S(16));
            dock.Bind(delegate(int width) {
                int pad = Dpi.S(16), gap = Dpi.S(width < Dpi.S(850) ? 7 : 10), small = Dpi.S(4), action = Dpi.S(ActionHeight);
                int w = Math.Max(1, width - 2 * pad), split = w * 53 / 100;
                int indent = _sessionTitle.Padding.Left;
                int th = PlaceText(_sessionTitle, pad, gap, split - gap);
                if (_sessionIdentity.Visible) th += small + PlaceText(_sessionIdentity, pad + indent, gap + th + small, split - gap - indent);
                int ah = PlaceText(_actual, pad + split + pad, gap, w - split - pad);
                int y = Math.Max(th, ah) + 2 * gap;
                summary.SetBounds(0, 0, width, y);
                if (_sessionRecoverySection.Visible) {
                    int bw = _sessionRecover.Visible ? Dpi.S(158) : 0;
                    int rh = PlaceText(_sessionRecoveryHint, pad, gap, w - (bw == 0 ? 0 : bw + gap));
                    if (_sessionRecover.Visible) {
                        rh = Math.Max(rh, action);
                        _sessionRecover.SetBounds(pad + w - bw, gap + (rh - action) / 2, bw, action);
                        _sessionRecoveryHint.Top = gap + (rh - _sessionRecoveryHint.Height) / 2;
                    }
                    _sessionRecoverySection.SetBounds(0, y, width, rh + 2 * gap); y += rh + 2 * gap;
                }
                if (_sessionOperations.Visible) {
                    int left = 2 * modeWidth + gap;
                    bool narrow = w < left + Dpi.S(574);
                    int mx = narrow ? 0 : left + 2 * pad, mw = w - mx;
                    bool inlineMode = narrow && w > left + Dpi.S(176);
                    int modeX = inlineMode ? w - left : 0, modeTextWidth = inlineMode ? modeX - gap : left;
                    int modeHeader = PlaceText(modeHeading, 0, 0, modeTextWidth);
                    int modeH = modeHeader;
                    if (inlineMode) modeH += small + PlaceText(modeHint, 0, modeHeader + small, modeTextWidth);
                    int modeY = inlineMode ? Math.Max(0, (modeH - action) / 2) : modeHeader + small;
                    modeH = Math.Max(modeH, modeY + action);
                    if (!inlineMode) modeH += small + PlaceText(modeHint, 0, modeH + small, modeTextWidth);
                    _normal.SetBounds(modeX, modeY, modeWidth, action);
                    _front.SetBounds(modeX + modeWidth + gap, modeY, modeWidth, action);

                    int my = narrow ? modeH + gap : 0, heading = Dpi.S(102);
                    int header = Math.Max(PlaceText(modelHeading, mx, my, heading),
                        PlaceText(_sessionDraftState, mx + heading, my, mw - heading));
                    int next = my + header + small;
                    if (_sessionModelPick.Visible) {
                        int labelw = Dpi.S(42), applyw = Dpi.S(116), row = Dpi.S(36);
                        int pair = 2 * row + small;
                        bool stack = mw < labelw + applyw + gap + Dpi.S(350);
                        int choices = Math.Max(1, mw - labelw - (stack ? 0 : applyw + gap));
                        int total = pair + (stack ? action + small : 0);
                        _sessionModelPick.SetBounds(mx, next, mw, total);
                        int offset = (row - frontCaption.Font.Height - Dpi.S(2)) / 2;
                        PlaceText(frontCaption, 0, offset, labelw);
                        PlaceText(backCaption, 0, row + small + offset, labelw);
                        _frontendModel.SetBounds(labelw, 0, choices, row);
                        _backendModel.SetBounds(labelw, row + small, choices, row);
                        _saveModels.SetBounds(mw - applyw, stack ? pair + small : (pair - action) / 2, applyw, action);
                        next += total + small;
                    }
                    next += PlaceText(_sessionModelHint, mx, next, mw);
                    int oh = Math.Max(modeH, next);
                    _sessionOperations.SetBounds(pad, y + gap, w, oh); y += oh + 2 * gap;
                }
                if (_sessionReceiptSection.Visible) {
                    int labelw = Dpi.S(112);
                    int rh = Math.Max(PlaceText(_sessionReceiptTitle, pad, gap, labelw),
                        PlaceText(_receipt, pad + labelw + gap, gap, w - labelw - gap)) + 2 * gap;
                    _sessionReceiptSection.SetBounds(0, y, width, rh); y += rh;
                }
                return y;
            });
        }

        private void RenderSessionDraft()
        {
            FrontdeskSession session = SelectedSession();
            ModelDraft draft;
            if (session == null || !_modelDrafts.TryGetValue(session.StatusKey, out draft)) return;
            bool reported = !string.IsNullOrEmpty(session.FrontendSelection)
                && !string.IsNullOrEmpty(session.BackendModel ?? session.WorkingModel);
            bool frontChanged = !string.Equals(draft.Frontend, FamilySelection(session.FrontendSelection ?? "kk/kk"), StringComparison.Ordinal);
            bool backChanged = !string.Equals(draft.Backend, FamilySelection(session.BackendModel ?? session.WorkingModel), StringComparison.Ordinal);
            bool changed = frontChanged || backChanged;
            Receipt receipt;
            bool waiting = _receipts.TryGetValue(session.StatusKey, out receipt) && receipt.Waiting;
            bool submitted = waiting && receipt.Models && string.Equals(draft.Frontend, receipt.Frontend, StringComparison.Ordinal)
                && string.Equals(draft.Backend, receipt.Backend, StringComparison.Ordinal);
            bool complete = _frontendModel.Model != null && _backendModel.Model != null;
            _sessionDraftState.Text = submitted ? (receipt.Id == null ? "正在提交模型选择" : "已发送，等待会话回执")
                : waiting ? (changed ? "草稿未应用；请求结束后可应用" : "请求尚未结束")
                : !complete ? "请选择前台和后台模型" : changed ? "草稿未应用 · " + (frontChanged && backChanged ? "前台和后台" : frontChanged ? "前台" : "后台")
                : reported ? "与会话回报一致" : "当前选择未完整回报";
            _sessionDraftState.ForeColor = waiting || !complete ? Skin.Amber : changed ? Skin.Accent : Skin.InkSoft;
            _tips.SetToolTip(_sessionDraftState, _sessionDraftState.Text);
        }

        private static void StyleModeButton(Button button, bool current)
        {
            button.BackColor = current ? Skin.Tint : Skin.Bg;
            button.ForeColor = current ? Skin.Accent : button.Enabled ? Skin.Ink : Skin.InkSoft;
            ((FlowButton)button).Current = current;
        }

        private void RenderMode()
        {
            FrontdeskSession selected = SelectedSession();
            FrontdeskSession live = LiveSession(_selectedKey);
            bool hidden = live != null && !MatchesSessionSearch(live);
            if (live != null) _selectedSnapshot = live;
            Receipt receipt = null;
            if (_selectedKey != null) _receipts.TryGetValue(_selectedKey, out receipt);
            bool healthy = !hidden && SessionFresh(selected);
            bool hasTarget = _selectedKey != null;
            bool notice = !string.IsNullOrEmpty(_scanNotice);
            bool readFailure = notice && (_scanNotice.IndexOf("无法读取", StringComparison.Ordinal) >= 0
                || _scanNotice.IndexOf("读取失败", StringComparison.Ordinal) >= 0
                || _scanNotice.IndexOf("读取会话失败", StringComparison.Ordinal) >= 0
                || _scanNotice.IndexOf("无法解析", StringComparison.Ordinal) >= 0);
            bool noMatch = _sessions.Items.Count == 0 && HasSessionFilter && _live.Count != 0;
            bool available = healthy && !selected.Busy && (receipt == null || !receipt.Waiting);
            bool modelsReported = healthy && selected.ModelsReported;

            // Removing a focused option would otherwise transfer focus to Apply before it
            // is disabled. A disappearing target must never focus another command.
            if (!healthy && _sessionOperations.ContainsFocus) _sessionSearch.Focus();
            _sessionOperations.Visible = healthy;
            SetModeAvailable(_normal, available && selected.Enabled);
            SetModeAvailable(_front, available && !selected.Enabled);
            PopulateModelSelectors(selected);
            bool complete = modelsReported && _frontendModel.Model != null && _backendModel.Model != null;
            if (!complete && _saveModels.Focused) _sessionSearch.Focus();
            SetModeAvailable(_saveModels, available && complete);
            _sessionModelPick.Visible = _sessionDraftState.Visible = modelsReported && _frontendModel.HasOptions;
            _normal.Text = healthy && !selected.Enabled ? "正常模式 · 当前" : "正常模式";
            _front.Text = healthy && selected.Enabled ? "沟通前台 · 当前" : "沟通前台";
            StyleModeButton(_normal, healthy && !selected.Enabled);
            StyleModeButton(_front, healthy && selected.Enabled);
            _sessionSearchClear.Enabled = HasSessionFilter;
            _sessionEmptyHint.Visible = _sessions.Items.Count == 0;
            _sessionEmptyHint.Text = !_sessionRosterRead ? "正在读取会话心跳…" : noMatch ? "没有符合条件的会话。可调整关键词、忙闲状态，或重置筛选。"
                : readFailure ? "未能读取可用会话，请查看下方说明。" : "尚无新鲜会话心跳。";
            _sessionListStatus.ForeColor = readFailure ? Skin.Amber : HasSessionFilter ? Skin.Accent : Skin.InkSoft;
            if (readFailure && _sessions.Items.Count == 0) _sessionListStatus.Text = "未能读取可用会话";

            _sessionTitle.Text = _selectedSnapshot != null ? SessionTitle(_selectedSnapshot)
                : !_sessionRosterRead ? "正在读取 OMP 会话" : noMatch ? "没有匹配的会话"
                : _live.Count != 0 ? "选择要操作的会话" : readFailure ? "会话数据读取失败" : "等待 OMP 会话";
            _sessionIdentity.Visible = _selectedSnapshot != null;
            _sessionIdentity.Text = _selectedSnapshot == null ? "" : "项目：" + _selectedSnapshot.ProjectName
                + " · PID " + _selectedSnapshot.Pid.ToString(CultureInfo.InvariantCulture) + " · ID " + (_selectedSnapshot.SessionId ?? "未知");
            string reportedFront = selected == null || string.IsNullOrEmpty(selected.FrontendModel) ? "未知" : selected.FrontendModel;
            string savedFront = selected == null ? null : selected.FrontendSelection;
            // In normal mode frontendModel is the working model, not the saved front
            // choice; label both so the report cannot look like a draft mismatch.
            string frontLine = selected != null && selected.Enabled
                ? "前台：" + reportedFront
                    + (!string.IsNullOrEmpty(savedFront) && savedFront != reportedFront ? "（选择 " + savedFront + "）" : "")
                : "当前模型：" + reportedFront
                    + (!string.IsNullOrEmpty(savedFront) ? "    前台选择：" + savedFront : "");
            _actual.Text = hidden ? "目标不在当前筛选结果中 · 操作已暂停"
                : healthy ? "运行回报：" + selected.ModeText + " · " + (selected.Busy ? "忙碌" : "空闲") + " · " + selected.UpdatedText
                    + "\r\n" + frontLine
                    + "    后台：" + (string.IsNullOrEmpty(selected.BackendModel) ? "尚未回报" : selected.BackendModel)
                    + "\r\n后台 ID：" + (string.IsNullOrEmpty(selected.BackendId) ? "未绑定" : selected.BackendId)
                : hasTarget ? "当前状态未知 · " + (_selectedSnapshot == null ? "未取得新鲜心跳" : "最后心跳 " + _selectedSnapshot.UpdatedText)
                : !_sessionRosterRead ? "正在读取本机扩展的会话心跳；尚未选择操作目标。"
                : noMatch ? "没有匹配项，不会自动选择其他会话。"
                : readFailure ? _scanNotice
                : _live.Count == 0 ? "当前未发现新鲜的会话心跳。" : "从上方列表选择目标后，才能切换工作方式或应用模型。";
            _actual.ForeColor = hidden || !healthy ? Skin.InkSoft : selected.Busy ? Skin.Amber : Skin.Ink;

            string recovery = hidden ? "重置筛选可恢复同一目标；模型草稿和回执都保留。"
                : hasTarget && !healthy ? (readFailure ? "本次未能读取所选目标，不能确认当前模式。名称和历史回执不代表实时状态。"
                    : "所选目标已离线、心跳过期或暂时不可读。等待新心跳，或在 OMP 中检查该会话；不会自动重发操作。")
                : noMatch ? "可以按名称、项目或忙闲筛选。重置筛选不会改动任何会话。"
                : !_sessionRosterRead ? "正在读取；不会启动、关闭或移动任何 OMP 窗口。"
                : readFailure && _live.Count == 0 ? "请检查前台控制运行目录及权限、会话状态文件，然后重新读取；读取失败不表示 OMP 已关闭。"
                : _live.Count == 0 ? "请新开 OMP 主窗口加载前台扩展；已打开的旧窗口可能尚未上报。会话出现后会自动列出。"
                : healthy && selected.Busy ? "会话正忙，不会中断当前工作；空闲后才可提交更改。"
                : "";
            if (notice && !(readFailure && !hasTarget && _live.Count == 0)) recovery += (recovery.Length == 0 ? "" : "\r\n") + _scanNotice;
            _sessionRecoveryHint.Text = recovery;
            bool caution = hasTarget && (!healthy || selected.Busy) || readFailure;
            _sessionRecoverySection.BackColor = caution ? Skin.Warm : Skin.Card;
            _sessionRecoveryHint.ForeColor = caution ? Skin.Amber : Skin.InkSoft;
            _sessionRecoveryClearsSearch = hidden || (!hasTarget && noMatch);
            _sessionRecoverySection.Visible = recovery.Length != 0;
            _sessionRecover.Visible = !healthy && _sessionRosterRead && (_sessionRecoveryClearsSearch || hasTarget || _live.Count == 0);
            _sessionRecover.Text = _sessionRecoveryClearsSearch ? "重置筛选"
                : _scanning ? "正在读取会话…" : "重新读取会话";
            _sessionRecover.AccessibleName = _sessionRecoveryClearsSearch ? "重置筛选，恢复会话选择"
                : "重新读取会话心跳，不启动或关闭任何会话";
            _sessionRecover.Enabled = _sessionRecoveryClearsSearch || !_scanning;
            _sessionModelHint.Text = !modelsReported
                ? "该会话未回报模型目录。请在空闲时退出并重新启动该 OMP 进程，恢复原会话；/reload-plugins 不会重载扩展。"
                : !_frontendModel.HasOptions ? "该会话的目录中没有可选模型，无法应用草稿。"
                : selected.Busy ? "可以先选模型，等会话空闲后再应用。" : "点选只改草稿，应用后不切换模式。实际模型由 AXO 映射。";
            RenderSessionDraft();

            _sessionReceiptSection.Visible = receipt != null;
            _sessionReceiptSection.BackColor = receipt == null || !healthy ? Skin.Bg : receipt.Waiting ? Skin.Warm : receipt.Ink == Skin.Green ? Skin.Positive : Skin.Negative;
            _sessionReceiptTitle.Text = receipt != null && receipt.Waiting ? (receipt.Id == null ? "正在提交请求" : "等待会话回执")
                : hidden || !healthy ? "保留的会话回执" : "本会话回执";
            string result = receipt == null ? "该会话尚未提交操作。" : receipt.Text;
            if (receipt != null && (hidden || !healthy))
                result = (receipt.Waiting ? "仍在等待同一目标的结果，尚未确认完成。"
                    : "以下是该目标的历史记录，不代表当前状态。") + "\r\n" + result;
            _receipt.Text = result;
            _receipt.ForeColor = receipt == null ? Skin.InkSoft : receipt.Waiting ? Skin.Amber : receipt.Ink;
            _sessionReceiptTitle.ForeColor = healthy ? _receipt.ForeColor : Skin.Ink;
            _tips.SetToolTip(_sessionTitle, _sessionTitle.Text);
            _tips.SetToolTip(_sessionIdentity, _selectedSnapshot == null ? _sessionIdentity.Text : SessionIdentity(_selectedSnapshot));
            _tips.SetToolTip(_actual, _actual.Text); _tips.SetToolTip(_receipt, result);
        }
    }
}
