// UpgradeCenter.cs -- 升级中心 GUI
//
// 一个窗口管 AI 命令行工具和桌面客户端的升级。
// 勾选要升的，按一个按钮，下方实时滚动 worker 输出。
//
// 设计取舍：
//   1. 升级逻辑全部留在 PowerShell worker 里，本程序只负责显示与调度。这样每个
//      worker 都还能单独在命令行跑，出问题时不必先修 GUI 才能升级。
//   2. 状态分两段取：本地版本瞬间可得，联网查最新版要 7 秒左右，所以开窗先画本地，
//      再在后台线程补上最新版。
//   3. 编译器是 Windows 自带的 .NET Framework csc.exe，只支持 C# 5：
//      不能用字符串插值、?. 、nameof 这些 C# 6 以后的语法。改动本文件时注意。
//
// 编译：build.cmd

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Security.Principal;
using System.Threading;
using System.Windows.Forms;

namespace UpgradeCenter
{
    // ------------------------------------------------------------------ 配置

    // 一个可升级目标：怎么显示、调哪个 worker、加什么参数。
    internal sealed class Target
    {
        public string Id;           // 与 get-status.ps1 里的 id 对应
        public string Label;        // 界面显示名
        public string Caption;      // 未读取版本或卡片放不下完整说明时的短说明
        public string Worker;       // worker 脚本绝对路径
        public string[] Args;       // 固定参数
        public string ForceArg;     // 勾了"强制重装"时追加的参数，为空表示不支持
        public string Note;         // 副标题，说明这个目标装在哪
    }

    internal static class Config
    {
        public const string Root = @"D:\APP\upgrade-center";
        public const string UpdateMutexName = @"Local\UpgradeCenterUpdate";

        public static readonly Target[] Targets = new Target[]
        {
            new Target {
                Id = "claudecode", Label = "Claude Code", Caption = "npm · 本地与全局同步升级",
                Worker = Root + @"\workers\upgrade-claude-code.ps1",
                Args = new string[0], ForceArg = "-Force",
                Note = "两棵 npm 树一起升：D:\\APP\\ClaudeCode 与 E:\\npm-global"
            },
            new Target {
                Id = "codex", Label = "Codex CLI", Caption = "npm · 全局安装",
                Worker = Root + @"\workers\upgrade-codex-cli.ps1",
                Args = new string[0], ForceArg = "-Force",
                Note = "npm 全局模式装在 D:\\app\\codex-cli"
            },
            new Target {
                Id = "omp", Label = "omp", Caption = "独立程序 · 内置更新器",
                Worker = Root + @"\workers\upgrade-omp.ps1",
                Args = new string[0], ForceArg = "-Force",
                Note = "独立 exe（18.0.0 起不再是 bun 包），走 omp 自带更新器，需要 Clash 7897"
            },
            new Target {
                Id = "claude-desktop", Label = "Claude 桌面版", Caption = "Anthropic 官方桌面客户端",
                Worker = Root + @"\workers\upgrade-desktop.ps1",
                Args = new string[] { "-Target", "claude-desktop" },
                Note = "Anthropic 官方桌面客户端，与 Claude Code 独立"
            },
            new Target {
                Id = "chatgpt-desktop", Label = "ChatGPT 桌面版", Caption = "WinGet · OpenAI.ChatGPT",
                Worker = Root + @"\workers\upgrade-desktop.ps1",
                Args = new string[] { "-Target", "chatgpt-desktop" },
                Note = "WinGet · OpenAI.ChatGPT（Windows 包名 OpenAI.Codex）"
            },
        };

        public static string StatusScript { get { return Root + @"\core\get-status.ps1"; } }
        public static string DailyScript { get { return Root + @"\auto-update.ps1"; } }
        public static string LogDir { get { return Root + @"\logs"; } }
        public static string StateFile { get { return Root + @"\var\ui-state.ini"; } }
    }

    // ------------------------------------------------------------------ 配色

    internal static class Skin
    {
        public static readonly Color Bg        = Color.FromArgb(0xF2, 0xF5, 0xFA);
        public static readonly Color Card      = Color.White;
        public static readonly Color Border    = Color.FromArgb(0xD6, 0xDF, 0xEB);
        public static readonly Color Outline   = Color.FromArgb(0x8C, 0x9F, 0xB8);
        public static readonly Color Ink       = Color.FromArgb(0x19, 0x2B, 0x44);
        public static readonly Color InkSoft   = Color.FromArgb(0x54, 0x66, 0x7E);
        public static readonly Color Accent    = Color.FromArgb(0x23, 0x60, 0xCA);
        public static readonly Color AccentHover = Color.FromArgb(0x18, 0x4D, 0xAE);
        public static readonly Color AccentBg  = Color.FromArgb(0xDF, 0xEB, 0xFF);
        public static readonly Color Selected  = Color.FromArgb(0xEF, 0xF5, 0xFF);
        public static readonly Color Hover     = Color.FromArgb(0xF7, 0xFA, 0xFF);
        public static readonly Color Green     = Color.FromArgb(0x11, 0x71, 0x4D);
        public static readonly Color GreenBg   = Color.FromArgb(0xE4, 0xF5, 0xED);
        public static readonly Color Amber     = Color.FromArgb(0x95, 0x50, 0x0B);
        public static readonly Color AmberBg   = Color.FromArgb(0xFF, 0xF0, 0xD9);
        public static readonly Color Red       = Color.FromArgb(0xB1, 0x30, 0x42);
        public static readonly Color RedBg     = Color.FromArgb(0xFD, 0xE9, 0xEB);
        public static readonly Color GrayBg    = Color.FromArgb(0xE9, 0xEE, 0xF5);
        public static readonly Color LogBg     = Color.FromArgb(0xF8, 0xFA, 0xFD);
        public static readonly Color LogInk    = Color.FromArgb(0x28, 0x39, 0x50);
        public static readonly Color LogMuted  = Color.FromArgb(0x45, 0x58, 0x71);

        public const string UiFont  = "Microsoft YaHei UI";
        public const string LogFont = "Consolas";
    }

    // 全局 DPI 缩放。进程在 Main 里声明为 DPI aware，字号按点走会自动放大，
    // 像素坐标则要自己乘系数，否则高 DPI 下控件会挤在一起。
    internal static class Dpi
    {
        private static float _scale = 1f;

        public static void Init()
        {
            try
            {
                using (Graphics g = Graphics.FromHwnd(IntPtr.Zero))
                    _scale = g.DpiX / 96f;
            }
            catch { _scale = 1f; }
            if (_scale < 0.5f || _scale > 8f) _scale = 1f;
        }

        public static int S(int px) { return (int)Math.Round(px * _scale); }
        public static int S(float px) { return (int)Math.Round(px * _scale); }
        public static float Scale { get { return _scale; } }
    }

    // 记住窗口位置、大小和最大化状态；首次切到紧凑布局时缩短旧版长窗。
    internal sealed class UiState
    {
        public int X, Y, W, H;
        public bool Maximized;
        public bool Compact;
        public bool HandoffLogOpen;  // 只在已确认升级换管理员窗口时沿用，不影响下次普通开窗

        public static UiState Load()
        {
            UiState s = new UiState();
            try
            {
                if (!File.Exists(Config.StateFile)) return s;
                foreach (string raw in File.ReadAllLines(Config.StateFile))
                {
                    string line = raw.Trim();
                    int i = line.IndexOf('=');
                    if (i <= 0 || line.StartsWith("#")) continue;
                    string key = line.Substring(0, i).Trim();
                    string val = line.Substring(i + 1).Trim();
                    int n;
                    if (!int.TryParse(val, out n)) continue;
                    switch (key)
                    {
                        case "x": s.X = n; break;
                        case "y": s.Y = n; break;
                        case "w": s.W = n; break;
                        case "h": s.H = n; break;
                        case "maximized": s.Maximized = n != 0; break;
                        case "compact": s.Compact = n != 0; break;
                        case "handoffLogOpen": s.HandoffLogOpen = n != 0; break;
                    }
                }
            }
            catch { }
            return s;
        }

        // 布局丢了不值得打断关窗，写失败一律吞掉。
        public void Save()
        {
            try
            {
                string dir = Path.GetDirectoryName(Config.StateFile);
                if (dir != null) Directory.CreateDirectory(dir);
                StringBuilder sb = new StringBuilder();
                sb.AppendLine("# 升级中心窗口布局，删掉即恢复默认");
                sb.AppendLine("x=" + X);
                sb.AppendLine("y=" + Y);
                sb.AppendLine("w=" + W);
                sb.AppendLine("h=" + H);
                sb.AppendLine("maximized=" + (Maximized ? 1 : 0));
                sb.AppendLine("compact=1");
                if (HandoffLogOpen) sb.AppendLine("handoffLogOpen=1");
                File.WriteAllText(Config.StateFile, sb.ToString(), new UTF8Encoding(false));
            }
            catch { }
        }
    }

    // ------------------------------------------------------------------ 小控件

    internal static class Art
    {
        internal const TextFormatFlags Line = TextFormatFlags.SingleLine | TextFormatFlags.NoPadding
            | TextFormatFlags.NoPrefix | TextFormatFlags.VerticalCenter;

        internal static int WidthOf(string text, Font font)
        {
            return TextRenderer.MeasureText(text, font, Size.Empty, Line).Width;
        }

        internal static void Text(Graphics g, string text, Font font, Rectangle area, Color ink)
        {
            TextRenderer.DrawText(g, text, font, area, ink, Line | TextFormatFlags.EndEllipsis);
        }

        internal static void Box(Graphics g, Rectangle area, int radius, Color fill, Color edge, float stroke)
        {
            if (area.Width <= stroke + 1 || area.Height <= stroke + 1) return;
            float inset = stroke > 0 ? stroke / 2f : 0f;
            RectangleF r = new RectangleF(area.X + inset, area.Y + inset,
                area.Width - (stroke > 0 ? stroke : 0f) - 1f,
                area.Height - (stroke > 0 ? stroke : 0f) - 1f);
            if (r.Width <= 0 || r.Height <= 0) return;
            float d = Math.Min(2 * radius, Math.Min(r.Width, r.Height));
            using (GraphicsPath path = new GraphicsPath())
            using (Brush brush = new SolidBrush(fill))
            {
                path.AddArc(r.Left, r.Top, d, d, 180, 90);
                path.AddArc(r.Right - d, r.Top, d, d, 270, 90);
                path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
                path.AddArc(r.Left, r.Bottom - d, d, d, 90, 90);
                path.CloseFigure();
                g.FillPath(brush, path);
                if (stroke > 0)
                    using (Pen pen = new Pen(edge, stroke)) g.DrawPath(pen, path);
            }
        }

        internal static void Focus(Graphics g, Rectangle area, Color ink, Color fill)
        {
            area.Inflate(-Dpi.S(4), -Dpi.S(4));
            ControlPaint.DrawFocusRectangle(g, area, ink, fill);
        }
    }

    internal enum ButtonTone { Normal, Primary, Check, Danger, Quiet }
    internal enum Symbol { None, Refresh, Upgrade, Stop, Folder, Expand, Collapse }

    // 只接管绘制。焦点、Space / Enter、鼠标捕获、禁用与 Click 都由原生按钮负责。
    internal sealed class ActionButton : Button
    {
        private readonly ButtonTone _tone;
        private bool _hot;
        internal Symbol Mark;

        internal ActionButton(string text, ButtonTone tone = ButtonTone.Normal, Symbol mark = Symbol.None)
        {
            Text = text;
            _tone = tone;
            Mark = mark;
            Font = new Font(Skin.UiFont, 9.25f, tone == ButtonTone.Primary ? FontStyle.Bold : FontStyle.Regular);
            FlatStyle = FlatStyle.Flat;
            FlatAppearance.BorderSize = 0;
            UseVisualStyleBackColor = false;
            Cursor = Cursors.Hand;
            SetStyle(ControlStyles.ResizeRedraw | ControlStyles.AllPaintingInWmPaint
                   | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint, true);
        }

        protected override void OnPaintBackground(PaintEventArgs pevent) { }
        protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); _hot = true; Invalidate(); }
        protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); _hot = false; Invalidate(); }
        protected override void OnMouseDown(MouseEventArgs e) { base.OnMouseDown(e); Invalidate(); }
        protected override void OnMouseUp(MouseEventArgs e) { base.OnMouseUp(e); Invalidate(); }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            Color backdrop = Parent != null ? Parent.BackColor : BackColor;
            g.Clear(backdrop);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            bool hot = Enabled && _hot, down = hot && Capture;
            bool quiet = _tone == ButtonTone.Quiet, primary = _tone == ButtonTone.Primary;
            Color fill = quiet ? backdrop : Skin.Card;
            Color ink = Skin.Ink, edge = Skin.Border;
            if (!Enabled)
            {
                ink = Skin.InkSoft;
                if (!quiet) fill = Skin.GrayBg;
            }
            else if (primary)
            {
                ink = Color.White;
                fill = down ? Skin.Ink : hot ? Skin.AccentHover : Skin.Accent;
            }
            else if (_tone == ButtonTone.Danger)
            {
                ink = edge = Skin.Red;
                if (hot) fill = Skin.RedBg;
            }
            else
            {
                if (_tone == ButtonTone.Check || hot) ink = edge = Skin.Accent;
                if (_tone == ButtonTone.Check) fill = Skin.Selected;
                if (hot) fill = down ? Skin.Border : Skin.AccentBg;
            }
            Art.Box(g, ClientRectangle, Dpi.S(7), fill, edge, primary || quiet ? 0 : Dpi.Scale);
            int icon = Mark == Symbol.None ? 0 : Dpi.S(16);
            int lead = icon == 0 ? 0 : icon + Dpi.S(7);
            int left = TextAlign == ContentAlignment.MiddleLeft ? Dpi.S(12)
                : Math.Max(Dpi.S(4), (Width - lead - Art.WidthOf(Text, Font)) / 2);
            if (icon > 0) DrawSymbol(g, left, (Height - icon) / 2, icon, ink);
            Art.Text(g, Text, Font, new Rectangle(left + lead, 0, Width - left - lead, Height), ink);
            if (Focused && ShowFocusCues) Art.Focus(g, ClientRectangle, ink, fill);
        }

        private void DrawSymbol(Graphics g, int x, int y, int size, Color ink)
        {
            GraphicsState state = g.Save();
            g.TranslateTransform(x, y);
            g.ScaleTransform(size / 16f, size / 16f);
            using (Pen p = new Pen(ink, 1.6f))
            {
                p.LineJoin = LineJoin.Round;
                p.StartCap = p.EndCap = LineCap.Round;
                switch (Mark)
                {
                    case Symbol.Refresh:
                        g.DrawArc(p, 2, 2, 12, 12, 18, 300);
                        g.DrawLines(p, new Point[] { new Point(9, 5), new Point(13, 5), new Point(13, 1) });
                        break;
                    case Symbol.Upgrade:
                        g.DrawLine(p, 8, 2, 8, 11);
                        g.DrawLines(p, new Point[] { new Point(3, 7), new Point(8, 2), new Point(13, 7) });
                        g.DrawLine(p, 3, 14, 13, 14);
                        break;
                    case Symbol.Stop:
                        g.DrawRectangle(p, 3, 3, 10, 10);
                        break;
                    case Symbol.Folder:
                        g.DrawPolygon(p, new Point[] { new Point(1, 3), new Point(6, 3), new Point(8, 5),
                            new Point(15, 5), new Point(15, 13), new Point(1, 13) });
                        break;
                    case Symbol.Expand:
                    case Symbol.Collapse:
                        int v = Mark == Symbol.Expand ? 2 : -2;
                        g.DrawLines(p, new Point[] { new Point(3, 8 - v), new Point(8, 8 + v), new Point(13, 8 - v) });
                        break;
                }
            }
            g.Restore(state);
        }
    }

    // 整张卡是一个真正的 CheckBox。图标、版本和空白区共用一次点击与一个 Tab 焦点。
    internal sealed class TargetIconCheck : CheckBox
    {
        private readonly TargetRow _row;
        private readonly Bitmap _logo;
        private bool _hot;
        private int _zoom;
        private CardFonts _fonts;

        // 文字按点缩放，几何按逻辑像素缩放。所有行共用有限的字号档位。
        private sealed class CardFonts
        {
            internal readonly Font Name, State, Note, Current, Latest, Compact;
            internal CardFonts(float z)
            {
                Name = new Font(Skin.UiFont, 10.75f * z, FontStyle.Bold);
                State = new Font(Skin.UiFont, 8.5f * z);
                Note = new Font(Skin.UiFont, 9f * z);
                Current = new Font(Skin.LogFont, 11.25f * z);
                Latest = new Font(Skin.LogFont, 11.25f * z, FontStyle.Bold);
                Compact = new Font(Skin.LogFont, 9.5f * z);
            }
        }
        private static readonly Dictionary<int, CardFonts> FontsByZoom = new Dictionary<int, CardFonts>();

        internal TargetIconCheck(TargetRow row)
        {
            _row = row;
            _logo = new Bitmap(typeof(TargetIconCheck), "Icons." + row.Target.Id + ".png");
            AccessibleName = "选择 " + row.Target.Label;
            AccessibleRole = AccessibleRole.CheckButton;
            AutoSize = false;
            TabStop = true;
            Margin = Padding.Empty;
            Cursor = Cursors.Hand;
            BackColor = Skin.Bg;
            Appearance = Appearance.Button;
            FlatStyle = FlatStyle.Flat;
            FlatAppearance.BorderSize = 0;
            SetStyle(ControlStyles.ResizeRedraw | ControlStyles.AllPaintingInWmPaint
                   | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint, true);
        }

        protected override void OnPaintBackground(PaintEventArgs pevent) { }

        internal void Place(Rectangle bounds, int zoom)
        {
            if (_zoom != zoom)
            {
                _zoom = zoom;
                if (!FontsByZoom.TryGetValue(zoom, out _fonts))
                    FontsByZoom[zoom] = _fonts = new CardFonts(zoom / 10f);
                Invalidate();
            }
            Bounds = bounds;
        }

        protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); _hot = true; Invalidate(); }
        protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); _hot = false; Invalidate(); }
        protected override void OnMouseDown(MouseEventArgs e) { base.OnMouseDown(e); Invalidate(); }
        protected override void OnMouseUp(MouseEventArgs e) { base.OnMouseUp(e); Invalidate(); }
        protected override void OnCheckedChanged(EventArgs e) { base.OnCheckedChanged(e); Invalidate(); }

        protected override void Dispose(bool disposing)
        {
            if (disposing) _logo.Dispose();
            base.Dispose(disposing);
        }

        private int Px(int dip) { return Dpi.S(dip * _zoom / 10f); }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.Clear(Parent != null ? Parent.BackColor : Skin.Bg);
            if (_fonts == null || Width < Px(100) || Height < Px(60)) return;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            bool hot = Enabled && _hot;
            Color fill = hot && (Checked || Capture) ? Skin.AccentBg : Checked ? Skin.Selected : hot ? Skin.Hover : Skin.Card;
            Color edge = Checked || hot ? Skin.Accent : Skin.Border;
            Art.Box(g, ClientRectangle, Px(10), fill, edge, (Checked ? 1.65f : 1f) * Dpi.Scale);

            int pad = Math.Min(Px(19), Px(12) + Math.Max(0, Width - Px(250)) / 14);
            int room = Width - 2 * pad, gap = Px(7);
            int nameH = Math.Max(Px(21), _fonts.Name.Height);
            int stateH = Math.Max(Px(19), _fonts.State.Height + Px(2));
            int headH = nameH + Px(2) + stateH;
            int valueH = Math.Max(Px(21), _fonts.Latest.Height + Px(2));
            bool hasVersion = _row.Local.Length > 0 && _row.Local != "not installed";
            bool pair = _row.ShowUpgrade || _row.LocalAhead;
            Font current = _fonts.Current, latest = _fonts.Latest;
            int between = Px(34);
            // 先让出「当前」前缀，再缩小等宽数字。超长版本宁可分两行也不挤掉新版。
            int pairWidth = pair ? PairWidth(current, latest, between) : 0;
            if (pairWidth > room)
            {
                current = latest = _fonts.Compact;
                pairWidth = PairWidth(current, latest, between);
            }
            bool split = pairWidth > room;
            if (split) valueH = 2 * Math.Max(current.Height, _fonts.State.Height);

            int block = headH + (hasVersion ? gap + valueH : 0);
            int noteRoom = Height - block - gap - Px(18);
            string note = null;
            int noteH = 0;
            const TextFormatFlags wrap = TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding;
            if (!hasVersion || noteRoom >= _fonts.Note.Height)
            {
                Size full = TextRenderer.MeasureText(g, _row.Target.Note, _fonts.Note, new Size(room, int.MaxValue), wrap);
                bool fits = full.Width <= room && full.Height <= noteRoom;
                note = fits ? _row.Target.Note : _row.Target.Caption;
                noteH = fits ? full.Height : _fonts.Note.Height;
                block += gap + noteH;
            }
            int y = (Height - block) / 2;
            int logo = Px(38), labelX = pad + logo + Px(11), tick = Px(18);
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.DrawImage(_logo, new Rectangle(pad, y + (headH - logo) / 2, logo, logo));
            int tickX = Width - pad - tick;
            Art.Text(g, _row.Target.Label, _fonts.Name, new Rectangle(labelX, y, tickX - Px(7) - labelX, nameH), Skin.Ink);
            DrawState(g, labelX, y + headH - stateH, stateH);
            DrawTick(g, new Rectangle(tickX, y + (headH - tick) / 2, tick, tick), hot);
            y += headH + gap;
            if (hasVersion)
            {
                DrawVersions(g, new Rectangle(pad, y, room, valueH), current, latest, between, pairWidth);
                y += valueH + gap;
            }
            if (note != null)
                TextRenderer.DrawText(g, note, _fonts.Note, new Rectangle(pad, y, room, noteH), Skin.InkSoft, wrap);
            if (Focused && ShowFocusCues) Art.Focus(g, ClientRectangle, Skin.Accent, fill);
        }

        private void DrawState(Graphics g, int x, int y, int height)
        {
            bool active = _row.Activity.Length > 0;
            string text = active ? _row.Activity : _row.StatusText;
            Color ink = active ? Skin.Accent : _row.StatusInk;
            Color bg = active ? Skin.AccentBg : _row.StatusFill;
            Rectangle tag = new Rectangle(x, y, Art.WidthOf(text, _fonts.State) + Px(14), height);
            Art.Box(g, tag, Px(5), bg, Color.Empty, 0);
            TextRenderer.DrawText(g, text, _fonts.State, tag, ink, Art.Line | TextFormatFlags.HorizontalCenter);
        }

        private void DrawTick(Graphics g, Rectangle r, bool hot)
        {
            Color fill = Checked ? (Enabled ? Skin.Accent : Skin.Outline) : (Enabled ? Skin.Card : Skin.GrayBg);
            Color edge = Enabled && (Checked || hot) ? Skin.Accent : Skin.Outline;
            Art.Box(g, r, Px(5), fill, edge, Dpi.Scale * 1.25f);
            if (!Checked) return;
            using (Pen p = new Pen(Color.White, Math.Max(1.5f, Px(2))))
            {
                p.StartCap = p.EndCap = LineCap.Round;
                p.LineJoin = LineJoin.Round;
                g.DrawLines(p, new Point[] { new Point(r.X + Px(4), r.Y + Px(9)),
                    new Point(r.X + Px(8), r.Y + Px(13)), new Point(r.X + Px(14), r.Y + Px(6)) });
            }
        }

        private int PairWidth(Font current, Font latest, int gap)
        {
            return Art.WidthOf(_row.Local, current) + gap + Art.WidthOf(_row.Latest, latest) + Px(2);
        }

        private void DrawVersions(Graphics g, Rectangle area, Font current, Font latest, int between, int pairWidth)
        {
            int label = Art.WidthOf("当前", _fonts.State) + Px(8);
            bool split = pairWidth > area.Width;
            bool prefix = split || pairWidth + label <= area.Width;
            if (split) area.Height /= 2;
            if (prefix)
            {
                Art.Text(g, "当前", _fonts.State, area, Skin.InkSoft);
                area.X += label;
                area.Width -= label;
            }
            Art.Text(g, _row.Local, current, area, _row.ShowUpgrade ? Skin.InkSoft : Skin.Ink);
            if (pairWidth == 0) return;
            if (split)
            {
                area.Y += area.Height;
                Art.Text(g, _row.ShowUpgrade ? "新版" : "来源", _fonts.State,
                    new Rectangle(area.Left - label, area.Y, label, area.Height), Skin.InkSoft);
            }
            else
            {
                int x = area.X + Art.WidthOf(_row.Local, current);
                if (_row.ShowUpgrade)
                {
                    int mid = area.Y + area.Height / 2, end = x + between - Px(9);
                    using (Pen p = new Pen(Skin.Accent, 1.5f * Dpi.Scale))
                    {
                        p.StartCap = p.EndCap = LineCap.Round;
                        g.DrawLine(p, x + Px(9), mid, end, mid);
                        g.DrawLine(p, end - Px(4), mid - Px(4), end, mid);
                        g.DrawLine(p, end - Px(4), mid + Px(4), end, mid);
                    }
                }
                else TextRenderer.DrawText(g, "源", _fonts.State, new Rectangle(x, area.Top, between, area.Height),
                    Skin.InkSoft, Art.Line | TextFormatFlags.HorizontalCenter);
                area.Width = area.Right - x - between;
                area.X = x + between;
            }
            Art.Text(g, _row.Latest, latest, area, _row.ShowUpgrade ? Skin.Accent : Skin.InkSoft);
        }
    }

    internal sealed class TargetRow
    {
        public readonly Target Target;
        public readonly TargetIconCheck Check;
        private readonly ToolTip _tips;
        public string Local = "";
        public string Latest = "";
        public string Run = "";
        public string Detail = "";
        public bool CanUpgrade;
        public bool Unknown = true;
        internal bool ShowUpgrade, LocalAhead;
        internal string StatusText, Activity = "";
        internal Color StatusFill, StatusInk;

        internal const int MinHeightDip = 94;
        internal const int MinWidthDip = 242;

        internal TargetRow(Target t, ToolTip tips)
        {
            Target = t;
            _tips = tips;
            Check = new TargetIconCheck(this);
            SetPill("未检查", Skin.GrayBg, Skin.InkSoft);
            Describe();
        }

        private void SetPill(string text, Color fill, Color ink)
        {
            StatusText = text;
            StatusFill = fill;
            StatusInk = ink;
        }

        private void Describe()
        {
            string text = Activity.Length > 0 ? Activity : StatusText;
            if (Local.Length > 0 && Local != "not installed") text += "  ·  当前 " + Local;
            if (Latest.Length > 0 && Latest != Local) text += "  ·  来源 " + Latest;
            Check.AccessibleDescription = text + "。" + Target.Note;
            if (Activity.Length == 0) _tips.SetToolTip(Check, text + Environment.NewLine + Target.Note);
            Check.Invalidate();
        }

        // 把一行状态数据画到界面上。CanUpgrade 决定"全选可升级"是否勾它。
        public void Apply(Dictionary<string, string> f)
        {
            Local = Get(f, "local");
            Latest = Get(f, "latest");
            Run = Get(f, "run");
            Detail = Get(f, "detail");

            string checkState = Get(f, "check");
            Activity = "";
            LocalAhead = false;
            ShowUpgrade = false;

            bool outOfSync = Detail.IndexOf("OUT OF SYNC", StringComparison.OrdinalIgnoreCase) >= 0;
            bool bloated = Detail.IndexOf("BLOATED", StringComparison.OrdinalIgnoreCase) >= 0;

            if (outOfSync)
            {
                // 两处安装都能比较且至少一处落后，才允许「全选可升级」选中。
                int cmp = CompareTrees(Latest, Local);
                Unknown = cmp == Incomparable;
                CanUpgrade = cmp > 0;
                LocalAhead = !Unknown && cmp < 0;
                SetPill("版本不一致", Skin.RedBg, Skin.Red);
            }
            else if (Local == "not installed")
            {
                Unknown = true; CanUpgrade = false;
                SetPill("未安装", Skin.GrayBg, Skin.InkSoft);
            }
            else if (Latest.Length == 0)
            {
                Unknown = true; CanUpgrade = false;
                if (checkState == "failed") SetPill("未查到", Skin.AmberBg, Skin.Amber);
                else SetPill("未检查", Skin.GrayBg, Skin.InkSoft);
            }
            else
            {
                Unknown = false;
                int cmp = CompareVersion(Latest, Local);
                if (cmp == Incomparable)
                {
                    // 无法按版本号比较的远程状态不自动勾选。
                    CanUpgrade = false;
                    Unknown = true;
                    SetPill("版本不明", Skin.GrayBg, Skin.InkSoft);
                }
                else if (cmp > 0)
                {
                    CanUpgrade = true;
                    SetPill("可升级", Skin.AmberBg, Skin.Amber);
                }
                else if (cmp < 0)
                {
                    // 本地反而比源新。以前这里只判"字符串不相等就算可升级"，于是会把
                    // 降级画成升级，"全选可升级"还会勾上它，一按就把新版换成旧版。
                    CanUpgrade = false;
                    LocalAhead = true;
                    SetPill("本地领先", Skin.GrayBg, Skin.InkSoft);
                }
                else
                {
                    CanUpgrade = false;
                    SetPill("已是最新", Skin.GreenBg, Skin.Green);
                }
            }

            ShowUpgrade = CanUpgrade;
            if (bloated && !outOfSync && !CanUpgrade)
                SetPill("占用异常", Skin.AmberBg, Skin.Amber);
            Describe();
        }

        // 读取、排队、执行都是临时显示，不覆盖检查结论；中断后也不会残留「升级中」。
        public void MarkBusy(string text)
        {
            if (Activity == text) return;
            Activity = text;
            Describe();
        }

        private static string Get(Dictionary<string, string> f, string k)
        {
            string v;
            return f.TryGetValue(k, out v) ? v : "";
        }

        // get-status.ps1 用「本地版本 / 全局版本」表示两处不同的安装。
        private static int CompareTrees(string latest, string local)
        {
            int split = local.IndexOf('/');
            if (split < 0) return Incomparable;
            int first = CompareVersion(latest, local.Substring(0, split));
            int second = CompareVersion(latest, local.Substring(split + 1));
            if (first == Incomparable || second == Incomparable) return Incomparable;
            if (first > 0 || second > 0) return 1;
            return Math.Min(first, second);
        }

        // CompareVersion 比不出来时的返回值。
        private const int Incomparable = int.MinValue;

        // 把 "7.2.140" 这类点分数字版本号拆成整数数组，带 -beta / +build 后缀的先截断。
        // 任何一段不是纯数字就返回 null，让调用方退回字符串比较。
        private static int[] ParseVersion(string s)
        {
            if (string.IsNullOrEmpty(s)) return null;
            string t = s.Trim();
            int cut = t.IndexOfAny(new char[] { '-', '+' });
            if (cut > 0) t = t.Substring(0, cut);
            if (t.Length == 0) return null;
            string[] parts = t.Split('.');
            int[] nums = new int[parts.Length];
            for (int i = 0; i < parts.Length; i++)
            {
                int v;
                if (!int.TryParse(parts[i], out v) || v < 0) return null;
                nums[i] = v;
            }
            return nums;
        }

        // a > b -> 1，a < b -> -1，相等 -> 0，任一边解析不了 -> Incomparable。
        // 位数不同的按缺位补 0 比，所以 "7.2" 和 "7.2.0" 相等。
        private static int CompareVersion(string a, string b)
        {
            int[] pa = ParseVersion(a);
            int[] pb = ParseVersion(b);
            if (pa == null || pb == null) return Incomparable;
            int n = Math.Max(pa.Length, pb.Length);
            for (int i = 0; i < n; i++)
            {
                int x = i < pa.Length ? pa[i] : 0;
                int y = i < pb.Length ? pb[i] : 0;
                if (x > y) return 1;
                if (x < y) return -1;
            }
            return 0;
        }
    }

    // 外层只负责纵向滚动；画布使用真实可视宽度，按行列分摊所有像素。
    internal sealed class CardGrid : Panel
    {
        private const int Inset = 4;
        private const double PreferredAspect = 2.55; // 名称、版本、状态与说明适合的卡片宽高比
        private readonly Panel _canvas = new Panel();
        private readonly List<TargetRow> _cards;
        private int _lines;

        internal static int MinSlotHeight { get { return Dpi.S(TargetRow.MinHeightDip) + 2 * Dpi.S(Inset); } }

        internal CardGrid(List<TargetRow> cards)
        {
            _cards = cards;
            Dock = DockStyle.Fill;
            Margin = Padding.Empty;
            DoubleBuffered = true;
            _canvas.Dock = DockStyle.Top;
            for (int i = 0; i < cards.Count; i++)
            {
                TargetIconCheck check = cards[i].Check;
                check.TabIndex = i;
                check.Enter += delegate { ScrollControlIntoView(check); };
                _canvas.Controls.Add(check);
            }
            Controls.Add(_canvas);
            _canvas.SizeChanged += delegate { ArrangeCards(); };
            SizeChanged += delegate { FitCanvas(); };
            FitCanvas();
        }

        private int ChooseLines(int width, int height)
        {
            int n = _cards.Count;
            int slotWidth = Dpi.S(TargetRow.MinWidthDip) + 2 * Dpi.S(Inset);
            int maxColumns = Math.Max(1, width / slotWidth);
            int minLines = Math.Max(1, (n + maxColumns - 1) / maxColumns);
            int maxLines = Math.Min(n, height / MinSlotHeight);
            // 在卡片可读、不必滚动的范围内选最接近期望宽高比的行数。
            int ideal = (int)Math.Round(Math.Sqrt(PreferredAspect * n * height / Math.Max(1, width)));
            return Math.Max(minLines, Math.Min(maxLines, ideal));
        }

        private void FitCanvas()
        {
            int height = ClientSize.Height;
            _lines = ChooseLines(Width, height);
            bool needsScroll = _lines * MinSlotHeight > height;
            if (needsScroll) _lines = ChooseLines(Width - SystemInformation.VerticalScrollBarWidth, height);
            int target = Math.Max(height, _lines * MinSlotHeight);
            SuspendLayout();
            if (_canvas.Height != target) _canvas.Height = target;
            AutoScroll = needsScroll;
            ResumeLayout(true);
            ArrangeCards();
        }

        private void ArrangeCards()
        {
            if (_lines == 0) return;
            int w = _canvas.ClientSize.Width, h = _canvas.ClientSize.Height, inset = Dpi.S(Inset);
            int n = _cards.Count, index = 0;
            // 同一个窗口内统一字号；不因某排少一项就单独放大这一排。
            int columns = (n + _lines - 1) / _lines;
            float rowScale = (h / _lines - 2 * inset) / (float)Dpi.S(TargetRow.MinHeightDip);
            float colScale = (w / columns - 2 * inset) / (float)Dpi.S(280);
            int zoom = Math.Max(10, Math.Min(13, 5 + (int)Math.Floor(Math.Min(rowScale, colScale) * 5)));
            for (int line = 0; line < _lines; line++)
            {
                // 每一排都用满宽度，余数依次分到前面几排。
                int count = n / _lines + (line < n % _lines ? 1 : 0);
                int top = h * line / _lines, bottom = h * (line + 1) / _lines;
                for (int col = 0; col < count; col++)
                {
                    int left = w * col / count, right = w * (col + 1) / count;
                    _cards[index++].Check.Place(new Rectangle(left + inset, top + inset,
                        Math.Max(0, right - left - 2 * inset), Math.Max(0, bottom - top - 2 * inset)), zoom);
                }
            }
        }
    }

    // 频率选好即保存；滚动页面时不应顺手改变计划。
    internal sealed class FrequencyBox : ComboBox
    {
        internal FrequencyBox()
        {
            Name = "updateFrequency";
            AccessibleName = "自动检查并更新的频率";
            AccessibleDescription = "自动检查并更新 Claude Code、Codex CLI 和 omp，不含桌面客户端。\r\n"
                + "选好即保存，按小时间隔时从现在开始计时。关闭窗口后仍按计划运行。";
            DropDownStyle = ComboBoxStyle.DropDownList;
            Font = new Font(Skin.UiFont, 10f);
            ForeColor = Skin.Ink;
            Width = Dpi.S(122);
            Items.Add("每天 08:00");
            Items.Add("每小时");
            for (int i = 2; i <= UpdateSchedule.MaxHours; i++) Items.Add("每 " + i + " 小时");
            MaxDropDownItems = Items.Count;
            Enabled = false;
        }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            if (DroppedDown) base.OnMouseWheel(e);
            else if (e is HandledMouseEventArgs) ((HandledMouseEventArgs)e).Handled = true;
        }
    }

    // ------------------------------------------------------------------ 主窗口

    internal sealed class MainForm : Form
    {
        private readonly List<TargetRow> _rows = new List<TargetRow>();
        private readonly RichTextBox _log = new RichTextBox();
        private readonly Label _status = new Label();
        private readonly ToolTip _tips = new ToolTip { InitialDelay = 600, ReshowDelay = 150, AutoPopDelay = 12000 };
        private readonly ActionButton _btnUpgrade = new ActionButton("升级选中项", ButtonTone.Primary, Symbol.Upgrade);
        private readonly ActionButton _btnCheck = new ActionButton("检查更新", ButtonTone.Check, Symbol.Refresh);
        private readonly ActionButton _btnSelect = new ActionButton("全选可升级");
        private readonly ActionButton _btnClear = new ActionButton("清空选择", ButtonTone.Quiet);
        private readonly ActionButton _btnCancel = new ActionButton("中断升级", ButtonTone.Danger, Symbol.Stop);
        private readonly ActionButton _btnLog = new ActionButton("打开日志目录", ButtonTone.Quiet, Symbol.Folder);
        private readonly CheckBox _force = new CheckBox();
        private readonly Label _overview = new Label();
        private readonly TableLayoutPanel _workspace = new TableLayoutPanel();
        private readonly ActionButton _toggleLog = new ActionButton("展开运行日志", ButtonTone.Quiet, Symbol.Expand);
        private bool _logExpanded;
        private readonly FrequencyBox _frequency = new FrequencyBox();
        private readonly Label _scheduleInfo = new Label();
        private readonly Label _startupStatus = new Label();
        private readonly ActionButton _btnStartup = new ActionButton("开启自启");
        private readonly bool _isAdministrator = Program.IsAdministrator();
        private const int HeaderHeight = 72;
        private const int OverviewHeight = 46;
        private const int DefaultColumns = 3;
        private const int LogHeaderHeight = 42;
        private const int FooterHeight = 62;
        private const int BodyInset = 12;

        [DllImport("user32.dll")]
        private static extern IntPtr SendMessage(IntPtr handle, uint message, IntPtr wParam, IntPtr lParam);

        // 上次关窗时的布局。窗口几何在构造函数里就要用，所以随字段一起读盘。
        private readonly UiState _ui = UiState.Load();

        private Thread _worker;
        private volatile Process _current;
        private volatile bool _busy;
        private volatile bool _refreshing;
        private volatile bool _cancelling;
        private bool _forceInstall;
        private string _logFile;
        private Mutex _updateMutex;
        // 交给管理员窗口前布局已写盘；关窗不再重写，免得它读到写了一半的文件。
        private bool _layoutSaved;
        // 子进程最后一次吐字的时刻，供 WaitForWorker 判断静默时长。
        // 由 stdout/stderr 的读取线程写、worker 线程读，所以要 volatile。
        private volatile int _lastOutputTick;

        // worker 的两道时限，理由见 WaitForWorker。以前这里是无参 WaitForExit()：
        // 2026-08-25 npm 装 Claude Code 卡了 43 分钟，界面那一行就一直停在"升级中"，
        // 除了手动点中断没有别的出路。
        private const int WorkerStallMs = 15 * 60 * 1000;
        private const int WorkerTotalMs = 120 * 60 * 1000;

        // 联网探测多个更新源，超时后保留已返回的结果，避免按钮一直锁住。
        private const int StatusTimeoutMs = 4 * 60 * 1000;

        public MainForm(bool startup, HashSet<string> handoff, bool force)
        {
            Text = _isAdministrator ? "升级中心（管理员）" : "升级中心";
            BackColor = Skin.Bg;
            Font = new Font(Skin.UiFont, 9f);
            AutoScaleMode = AutoScaleMode.None;   // 缩放自己算，见 Dpi.S
            MinimumSize = new Size(Dpi.S(580), Dpi.S(480));
            Disposed += delegate { _tips.Dispose(); };
            ApplyStoredGeometry();
            // 优先读 .ico 文件：它带 16 到 256 全套尺寸，标题栏和 Alt+Tab 各取所需。
            // ExtractAssociatedIcon 只能拿到 32x32，缩到 16 会糊。
            try
            {
                string iconPath = Path.Combine(Config.Root, @"assets\upgrade-center.ico");
                if (File.Exists(iconPath)) Icon = new Icon(iconPath);
                else Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
            }
            catch { }

            BuildHeader();
            Panel body = new Panel();
            body.Dock = DockStyle.Fill;
            body.TabIndex = 1;
            body.Padding = new Padding(Dpi.S(BodyInset));
            body.BackColor = Skin.Bg;
            Controls.Add(body);
            Controls.SetChildIndex(body, 0);

            _workspace.Dock = DockStyle.Fill;
            _workspace.ColumnCount = 1;
            _workspace.RowCount = 3;
            _workspace.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
            _workspace.RowStyles.Add(new RowStyle(SizeType.Absolute, Dpi.S(OverviewHeight)));
            _workspace.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
            _workspace.RowStyles.Add(new RowStyle(SizeType.Absolute, Dpi.S(LogHeaderHeight)));
            _workspace.Controls.Add(BuildOverview(), 0, 0);
            _workspace.Controls.Add(BuildRows(), 0, 1);
            _workspace.Controls.Add(BuildLog(), 0, 2);
            _workspace.SizeChanged += delegate { ResizeLogDrawer(); };
            body.Controls.Add(_workspace);
            SetLogExpanded(handoff != null && _ui.HandoffLogOpen);

            BuildToolbar();
            UpdateSelectionButton();

            Shown += delegate
            {
                LogBanner();
                if (_frequency.SelectedIndex < 0) RefreshSchedule();
                if (handoff != null) ContinueHandoff(handoff, force);
                else if (startup) SetStatus("未检查更新 · 登录打开不自动升级");
                else StartLocalRefresh(true);
            };
            FormClosing += OnClosing;
            FormClosed += delegate { if (!_layoutSaved) SaveLayout(); };
        }

        // 窗口几何：旧版的长窗口只在迁移时缩短，后续尊重手动调整。
        // 存的是外框 Bounds 而不是 ClientSize，因为要连位置一起还原。
        private void ApplyStoredGeometry()
        {
            int cardRows = (Config.Targets.Length + DefaultColumns - 1) / DefaultColumns;
            int wantH = Dpi.S(HeaderHeight + 2 * BodyInset + OverviewHeight + LogHeaderHeight + FooterHeight)
                + cardRows * CardGrid.MinSlotHeight;
            Rectangle wa;
            if (_ui.W >= MinimumSize.Width && _ui.H >= MinimumSize.Height)
            {
                Rectangle want = new Rectangle(_ui.X, _ui.Y, _ui.W, _ui.H);
                wa = Screen.FromRectangle(want).WorkingArea;
                // 屏幕比存的时候小了（换显示器、改缩放、拔掉扩展屏）就夹进工作区，
                // 而不是整块丢弃退回默认：用户拖出来的形状还是要尽量保住。
                int height = _ui.Compact ? want.Height : Math.Min(want.Height, wantH + Height - ClientSize.Height);
                Size size = new Size(Math.Min(want.Width, wa.Width), Math.Min(height, wa.Height));
                Point at = new Point(
                    Math.Max(wa.Left, Math.Min(want.X, wa.Right - size.Width)),
                    Math.Max(wa.Top, Math.Min(want.Y, wa.Bottom - size.Height)));
                StartPosition = FormStartPosition.Manual;
                Bounds = new Rectangle(at, size);
                if (_ui.Maximized) WindowState = FormWindowState.Maximized;
                return;
            }

            StartPosition = FormStartPosition.CenterScreen;
            wa = Screen.PrimaryScreen.WorkingArea;
            ClientSize = new Size(
                Math.Min(Dpi.S(940), wa.Width - Dpi.S(40)),
                Math.Min(wantH, wa.Height - Dpi.S(60)));
            if (_ui.Maximized) WindowState = FormWindowState.Maximized;
        }

        private void SaveLayout(bool forHandoff = false)
        {
            Rectangle b = WindowState == FormWindowState.Normal ? Bounds : RestoreBounds;
            if (b.Width > 0 && b.Height > 0)
            {
                _ui.X = b.X; _ui.Y = b.Y; _ui.W = b.Width; _ui.H = b.Height;
            }
            _ui.Maximized = WindowState == FormWindowState.Maximized;
            _ui.HandoffLogOpen = forHandoff && _logExpanded;
            _ui.Save();
        }

        private void BuildHeader()
        {
            Panel head = new Panel { Dock = DockStyle.Top, Height = Dpi.S(HeaderHeight), BackColor = Skin.Card, TabIndex = 0 };
            int edge = Dpi.S(16), side = Dpi.S(40), left = edge + side + Dpi.S(13);
            Icon logo = Icon == null ? null : new Icon(Icon, side, side);
            head.Disposed += delegate { if (logo != null) logo.Dispose(); };
            head.Paint += delegate(object s, PaintEventArgs e)
            {
                if (logo != null) e.Graphics.DrawIcon(logo, new Rectangle(edge, (head.Height - side) / 2, side, side));
                using (Pen pen = new Pen(Skin.Border)) e.Graphics.DrawLine(pen, 0, head.Height - 1, head.Width, head.Height - 1);
            };

            Label title = new Label { Text = "升级中心", Font = new Font(Skin.UiFont, 16f, FontStyle.Bold),
                ForeColor = Skin.Ink, TextAlign = ContentAlignment.MiddleLeft };
            title.SetBounds(left, Dpi.S(9), Dpi.S(150), Dpi.S(31));
            head.Controls.Add(title);
            _scheduleInfo.Name = "scheduleInfo";
            _scheduleInfo.ForeColor = Skin.InkSoft;
            _scheduleInfo.TextAlign = ContentAlignment.MiddleLeft;
            _scheduleInfo.AutoEllipsis = true;
            _scheduleInfo.Text = "正在读取自动更新计划…";
            head.Controls.Add(_scheduleInfo);
            Label frequencyLabel = new Label { Text = "自动更新", ForeColor = Skin.InkSoft,
                TextAlign = ContentAlignment.MiddleRight };
            head.Controls.Add(frequencyLabel);
            _frequency.TabIndex = 0;
            _frequency.SelectionChangeCommitted += delegate { ChangeSchedule(); };
            head.Controls.Add(_frequency);
            _tips.SetToolTip(frequencyLabel, _frequency.AccessibleDescription);
            _tips.SetToolTip(_frequency, _frequency.AccessibleDescription);

            _startupStatus.Name = "startupText";
            _startupStatus.AccessibleName = "Windows 登录自启状态";
            _startupStatus.ForeColor = Skin.InkSoft;
            _startupStatus.TextAlign = ContentAlignment.MiddleRight;
            _startupStatus.UseMnemonic = false;
            _startupStatus.AutoEllipsis = true;
            head.Controls.Add(_startupStatus);
            _btnStartup.Name = "btnStartup";
            _btnStartup.TabIndex = 1;
            _btnStartup.AccessibleName = "开机自启开关";
            _btnStartup.Size = new Size(Dpi.S(88), Dpi.S(34));
            head.Controls.Add(_btnStartup);
            Action place = delegate
            {
                int right = head.ClientSize.Width - edge, middle = head.Height / 2;
                int gap = Dpi.S(10), groupGap = Dpi.S(28), labelWidth = Dpi.S(62);
                int statusWidth = Math.Min(Dpi.S(206), TextRenderer.MeasureText(_startupStatus.Text, _startupStatus.Font).Width + Dpi.S(6));
                int boxLeft = right - _btnStartup.Width - gap - statusWidth - groupGap - _frequency.Width;
                bool compact = boxLeft - gap - labelWidth - edge < left + Dpi.S(172);
                if (compact)
                {
                    // 窄窗把两组标签放在控件上方，保留完整频率和下次检查时间。
                    statusWidth = Math.Max(_btnStartup.Width, Math.Min(statusWidth, Dpi.S(140)));
                    boxLeft = right - statusWidth - Dpi.S(18) - _frequency.Width;
                    _startupStatus.SetBounds(right - statusWidth, Dpi.S(5), statusWidth, Dpi.S(22));
                    _btnStartup.Location = new Point(right - _btnStartup.Width, Dpi.S(29));
                    frequencyLabel.SetBounds(boxLeft, Dpi.S(5), _frequency.Width, Dpi.S(22));
                    _frequency.Location = new Point(boxLeft, _btnStartup.Top + (_btnStartup.Height - _frequency.Height) / 2);
                }
                else
                {
                    _btnStartup.Location = new Point(right - _btnStartup.Width, middle - _btnStartup.Height / 2);
                    _startupStatus.SetBounds(_btnStartup.Left - gap - statusWidth, Dpi.S(24), statusWidth, Dpi.S(24));
                    frequencyLabel.SetBounds(boxLeft - gap - labelWidth, Dpi.S(24), labelWidth, Dpi.S(24));
                    _frequency.Location = new Point(boxLeft, middle - _frequency.Height / 2);
                }
                frequencyLabel.TextAlign = compact ? ContentAlignment.MiddleLeft : ContentAlignment.MiddleRight;
                _scheduleInfo.SetBounds(left, Dpi.S(41), Math.Max(0, frequencyLabel.Left - edge - left), Dpi.S(21));
            };
            head.Resize += delegate { place(); };
            _startupStatus.TextChanged += delegate { _tips.SetToolTip(_startupStatus, _startupStatus.Text); place(); };
            Controls.Add(head);
            new DesktopStartup("升级中心", Path.Combine(Config.Root, @"bin\UpgradeCenter.exe"),
                "--startup", Config.Root).Bind(_startupStatus, _btnStartup);
            place();

            Activated += delegate { RefreshSchedule(); };
            var timer = new System.Windows.Forms.Timer { Interval = 60000 };
            timer.Tick += delegate { if (WindowState != FormWindowState.Minimized) RefreshSchedule(); };
            head.Disposed += delegate { timer.Dispose(); };
            timer.Start();
        }

        private void ShowSchedule(UpdateSchedule schedule)
        {
            _frequency.SelectedIndex = schedule.Hours;
            _frequency.Enabled = schedule.Enabled;
            _scheduleInfo.ForeColor = schedule.Enabled ? Skin.InkSoft : Skin.Amber;
            _scheduleInfo.Text = !schedule.Enabled ? "自动更新已禁用" : schedule.NextRun.Year < 2000
                ? "下次自动检查时间待定" : "下次自动检查：" + schedule.NextRun.ToString("MM/dd HH:mm");
            _tips.SetToolTip(_scheduleInfo, _frequency.AccessibleDescription);
        }

        private void RefreshSchedule()
        {
            if (_frequency.DroppedDown) return;
            try { ShowSchedule(UpdateSchedule.Read()); }
            catch (Exception error)
            {
                _frequency.Enabled = false;
                _frequency.SelectedIndex = -1;
                _scheduleInfo.ForeColor = Skin.Amber;
                _scheduleInfo.Text = "无法读取自动更新计划";
                _tips.SetToolTip(_scheduleInfo, DesktopStartup.ErrorMessage(error));
            }
        }

        private void ChangeSchedule()
        {
            try { ShowSchedule(UpdateSchedule.Change(_frequency.SelectedIndex)); }
            catch (Exception error)
            {
                _frequency.DroppedDown = false;
                RefreshSchedule();
                MessageBox.Show(this, DesktopStartup.ErrorMessage(error) + (_isAdministrator ? "" :
                    "\r\n如权限不足，请从桌面重新打开升级中心并允许管理员授权。"),
                    "无法更改自动更新频率", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        private Control BuildOverview()
        {
            Panel bar = new Panel { Dock = DockStyle.Fill, Margin = Padding.Empty, TabIndex = 0 };
            Label title = new Label { Text = "组件 " + Config.Targets.Length, ForeColor = Skin.Ink,
                TextAlign = ContentAlignment.MiddleLeft, Font = new Font(Skin.UiFont, 12f, FontStyle.Bold) };
            title.SetBounds(Dpi.S(4), 0, Dpi.S(65), Dpi.S(34));
            bar.Controls.Add(title);
            _overview.ForeColor = Skin.InkSoft;
            _overview.TextAlign = ContentAlignment.MiddleLeft;
            _overview.AutoEllipsis = true;
            bar.Controls.Add(_overview);

            _btnClear.TabIndex = 0;
            _btnClear.Size = new Size(Dpi.S(72), Dpi.S(34));
            _btnClear.Click += delegate { foreach (TargetRow row in _rows) row.Check.Checked = false; };
            bar.Controls.Add(_btnClear);
            _btnSelect.TabIndex = 1;
            _btnSelect.Size = new Size(Dpi.S(100), Dpi.S(34));
            _btnSelect.Click += delegate { SelectUpgradable(); };
            _tips.SetToolTip(_btnSelect, "只勾选已确认可升级的组件，取消其余选择。");
            bar.Controls.Add(_btnSelect);
            _btnCheck.TabIndex = 2;
            _btnCheck.Size = new Size(Dpi.S(108), Dpi.S(34));
            _btnCheck.Click += delegate { StartLocalRefresh(true, true, null); };
            _tips.SetToolTip(_btnCheck, "读取本地版本并联网检查，自动勾选可升级项，不会直接安装。");
            bar.Controls.Add(_btnCheck);
            Action place = delegate
            {
                int gap = Dpi.S(8);
                int top = (bar.ClientSize.Height - Dpi.S(34)) / 2;
                title.Top = top;
                _btnCheck.Location = new Point(bar.ClientSize.Width - Dpi.S(4) - _btnCheck.Width, top);
                _btnSelect.Location = new Point(_btnCheck.Left - gap - _btnSelect.Width, top);
                _btnClear.Location = new Point(_btnSelect.Left - gap - _btnClear.Width, top);
                _overview.SetBounds(title.Right, top, Math.Max(0, _btnClear.Left - title.Right - gap), Dpi.S(34));
            };
            bar.Resize += delegate { place(); };
            place();
            return bar;
        }

        private Control BuildRows()
        {
            for (int i = 0; i < Config.Targets.Length; i++)
            {
                TargetRow row = new TargetRow(Config.Targets[i], _tips);
                row.Check.CheckedChanged += delegate { UpdateSelectionButton(); };
                _rows.Add(row);
            }
            return new CardGrid(_rows) { TabIndex = 1 };
        }

        private Control BuildLog()
        {
            _log.Dock = DockStyle.Fill;
            _log.BackColor = Skin.LogBg;
            _log.ForeColor = Skin.LogInk;
            _log.Font = new Font("Cascadia Mono", 10.5f);
            _log.AccessibleName = "运行日志";
            _log.Visible = false;
            _log.ReadOnly = true;
            _log.BorderStyle = BorderStyle.None;
            _log.WordWrap = true;
            _log.ScrollBars = RichTextBoxScrollBars.Vertical;
            _log.DetectUrls = false;
            _log.SizeChanged += delegate { if (_log.Visible) ScrollLogToEnd(); };

            int inset = Dpi.S(4);
            Panel wrap = new Panel { Dock = DockStyle.Fill, TabIndex = 2,
                Margin = new Padding(inset, inset, inset, 0), Padding = new Padding(1), BackColor = Skin.Border };
            Panel console = new Panel { Dock = DockStyle.Fill, TabIndex = 1, BackColor = Skin.LogBg,
                Padding = new Padding(Dpi.S(12), Dpi.S(8), Dpi.S(8), Dpi.S(6)) };
            console.Controls.Add(_log);
            wrap.Controls.Add(console);
            Panel header = new Panel { Dock = DockStyle.Top, TabIndex = 0,
                Height = Dpi.S(LogHeaderHeight) - inset - wrap.Padding.Vertical, BackColor = Skin.Card };
            console.Paint += delegate(object s, PaintEventArgs e)
            {
                using (Pen p = new Pen(Skin.Border)) e.Graphics.DrawLine(p, 0, 0, console.Width, 0);
            };
            // 展开目标覆盖标题和中间留白；目录按钮独立，不触发抽屉切换。
            _toggleLog.Dock = DockStyle.Fill;
            _toggleLog.TabIndex = 0;
            _toggleLog.BackColor = Skin.Card;
            _toggleLog.TextAlign = ContentAlignment.MiddleLeft;
            _toggleLog.Click += delegate { SetLogExpanded(!_logExpanded); };
            header.Controls.Add(_toggleLog);
            _btnLog.Dock = DockStyle.Right;
            _btnLog.TabIndex = 1;
            _btnLog.BackColor = Skin.Card;
            _btnLog.Width = Dpi.S(132);
            _btnLog.Click += delegate { OpenLogDir(); };
            header.Controls.Add(_btnLog);
            wrap.Controls.Add(header);
            wrap.Controls.SetChildIndex(console, 0);
            return wrap;
        }

        private void SetLogExpanded(bool expanded)
        {
            _logExpanded = expanded;
            _toggleLog.Mark = expanded ? Symbol.Collapse : Symbol.Expand;
            _toggleLog.Text = expanded ? "收起运行日志" : "展开运行日志";
            ResizeLogDrawer();
            _log.Visible = expanded;
            if (expanded) ScrollLogToEnd();
        }

        private void ResizeLogDrawer()
        {
            // 展开日志时最多占去约三分之一高度；小窗也给组件区留出至少一排完整的高度。
            int room = _workspace.ClientSize.Height - Dpi.S(OverviewHeight) - Dpi.S(LogHeaderHeight);
            int logHeight = Math.Min(Math.Max(0, room - CardGrid.MinSlotHeight), Math.Max(Dpi.S(96), room / 3));
            _workspace.RowStyles[2].Height = Dpi.S(LogHeaderHeight) + (_logExpanded ? logHeight : 0);
        }

        private void ScrollLogToEnd()
        {
            // RichEdit 可以把最后一行推到视口顶部；按实际可见行数保留前面的输出。
            IntPtr handle = _log.Handle;
            const uint GetLineCount = 0x00BA, GetFirstVisibleLine = 0x00CE, LineScroll = 0x00B6;
            int lines = SendMessage(handle, GetLineCount, IntPtr.Zero, IntPtr.Zero).ToInt32();
            int first = SendMessage(handle, GetFirstVisibleLine, IntPtr.Zero, IntPtr.Zero).ToInt32();
            int page = Math.Max(1, (_log.ClientSize.Height - Dpi.S(4)) / _log.Font.Height);
            int delta = Math.Max(0, lines - page) - first;
            if (delta != 0) SendMessage(handle, LineScroll, IntPtr.Zero, new IntPtr(delta));
        }

        private void BuildToolbar()
        {
            Panel bar = new Panel { Dock = DockStyle.Bottom, Height = Dpi.S(FooterHeight), BackColor = Skin.Card, TabIndex = 2 };
            bar.Paint += delegate(object s, PaintEventArgs e)
            {
                using (Pen p = new Pen(Skin.Border)) e.Graphics.DrawLine(p, 0, 0, bar.Width, 0);
            };
            _btnUpgrade.Enabled = false;
            _btnUpgrade.Size = new Size(Dpi.S(158), Dpi.S(38));
            _btnUpgrade.TabIndex = 2;
            _btnUpgrade.Click += delegate { StartUpgrade(); };
            bar.Controls.Add(_btnUpgrade);
            _btnCancel.Size = new Size(Dpi.S(108), Dpi.S(38));
            _btnCancel.TabIndex = 1;
            _btnCancel.Enabled = false;
            _btnCancel.Click += delegate { CancelUpgrade(); };
            bar.Controls.Add(_btnCancel);

            _force.Text = "强制重装（支持的组件）";
            _force.AccessibleDescription = "版本相同时也重装，仅对支持此选项的组件生效。";
            _force.TabIndex = 0;
            _force.ForeColor = Skin.Ink;
            _force.AutoSize = false;
            _force.Size = new Size(Dpi.S(174), Dpi.S(38));
            _force.Cursor = Cursors.Hand;
            _tips.SetToolTip(_force, _force.AccessibleDescription);
            bar.Controls.Add(_force);
            _status.ForeColor = Skin.InkSoft;
            _status.TextAlign = ContentAlignment.MiddleLeft;
            _status.AutoEllipsis = true;
            _status.UseMnemonic = false;
            _status.Text = "就绪";
            bar.Controls.Add(_status);

            Action place = delegate
            {
                int width = bar.ClientSize.Width, height = bar.ClientSize.Height, pad = Dpi.S(16);
                bool stacked = width < Dpi.S(764);
                int y = stacked ? height - Dpi.S(10) - _btnUpgrade.Height : (height - _btnUpgrade.Height) / 2;
                _btnUpgrade.Location = new Point(width - pad - _btnUpgrade.Width, y);
                _btnCancel.Location = new Point(_btnUpgrade.Left - Dpi.S(8) - _btnCancel.Width, y);
                _force.Location = new Point(stacked ? pad : _btnCancel.Left - pad - _force.Width, y);
                int end = stacked ? width - pad : _force.Left - pad;
                _status.SetBounds(pad, stacked ? Dpi.S(7) : (height - Dpi.S(24)) / 2,
                    Math.Max(0, end - pad), Dpi.S(24));
            };
            Action syncBar = delegate
            {
                int want = ClientSize.Width < Dpi.S(764) ? Dpi.S(84) : Dpi.S(FooterHeight);
                if (bar.Height != want)
                {
                    SuspendLayout();
                    bar.Height = want;
                    ResumeLayout(true);
                }
                place();
            };
            SizeChanged += delegate { syncBar(); };
            bar.Resize += delegate { place(); };
            Controls.Add(bar);
            syncBar();
        }

        // -------------------------------------------------------------- 状态

        // 开窗时先在日志区交代清楚：程序在哪、每个目标由哪个脚本负责、脚本在不在。
        // 缺脚本要在点下升级之前就看见，而不是点了才报错。
        private void LogBanner()
        {
            AppendLine("升级中心    " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"), Skin.Accent);
            AppendLine("程序目录  " + Config.Root, Skin.InkSoft);
            AppendLine("", Skin.InkSoft);
            foreach (Target t in Config.Targets)
            {
                bool exists = File.Exists(t.Worker);
                string mark = exists ? "  ok " : " 缺失";
                AppendLine(string.Format("{0}  {1,-12} {2}", mark, t.Label, t.Worker),
                    exists ? Skin.LogInk : Skin.Red);
            }
            AppendRule();
        }

        // 每次联网检查后把结论写进日志，界面上的状态灯是结论，日志里留的是依据。
        private void LogCheckSummary()
        {
            AppendLine("检查完成    " + DateTime.Now.ToString("HH:mm:ss"), Skin.Accent);
            foreach (TargetRow r in _rows)
            {
                string verdict = r.StatusText + (r.CanUpgrade ? " → " + r.Latest : "");
                AppendLine(string.Format("    {0,-12} {1,-12} {2}", r.Target.Label, r.Local, verdict), r.StatusInk);
            }
            AppendRule();
        }

        private void StartLocalRefresh(bool alsoRemote) { StartLocalRefresh(alsoRemote, false, null); }

        // ownLogFile：单独按"检查更新"时给结论开一个自己的 check-*.log。以前这里不开
        // 日志文件，_logFile 还留着上一次升级的路径，检查结论就被追加进那个
        // upgrade-*.log，文件名会骗人。开窗时的自动检查不写盘。
        // then：刷新结束、按钮解禁后在界面线程上接着做的事（管理员窗口接手升级用）。
        private void StartLocalRefresh(bool alsoRemote, bool ownLogFile, MethodInvoker then)
        {
            if (_busy || _refreshing) return;
            _refreshing = true;
            if (ownLogFile) OpenLogFile("check"); else _logFile = null;
            SetUiEnabled(false);
            SetStatus("正在读取本地版本...");
            Thread t = new Thread(delegate()
            {
                try
                {
                    RunStatus(false, "");
                    if (alsoRemote)
                    {
                        UiInvoke(delegate { SetStatus("正在联网检查更新…"); });
                        UiInvoke(delegate
                        {
                            foreach (TargetRow r in _rows) r.MarkBusy("查询中");
                        });
                        RunStatus(true, "");
                    }
                    UiInvoke(delegate
                    {
                        if (alsoRemote)
                        {
                            SelectUpgradable();
                            LogCheckSummary();
                        }
                        else SetStatus("已读取本地版本");
                    });
                }
                finally
                {
                    _refreshing = false;
                    UiInvoke(delegate
                    {
                        SetUiEnabled(true);
                        if (then != null) then();
                    });
                }
            });
            t.IsBackground = true;
            t.Start();
        }

        // 跑一次 get-status.ps1，把结果贴回界面。only 为空表示全部目标。
        private void RunStatus(bool remote, string only)
        {
            List<string> lines = new List<string>();
            try
            {
                ProcessStartInfo psi = NewPsInfo(Config.StatusScript);
                if (remote) psi.Arguments += " -Remote";
                if (only.Length > 0) psi.Arguments += " -Only " + only;

                using (Process p = new Process())
                {
                    p.StartInfo = psi;
                    // stderr 必须异步收：同步地先 ReadToEnd() 读完 stdout 再读 stderr，
                    // 一旦子进程把 stderr 缓冲区写满就会双方互等，界面整个卡死。
                    StringBuilder err = new StringBuilder();
                    p.ErrorDataReceived += delegate(object s, DataReceivedEventArgs e)
                    {
                        if (e.Data != null) err.AppendLine(e.Data);
                    };
                    p.Start();
                    p.BeginErrorReadLine();

                    // ReadToEnd() 一直读到 stdout 关闭为止，脚本卡在某个 HTTP 上就再
                    // 也不返回。看门狗超时后杀掉进程树，管道随之关闭，ReadToEnd() 自然
                    // 被放出来——这样正常路径上的行为一个字都没变。
                    Process target = p;
                    bool[] killed = new bool[1];
                    Thread watchdog = new Thread(delegate()
                    {
                        if (target.WaitForExit(StatusTimeoutMs)) return;
                        killed[0] = true;
                        KillTree(target);
                    });
                    watchdog.IsBackground = true;
                    watchdog.Start();

                    string all = p.StandardOutput.ReadToEnd();
                    p.WaitForExit(20000);

                    foreach (string ln in all.Split('\n'))
                    {
                        string s = ln.Trim();
                        if (s.StartsWith("id=")) lines.Add(s);
                    }
                    if (killed[0])
                    {
                        UiInvoke(delegate
                        {
                            AppendLine("[!]  状态脚本超过 " + (StatusTimeoutMs / 60000)
                                + " 分钟没有结束，已结束它的进程树", Skin.Amber);
                        });
                    }
                    else if (lines.Count == 0 && err.Length > 0)
                    {
                        string why = err.ToString();
                        UiInvoke(delegate { AppendLine("[!]  状态脚本没有输出: " + why.Trim(), Skin.Amber); });
                    }
                }
            }
            catch (Exception ex)
            {
                UiInvoke(delegate { AppendLine("[!]  读取状态失败: " + ex.Message, Skin.Amber); });
            }

            UiInvoke(delegate
            {
                HashSet<string> seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (string ln in lines)
                {
                    Dictionary<string, string> f = ParseLine(ln);
                    string id;
                    if (!f.TryGetValue("id", out id)) continue;
                    seen.Add(id);
                    foreach (TargetRow r in _rows)
                        if (r.Target.Id == id) r.Apply(f);
                }
                if (remote)
                {
                    foreach (TargetRow r in _rows)
                        if ((only.Length == 0 || only == r.Target.Id) && !seen.Contains(r.Target.Id))
                            r.Apply(new Dictionary<string, string> {
                                { "local", r.Local }, { "run", r.Run }, { "detail", r.Detail }, { "check", "failed" }
                            });
                }
            });
        }

        private static Dictionary<string, string> ParseLine(string line)
        {
            Dictionary<string, string> d = new Dictionary<string, string>();
            foreach (string part in line.Split('|'))
            {
                int i = part.IndexOf('=');
                if (i <= 0) continue;
                d[part.Substring(0, i)] = part.Substring(i + 1).Trim();
            }
            return d;
        }

        private string SummaryText()
        {
            int up = 0, unknown = 0;
            foreach (TargetRow r in _rows)
            {
                if (r.CanUpgrade) up++;
                else if (r.Unknown) unknown++;
            }
            if (up > 0) return "发现 " + up + " 项可升级" + (unknown > 0 ? "；" + unknown + " 项未确认" : "");
            return unknown == 0 ? "没有可升级项" : "没有确认可升级的项目；" + unknown + " 项未确认";
        }

        private void SelectUpgradable()
        {
            foreach (TargetRow r in _rows) r.Check.Checked = r.CanUpgrade;
            SetStatus(SummaryText());
        }

        // -------------------------------------------------------------- 升级

        private void StartUpgrade()
        {
            if (_busy || _refreshing) return;

            List<TargetRow> picked = new List<TargetRow>();
            foreach (TargetRow r in _rows)
                if (r.Check.Checked) picked.Add(r);

            if (picked.Count == 0)
            {
                MessageBox.Show(this, "先勾选要升级的项。", "升级中心",
                    MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            StringBuilder sb = new StringBuilder();
            sb.AppendLine("将依次升级以下 " + picked.Count + " 项：");
            sb.AppendLine();
            List<string> warn = new List<string>();
            List<string> needsClose = new List<string>();
            foreach (TargetRow r in picked)
            {
                string ver = r.Latest.Length > 0 && r.Latest != r.Local
                    ? (r.Local + " -> " + r.Latest) : ("当前 " + r.Local);
                sb.AppendLine("    " + r.Target.Label + "    " + ver);
                if (r.Run == "running" && (r.Target.Id == "claudecode" || r.Target.Id == "omp" || r.Target.Id == "codex"))
                    warn.Add(r.Target.Label);
                if (r.Run == "running" && r.Target.Worker == Config.Root + @"\workers\upgrade-desktop.ps1")
                    needsClose.Add(r.Target.Label);
                if (!File.Exists(r.Target.Worker))
                    warn.Add(r.Target.Label + "（worker 脚本不存在）");
            }
            if (_force.Checked)
            {
                sb.AppendLine();
                // ForceArg 为空的目标（例如桌面客户端）拿不到强制参数，之前对话框照样只说
                // "已勾选强制重装"，看着像会强制，实际不会。
                List<string> noForce = new List<string>();
                foreach (TargetRow r in picked)
                    if (string.IsNullOrEmpty(r.Target.ForceArg)) noForce.Add(r.Target.Label);
                if (noForce.Count == 0)
                    sb.AppendLine("已勾选强制重装。");
                else
                    sb.AppendLine("已勾选强制重装（" + string.Join("、", noForce.ToArray())
                        + " 不支持强制，将按常规升级）。");
            }
            if (warn.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("注意：" + string.Join("、", warn.ToArray()) + " 正在运行。");
                sb.AppendLine("文件照样会被替换，但那些会话要重启才会用上新版本。");
            }
            if (needsClose.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("请先退出 " + string.Join("、", needsClose.ToArray()) + "，升级中心不会强制关闭客户端。");
            }
            if (!_isAdministrator)
            {
                sb.AppendLine();
                sb.AppendLine("确认后经 Windows UAC 换成管理员窗口，直接升级以上项目，不再重新检查和勾选。");
            }
            sb.AppendLine();
            sb.AppendLine("开始吗？");

            if (MessageBox.Show(this, sb.ToString(), "确认升级",
                    MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK)
                return;

            if (_isAdministrator) BeginUpgrade(picked, _force.Checked);
            else OpenAsAdministrator(picked, _force.Checked);
        }

        // 已确认的升级从这里开跑：普通确认框之后，或管理员窗口接到普通窗口的交接之后。
        private void BeginUpgrade(List<TargetRow> picked, bool force)
        {
            if (!TryAcquireUpdateMutex())
            {
                MessageBox.Show(this, "另一个升级任务正在运行，本次手动升级不重复启动。", "升级中心",
                    MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            _cancelling = false;
            _forceInstall = force;
            _busy = true;
            SetUiEnabled(false);
            OpenLogFile("upgrade");

            _worker = new Thread(delegate() { UpgradeLoop(picked); });
            _worker.IsBackground = true;
            _worker.Start();
        }

        // 普通窗口确认后交给管理员窗口：只传 Config.Targets 里的 id 和强制开关，
        // worker 路径与参数由管理员进程按自己编译进去的配置取。以前这里只重开无参数页面，
        // 管理员窗口会再跑一整轮联网检查、要求重新勾选并确认。
        private void OpenAsAdministrator(List<TargetRow> picked, bool force)
        {
            List<string> ids = new List<string>();
            foreach (TargetRow r in picked) ids.Add(r.Target.Id);
            string args = Program.UpgradeArg + " " + string.Join(",", ids.ToArray());
            if (force) args += " " + Program.ForceArg;
            try
            {
                // 管理员窗口在构造时读布局，先写盘它才摆在原处。
                SaveLayout(true);
                _layoutSaved = true;
                Program.StartElevated(args);
                Close();
                return;
            }
            catch (System.ComponentModel.Win32Exception error)
            {
                if (error.NativeErrorCode == 1223) SetStatus("已取消管理员授权，未执行升级。");
                else MessageBox.Show(this, error.Message, "无法打开管理员窗口", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            catch (Exception error)
            {
                MessageBox.Show(this, error.Message, "无法打开管理员窗口", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            _layoutSaved = false;
        }

        // 管理员窗口接手普通窗口已确认的目标：只读一次本地版本，然后直接升级。
        private void ContinueHandoff(HashSet<string> ids, bool force)
        {
            List<TargetRow> picked = new List<TargetRow>();
            List<string> labels = new List<string>();
            foreach (TargetRow r in _rows)
            {
                bool want = ids.Contains(r.Target.Id);
                r.Check.Checked = want;
                if (!want) continue;
                picked.Add(r);
                labels.Add(r.Target.Label);
            }
            _force.Checked = force;
            AppendLine("接续普通窗口已确认的升级：" + string.Join("、", labels.ToArray())
                + (force ? "（强制重装）" : ""), Skin.Accent);
            StartLocalRefresh(false, false, delegate { BeginUpgrade(picked, force); });
        }

        private bool TryAcquireUpdateMutex()
        {
            try
            {
                _updateMutex = new Mutex(false, Config.UpdateMutexName);
                try
                {
                    if (_updateMutex.WaitOne(0)) return true;
                }
                catch (AbandonedMutexException) { return true; }
                _updateMutex.Dispose();
                _updateMutex = null;
            }
            catch { _updateMutex = null; }
            return false;
        }

        private void ReleaseUpdateMutex()
        {
            Mutex m = _updateMutex;
            _updateMutex = null;
            if (m == null) return;
            try { m.ReleaseMutex(); } catch { }
            try { m.Dispose(); } catch { }
        }

        private void UpgradeLoop(List<TargetRow> picked)
        {
            int okCount = 0;
            List<string> failed = new List<string>();

            foreach (TargetRow row in picked)
            {
                if (_cancelling) break;
                TargetRow r = row;
                UiInvoke(delegate
                {
                    r.MarkBusy("升级中");
                    SetStatus("正在升级 " + r.Target.Label + " ...");
                    AppendRule();
                    AppendLine(">>> " + r.Target.Label + "    " + DateTime.Now.ToString("HH:mm:ss"), Skin.Accent);
                });

                int code = RunWorker(r.Target);
                if (_cancelling) break;

                if (code == 0)
                {
                    okCount++;
                    UiInvoke(delegate { AppendLine("<<< " + r.Target.Label + " 完成", Skin.Green); });
                }
                else
                {
                    failed.Add(r.Target.Label);
                    UiInvoke(delegate
                    {
                        AppendLine("<<< " + r.Target.Label + " 失败（退出码 " + code + "），后续项目继续", Skin.Red);
                    });
                }

                // 升完立刻重查这一项，界面上马上能看到新版本号。
                RunStatus(true, r.Target.Id);
            }

            UiInvoke(delegate
            {
                AppendRule();
                string msg;
                if (_cancelling)
                    msg = "已中断，完成 " + okCount + " 项";
                else
                {
                    msg = "完成 " + okCount + " 项";
                    if (failed.Count > 0) msg += "，失败 " + failed.Count + " 项：" + string.Join("、", failed.ToArray());
                }
                AppendLine(msg, (_cancelling || failed.Count > 0) ? Skin.Amber : Skin.Green);
                if (_logFile != null) AppendLine("日志: " + _logFile, Skin.InkSoft);
                SetStatus(msg);
                foreach (TargetRow r in _rows) r.Check.Checked = false;
                _busy = false;
                SetUiEnabled(true);
                ReleaseUpdateMutex();
            });
        }

        // 启一个 powershell 子进程跑 worker，stdout/stderr 实时贴到日志区。
        // 子进程的 stdin 立刻关掉：worker 里万一有 Read-Host，会读到 EOF 直接放弃，
        // 而不是在没有控制台的情况下永远等下去。
        private int RunWorker(Target t)
        {
            if (!File.Exists(t.Worker))
            {
                UiInvoke(delegate { AppendLine("[!]  worker 脚本不存在: " + t.Worker, Skin.Red); });
                return -1;
            }

            try
            {
                ProcessStartInfo psi = NewPsInfo(t.Worker);
                foreach (string a in t.Args) psi.Arguments += " " + a;
                if (_forceInstall && !string.IsNullOrEmpty(t.ForceArg)) psi.Arguments += " " + t.ForceArg;
                psi.RedirectStandardInput = true;

                using (Process p = new Process())
                {
                    p.StartInfo = psi;
                    p.OutputDataReceived += delegate(object s, DataReceivedEventArgs e)
                    {
                        if (e.Data == null) return;
                        _lastOutputTick = Environment.TickCount;
                        UiInvoke(delegate { AppendLine(e.Data, ColorFor(e.Data)); });
                    };
                    p.ErrorDataReceived += delegate(object s, DataReceivedEventArgs e)
                    {
                        if (e.Data == null) return;
                        _lastOutputTick = Environment.TickCount;
                        UiInvoke(delegate { AppendLine(e.Data, Skin.Red); });
                    };
                    p.Start();
                    _current = p;
                    int startTick = Environment.TickCount;
                    _lastOutputTick = startTick;
                    p.BeginOutputReadLine();
                    p.BeginErrorReadLine();
                    try { p.StandardInput.Close(); } catch { }

                    string why = WaitForWorker(p, startTick);
                    if (why != null)
                    {
                        string msg = why;
                        UiInvoke(delegate
                        {
                            AppendLine("[!]  " + msg + "，判定为卡住，正在结束它的进程树", Skin.Red);
                        });
                        KillTree(p);
                        p.WaitForExit(20000);
                    }

                    _current = null;
                    // 进程树杀不掉时读 ExitCode 会抛异常，这里只当失败处理。
                    if (!p.HasExited) return -1;
                    return p.ExitCode;
                }
            }
            catch (Exception ex)
            {
                UiInvoke(delegate { AppendLine("[!]  启动 worker 失败: " + ex.Message, Skin.Red); });
                return -1;
            }
        }

        // 等 worker 结束，同时盯着两个时限。返回 null 表示它自己退出了，
        // 返回一句话表示判定卡住，调用方负责杀树。
        //
        // 为什么不用固定总时限当主判据：npm 装 Claude Code 时会连续几分钟一个字都不
        // 打——2.1.245 起 CLI 是 121 MB 压缩、384 MB 解包的原生二进制，传输和解包
        // 全程静默。所以"多久没有任何输出"才是能用的死活判据。worker 自己每 30 秒
        // 打一条心跳，正常情况下这个计时器根本不会接近上限。
        //
        // 如果进程持续输出进度却一直不结束，静默计时器不生效，仍需总时限。
        private string WaitForWorker(Process p, int startTick)
        {
            while (!p.WaitForExit(1000))
            {
                // 用户按了中断，KillCurrentTree 已经在杀了，这里只等它退出，
                // 不要再报一次"卡住"。
                if (_cancelling) continue;

                // Environment.TickCount 是 int，约 24.9 天回绕成负数。C# 默认不检查
                // 整数溢出，相减得到的差值跨回绕依然正确，直接比大小才会出错。
                int now = Environment.TickCount;
                if (now - _lastOutputTick >= WorkerStallMs)
                {
                    return "worker 连续 " + (WorkerStallMs / 60000) + " 分钟没有任何输出";
                }
                if (now - startTick >= WorkerTotalMs)
                {
                    return "worker 已经跑了 " + (WorkerTotalMs / 60000) + " 分钟还没结束";
                }
            }
            return null;
        }

        private static ProcessStartInfo NewPsInfo(string script)
        {
            ProcessStartInfo psi = new ProcessStartInfo();
            psi.FileName = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System),
                @"WindowsPowerShell\v1.0\powershell.exe");
            psi.Arguments = "-NoProfile -NoLogo -ExecutionPolicy Bypass -File \"" + script + "\"";
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            psi.RedirectStandardOutput = true;
            psi.RedirectStandardError = true;
            psi.StandardOutputEncoding = Encoding.UTF8;
            psi.StandardErrorEncoding = Encoding.UTF8;
            psi.WorkingDirectory = Config.Root;
            return psi;
        }

        // worker 的输出前缀是约定好的：[OK] / [!] / [*]。
        private static Color ColorFor(string line)
        {
            string s = line.TrimStart();
            if (s.StartsWith("[OK]")) return Skin.Green;
            if (s.StartsWith("[!]")) return Skin.Amber;
            if (s.StartsWith("[*]")) return Skin.Accent;
            if (s.StartsWith("===") || s.StartsWith("---")) return Skin.InkSoft;
            return Skin.LogInk;
        }

        // -------------------------------------------------------------- 日志

        private void OpenLogFile(string kind)
        {
            try
            {
                Directory.CreateDirectory(Config.LogDir);
                _logFile = Path.Combine(Config.LogDir,
                    kind + "-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".log");
                File.WriteAllText(_logFile, "", new UTF8Encoding(true));
                TrimOldLogs();
            }
            catch { _logFile = null; }
        }

        // 每类只留最近 30 个，避免这个目录无限长大。
        private void TrimOldLogs()
        {
            foreach (string pattern in new string[] { "upgrade-*.log", "check-*.log" })
            {
                try
                {
                    string[] files = Directory.GetFiles(Config.LogDir, pattern);
                    if (files.Length <= 30) continue;
                    // 文件名是 <类别>-yyyyMMdd-HHmmss.log，按字典序排就是按时间排。
                    Array.Sort(files, StringComparer.OrdinalIgnoreCase);
                    for (int i = 0; i < files.Length - 30; i++)
                    {
                        try { File.Delete(files[i]); } catch { }
                    }
                }
                catch { }
            }
        }

        private void AppendRule()
        {
            AppendLine(new string('-', 72), Skin.InkSoft);
        }

        private void AppendLine(string text, Color color)
        {
            _log.SelectionStart = _log.TextLength;
            _log.SelectionLength = 0;
            // 浅底沿用深色语义色，辅助行也保留足够对比度；不改变写盘文本。
            _log.SelectionColor = color == Skin.InkSoft ? Skin.LogMuted : color;
            _log.AppendText(text + Environment.NewLine);
            _log.SelectionColor = Skin.LogInk;
            _log.SelectionStart = _log.TextLength;
            if (_logExpanded) ScrollLogToEnd();

            if (_logFile != null)
            {
                try { File.AppendAllText(_logFile, text + Environment.NewLine, new UTF8Encoding(false)); }
                catch { }
            }
        }

        private void OpenLogDir()
        {
            try
            {
                Directory.CreateDirectory(Config.LogDir);
                Process.Start("explorer.exe", "\"" + Config.LogDir + "\"");
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, "打不开日志目录: " + ex.Message, "升级中心",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        // -------------------------------------------------------------- 杂项

        private void SetUiEnabled(bool on)
        {
            _btnCheck.Enabled = on;
            _btnCheck.Text = _refreshing ? "检查中…" : "检查更新";
            _force.Enabled = on;
            _btnCancel.Enabled = !on && _busy;
            foreach (TargetRow r in _rows)
            {
                r.Check.Enabled = on;
                if (on) r.MarkBusy("");
                else if (_refreshing) r.MarkBusy("读取中");
                else if (r.Check.Checked) r.MarkBusy("等待升级");
            }
            UpdateSelectionButton();
            Cursor = on ? Cursors.Default : Cursors.AppStarting;
        }

        private void UpdateSelectionButton()
        {
            int selected = 0, upgradable = 0, pending = 0, unknown = 0;
            foreach (TargetRow row in _rows)
            {
                if (row.Check.Checked) selected++;
                if (row.CanUpgrade) upgradable++;
                if (row.Unknown) unknown++;
                if (row.StatusText == "未检查") pending++;
            }
            string summary = _refreshing ? "检查中" : _busy ? "升级中" : pending == _rows.Count ? "未检查"
                : upgradable > 0 ? upgradable + " 项可升级" : unknown > 0 ? unknown + " 项未确认" : "无可升级项";
            _overview.Text = summary + "   ·   已选 " + selected + " 项";
            _overview.ForeColor = selected > 0 || _busy || _refreshing ? Skin.Accent : Skin.InkSoft;
            bool idle = !_busy && !_refreshing;
            _btnSelect.Enabled = idle && upgradable > 0;
            _btnClear.Enabled = idle && selected > 0;
            _btnUpgrade.Text = selected == 0 ? "升级选中项" : "升级选中项 (" + selected + ")";
            _btnUpgrade.Enabled = idle && selected > 0;
        }

        private void SetStatus(string text) { _status.Text = text; }

        private void UiInvoke(MethodInvoker action)
        {
            if (IsDisposed || !IsHandleCreated) return;
            try
            {
                if (InvokeRequired) BeginInvoke(action);
                else action();
            }
            catch (ObjectDisposedException) { }
            catch (InvalidOperationException) { }
        }

        // 中断：先立起 _cancelling 让升级循环在当前项结束后停下，再把正在跑的 worker
        // 连同它的子进程一起结束掉。
        private void CancelUpgrade()
        {
            if (!_busy || _cancelling) return;
            if (MessageBox.Show(this,
                    "中断会结束正在跑的 worker 及其子进程（npm / winget 等）。\r\n" +
                    "正在写入的目录可能停在中间状态，之后重跑一次升级即可。\r\n\r\n确定中断吗？",
                    "升级中心", MessageBoxButtons.YesNo, MessageBoxIcon.Warning,
                    MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;

            _cancelling = true;
            _btnCancel.Enabled = false;
            SetStatus("正在中断...");
            AppendLine("[!]  收到中断请求，正在结束当前 worker 及其子进程...", Skin.Amber);
            KillCurrentTree();
        }

        // .NET Framework 的 Process.Kill() 只结束这一个进程。worker 本身是
        // powershell.exe，真正在干活的 npm / node / winget 是它的子进程，只杀父进程
        // 的话它们会活下来继续跑完，界面却已经认为升级停了——比装到一半更难查。
        // Kill(true) 是 .NET Core 3.0 才有的，这里编译器是 .NET Framework 的 csc，
        // 所以借 Windows 自带的 taskkill /T 结束整棵进程树。
        private void KillCurrentTree()
        {
            KillTree(_current);
        }

        private void KillTree(Process p)
        {
            if (p == null) return;
            int pid;
            try
            {
                if (p.HasExited) return;
                pid = p.Id;
            }
            catch { return; }

            try
            {
                ProcessStartInfo psi = new ProcessStartInfo();
                psi.FileName = "taskkill.exe";
                psi.Arguments = "/PID " + pid + " /T /F";
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                psi.RedirectStandardOutput = true;
                psi.RedirectStandardError = true;
                using (Process k = Process.Start(psi))
                {
                    // 读干净再等，否则输出填满管道时 taskkill 会卡住不退出。
                    k.StandardOutput.ReadToEnd();
                    k.StandardError.ReadToEnd();
                    k.WaitForExit(10000);
                }
            }
            catch { }

            // taskkill 可能因为权限或竞态漏掉根进程，兜一手。
            try { if (!p.HasExited) p.Kill(); }
            catch { }
        }

        // 升级中途关窗会把 worker 拦腰砍断（npm 装到一半的树最难收拾），所以要拦一下。
        private void OnClosing(object sender, FormClosingEventArgs e)
        {
            if (!_busy) return;
            DialogResult r = MessageBox.Show(this,
                "升级还在进行中。现在关闭会中断正在跑的升级，可能留下装了一半的目录。\r\n\r\n仍要关闭吗？",
                "升级中心", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2);
            if (r != DialogResult.Yes) { e.Cancel = true; return; }
            _cancelling = true;
            KillCurrentTree();
        }
    }

    // ------------------------------------------------------------------ 入口

    internal static class Program
    {
        [DllImport("user32.dll")]
        private static extern bool SetProcessDPIAware();

        [DllImport("user32.dll")]
        private static extern bool AllowSetForegroundWindow(int processId);
        private const int AsfwAny = -1;

        // 普通窗口确认升级后经 UAC 交给管理员窗口：--upgrade <id,id,...> [--force]。
        internal const string UpgradeArg = "--upgrade";
        internal const string ForceArg = "--force";

        [STAThread]
        private static int Main(string[] args)
        {
            // 兼容原有计划任务入口：不创建窗口、不提权、不改变任务或 worker 的行为。
            if (args.Length == 1 && args[0] == "--daily")
            {
                try { return RunDaily(); }
                catch (Exception error) { ReportCrash(error, false); return 1; }
            }
            try { SetProcessDPIAware(); } catch { }
            Dpi.Init();
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            bool startup = args.Length == 1 && args[0] == "--startup";
            HashSet<string> handoff = null;
            bool force = false;
            if (args.Length >= 2 && args[0] == UpgradeArg)
            {
                handoff = ParseTargetIds(args[1]);
                force = args.Length == 3 && args[2] == ForceArg;
                string why = null;
                if (args.Length > 3 || (args.Length == 3 && !force))
                    why = UpgradeArg + " 后只接受目标 id 列表和可选的 " + ForceArg + "。";
                else if (handoff == null)
                    why = UpgradeArg + " 只接受已知目标 id，用英文逗号分隔，不能重复。";
                // 不在这里再次提权：没有管理员权限就报错退出，避免循环弹 UAC。
                else if (!IsAdministrator())
                    why = UpgradeArg + " 是普通窗口确认升级后经 UAC 打开的管理员入口，当前进程没有管理员权限。";
                if (why != null)
                {
                    MessageBox.Show(why, "升级中心", MessageBoxButtons.OK, MessageBoxIcon.Error);
                    return 1;
                }
            }
            else if (args.Length != 0 && !startup)
            {
                MessageBox.Show("只接受 --startup（登录打开页面）、--daily（执行计划自动升级）或 "
                    + UpgradeArg + " <id,...> [" + ForceArg + "]（普通窗口确认后由管理员窗口接着升级）。", "升级中心",
                    MessageBoxButtons.OK, MessageBoxIcon.Error);
                return 1;
            }

            // 没有这两个钩子，任何未捕获异常只会留一条事件查看器记录，排查要绕一大圈。
            Application.ThreadException += delegate(object s, ThreadExceptionEventArgs e)
            {
                ReportCrash(e.Exception);
            };
            AppDomain.CurrentDomain.UnhandledException += delegate(object s, UnhandledExceptionEventArgs e)
            {
                ReportCrash(e.ExceptionObject as Exception);
            };

            // 桌面打开（无参数）直接要管理员令牌：检查和升级都在同一个管理员窗口里完成，
            // 不再中途换窗口。登录 --startup 与计划任务 --daily 仍用普通令牌；取消 UAC 或
            // 提权失败时照常开普通窗口，升级时仍可经 UAC 交接。
            if (args.Length == 0 && !IsAdministrator())
            {
                try
                {
                    StartElevated("");
                    return 0;
                }
                catch (System.ComponentModel.Win32Exception) { }
            }

            Application.Run(new MainForm(startup, handoff, force));
            return 0;
        }

        internal static bool IsAdministrator()
        {
            using (WindowsIdentity identity = WindowsIdentity.GetCurrent())
                return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        }

        // 经 UAC 以管理员身份启动本 exe；取消或失败抛 Win32Exception（取消是 1223）。
        // 先放行前台激活，管理员窗口才能直接到最前面：调用方随后就退出或关窗。
        internal static void StartElevated(string arguments)
        {
            AllowSetForegroundWindow(AsfwAny);
            ProcessStartInfo psi = new ProcessStartInfo(Application.ExecutablePath, arguments);
            psi.UseShellExecute = true;
            psi.Verb = "runas";
            psi.WorkingDirectory = Config.Root;
            using (Process next = Process.Start(psi)) { }
        }

        // 交接参数只认 Config.Targets 里的 id；空项、重复或未知 id 一律拒绝。
        private static HashSet<string> ParseTargetIds(string list)
        {
            HashSet<string> known = new HashSet<string>(StringComparer.Ordinal);
            foreach (Target t in Config.Targets) known.Add(t.Id);
            HashSet<string> ids = new HashSet<string>(StringComparer.Ordinal);
            foreach (string id in list.Split(','))
                if (!known.Contains(id) || !ids.Add(id)) return null;
            return ids;
        }

        private static int RunDaily()
        {
            ProcessStartInfo psi = new ProcessStartInfo();
            psi.FileName = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System),
                @"WindowsPowerShell\v1.0\powershell.exe");
            psi.Arguments = "-NoProfile -NoLogo -NonInteractive -ExecutionPolicy Bypass -File \"" + Config.DailyScript + "\"";
            psi.WorkingDirectory = Config.Root;
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            // 日志仍由 auto-update.ps1 管理；异步排空输出，避免无人值守管道阻塞。
            psi.RedirectStandardOutput = true;
            psi.RedirectStandardError = true;
            using (Process worker = Process.Start(psi))
            {
                worker.BeginOutputReadLine();
                worker.BeginErrorReadLine();
                worker.WaitForExit();
                return worker.ExitCode;
            }
        }

        private static void ReportCrash(Exception ex, bool interactive = true)
        {
            string text = ex == null ? "unknown error" : ex.ToString();
            string path = null;
            try
            {
                Directory.CreateDirectory(Config.LogDir);
                path = Path.Combine(Config.LogDir,
                    "crash-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".log");
                File.WriteAllText(path, text, new UTF8Encoding(true));
            }
            catch { }
            if (!interactive) return;
            try
            {
                MessageBox.Show("升级中心出错了：\r\n\r\n" + text
                    + (path != null ? ("\r\n\r\n已写入 " + path) : ""),
                    "升级中心", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            catch { }
        }
    }
}
