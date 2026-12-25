using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

internal enum LinkState { Working, Online, Paused, Attention }
internal enum UsbAction { Repair, Pause, Refresh, Login, Log, Folder }

// The view and the embedded device artwork share 96-dpi design units. The
// existing manifest makes this application system-DPI aware.
internal sealed partial class TabletForm
{
    private const string DefaultNotice = "暂停仅对本次插线生效。关闭窗口不会停止联网。";
    private const string WaitNotice = "操作尚未结束，请完成后再关闭窗口。";
    private const int CompactHeight = 454;
    private readonly ToolTip tips = new ToolTip { InitialDelay = 400, ReshowDelay = 100, AutoPopDelay = 12000 };
    private readonly System.Windows.Forms.Timer motion = new System.Windows.Forms.Timer { Interval = 40 };
    private readonly Stopwatch elapsed = new Stopwatch();
    private readonly Label startupHint = new Label(), lastResult = new Label(), notice = new Label();
    private readonly TextBox log = new TextBox();
    private readonly LinkBanner banner = new LinkBanner();
    private readonly UsbButton start = new UsbButton(UsbAction.Repair, "启动 / 修复");
    private readonly UsbButton stop = new UsbButton(UsbAction.Pause, "暂停联网");
    private readonly UsbButton refresh = new UsbButton(UsbAction.Refresh, "刷新状态");
    private readonly UsbButton toggleStartup = new UsbButton(UsbAction.Login, "读取中");
    private readonly UsbButton showLog = new UsbButton(UsbAction.Log, "运行日志");
    private readonly UsbButton openLog = new UsbButton(UsbAction.Folder, "打开目录");
    private UsbButton activeButton;
    private LinkState connectionState = LinkState.Working;
    private string connectionTitle = "正在检查连接", connectionHint = "正在读取电脑和平板的网络状态。";
    private float scale;
    private Font normal, small, emphasis, logFont;

    private int Px(int value) { return (int)Math.Round(value * scale); }
    private void Place(Control item, int x, int y, int w, int h)
    {
        item.SetBounds(Px(x), Px(y), Px(w), Px(h));
    }

    private void BuildView()
    {
        SuspendLayout();
        AutoScaleMode = AutoScaleMode.None;
        using (Graphics graphics = Graphics.FromHwnd(IntPtr.Zero)) scale = graphics.DpiX / 96f;
        Text = "平板 USB 联网";
        Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
        StartPosition = FormStartPosition.CenterScreen;
        FormBorderStyle = FormBorderStyle.FixedSingle;
        MaximizeBox = false;
        DoubleBuffered = true;
        BackColor = Color.White;
        normal = new Font("Microsoft YaHei UI", 10.5f);
        small = new Font(normal.FontFamily, 9.5f);
        emphasis = new Font(normal, FontStyle.Bold);
        Font = normal;
        ForeColor = Style.Ink;
        ClientSize = new Size(Px(580), Px(CompactHeight));

        var loginTitle = new Label { Text = "登录 Windows 时自动联网", Font = emphasis, TextAlign = ContentAlignment.MiddleLeft };
        foreach (Label info in new[] { notice, startupHint, lastResult })
        {
            info.ForeColor = Style.Quiet;
            info.Font = small;
            info.AutoEllipsis = true;
            info.TextAlign = ContentAlignment.MiddleLeft;
        }
        notice.TextAlign = ContentAlignment.MiddleCenter;
        Notice(DefaultNotice, false);
        lastResult.Text = "正在读取";
        lastResult.AccessibleRole = AccessibleRole.StatusBar;
        log.Multiline = true;
        log.ReadOnly = true;
        log.WordWrap = false;
        log.ScrollBars = ScrollBars.Both;
        log.BorderStyle = BorderStyle.None;
        log.BackColor = Style.LogPaper;
        log.Font = logFont = new Font("Consolas", 9.5f);
        log.MaxLength = 0;
        log.Visible = false;
        log.AccessibleName = "运行日志内容";
        Controls.AddRange(new Control[] { banner, start, stop, notice, loginTitle, startupHint, toggleStartup,
                                         showLog, lastResult, openLog, log });
        banner.Controls.Add(refresh);
        Place(banner, 0, 0, 580, 206);
        Place(refresh, 464, 12, 104, 34);
        Place(start, 30, 230, 253, 44);
        Place(stop, 297, 230, 253, 44);
        Place(notice, 22, 283, 536, 24);
        Place(loginTitle, 77, 337, 338, 24);
        Place(startupHint, 77, 361, 344, 22);
        Place(toggleStartup, 423, 337, 136, 44);
        Place(showLog, 19, 407, 130, 38);
        Place(lastResult, 157, 407, 253, 38);
        Place(openLog, 447, 408, 114, 36);
        showLog.Click += delegate { ExpandLog(!showLog.IsOn); };
        ShowLink(connectionState, connectionTitle, connectionHint);
        tips.SetToolTip(refresh, "只读取连接状态，不执行修复  (F5)");
        tips.SetToolTip(start, "正常联网时不做更改；修复网络共享时可能需要管理员授权。");
        tips.SetToolTip(stop, "保留文件传输和 USB 调试，重新插线后恢复联网。");
        tips.SetToolTip(toggleStartup, "仅修改登录自启。登录时不请求管理员权限，失败原因会写入日志。");
        tips.SetToolTip(openLog, "打开运行日志所在文件夹");
        motion.Tick += delegate { Animate(); };
        ResumeLayout(false);
    }

    private void ExpandLog(bool expand)
    {
        Rectangle area = Screen.FromControl(this).WorkingArea;
        int extra = Math.Max(Px(106), Math.Min(Px(238), area.Height - (Height - ClientSize.Height) - Px(CompactHeight + 20)));
        showLog.IsOn = expand;
        showLog.AccessibleName = expand ? "收起运行日志" : "展开运行日志";
        if (expand) Top = Math.Max(area.Top, Math.Min(Top, area.Bottom - Height - extra - Px(6)));
        log.Visible = false;
        ClientSize = new Size(Px(580), Px(CompactHeight) + (expand ? extra : 0));
        if (expand)
        {
            log.SetBounds(Px(20), Px(CompactHeight + 13), ClientSize.Width - Px(40), extra - Px(26));
            log.Visible = true;
            log.ScrollToCaret();
        }
        Invalidate();
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (keyData == Keys.F5) { if (!busy) refresh.PerformClick(); return true; }
        if (keyData == Keys.Escape && showLog.IsOn) { ExpandLog(false); showLog.Focus(); return true; }
        return base.ProcessCmdKey(ref msg, keyData);
    }

    private void ShowLink(LinkState state, string title, string hint)
    {
        connectionState = state; connectionTitle = title; connectionHint = hint;
        banner.UpdateState(state, title, hint);
        if (state != LinkState.Working) start.Text = state == LinkState.Paused ? "恢复联网" : "启动 / 修复";
        ApplyStateButtons();
    }

    private void ApplyStateButtons()
    {
        stop.Enabled = !busy && connectionState != LinkState.Paused;
    }

    private void Notice(string message, bool error)
    {
        notice.ForeColor = error ? Color.FromArgb(170, 66, 36) : Style.Quiet;
        notice.Text = message;
        tips.SetToolTip(notice, error ? message : "");
    }

    private void Animate()
    {
        int degrees = (int)(elapsed.ElapsedMilliseconds * 360 / 1100 % 360);
        activeButton.Spin = degrees;
        banner.Turn(degrees);
        if (activeButton != toggleStartup)
        {
            long seconds = elapsed.ElapsedMilliseconds / 1000;
            lastResult.Text = seconds == 0 ? "操作中…" : "已等待 " + seconds + " 秒";
        }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        Graphics g = e.Graphics;
        g.ScaleTransform(scale, scale);
        using (var rule = new Pen(Style.Rule, 1))
        {
            g.DrawLine(rule, 30, 322, 550, 322);
            g.DrawLine(rule, 30, 398, 550, 398);
        }
        g.SmoothingMode = SmoothingMode.AntiAlias;
        Style.Fill(g, Color.FromArgb(235, 246, 243), 30, 341, 36, 36, 10);
        using (var ink = new SolidBrush(Style.Teal))
            for (int i = 0; i < 4; i++) g.FillRectangle(ink, 40 + (i % 2) * 9, 351 + (i / 2) * 9, 7, 7);
        if (showLog.IsOn)
            using (var paper = new SolidBrush(Style.LogPaper)) g.FillRectangle(paper, 0, CompactHeight, 580, 244);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            timer.Dispose();
            motion.Dispose();
            tips.Dispose();
            if (normal != null) normal.Dispose();
            if (small != null) small.Dispose();
            if (emphasis != null) emphasis.Dispose();
            if (logFont != null) logFont.Dispose();
        }
        base.Dispose(disposing);
    }
}

internal static class Style
{
    internal static readonly Color Ink = Color.FromArgb(27, 52, 53), Quiet = Color.FromArgb(91, 111, 113),
        Teal = Color.FromArgb(4, 119, 101), Rule = Color.FromArgb(227, 234, 232), LogPaper = Color.FromArgb(243, 248, 247);
    internal const TextFormatFlags Center = TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine |
        TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding;

    internal static GraphicsPath Round(float x, float y, float w, float h, float radius)
    {
        var path = new GraphicsPath();
        float d = radius * 2;
        path.AddArc(x, y, d, d, 180, 90);
        path.AddArc(x + w - d, y, d, d, 270, 90);
        path.AddArc(x + w - d, y + h - d, d, d, 0, 90);
        path.AddArc(x, y + h - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    internal static void Fill(Graphics g, Color color, float x, float y, float w, float h, float radius)
    {
        using (var shape = Round(x, y, w, h, radius))
        using (var brush = new SolidBrush(color)) g.FillPath(brush, shape);
    }

    internal static Pen Stroke(Color color, float width)
    {
        return new Pen(color, width) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
    }
}

internal sealed class UsbButton : Button
{
    private readonly UsbAction action;
    private readonly Font actionFont;
    private bool hot, down, isOn;
    private int spin = -1;
    internal bool IsOn { get { return isOn; } set { if (value != isOn) { isOn = value; Invalidate(); } } }
    internal int Spin { get { return spin; } set { spin = value; Invalidate(); } }
    internal UsbAction Action { get { return action; } }

    internal UsbButton(UsbAction action, string text)
    {
        this.action = action;
        Text = text;
        DoubleBuffered = true;
        Cursor = Cursors.Hand;
        FlatStyle = FlatStyle.Flat;
        FlatAppearance.BorderSize = 0;
        UseVisualStyleBackColor = false;
        SetStyle(ControlStyles.Opaque, true);
        if (action == UsbAction.Repair || action == UsbAction.Pause)
            Font = actionFont = new Font("Microsoft YaHei UI", 11, FontStyle.Bold);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && actionFont != null) actionFont.Dispose();
        base.Dispose(disposing);
    }

    protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); hot = true; Invalidate(); }
    protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); hot = false; Invalidate(); }
    protected override void OnMouseDown(MouseEventArgs e) { base.OnMouseDown(e); if (e.Button == MouseButtons.Left) down = true; Invalidate(); }
    protected override void OnMouseUp(MouseEventArgs e) { down = false; base.OnMouseUp(e); Invalidate(); }
    protected override void OnEnabledChanged(EventArgs e) { down = false; base.OnEnabledChanged(e); Invalidate(); }
    protected override void OnMouseCaptureChanged(EventArgs e) { if (!Capture) down = false; base.OnMouseCaptureChanged(e); }
    protected override void OnKeyDown(KeyEventArgs e) { if (e.KeyCode == Keys.Space) { down = true; Invalidate(); } base.OnKeyDown(e); }
    protected override void OnKeyUp(KeyEventArgs e) { down = false; base.OnKeyUp(e); Invalidate(); }
    protected override void OnLostFocus(EventArgs e) { down = false; base.OnLostFocus(e); Invalidate(); }

    protected override void OnPaint(PaintEventArgs e)
    {
        Graphics g = e.Graphics;
        float s = g.DpiX / 96f, w = Width / s, h = Height / s;
        bool primary = action == UsbAction.Repair, dark = action == UsbAction.Refresh;
        // Flat Button does not clear its back buffer. Paint the entire surface,
        // including the pixels outside the rounded corners, before the icon.
        if (dark)
        {
            GraphicsState origin = g.Save();
            g.TranslateTransform(-Left, -Top);
            LinkBanner.PaintWash(g, Parent.ClientRectangle);
            g.Restore(origin);
        }
        else g.Clear(Color.White);
        bool muted = !Enabled && spin < 0;
        Color ink = primary || dark ? Color.White : Style.Ink;
        Color bg = Color.Transparent;
        if (primary)
            bg = muted ? Color.FromArgb(171, 201, 195) : down ? Color.FromArgb(4, 83, 72) : hot ? Color.FromArgb(4, 137, 115) : Style.Teal;
        else if (dark)
            bg = Color.FromArgb(down ? 55 : hot && Enabled ? 37 : 17, Color.White);
        else if (hot && Enabled)
        {
            ink = Style.Teal;
            bg = down ? Color.FromArgb(218, 236, 232) : Color.FromArgb(240, 247, 245);
        }
        if (muted && !primary) ink = dark ? Color.FromArgb(149, 176, 176) : Color.FromArgb(148, 161, 161);
        GraphicsState saved = g.Save();
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.ScaleTransform(s, s);
        if (bg.A != 0) Style.Fill(g, bg, 1, 1, w - 2, h - 2, 10);
        if (action == UsbAction.Pause || Focused && ShowFocusCues)
        {
            Color border = Focused && ShowFocusCues ? (primary || dark ? Color.White : Style.Teal) : Color.FromArgb(202, 217, 214);
            float inset = Focused && ShowFocusCues ? 3 : 1;
            using (var path = Style.Round(inset, inset, w - inset * 2, h - inset * 2, 9))
            using (var pen = new Pen(border, Focused && ShowFocusCues ? 1.5f : 1)) g.DrawPath(pen, path);
        }
        int textWidth = TextRenderer.MeasureText(g, Text, Font, Size.Empty, Style.Center).Width;
        float x = (w - textWidth / s - 26) / 2;
        float shift = down && hot ? 1 : 0;
        if (action == UsbAction.Login)
        {
            x = w - 57;
            Style.Fill(g, muted ? Color.FromArgb(205, 215, 214) : isOn ? Style.Teal : Color.FromArgb(139, 157, 156), x, h / 2 - 12, 46, 24, 12);
            float thumb = x + (isOn ? 34 : 12);
            g.FillEllipse(Brushes.White, thumb - 9, h / 2 - 9, 18, 18);
            if (spin >= 0)
                using (var pen = Style.Stroke(Style.Teal, 2)) g.DrawArc(pen, thumb - 5, h / 2 - 5, 10, 10, spin, 250);
            x = x - 12 - textWidth / s;
        }
        else
        {
            if (action == UsbAction.Log) x = 12;
            g.TranslateTransform(x + 9, h / 2 + shift);
            using (var p = Style.Stroke(ink, 1.75f))
            {
                if (spin >= 0) g.DrawArc(p, -7, -7, 14, 14, spin, 250);
                else if (action == UsbAction.Repair)
                {
                    g.DrawLine(p, 0, -8, 0, -1);
                    g.DrawArc(p, -7, -6, 14, 14, -55, 290);
                }
                else if (action == UsbAction.Pause)
                {
                    g.DrawEllipse(p, -8, -8, 16, 16);
                    g.DrawLine(p, -2, -3, -2, 3); g.DrawLine(p, 2, -3, 2, 3);
                }
                else if (action == UsbAction.Refresh)
                {
                    g.DrawArc(p, -6, -6, 12, 12, 85, 250); g.DrawArc(p, -6, -6, 12, 12, -15, 80);
                    g.DrawLine(p, 5.5f, -6, 5.5f, -2); g.DrawLine(p, 5.5f, -2, 1.5f, -2);
                }
                else if (action == UsbAction.Log)
                {
                    g.DrawLines(p, new[] { new Point(-7, -3), new Point(-4, 0), new Point(-7, 3) });
                    g.DrawLine(p, -1, 3, 6, 3);
                    g.TranslateTransform(30 + textWidth / s, 0);
                    if (isOn) g.RotateTransform(180);
                    g.DrawLines(p, new[] { new Point(-4, -2), new Point(0, 2), new Point(4, -2) });
                }
                else
                    g.DrawLines(p, new[] { new Point(-8, -6), new Point(-2, -6), new Point(0, -4), new Point(8, -4), new Point(8, 6), new Point(-8, 6), new Point(-8, -6) });
            }
            x += 26;
        }
        g.Restore(saved);
        TextRenderer.DrawText(g, Text, Font, new Rectangle((int)Math.Round(x * s), (int)Math.Round(shift * s), textWidth + 1, Height), ink, Style.Center);
    }
}

// A single illustration carries the result. The cable is only joined and
// checked after a successful network operation. No timer runs while idle.
internal sealed class LinkBanner : Control
{
    private LinkState state;
    private string title = "", hint = "";
    private readonly Font heading = new Font("Microsoft YaHei UI", 16.5f, FontStyle.Bold);
    private readonly Font caption = new Font("Microsoft YaHei UI", 10);
    private int angle;

    internal LinkBanner()
    {
        DoubleBuffered = true;
        AccessibleRole = AccessibleRole.StatusBar;
        TabStop = false;
        SetStyle(ControlStyles.ResizeRedraw, true);
    }

    internal void UpdateState(LinkState next, string headline, string body)
    {
        state = next; title = headline; hint = body;
        AccessibleName = title + "。" + hint;
        Invalidate();
    }

    internal void Turn(int degrees)
    {
        angle = degrees;
        float s = Width / 580f;
        Invalidate(new Rectangle(Width / 2 - (int)(24 * s), (int)(39 * s), (int)(48 * s), (int)(50 * s)));
    }

    internal static void PaintWash(Graphics g, Rectangle bounds)
    {
        using (var wash = new LinearGradientBrush(bounds, Color.FromArgb(13, 62, 64), Color.FromArgb(21, 38, 48), 25f))
            g.FillRectangle(wash, bounds);
    }

    protected override void OnPaintBackground(PaintEventArgs e)
    {
        PaintWash(e.Graphics, ClientRectangle);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        Graphics g = e.Graphics;
        float s = Width / 580f;
        GraphicsState saved = g.Save();
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.ScaleTransform(s, s);
        if (e.ClipRectangle.Left < Width / 2 - 25 * s || e.ClipRectangle.Right > Width / 2 + 25 * s)
        {
            using (var dust = new SolidBrush(Color.FromArgb(26, 170, 231, 211)))
            {
                for (int x = 14; x < 580; x += 12)
                    for (int y = 14; y < 117; y += 12)
                        if (x < 113 || (x > 466 && y > 50)) g.FillEllipse(dust, x, y, 1.5f, 1.5f);
            }
            DrawDevices(g);
        }
        DrawSignal(g);
        g.Restore(saved);
        TextRenderer.DrawText(g, title, heading, new Rectangle(0, (int)(120 * s), Width, (int)(37 * s)), Color.White, Style.Center);
        TextRenderer.DrawText(g, hint, caption, new Rectangle(0, (int)(159 * s), Width, (int)(29 * s)), Color.FromArgb(197, 222, 218), Style.Center);
    }

    private void DrawDevices(Graphics g)
    {
        Color wire = state == LinkState.Online ? Color.FromArgb(107, 228, 190) : Color.FromArgb(131, 173, 174);
        using (var cord = Style.Stroke(wire, 2.8f))
        {
            int gap = state == LinkState.Online ? 0 : 9;
            g.DrawBezier(cord, 220, 64, 242, 64, 244, 77, 274 - gap, 66);
            g.DrawBezier(cord, 306 + gap, 62, 339, 51, 344, 64, 369, 64);
        }
        Style.Fill(g, wire, 218, 59, 12, 10, 3);
        Style.Fill(g, wire, 359, 59, 12, 10, 3);
        Color frame = Color.FromArgb(204, 229, 225);
        Style.Fill(g, Color.FromArgb(99, 142, 144), 165, 86, 14, 16, 2);
        Style.Fill(g, frame, 146, 100, 52, 4, 2);
        Style.Fill(g, frame, 119, 22, 106, 69, 7);
        DrawWallpaper(g, 123, 26, 98, 58, false);
        Style.Fill(g, frame, 365, 18, 65, 91, 8);
        DrawWallpaper(g, 369, 22, 57, 83, true);
        Style.Fill(g, Color.FromArgb(218, Color.White), 388, 100, 19, 2, 1);
    }

    private static void DrawWallpaper(Graphics g, int x, int y, int w, int h, bool tablet)
    {
        GraphicsState saved = g.Save();
        g.TranslateTransform(x, y);
        using (var mask = Style.Round(0, 0, w, h, 4)) g.SetClip(mask, CombineMode.Intersect);
        Color sky = tablet ? Color.FromArgb(243, 150, 100) : Color.FromArgb(56, 182, 171);
        using (var wash = new LinearGradientBrush(new Rectangle(0, 0, w, h), sky, Color.FromArgb(255, 236, 177), 90f))
            g.FillRectangle(wash, 0, 0, w, h);
        using (var sun = new SolidBrush(Color.FromArgb(255, 249, 211)))
            g.FillEllipse(sun, tablet ? 11 : 60, tablet ? 17 : 10, 14, 14);
        using (var back = new SolidBrush(tablet ? Color.FromArgb(218, 106, 66) : Color.FromArgb(33, 150, 141)))
        using (var front = new SolidBrush(tablet ? Color.FromArgb(145, 66, 59) : Color.FromArgb(11, 96, 97)))
        using (var hill = new GraphicsPath())
        {
            hill.AddBezier(-2, h * .63f, w * .35f, h * .18f, w * .54f, h * .98f, w + 2, h * .4f);
            hill.AddLine(w + 2, h + 2, -2, h + 2); hill.CloseFigure();
            g.FillPath(back, hill);
            hill.Reset();
            hill.AddBezier(-2, h * .81f, w * .45f, h, w * .58f, h * .33f, w + 2, h * .75f);
            hill.AddLine(w + 2, h + 2, -2, h + 2); hill.CloseFigure();
            g.FillPath(front, hill);
        }
        g.Restore(saved);
    }

    private void DrawSignal(Graphics g)
    {
        Color accent = state == LinkState.Online ? Color.FromArgb(92, 235, 180) :
            state == LinkState.Attention ? Color.FromArgb(255, 198, 112) : Color.FromArgb(180, 226, 221);
        using (var glow = new SolidBrush(Color.FromArgb(30, accent))) g.FillEllipse(glow, 267, 41, 46, 46);
        using (var core = new SolidBrush(accent)) g.FillEllipse(core, 273, 47, 34, 34);
        using (var p = Style.Stroke(Style.Ink, 2.8f))
        {
            if (state == LinkState.Working) g.DrawArc(p, 282, 56, 16, 16, angle, 254);
            else if (state == LinkState.Online) g.DrawLines(p, new[] { new Point(282, 64), new Point(288, 70), new Point(298, 58) });
            else if (state == LinkState.Paused) { g.DrawLine(p, 286, 58, 286, 70); g.DrawLine(p, 294, 58, 294, 70); }
            else { g.DrawLine(p, 290, 56, 290, 65); g.DrawLine(p, 290, 71, 290, 71.3f); }
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) { heading.Dispose(); caption.Dispose(); }
        base.Dispose(disposing);
    }
}
