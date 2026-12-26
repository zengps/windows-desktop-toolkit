using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;

namespace ExitBoard
{
    internal static class Config
    {
        private static string home = "";
        private static string instance = "";
        public static string Title { get { return instance.Length == 0 ? "出口台面" : "出口台面 - 新出口"; } }
        public static string StartupName { get { return instance.Length == 0 ? "出口台面" : "出口台面-新出口"; } }
        public static string Home { get { return home; } }
        // Scope desktop changes to the explicitly selected instance.
        public static bool IsNewUi { get { return instance == "new"; } }

        public static void Initialize(string[] args)
        {
            string requestedInstance = "";
            string requestedHome = "";
            // The new executable must remain isolated even when launched without a shortcut.
            for (int i = 0; i < args.Length; i++)
            {
                if (args[i] == "--instance" && i + 1 < args.Length) requestedInstance = args[++i];
                else if (args[i] == "--home" && i + 1 < args.Length) requestedHome = args[++i];
                else throw new ArgumentException("未知或不完整的启动参数。");
            }
            if (requestedInstance != "" && requestedInstance != "new")
                throw new ArgumentException("不支持的出口台面实例。");
            if (requestedInstance.Length == 0 && Path.GetFileName(Application.ExecutablePath).Equals("ExitBoard-New.exe", StringComparison.OrdinalIgnoreCase)) requestedInstance = "new";
            if (requestedHome.Length == 0 && requestedInstance == "new")
                requestedHome = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ExitBoard-New");
            instance = requestedInstance;
            home = requestedHome.Length == 0 ? "" : Path.GetFullPath(requestedHome);
        }
        public static string Root { get { return Path.GetFullPath(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "..")); } }
        public static string Python { get { return @"D:\APP\Python\python.exe"; } }
        public static string Board { get { return Path.Combine(Root, "board.py"); } }
        public static string Manager { get { return Path.Combine(Root, "pool_manager.py"); } }
        public static string Var { get { return home.Length == 0 ? Path.Combine(Root, "var") : Path.Combine(home, "var"); } }
        // What a person reads for exit N. The Clash group stays exit-NN and the
        // port stays the join key; only the label changes.
        public static string ExitName(int number) { return "出口" + number.ToString(CultureInfo.InvariantCulture); }

    }

    internal static class Native
    {
        [DllImport("user32.dll")] public static extern bool SetProcessDPIAware();
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowTextLength(IntPtr h);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr h, StringBuilder b, int n);
        [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr h);
        [DllImport("user32.dll")] public static extern bool IsIconic(IntPtr h);
        [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr h, int n);
        [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
        private delegate bool EnumProc(IntPtr h, IntPtr p);
        [DllImport("user32.dll")] private static extern bool EnumWindows(EnumProc p, IntPtr v);
        public const int SW_RESTORE = 9;
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr SendMessage(IntPtr h, int msg, IntPtr w, string l);
        [DllImport("user32.dll")] public static extern IntPtr SendMessage(IntPtr h, int msg, IntPtr w, IntPtr l);
        [DllImport("user32.dll")] public static extern int GetScrollPos(IntPtr h, int bar);
        private const int EM_SETCUEBANNER = 0x1501;
        // Grey hint text inside an empty TextBox; it needs the v6 common
        // controls that EnableVisualStyles loads.
        public static void SetCueBanner(TextBox box, string text)
        {
            try { SendMessage(box.Handle, EM_SETCUEBANNER, IntPtr.Zero, text); } catch { }
        }
        public static IntPtr FindByExactTitle(string title)
        {
            IntPtr found = IntPtr.Zero;
            EnumProc callback = delegate(IntPtr h, IntPtr p) {
                if (!IsWindowVisible(h)) return true;
                int n = GetWindowTextLength(h);
                if (n != title.Length) return true;
                StringBuilder b = new StringBuilder(n + 1);
                GetWindowText(h, b, b.Capacity);
                if (string.Equals(b.ToString(), title, StringComparison.Ordinal)) { found = h; return false; }
                return true;
            };
            EnumWindows(callback, IntPtr.Zero);
            return found;
        }
    }

    internal static class Safe
    {
        private static JavaScriptSerializer NewSerializer()
        {
            JavaScriptSerializer s = new JavaScriptSerializer();
            s.MaxJsonLength = 16 * 1024 * 1024;
            s.RecursionLimit = 256;
            return s;
        }
        public static Dictionary<string, object> Parse(string text)
        {
            object value = NewSerializer().DeserializeObject(text);
            return value as Dictionary<string, object> ?? new Dictionary<string, object>();
        }
        public static string Serialize(object value) { return NewSerializer().Serialize(value); }
        public static Dictionary<string, object> GetDict(Dictionary<string, object> d, string key)
        {
            object v; return d != null && d.TryGetValue(key, out v) ? v as Dictionary<string, object> : null;
        }
        public static object[] GetArray(Dictionary<string, object> d, string key)
        {
            object v;
            if (d == null || !d.TryGetValue(key, out v) || v == null) return new object[0];
            object[] a = v as object[];
            if (a != null) return a;
            ArrayList list = v as ArrayList;
            return list == null ? new object[0] : list.ToArray();
        }
        public static string GetString(Dictionary<string, object> d, string key)
        {
            object v; return d != null && d.TryGetValue(key, out v) && v != null ? Clean(Convert.ToString(v, CultureInfo.InvariantCulture)) : "";
        }
        public static int GetInt(Dictionary<string, object> d, string key)
        {
            object v; int n;
            if (d == null || !d.TryGetValue(key, out v) || v == null) return 0;
            return int.TryParse(Convert.ToString(v, CultureInfo.InvariantCulture), NumberStyles.Integer, CultureInfo.InvariantCulture, out n) ? n : 0;
        }
        public static double GetDouble(Dictionary<string, object> d, string key)
        {
            object v; double n;
            if (d == null || !d.TryGetValue(key, out v) || v == null) return 0;
            if (v is double) return (double)v;
            if (v is int) return (int)v;
            return double.TryParse(Convert.ToString(v, CultureInfo.InvariantCulture), NumberStyles.Float, CultureInfo.InvariantCulture, out n) ? n : 0;
        }
        public static bool GetBool(Dictionary<string, object> d, string key)
        {
            object v; bool b;
            if (d == null || !d.TryGetValue(key, out v) || v == null) return false;
            if (v is bool) return (bool)v;
            return bool.TryParse(Convert.ToString(v, CultureInfo.InvariantCulture), out b) && b;
        }
        // Diagnostics can contain a pasted link, including user info, a secret path or query.
        private static readonly Regex webLink = new Regex(@"https?:(?:\\?/){2}\S+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        public static string RedactLinks(string text)
        {
            return text.IndexOf("http", StringComparison.OrdinalIgnoreCase) < 0 ? text : webLink.Replace(text, "[链接已隐藏]");
        }
        public static string Clean(object value)
        {
            string text = value == null ? "" : Convert.ToString(value, CultureInfo.InvariantCulture);
            StringBuilder b = new StringBuilder(text.Length);
            for (int i = 0; i < text.Length; i++)
            {
                // Invisible characters (controls, format and bidi marks, line separators) show as [U+XXXX].
                int width = char.IsSurrogatePair(text, i) ? 2 : 1;
                UnicodeCategory cat = CharUnicodeInfo.GetUnicodeCategory(text, i);
                if (cat == UnicodeCategory.Control || cat == UnicodeCategory.Format || cat == UnicodeCategory.Surrogate ||
                    cat == UnicodeCategory.LineSeparator || cat == UnicodeCategory.ParagraphSeparator)
                    b.Append("[U+").Append((width == 2 ? char.ConvertToUtf32(text, i) : (int)text[i]).ToString("X4", CultureInfo.InvariantCulture)).Append("]");
                else b.Append(text, i, width);
                i += width - 1;
            }
            return b.ToString();
        }
        public static string JoinArray(Dictionary<string, object> d, string key)
        {
            List<string> parts = new List<string>();
            foreach (object item in GetArray(d, key))
            {
                Dictionary<string, object> row = item as Dictionary<string, object>;
                if (row != null) parts.Add(GetString(row, "name") + (GetString(row, "error").Length > 0 ? ": " + GetString(row, "error") : ""));
                else parts.Add(Clean(item));
            }
            return string.Join(", ", parts.ToArray());
        }
    }

    internal sealed class BackendResult
    {
        public Dictionary<string, object> Data;
        public string Error;
        public int ExitCode;
    }

    internal sealed class Backend
    {
        public delegate void Progress(string text);
        // The running child, so another thread can stop it by process tree.
        private volatile Process current;
        private volatile bool cancelled;
        public void Cancel()
        {
            cancelled = true;
            Process p = current;
            if (p != null) KillTree(p);
        }
        public bool Cancelled { get { return cancelled; } }
        public BackendResult Run(string command, object payload, Progress progress, Action<Dictionary<string, object>> nodeEvent = null)
        {
            if (cancelled) return new BackendResult { Error = "已取消: " + Safe.Clean(command), ExitCode = -1 };
            Process p = new Process();
            p.StartInfo.FileName = Config.Python;
            p.StartInfo.Arguments = "\"" + Config.Board + "\" --command " + command + " --payload -";
            p.StartInfo.WorkingDirectory = Config.Root;
            p.StartInfo.UseShellExecute = false;
            p.StartInfo.CreateNoWindow = true;
            if (Config.Home.Length == 0)
            {
                p.StartInfo.EnvironmentVariables.Remove("EXITBOARD_HOME");
                p.StartInfo.EnvironmentVariables["EXITBOARD_INSTANCE"] = "legacy";
            }
            else
            {
                p.StartInfo.EnvironmentVariables["EXITBOARD_HOME"] = Config.Home;
                p.StartInfo.EnvironmentVariables.Remove("EXITBOARD_INSTANCE");
            }
            p.StartInfo.RedirectStandardInput = true;
            p.StartInfo.RedirectStandardOutput = true;
            p.StartInfo.RedirectStandardError = true;
            // .NET Framework 4.0 has no StandardInputEncoding property; Python
            // receives UTF-8 JSON through the binary stream below.
            p.StartInfo.StandardOutputEncoding = Encoding.UTF8;
            p.StartInfo.StandardErrorEncoding = Encoding.UTF8;
            StringBuilder stdout = new StringBuilder();
            StringBuilder stderr = new StringBuilder();
            object outputLock = new object();
            object errorLock = new object();
            ManualResetEvent outDone = new ManualResetEvent(false);
            ManualResetEvent errDone = new ManualResetEvent(false);
            p.OutputDataReceived += delegate(object s, DataReceivedEventArgs e) {
                if (e.Data == null) outDone.Set(); else lock (outputLock) stdout.AppendLine(e.Data);
            };
            p.ErrorDataReceived += delegate(object s, DataReceivedEventArgs e) {
                if (e.Data == null) errDone.Set();
                else {
                    if (e.Data.StartsWith("PROGRESS ", StringComparison.Ordinal)) { if (progress != null) progress(Safe.Clean(e.Data)); }
                    else if (e.Data.StartsWith("NODE_EVENT ", StringComparison.Ordinal)) {
                        Dictionary<string, object> message;
                        try { message = Safe.Parse(e.Data.Substring(11)); }
                        catch (ArgumentException) { lock (errorLock) stderr.AppendLine("检测事件格式无效"); return; }
                        catch (InvalidOperationException) { lock (errorLock) stderr.AppendLine("检测事件格式无效"); return; }
                        if (nodeEvent != null) nodeEvent(message);
                    }
                    else lock (errorLock) stderr.AppendLine(e.Data);
                }
            };
            try
            {
                p.Start();
                current = p;
                // A Cancel that raced the start saw no process; honour it now.
                if (cancelled) KillTree(p);
                p.BeginOutputReadLine();
                p.BeginErrorReadLine();
                byte[] bytes = Encoding.UTF8.GetBytes(Safe.Serialize(payload));
                // Raw stdin keeps a console encoding preamble out of the JSON.
                Stream input = p.StandardInput.BaseStream;
                input.Write(bytes, 0, bytes.Length);
                input.Close();
                // edit / refresh-pool / emit / apply can all start an isolated core
                // and probe nodes serially, so they get the same long budget as test.
                // confirm may have to roll back an expired trial; both writes can
                // restart the core, so neither may be killed mid-transaction.
                bool longRunning = command == "test" || command == "fast-latency" || command == "refresh-ip" || command == "edit" || command == "refresh-pool"
                    || command == "emit" || command == "apply" || command == "trial-confirm" || command == "trial-rollback";
                int timeout = command == "live-groups" ? 10000 : command == "trial-status" ? 15000
                    : (longRunning ? 30 * 60 * 1000 : 3 * 60 * 1000);
                if (!p.WaitForExit(timeout))
                {
                    // Kill the whole tree: python's finally never runs after a hard
                    // kill, so the isolated verge-mihomo it started would be orphaned.
                    KillTree(p);
                    return new BackendResult { Error = "命令超时: " + Safe.Clean(command), ExitCode = -1 };
                }
                outDone.WaitOne(5000); errDone.WaitOne(5000);
                string output; string error;
                lock (outputLock) output = stdout.ToString();
                lock (errorLock) error = stderr.ToString();
                Dictionary<string, object> data;
                string trimmed = output.Trim();
                if (trimmed.Length == 0)
                    return new BackendResult { Error = "后端没有输出 (退出码 " + p.ExitCode + ")\r\n" + Safe.Clean(error), ExitCode = p.ExitCode };
                try { data = Safe.Parse(trimmed); }
                catch (Exception ex) { return new BackendResult { Error = "后端返回的 JSON 无效: " + Safe.Clean(ex.GetType().Name) + "\r\n" + Safe.Clean(error), ExitCode = p.ExitCode }; }
                // A reply without "ok" is a crash, not a business refusal.
                if (!data.ContainsKey("ok"))
                    return new BackendResult { Error = "后端返回缺少 ok 字段 (退出码 " + p.ExitCode + ")\r\n" + Safe.Clean(error), ExitCode = p.ExitCode };
                return new BackendResult { Data = data, Error = error.Trim(), ExitCode = p.ExitCode };
            }
            catch (Exception ex) { return new BackendResult { Error = "无法调用后端: " + Safe.Clean(ex.Message), ExitCode = -1 }; }
            finally { current = null; p.Dispose(); outDone.Close(); errDone.Close(); }
        }

        private static void KillTree(Process p)
        {
            try
            {
                ProcessStartInfo info = new ProcessStartInfo("taskkill", "/T /F /PID " + p.Id.ToString(CultureInfo.InvariantCulture));
                info.UseShellExecute = false; info.CreateNoWindow = true;
                using (Process killer = Process.Start(info)) { killer.WaitForExit(10000); }
            }
            catch { }
            try { if (!p.HasExited) p.Kill(); } catch { }
        }
    }

    internal sealed class NodeInfo
    {
        public string Label, Airport, Key, AirportName, Name, Display, Egress, Grade, Region;
        public string SearchText = "";
        public string MeasuredAt = "", LatencyAt = "", LatencyError = "", StatusText = "";
        public string EgressAt = "", EgressSource = "", EgressError = "", EgressSkippedAt = "";
        public string LastIp = "", LastIpAt = "", LastIpSource = "";
        public string CheckAt = "", CheckStatus = "", CheckError = "";
        public int Median, LatencyMs;
        public bool Present, Stale, HasConnectionSamples, UnifiedDelay;
    }


    [Serializable]
    internal sealed class DragInfo
    {
        public string Label;
        public int Pool;
        public int Position;
    }

    // WinForms normally scrolls an AutoScroll panel to whichever child takes
    // focus, and disabling the pool lists for every backend call moved focus,
    // which is how the column opened at 出口10 and jumped after each refresh.
    // Keeping the current offset makes the reader's position theirs alone.
    internal sealed class StablePanel : Panel
    {
        protected override Point ScrollToControl(Control activeControl) { return DisplayRectangle.Location; }

        // AutoScroll keeps the largest historical child extent after a maximized
        // window shrinks. That stale tail lets the last exit row scroll off-screen,
        // leaving a blank viewport. Rebase to this grid's actual content and clamp.
        public void SetContentExtent(int height)
        {
            int extent = Math.Max(Math.Max(0, height), ClientSize.Height);
            if (AutoScrollMinSize.Height != extent) AutoScrollMinSize = new Size(0, extent);
            PerformLayout();
            int max = Math.Max(0, extent - ClientSize.Height);
            int current = Math.Max(0, -AutoScrollPosition.Y);
            if (current > max) AutoScrollPosition = new Point(0, max);
        }
    }

    // Native LVS_EX_DOUBLEBUFFER (set from DoubleBuffered at handle creation): a cell
    // update repaints off-screen instead of erasing the rows to white first.
    internal sealed class BufferedListView : ListView
    {
        public BufferedListView() { DoubleBuffered = true; }
    }

    // One palette and one type scale for both windows. The first build mixed
    // literal ARGB triples into thirty call sites, so a color could only be
    // changed by grep.
    internal static class Ink
    {
        public static readonly Color Back = Color.FromArgb(243, 245, 248);
        public static readonly Color PanelBack = Config.IsNewUi ? Color.FromArgb(229, 240, 238) : Color.FromArgb(232, 237, 243);
        public static readonly Color Surface = Color.FromArgb(255, 255, 255);
        public static readonly Color SurfaceAlt = Color.FromArgb(247, 249, 252);
        public static readonly Color Line = Color.FromArgb(210, 217, 226);
        public static readonly Color Text = Color.FromArgb(31, 41, 55);
        public static readonly Color Muted = Color.FromArgb(91, 103, 120);
        public static readonly Color Accent = Config.IsNewUi ? Color.FromArgb(19, 104, 94) : Color.FromArgb(37, 99, 184);
        public static readonly Color AccentDark = Config.IsNewUi ? Color.FromArgb(11, 81, 73) : Color.FromArgb(28, 78, 148);
        public static readonly Color Good = Color.FromArgb(22, 115, 74);
        public static readonly Color Warn = Color.FromArgb(138, 90, 0);
        public static readonly Color Bad = Color.FromArgb(180, 35, 24);
        public static readonly Color Selected = Color.FromArgb(220, 235, 255);
        public static readonly Color Hover = Color.FromArgb(232, 241, 255);
        public static readonly Color WarnBack = Color.FromArgb(255, 244, 214);
        public static readonly Color GoodBack = Color.FromArgb(232, 245, 238);
        public static readonly Color BadBack = Color.FromArgb(253, 236, 236);
        public static readonly Color LogBack = Color.FromArgb(248, 250, 252);
        public static readonly Color NowBack = Color.FromArgb(243, 232, 255);
        public static readonly Color NowInk = Color.FromArgb(109, 40, 217);
        public const string Face = "Microsoft YaHei UI";
        public const float Size = 10.5f;
        public static Font Ui() { return new Font(Face, Size); }
        public static Font Ui(float size) { return new Font(Face, size); }
        public static Font Ui(float size, FontStyle style) { return new Font(Face, size, style); }
    }


    internal sealed partial class MainForm : Form, IMessageFilter
    {
        private Button latencyRefreshButton, latencyStopButton, airportLatencyButton;
        private ComboBox latencyInterval;
        private Label latencyStatus;
        private readonly System.Windows.Forms.Timer latencyTimer = new System.Windows.Forms.Timer();
        private readonly int[] latencyMinutes = new int[] { 0, 1, 5, 15, 30 };
        private Backend latencyBackend;
        private readonly ManualResetEvent latencyIdle = new ManualResetEvent(true);
        private List<NodeInfo> latencyWork;
        private int latencyDone, latencyGeneration;
        private bool quickOnly, refreshingIps;
        private int quickCount;
        private bool latencyRound, latencyAutomatic, latencyStopped, latencyInitialized, latencyClosing;
        private DateTime latencyDue = DateTime.MaxValue;
        private string latencyLast = "尚未刷新";
        private bool latencyClosePending;
        private readonly Color Back = Ink.Back;
        private readonly Color PanelBack = Ink.PanelBack;
        private readonly Color Surface = Ink.Surface;
        private readonly Color SurfaceAlt = Ink.SurfaceAlt;
        private readonly Color Line = Ink.Line;
        private readonly Color TextColor = Ink.Text;
        private readonly Color Muted = Ink.Muted;
        private readonly Color Accent = Ink.Accent;
        private readonly Color Good = Ink.Good;
        private readonly Color Warn = Ink.Warn;
        private readonly Color Bad = Ink.Bad;
        private readonly Color Selected = Ink.Selected;
        private Label changes, statusLine, statInventory, statSlots, statCheck, statShared;
        private StablePanel poolScroll;
        private bool poolLayoutPending;
        private TableLayoutPanel poolGrid;
        private FlowLayoutPanel poolActions;
        private Label libraryHeading;
        private readonly System.Windows.Forms.Timer filterDelay = new System.Windows.Forms.Timer { Interval = 90 };
        private Panel notice, logPanel;
        private Button refreshButton, syncButton, resetButton, removeButton, testSelectedButton, qualitySelectedButton, testAllButton, qualityAllButton, refreshPoolButton, emitButton, applyButton, logToggle;
        private TextBox search, log;
        private ComboBox airport, region;
        private CheckBox onlyAvailable, onlyUnused;
        private ListView library;
        private readonly List<ExitCard> cards = new List<ExitCard>();
        private readonly Font cardHeadingFont = Ink.Ui(11f, FontStyle.Bold);
        private readonly Font poolActionFont = Ink.Ui(12f, FontStyle.Regular);
        private readonly Font poolPrimaryFont = Ink.Ui(12.5f, FontStyle.Bold);
        private ContextMenuStrip poolMenu;
        private readonly Dictionary<ListView, ImageList> poolRowImages = new Dictionary<ListView, ImageList>();
        private readonly Dictionary<ListView, int> poolBaseItemHeights = new Dictionary<ListView, int>();
        private readonly ToolTip tips = new ToolTip();
        // IP pills report only duplicate addresses within this instance's draft.
        private enum IpMark { Unique, Unknown, Failed, Shared }
        private Dictionary<string, NodeInfo> nodes = new Dictionary<string, NodeInfo>(StringComparer.Ordinal);
        private readonly Dictionary<ListView, int[]> columnWeights = new Dictionary<ListView, int[]>();
        private List<List<string>> draft = new List<List<string>>();
        // The first two cells differ by list. Name and measurement cells share one layout;
        // the stable node label lives in ListViewItem.Tag, never in a display column.
        private const int NodeNameColumn = 2, LatencyColumn = 3, IpColumn = 4, IpStatusColumn = 5, QualityColumn = 6;
        // Library sort: which column and which direction. Sorting is what makes
        // "test a whole region, then take the best" a two-click job instead of
        // reading 130 rows, so it lives next to the filters rather than in the
        // node name string.
        private int sortColumn = LatencyColumn;
        private bool sortDescending;
        private string draftRevision = "";
        private bool draftSaved = true, validationOk, busy, closingAllowed;
        // An edit made while the backend is busy still has to reach disk. The
        // flag remembers it and SetBusy flushes it, so "自动保存" never quietly
        // means "saved everything except the last drag".
        private bool draftSavePending;
        // The batch test in flight, if any, and whether a confirmed close waits
        // for it to stop. Only batch tests can be cancelled.
        private Backend batchBackend;
        private bool closeAfterCancel;
        // Set while a dropdown is being refilled. Assigning SelectedIndex raises
        // SelectedIndexChanged, and letting that rebuild 345 rows mid-refill was
        // one of the redundant repaints behind the flicker.
        private bool fillingChoices;
        private int selectedPool = -1;
        private int dpi = 96;
        // Device pixels for a logical size. The process is DPI-aware, so every
        // hand-picked pixel constant has to pass through here.
        private int Px(int logical) { return logical * dpi / 96; }
        // The pool cards live on an AutoScroll panel, but every pixel of it
        // is covered by a ListView. WM_MOUSEWHEEL goes to the focused control,
        // and a ListView holding 4 rows in a 6-row card has no scrollbar, so it
        // swallowed the notch and the panel never scrolled: the lower exits were
        // unreachable by wheel. A filter runs before dispatch, so the wheel works
        // wherever the pointer sits over the panel, focus be damned.
        private const int WM_MOUSEWHEEL = 0x020A;
        public bool PreFilterMessage(ref Message m)
        {
            if (m.Msg != WM_MOUSEWHEEL) return false;
            Panel target = poolScroll;
            if (target == null || !target.IsHandleCreated || !target.Visible) return false;
            // Only while the pointer is over the pool column; the node library
            // keeps its own wheel behaviour.
            if (!target.RectangleToScreen(target.ClientRectangle).Contains(Cursor.Position)) return false;
            int delta = (short)(((long)m.WParam >> 16) & 0xFFFF);
            if (delta == 0) return false;
            int lines = SystemInformation.MouseWheelScrollLines;
            if (lines <= 0) lines = 3;
            int step = delta * lines * (Font.Height + Px(9)) / 120;
            int limit = Math.Max(0, target.DisplayRectangle.Height - target.ClientSize.Height);
            int offset = Math.Max(0, Math.Min(limit, -target.AutoScrollPosition.Y - step));
            target.AutoScrollPosition = new Point(0, offset);
            return true;
        }

        private int LoadLatencyInterval()
        {
            try {
                string path = Path.Combine(Config.Var, "desktop-ui.json");
                if (File.Exists(path)) {
                    Dictionary<string, object> settings = Safe.Parse(File.ReadAllText(path, Encoding.UTF8));
                    if (settings.ContainsKey("latency_minutes")) {
                        int index = Array.IndexOf(latencyMinutes, Safe.GetInt(settings, "latency_minutes")); if (index >= 0) return index;
                    }
                }
            } catch { }
            return Config.IsNewUi ? 0 : 2;
        }
        private void SaveLatencyInterval()
        {
            try {
                Directory.CreateDirectory(Config.Var);
                File.WriteAllText(Path.Combine(Config.Var, "desktop-ui.json"), Safe.Serialize(new Dictionary<string, object> { { "latency_minutes", latencyMinutes[latencyInterval.SelectedIndex] } }), new UTF8Encoding(false));
            } catch (Exception ex) { AppendLog("刷新间隔保存失败: " + Safe.Clean(ex.Message)); }
        }
        // Which sample the display reads: the lightweight latency result or the
        // full admission-test median. The one with the NEWER timestamp wins, so a
        // recently refreshed latency never hides a fresher full-test verdict, and
        // a newer full-test failure (median missing) must not fall back to an
        // older lightweight success either. Sort and tooltip use the same rule.
        private static bool NewestIsLatency(NodeInfo n)
        {
            if (n.LatencyAt.Length == 0) return false;
            if (n.MeasuredAt.Length == 0) return true;
            DateTimeOffset latency, measured;
            bool parseLatency = DateTimeOffset.TryParse(n.LatencyAt, CultureInfo.InvariantCulture, DateTimeStyles.None, out latency);
            bool parseMeasured = DateTimeOffset.TryParse(n.MeasuredAt, CultureInfo.InvariantCulture, DateTimeStyles.None, out measured);
            if (!parseLatency) return false;
            if (!parseMeasured) return true;
            return latency >= measured;
        }
        private static int DisplayLatency(NodeInfo n) { return NewestIsLatency(n) ? n.LatencyMs : n.Median; }
        // Probe priority is independent of the library's current sort and selection order.
        private static int CompareProbePriority(NodeInfo a, NodeInfo b)
        {
            int x = DisplayLatency(a), y = DisplayLatency(b);
            if ((x > 0) != (y > 0)) return x > 0 ? -1 : 1;
            return x > 0 && x != y ? x.CompareTo(y) : string.CompareOrdinal(a.Label, b.Label);
        }
        private static string LatencyText(NodeInfo n)
        {
            if (NewestIsLatency(n))
            {
                if (n.LatencyMs > 0) return n.LatencyMs.ToString(CultureInfo.InvariantCulture);
                return n.LatencyError.IndexOf("超时", StringComparison.Ordinal) >= 0 || n.LatencyError.IndexOf("timeout", StringComparison.OrdinalIgnoreCase) >= 0 ? "超时" : "失败";
            }
            if (n.Median > 0)
                return n.Median.ToString(CultureInfo.InvariantCulture) + (n.MeasuredAt.Length == 0 ? " (历史)" : "");
            if (n.MeasuredAt.Length == 0 && !n.HasConnectionSamples) return "未测";
            return "失败";
        }
        private static string TestTime(string stamp)
        {
            DateTimeOffset time;
            return DateTimeOffset.TryParse(stamp, CultureInfo.InvariantCulture, DateTimeStyles.None, out time)
                ? time.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) : stamp;
        }
        private static string LatencyDetail(NodeInfo n)
        {
            if (NewestIsLatency(n))
                return (n.UnifiedDelay ? "统一延迟（Cloudflare 204）：" : "单次连接测速：") + (n.LatencyMs > 0 ? n.LatencyMs + " ms" : LatencyText(n)) + " · " + TestTime(n.LatencyAt)
                    + (n.LatencyError.Length > 0 ? "（" + n.LatencyError + "）" : "");
            if (n.Median > 0)
                return "连接延迟中位数：" + n.Median + " ms · " + (n.MeasuredAt.Length > 0 ? TestTime(n.MeasuredAt) : "时间未知");
            if (n.MeasuredAt.Length == 0 && !n.HasConnectionSamples) return "延迟未测";
            return "连接测试无应答 · " + (n.MeasuredAt.Length > 0 ? TestTime(n.MeasuredAt) : "时间未知");
        }
        private void PostLatency(MethodInvoker action)
        {
            if (latencyClosing || IsDisposed || !IsHandleCreated) return;
            try { BeginInvoke((MethodInvoker)delegate { if (!latencyClosing && !IsDisposed) action(); }); }
            catch (InvalidOperationException) { }
        }
        private void ScheduleLatency()
        {
            int minutes = latencyMinutes[latencyInterval.SelectedIndex];
            latencyDue = minutes > 0 && !latencyStopped ? DateTime.UtcNow.AddMinutes(minutes) : DateTime.MaxValue;
        }
        private void RefreshInventoryForLatency(bool automatic)
        {
            if (busy || !draftSaved || draftSavePending || !latencyInitialized || latencyClosing || latencyClosePending || latencyRound || latencyBackend != null) return;
            if (automatic && (!Visible || WindowState == FormWindowState.Minimized)) return;
            latencyDue = DateTime.MaxValue;
            RunCommand("state", Empty(), delegate(Dictionary<string, object> data) {
                HandleState(data);
                StartLatencyRound(automatic);
            }, ScheduleLatency, "正在同步订阅与草稿");
        }
        private void TestAirportLatency()
        {
            if (!CanQuickTest()) return;
            if (filterDelay.Enabled) { filterDelay.Stop(); RefreshLibrary(); }
            List<NodeInfo> work = FilteredNodes();
            if (work.Count == 0) { latencyStatus.Text = "当前筛选没有可测节点"; return; }
            // The generation changes now. PumpLatency waits for the old child to exit.
            Backend previous = latencyBackend;
            if (latencyRound) {
                foreach (string label in latencyChecks.Entries.Keys) visibleProbes.Remove(label);
                FinishProbeRound(latencyChecks, true);
            }
            StartLatencyRound(false, work);
            if (previous != null) ThreadPool.QueueUserWorkItem(delegate { previous.Cancel(); });
        }
        private List<NodeInfo> FilteredNodes()
        {
            return library.Items.Cast<ListViewItem>().Select(item => nodes[(string)item.Tag])
                .Where(n => n.Present && !n.Stale).ToList();
        }
        private bool CanQuickTest()
        {
            return latencyInitialized && !busy && !draftSavePending && draftSaved && !latencyClosing && !latencyClosePending
                && quickCount > 0 && (!latencyRound || !quickOnly);
        }
        private void StartLatencyRound(bool automatic, List<NodeInfo> filtered = null)
        {
            quickOnly = filtered != null; refreshingIps = false;
            latencyStopped = false; latencyAutomatic = automatic; latencyDone = 0;
            latencyWork = filtered ?? (Config.IsNewUi && !automatic ? FilteredNodes()
                : nodes.Values.Where(n => n.Present && !n.Stale).ToList());
            latencyWork.Sort(CompareProbePriority);
            if (Config.IsNewUi && automatic) {
                var shown = new HashSet<string>(library.Items.Cast<ListViewItem>().Select(item => (string)item.Tag));
                if (shown.Count > 0 && shown.Count < latencyWork.Count)
                    latencyWork = latencyWork.OrderByDescending(n => shown.Contains(n.Label)).ToList();
            }
            latencyGeneration++; latencyRound = true; latencyDue = DateTime.MaxValue;
            latencyChecks = BeginProbeRound(latencyWork.Select(n => n.Label), Config.IsNewUi);
            latencyStatus.Text = ProbeProgress(latencyChecks, "检测中");
            PumpLatency();
        }
        private Backend PauseLatencyForOperation()
        {
            // Invalidate queued callbacks before foreground state/edit can replace
            // node identities. An interrupted batch remains queued for resumption.
            latencyGeneration++;
            if (latencyChecks != null && !latencyChecks.Closed) {
                foreach (NodeProbe probe in latencyChecks.Entries.Values)
                    if (probe.Phase == ProbePhase.Running) probe.Phase = ProbePhase.Waiting;
                RefreshProbeCells();
            }
            return latencyBackend;
        }
        private void StopCurrentTest()
        {
            if (Config.IsNewUi && batchBackend != null) {
                Backend runningBatch = batchBackend;
                ShowProgress("正在停止检测");
                AppendLog("正在停止当前检测，已完成节点的记录会保留。");
                ThreadPool.QueueUserWorkItem(delegate { runningBatch.Cancel(); });
                return;
            }
            StopLatencyRound();
        }
        private void StopLatencyRound()
        {
            latencyGeneration++; latencyStopped = true; latencyRound = false; latencyDue = DateTime.MaxValue;
            FinishProbeRound(latencyChecks, true);
            latencyStatus.Text = ProbeProgress(latencyChecks, "已停止");
            Backend running = latencyBackend;
            if (running != null) ThreadPool.QueueUserWorkItem(delegate { running.Cancel(); });
        }
        private void PumpLatency()
        {
            if (latencyClosing || latencyClosePending || !latencyInitialized) return;
            if (airportLatencyButton != null) airportLatencyButton.Enabled = CanQuickTest();
            latencyRefreshButton.Enabled = !busy && draftSaved && !latencyRound && latencyBackend == null && (!Config.IsNewUi || quickCount > 0);
            latencyStopButton.Enabled = (Config.IsNewUi && batchBackend != null) || latencyRound || latencyBackend != null || latencyDue != DateTime.MaxValue;
            if (latencyBackend != null) return;
            if (!latencyRound) {
                if (!busy && !latencyStopped && DateTime.UtcNow >= latencyDue) RefreshInventoryForLatency(true);
                return;
            }
            if (busy || draftSavePending || !Visible || WindowState == FormWindowState.Minimized) {
                latencyStatus.Text = ProbeProgress(latencyChecks, "已暂停") + " / " + latencyLast; return;
            }
            if (latencyDone >= latencyWork.Count && latencyChecks.LatencyOnly && !quickOnly) {
                // Only follow up samples returned by this round, on the same endpoint.
                FinishProbeRound(latencyChecks, false);
                latencyWork = latencyWork.Where(n => {
                    NodeInfo current;
                    return nodes.TryGetValue(n.Label, out current) && current.Airport == n.Airport && current.Key == n.Key
                        && current.Present && !current.Stale && latencyChecks.Entries[n.Label].SampleAt != ""
                        && latencyChecks.Entries[n.Label].SampleAt == current.LatencyAt && NewestIsLatency(current);
                }).Select(n => nodes[n.Label]).ToList();
                latencyWork.Sort(CompareProbePriority);
                refreshingIps = true; latencyDone = 0;
                ProbeRound delays = latencyChecks;
                latencyChecks = BeginProbeRound(latencyWork.Select(n => n.Label));
                foreach (var pair in latencyChecks.Entries) pair.Value.SampleAt = delays.Entries[pair.Key].SampleAt;
            }
            if (latencyDone >= latencyWork.Count) {
                latencyRound = false;
                DateTime finished = DateTime.Now;
                latencyLast = "最近完成 " + finished.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
                FinishProbeRound(latencyChecks, false);
                latencyStatus.Text = Config.IsNewUi ? ProbeProgress(latencyChecks, quickOnly ? "快测" : "已刷新") + " · " + finished.ToString("HH:mm", CultureInfo.InvariantCulture)
                    : ProbeProgress(latencyChecks, "本轮结束") + " / " + latencyLast;
                ScheduleLatency(); PumpLatency(); return;
            }
            List<string> labels = new List<string>(); Dictionary<string, object> expected = new Dictionary<string, object>(StringComparer.Ordinal);
            int count = Math.Min(latencyChecks.LatencyOnly ? 200 : 8, latencyWork.Count - latencyDone);
            for (int i = 0; i < count; i++) {
                NodeInfo old = latencyWork[latencyDone + i], current;
                if (!nodes.TryGetValue(old.Label, out current) || !current.Present || current.Stale || current.Airport != old.Airport || current.Key != old.Key) continue;
                NodeProbe probe = latencyChecks.Entries[current.Label], visible;
                if (probe.Phase == ProbePhase.Done) continue;
                if (visibleProbes.TryGetValue(current.Label, out visible) && visible != probe
                    && current.CheckAt.Length > 0 && StampAtLeast(current.CheckAt, probe.StartedAt)) {
                    probe.Phase = ProbePhase.Done; latencyChecks.Completed++; continue;
                }
                var identity = new Dictionary<string, object> { { "airport", current.Airport }, { "key", current.Key } };
                if (refreshingIps) {
                    if (current.LatencyAt != probe.SampleAt || !NewestIsLatency(current)) continue;
                    identity["latency_at"] = probe.SampleAt;
                }
                visibleProbes[current.Label] = probe;
                labels.Add(current.Label); expected[current.Label] = identity;
            }
            if (labels.Count == 0) { latencyDone += count; return; }
            int generation = latencyGeneration;
            Backend backend = new Backend(); latencyBackend = backend; latencyIdle.Reset();
            ProbeRound checks = latencyChecks;
            string command = checks.LatencyOnly ? "fast-latency" : refreshingIps ? "refresh-ip" : "latency";
            latencyStatus.Text = ProbeProgress(checks, "检测中");
            Thread worker = new Thread(delegate() {
                BackendResult result;
                try { result = backend.Run(command,
                    new Dictionary<string, object> { { "labels", labels.ToArray() }, { "expected_nodes", expected },
                        { "with_ip", !checks.LatencyOnly }, { "stream_events", true } }, null,
                    delegate(Dictionary<string, object> message) { PostLatency(delegate { if (generation == latencyGeneration && !backend.Cancelled) HandleProbeEvent(checks, message); }); }); }
                catch (Exception ex) { result = new BackendResult { Error = Safe.Clean(ex.Message), ExitCode = -1 }; }
                finally { latencyIdle.Set(); }
                PostLatency(delegate {
                    if (latencyBackend == backend) latencyBackend = null;
                    if (latencyClosePending) { Close(); return; }
                    if (generation != latencyGeneration || backend.Cancelled) {
                        if (latencyStopped && !latencyRound && !busy && batchBackend == null) ReloadTestState();
                        else if (latencyRound && !busy) PumpLatency();
                        return;
                    }
                    HandleProbeReply(checks, result.Data, labels);
                    if (result.Data != null) LogMessages(result.Data);
                    if (result.Data == null || !Safe.GetBool(result.Data, "ok")) {
                        latencyRound = false; FinishProbeRound(checks, false); ScheduleLatency();
                        string reason = result.Data == null ? Safe.RedactLinks(result.Error ?? "后端没有返回结果") : Safe.JoinArray(result.Data, "errors");
                        latencyStatus.Text = ProbeProgress(checks, "检测已停止") + (reason.Length > 0 ? " · " + reason : "");
                        AppendLog(latencyStatus.Text);
                        return;
                    }
                    latencyDone += count;
                    PumpLatency();
                });
            });
            worker.IsBackground = true; worker.Name = "latency-refresh"; worker.Start();
        }
        private sealed class LibraryLatencyComparer : IComparer
        {
            private readonly MainForm form;
            public LibraryLatencyComparer(MainForm owner) { form = owner; }
            public int Compare(object a, object b) {
                NodeInfo x, y;
                if (!form.nodes.TryGetValue((string)((ListViewItem)a).Tag, out x) || !form.nodes.TryGetValue((string)((ListViewItem)b).Tag, out y)) return 0;
                return form.CompareNodes(x, y);
            }
        }
        private static bool StampAtLeast(string incoming, string previous)
        {
            if (incoming == previous) return true;
            DateTimeOffset next, old;
            return DateTimeOffset.TryParse(incoming, CultureInfo.InvariantCulture, DateTimeStyles.None, out next)
                && (!DateTimeOffset.TryParse(previous, CultureInfo.InvariantCulture, DateTimeStyles.None, out old) || next >= old);
        }
        private static bool ReadLastSuccess(NodeInfo n, Dictionary<string, object> row)
        {
            string ip = Safe.GetString(row, "last_success_ip"), at = Safe.GetString(row, "last_success_at");
            if (ip.Length == 0 || (n.LastIp.Length > 0 && (at == n.LastIpAt || !StampAtLeast(at, n.LastIpAt)))) return false;
            n.LastIp = ip; n.LastIpAt = at; n.LastIpSource = Safe.GetString(row, "last_success_source");
            return true;
        }
        private static bool MergeIpObservation(NodeInfo n, Dictionary<string, object> row)
        {
            if (!row.ContainsKey("egress")) return false;
            string at = Safe.GetString(row, "egress_at"), skipped = Safe.GetString(row, "egress_skipped_at");
            bool changed = ReadLastSuccess(n, row);
            if (StampAtLeast(at, n.EgressAt)) {
                string ip = Safe.GetString(row, "egress").Trim(), error = Safe.GetString(row, "egress_error"), source = Safe.GetString(row, "egress_source");
                changed |= n.Egress != ip || n.EgressAt != at || n.EgressError != error || n.EgressSource != source;
                n.Egress = ip; n.EgressAt = at; n.EgressError = error; n.EgressSource = source;
            }
            if (skipped.Length > 0 && StampAtLeast(skipped, n.EgressSkippedAt) && StampAtLeast(skipped, n.EgressAt)) {
                changed |= n.EgressSkippedAt != skipped; n.EgressSkippedAt = skipped;
            } else if (n.EgressSkippedAt.Length > 0 && StampAtLeast(n.EgressAt, n.EgressSkippedAt)) {
                n.EgressSkippedAt = ""; changed = true;
            }
            if (changed) n.SearchText = string.Join(" ", n.Label, n.AirportName, n.Region, n.Display, n.Name, n.LastIp);
            return changed;
        }
        private void MergeLatencyResults(Dictionary<string, object> data)
        {
            HashSet<string> changed = new HashSet<string>(StringComparer.Ordinal);
            bool observationChanged = false;
            foreach (object value in Safe.GetArray(data, "results")) {
                Dictionary<string, object> row = value as Dictionary<string, object>; NodeInfo n;
                string label = Safe.GetString(row, "label"), stamp = Safe.GetString(row, "latency_at");
                if (!nodes.TryGetValue(label, out n) || n.Airport != Safe.GetString(row, "airport") || n.Key != Safe.GetString(row, "key")) continue;
                changed.Add(label);
                string measuredAt = Safe.GetString(row, "measured_at");
                if (row.ContainsKey("measured_at") && StampAtLeast(measuredAt, n.MeasuredAt)) {
                    n.MeasuredAt = measuredAt; n.Median = Safe.GetInt(row, "median");
                    n.HasConnectionSamples = row.ContainsKey("ok") && row["ok"] != null;
                    if (row.ContainsKey("quality_grade")) n.Grade = Safe.GetString(row, "quality_grade");
                }
                string checkAt = Safe.GetString(row, "check_at");
                if (row.ContainsKey("check_at") && StampAtLeast(checkAt, n.CheckAt)) {
                    n.CheckAt = checkAt; n.CheckStatus = Safe.GetString(row, "check_status"); n.CheckError = Safe.GetString(row, "check_error");
                }
                DateTimeOffset incoming;
                if (DateTimeOffset.TryParse(stamp, CultureInfo.InvariantCulture, DateTimeStyles.None, out incoming) && StampAtLeast(stamp, n.LatencyAt)) {
                    n.LatencyAt = stamp; n.LatencyMs = Safe.GetInt(row, "latency_ms"); n.LatencyError = Safe.GetString(row, "latency_error"); changed.Add(label);
                    n.UnifiedDelay = Safe.GetBool(row, "unified_delay");
                    latencyLast = "最近更新 " + incoming.ToLocalTime().ToString("HH:mm:ss", CultureInfo.InvariantCulture);
                }
                observationChanged |= MergeIpObservation(n, row);
            }
            if (changed.Count == 0) return;
            bool peersChanged = UpdateDraftEvidence(changed);
            // Only a node entering or leaving the current search needs a rebuild.
            if (search.Text.Trim().Length > 0 && observationChanged && LibraryMembershipChanged(changed)) RefreshLibrary();
            else {
                // In place: rows keep their positions while results stream in; the round
                // ends with one re-sort (SettleLibraryOrder).
                foreach (ListViewItem item in library.Items) {
                    string label = item.Tag as string; if (label == null || (!peersChanged && !changed.Contains(label))) continue;
                    SetMeasuredCells(item, nodes[label], false);
                }
                if (sortColumn >= LatencyColumn) librarySortPending = true;
            }
            foreach (ExitCard card in cards)
                foreach (ListViewItem item in card.Members.Items) {
                    string label = item.Tag as string; NodeInfo n;
                    if (label == null || (!peersChanged && !changed.Contains(label)) || !nodes.TryGetValue(label, out n)) continue;
                    SetMeasuredCells(item, n, true);
                }
            if (peersChanged) ApplyStats();
        }

        public MainForm()
        {
            Text = Config.Title; MinimumSize = new Size(1040, 700); Size = new Size(1400, 900); StartPosition = FormStartPosition.CenterScreen; WindowState = FormWindowState.Maximized;
            AutoScaleMode = AutoScaleMode.Dpi;
            using (Graphics g = CreateGraphics()) dpi = (int)g.DpiX;
            Padding = new Padding(Px(8), Px(4), Px(8), Px(4));
            Font = Ink.Ui(); BackColor = Back; ForeColor = TextColor;
            Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
            tips.AutoPopDelay = 30000; tips.InitialDelay = 300; tips.ReshowDelay = 100;
            if (Config.IsNewUi) {
                KeyPreview = true;
                KeyDown += delegate(object o, KeyEventArgs k) {
                    if (k.Control && k.KeyCode == Keys.F && search.Visible) { search.Focus(); search.SelectAll(); k.SuppressKeyPress = true; }
                    else if (k.KeyCode == Keys.Escape && search.Focused) { search.Clear(); k.SuppressKeyPress = true; }
                };
                filterDelay.Tick += delegate { filterDelay.Stop(); RefreshLibrary(); };
            }
            FormClosed += delegate { filterDelay.Dispose(); if (trialBackend != null) { Backend running = trialBackend; ThreadPool.QueueUserWorkItem(delegate { running.Cancel(); }); } };
            BuildUi(); Shown += delegate { RunCommand("state", new Dictionary<string, object>(), HandleState, "正在读取池状态"); };
            latencyTimer.Interval = 500;
            latencyTimer.Tick += delegate { PumpLatency(); PollLiveIfDue(); TickTrial(); };
            latencyTimer.Start();
            FormClosing += OnClosing;
            Application.AddMessageFilter(this);
            FormClosed += delegate { latencyClosing = true; latencyTimer.Stop(); latencyTimer.Dispose(); tips.Dispose(); cardHeadingFont.Dispose(); poolActionFont.Dispose(); poolPrimaryFont.Dispose(); poolMenu.Dispose(); Application.RemoveMessageFilter(this); };
        }
        private void BuildUi()
        {
            BuildPoolMenu();
            refreshButton = MakeButton("刷新", delegate { RunCommand("state", Empty(), HandleState, "正在刷新机场与节点"); });
            tips.SetToolTip(refreshButton, "重读列表和已保存的结果。要重新检测节点，请点右侧「刷新延迟/IP」。");
            statInventory = Chip("机场 - · 端点 -", Muted);
            statSlots = Chip("槽位 -", Muted);
            statCheck = Chip("校验 -", Muted);
            statShared = Chip("IP重复 -", Muted);
            statCheck.Cursor = Cursors.Hand; statCheck.Click += delegate { ShowLog(true); };
            statShared.Cursor = Cursors.Hand; statShared.Click += delegate { ShowLog(true); };
            removeButton = MakeButton("移除选中", delegate { RemoveSelected(); });
            resetButton = MakeButton("放弃草稿", delegate {
                if (MessageBox.Show(this, "放弃手动编排并恢复当前运行池? 同名节点的参数更新仍会自动跟随到草稿, 不会改变运行出口。", Config.Title, MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
                RunCommand("reset", Empty(), delegate(Dictionary<string, object> d) { draftSaved = true; AfterRefreshState(d); }, "正在放弃草稿");
            });
            // The button must perform a real refresh, not only fill missing proof.
            // The force flag is passed through the JSON command to the backend.
            refreshPoolButton = MakeButton("补测池内", delegate {
                RunCommand("refresh-pool", new Dictionary<string, object> { { "force", true } }, delegate(Dictionary<string, object> d) {
                    draftSaved = true; LogMessages(d); HandleState(d);
                }, ReloadTestState, "正在补测池内成员");
            });
            // emit may have measured members before validation refused; refresh so
            // the new numbers show up even on a refusal.
            emitButton = MakeButton("生成候选", delegate {
                RunCommand("emit", Empty(), delegate(Dictionary<string, object> d) {
                    AppendLog("候选已生成, 尚未发布"); RunCommand("state", Empty(), HandleState, "正在刷新池状态");
                }, ReloadTestState, "正在生成候选");
            });
            applyButton = MakeButton(Config.IsNewUi ? "发布到新出口" : "应用到 Clash", ApplyCandidate); MakePrimary(applyButton);
            // Statistics stay left; Windows logon registration stays right and
            // does not affect the pool or any running process.
            Label startupStatus = Chip("", Muted);
            startupStatus.Name = "StartupStatus"; startupStatus.AccessibleName = "Windows 登录自启状态";
            Button startupToggle = MakeButton("开启自启", null);
            startupToggle.Name = "StartupToggle"; startupToggle.AccessibleName = "Windows 登录自启开关";
            new DesktopStartup(Config.StartupName, Application.ExecutablePath, Config.IsNewUi ? "--instance new" : "", Config.Root).Bind(startupStatus, startupToggle);
            syncButton = MakeButton("同步登记", delegate { RunCommand("sync", Empty(), AfterRefreshState, "正在同步登记"); });
            Control[] statusActions = Config.IsNewUi ? new Control[] { syncButton, startupStatus, startupToggle } : new Control[] { startupStatus, startupToggle };
            TableLayoutPanel toolbar = Strip(new Control[] { refreshButton, statInventory, statSlots, statCheck, statShared }, statusActions);
            toolbar.Dock = DockStyle.Top; toolbar.Padding = new Padding(0, Px(2), 0, Px(2));

            if (!Config.IsNewUi) {
                notice = new Panel(); notice.Dock = DockStyle.Top; notice.BackColor = Ink.WarnBack; notice.Visible = false; notice.Padding = new Padding(Px(10), Px(2), Px(2), Px(2));
                changes = new Label(); changes.Dock = DockStyle.Fill; changes.ForeColor = Warn; changes.AutoEllipsis = true; changes.TextAlign = ContentAlignment.MiddleLeft;
                changes.Cursor = Cursors.Hand; changes.Click += delegate {
                    ShowLog(true);
                    foreach (string line in changesDetails) AppendLog("订阅变化 " + line);
                };
                syncButton.AutoSize = false; syncButton.Dock = DockStyle.Right;
                notice.Controls.Add(changes); notice.Controls.Add(syncButton);
            }

            SplitContainer split = new SplitContainer(); split.Dock = DockStyle.Fill; split.BackColor = Back; split.SplitterWidth = Px(6);
            split.Resize += delegate {
                int width = split.ClientSize.Width;
                if (width < Px(400)) return;
                int rightWidth = Math.Min(width - Px(240), Math.Max(Px(380), width * 36 / 100));
                split.SplitterDistance = width - rightWidth;
            };
            // Rebuild from backend state to represent every configured exit.
            poolScroll = new StablePanel(); poolScroll.Dock = DockStyle.Fill; poolScroll.AutoScroll = true; poolScroll.BackColor = Back;
            poolGrid = new TableLayoutPanel { Dock = DockStyle.Top, BackColor = Back, Margin = Padding.Empty, Height = 0 };
            poolGrid.ColumnCount = 2;
            poolGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50)); poolGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
            poolScroll.Controls.Add(poolGrid);
            // Keep actions in a fixed footer; only the exit-card area scrolls.
            poolActions = new FlowLayoutPanel { Dock = DockStyle.Bottom, BackColor = Back, WrapContents = !Config.IsNewUi, AutoSize = !Config.IsNewUi, AutoSizeMode = AutoSizeMode.GrowAndShrink };
            poolActions.Padding = new Padding(Px(8), Px(3), Px(8), Px(3));
            if (Config.IsNewUi) poolActions.Height = Px(72);
            if (Config.IsNewUi) {
                addExitButton = MakeButton("新增出口", delegate { AddExit(); });
                tips.SetToolTip(addExitButton, "在草稿末尾新增一个空出口；加入节点并发布后才生效。");
            }
            Control[] poolButtons = Config.IsNewUi ? new Control[] { addExitButton, removeButton, resetButton, refreshPoolButton } : new Control[] { removeButton, resetButton, refreshPoolButton };
            Control[] productionButtons = new Control[] { emitButton, applyButton };
            foreach (Control c in poolButtons) c.Margin = new Padding(Px(3), 0, Px(3), 0);
            foreach (Control c in productionButtons) c.Margin = new Padding(Px(6), 0, Px(6), 0);
            poolActions.Controls.AddRange(poolButtons);
            poolActions.Controls.AddRange(productionButtons);
            split.Panel1.Controls.Add(poolScroll); split.Panel1.Controls.Add(poolActions);
            if (Config.IsNewUi) {
                split.Panel1.Resize += delegate { QueuePoolLayout(); };
                poolScroll.ClientSizeChanged += delegate { QueuePoolLayout(); };
            }

            Panel right = new Panel(); right.Dock = DockStyle.Fill; right.BackColor = Back; right.Padding = new Padding(Px(4), 0, 0, 0);
            search = new TextBox(); search.Dock = DockStyle.Top; search.BackColor = Surface; search.ForeColor = TextColor; search.BorderStyle = BorderStyle.FixedSingle;
            search.TextChanged += delegate { if (Config.IsNewUi) { filterDelay.Stop(); filterDelay.Start(); } else RefreshLibrary(); };
            search.HandleCreated += delegate { Native.SetCueBanner(search, "搜索 标签 / 机场 / 地区 / 节点名 / IP"); };
            Panel searchBox = new Panel(); searchBox.Dock = DockStyle.Top; searchBox.BackColor = Back; searchBox.Padding = new Padding(0, Px(2), 0, Px(2));
            searchBox.Controls.Add(search);
            airport = MakeChoiceBox(); airport.SelectedIndexChanged += delegate { if (!fillingChoices) RefreshLibrary(); };
            region = MakeChoiceBox(); region.SelectedIndexChanged += delegate { if (!fillingChoices) RefreshLibrary(); };
            // Both checkboxes hide rows, so they change what each dropdown entry
            // is worth: refill the entries, then rebuild the list.
            onlyAvailable = new CheckBox(); onlyAvailable.Text = "仅可用"; onlyAvailable.Checked = true; onlyAvailable.AutoSize = true; onlyAvailable.CheckedChanged += delegate { FillAirports(); FillRegions(); RefreshLibrary(); };
            onlyUnused = new CheckBox(); onlyUnused.Text = "仅未分配"; onlyUnused.AutoSize = true; onlyUnused.CheckedChanged += delegate { FillAirports(); FillRegions(); RefreshLibrary(); };
            tips.SetToolTip(onlyUnused, "按节点标签隐藏已加入草稿的成员；不同节点即使 IP 相同也会保留，并在 IP 状态中提示重复。");
            FlowLayoutPanel filterRow = new FlowLayoutPanel(); filterRow.Dock = DockStyle.Top; filterRow.AutoSize = true; filterRow.AutoSizeMode = AutoSizeMode.GrowAndShrink; filterRow.WrapContents = true; filterRow.BackColor = Back;
            filterRow.Controls.AddRange(new Control[] { airport, region, onlyAvailable, onlyUnused });
            library = MakeList(new string[] { "机场", "地区", "节点名", "延迟", "上次成功 IP", "IP 状态", "质量" },
                Config.IsNewUi ? new int[] { 68, 54, 158, 58, 132, 82, 50 } : new int[] { 68, 54, 166, 56, 136, 82, 40 });
            library.Dock = DockStyle.Fill; library.MultiSelect = true; library.ItemDrag += LibraryDrag; library.SelectedIndexChanged += delegate { UpdateButtons(); };
            // Only this list sorts: the pool cards carry a meaningful order
            // (fastest first, which is failover priority) that must not be
            // reshuffled by a stray header click.
            library.HeaderStyle = ColumnHeaderStyle.Clickable; library.ColumnClick += SortLibrary;
            testSelectedButton = MakeButton("测选中延迟/IP", delegate { TestLibrarySelected(false); }); qualitySelectedButton = MakeButton("测选中 IP/质量", delegate { TestLibrarySelected(true); });
            testAllButton = MakeButton("全量测延迟/IP", delegate { TestAll(false); }); qualityAllButton = MakeButton("全量测 IP/质量", delegate { TestAll(true); });
            latencyRefreshButton = MakeButton("刷新延迟/IP", delegate { RefreshInventoryForLatency(false); });
            tips.SetToolTip(latencyRefreshButton, Config.IsNewUi
                ? "刷新当前筛选的可用节点，先并发测延迟，再逐个查 IP。自动刷新覆盖全部节点，优先测当前筛选。"
                : "优先测已知延迟低的节点，未知排最后。有有效延迟就查该节点的 IP；只有查到地址才覆盖上次成功记录。");
            foreach (Button b in new Button[] { testSelectedButton, testAllButton }) tips.SetToolTip(b, "三次连接采样取中位数，再按延迟从低到高查询出口 IP。" + (Config.IsNewUi ? "与快测的统一延迟口径不同。" : ""));
            foreach (Button b in new Button[] { qualitySelectedButton, qualityAllButton }) tips.SetToolTip(b, "有有效连接样本就查出口 IP；三次采样全部通过后再评估站点质量。");
            latencyStopButton = MakeButton("停止", delegate { StopCurrentTest(); });
            latencyInterval = MakeChoiceBox(); latencyInterval.Width = Px(150);
            latencyInterval.Items.AddRange(new object[] { "自动刷新: 关闭", "自动刷新: 1分钟", "自动刷新: 5分钟", "自动刷新: 15分钟", "自动刷新: 30分钟" });
            latencyInterval.SelectedIndex = LoadLatencyInterval();
            latencyInterval.SelectedIndexChanged += delegate {
                SaveLatencyInterval(); latencyStopped = false;
                if (latencyInterval.SelectedIndex == 0 && latencyAutomatic) StopLatencyRound();
                else if (!latencyRound) ScheduleLatency();
            };
            latencyStatus = new Label { AutoSize = false, AutoEllipsis = true, TextAlign = ContentAlignment.MiddleLeft, ForeColor = Muted, Text = latencyLast };
            FlowLayoutPanel libraryActions = new FlowLayoutPanel(); libraryActions.Dock = DockStyle.Bottom; libraryActions.AutoSize = true; libraryActions.AutoSizeMode = AutoSizeMode.GrowAndShrink; libraryActions.WrapContents = true; libraryActions.BackColor = Back; libraryActions.Padding = new Padding(0, Px(2), 0, 0);
            libraryActions.Controls.AddRange(new Control[] { testSelectedButton, qualitySelectedButton, testAllButton, qualityAllButton, latencyRefreshButton, latencyStopButton, latencyInterval, latencyStatus });
            libraryActions.SetFlowBreak(qualityAllButton, true);
            right.Controls.Add(library); right.Controls.Add(filterRow); right.Controls.Add(searchBox); right.Controls.Add(libraryActions);
            split.Panel2.Controls.Add(right);

            // The status strip shows what is running, else the newest log line;
            // the full log folds open above it and is mirrored to var/desktop.log.
            logToggle = MakeButton("展开日志", delegate { ShowLog(!logPanel.Visible); });
            statusLine = new Label(); statusLine.Dock = DockStyle.Fill; statusLine.AutoEllipsis = true; statusLine.TextAlign = ContentAlignment.MiddleLeft; statusLine.ForeColor = TextColor; statusLine.Cursor = Cursors.Hand;
            statusLine.Click += delegate { ShowLog(!logPanel.Visible); };
            logToggle.AutoSize = false; logToggle.Dock = DockStyle.Right;
            Panel status = new Panel(); status.Dock = DockStyle.Bottom; status.BackColor = Back; status.Padding = new Padding(Px(4), Px(2), 0, 0);
            status.Controls.Add(statusLine); status.Controls.Add(logToggle);
            log = new TextBox(); log.Dock = DockStyle.Fill; log.Multiline = true; log.ReadOnly = true; log.ScrollBars = ScrollBars.Vertical; log.BackColor = Ink.LogBack; log.ForeColor = TextColor; log.BorderStyle = BorderStyle.FixedSingle;
            logPanel = new Panel(); logPanel.Dock = DockStyle.Bottom; logPanel.Height = Font.Height * 9 + Px(12); logPanel.Visible = false; logPanel.Padding = new Padding(0, Px(4), 0, 0);
            logPanel.Controls.Add(log);
            if (Config.IsNewUi) {
                Controls.Add(BuildWorkspace(split, toolbar));
                trialBar = BuildTrialBar();
                Controls.Add(trialBar);
            }
            else { Controls.Add(split); Controls.Add(notice); Controls.Add(toolbar); }
            Controls.Add(logPanel); Controls.Add(status);
            if (Config.IsNewUi) {
                Panel banner = new Panel { Dock = DockStyle.Top, Height = Font.Height * 2 + Px(12), BackColor = Color.FromArgb(22, 58, 63), Padding = new Padding(Px(12), 0, Px(12), 0) };
                Label heading = new Label { Text = "新出口工作台", Dock = DockStyle.Left, TextAlign = ContentAlignment.MiddleLeft, AutoSize = false, Width = Px(160), Font = Ink.Ui(15f, FontStyle.Bold), ForeColor = Color.White };
                Label scope = new Label { Text = "独立后台  /  编辑自动存草稿，发布后才改变新出口", Dock = DockStyle.Fill, AutoEllipsis = true, TextAlign = ContentAlignment.MiddleLeft, ForeColor = Color.FromArgb(218,239,233) };
                banner.Controls.Add(scope); banner.Controls.Add(heading); Controls.Add(banner);
                airportLatencyButton = MakeButton("快测延迟", delegate { TestAirportLatency(); });
                airportLatencyButton.Dock = DockStyle.Right; airportLatencyButton.ForeColor = Accent;
                airportLatencyButton.FlatAppearance.BorderColor = Accent;
                tips.SetToolTip(airportLatencyButton, "仅测当前筛选的可用节点。替换进行中的刷新，不查 IP，不改准入成绩。统一延迟，单位 ms。");
                airportLatencyButton.EnabledChanged += delegate { airportLatencyButton.ForeColor = airportLatencyButton.Enabled ? Accent : Muted; };
                libraryHeading = new Label { Dock = DockStyle.Fill, Text = "节点库", TextAlign = ContentAlignment.MiddleLeft, ForeColor = Accent, AutoEllipsis = true, Padding = new Padding(Px(6),0,0,0) };
                var libraryBar = new Panel { Dock = DockStyle.Top, Height = Font.Height + Px(20), BackColor = PanelBack, Padding = new Padding(Px(3), Px(3), Px(6), Px(3)) };
                tips.SetToolTip(latencyInterval, "自动刷新全部可用节点，当前筛选优先。先测延迟，再查 IP。间隔从本轮结束算起。");
                libraryBar.Controls.Add(libraryHeading); libraryBar.Controls.Add(airportLatencyButton);
                right.Controls.Add(libraryBar);
                tips.SetToolTip(search, "Ctrl+F 搜索；Esc 清空。可按标签、机场、地区、节点名或 IP 查找。");
                tips.SetToolTip(emitButton, "校验并生成候选，不改变运行出口");
                tips.SetToolTip(applyButton, "发布前需确认；已有发布时 2 分钟内不保留就自动回退");
            }
            // Text-dependent sizes are measured only now: a control takes the
            // form's font when it joins the form, and measuring earlier used the
            // 9pt default, which clipped 同步登记 and 展开日志.
            int buttonHeight = refreshButton.GetPreferredSize(Size.Empty).Height;
            foreach (Label chip in new Label[] { statInventory, statSlots, statCheck, statShared, startupStatus })
                chip.Margin = new Padding(Px(6), Px(3) + Math.Max(0, (buttonHeight - chip.GetPreferredSize(Size.Empty).Height) / 2), 0, 0);
            toolbar.Height = buttonHeight + Px(6) + toolbar.Padding.Vertical;
            // New UI draft and publish controls live with the cards; legacy keeps its strip.
            Size buttonSize = new Size(0, buttonHeight + Px(6));
            foreach (Control c in poolButtons) { c.AutoSize = false; c.Size = new Size(c.GetPreferredSize(Size.Empty).Width + Px(8), buttonSize.Height); }
            Size primarySize = new Size(0, buttonSize.Height + Px(4));
            foreach (Control c in productionButtons) { c.AutoSize = false; c.Size = new Size(c.GetPreferredSize(Size.Empty).Width + Px(16), primarySize.Height); }
            // Let the flow choose its height at the actual column width, including wraps.
            applyButton.Font = Ink.Ui(11.5f, FontStyle.Bold); emitButton.Font = Ink.Ui(11f);
            if (Config.IsNewUi) {
                poolActions.SizeChanged += delegate { SizePoolActions(); };
                SizePoolActions();
            }
            if (notice != null) { syncButton.Size = new Size(syncButton.GetPreferredSize(Size.Empty).Width, buttonHeight); notice.Height = buttonHeight + notice.Padding.Vertical; }
            searchBox.Height = search.PreferredHeight + searchBox.Padding.Vertical;
            int checkTop = Px(4) + Math.Max(0, (airport.PreferredHeight - onlyAvailable.GetPreferredSize(Size.Empty).Height) / 2);
            onlyAvailable.Margin = new Padding(Px(4), checkTop, Px(6), 0); onlyUnused.Margin = new Padding(Px(4), checkTop, 0, 0);
            latencyInterval.Margin = new Padding(Px(3), Px(3) + Math.Max(0, (buttonHeight - latencyInterval.PreferredHeight) / 2), Px(3), 0);
            // Fixed size: progress text changes with every result and must not re-wrap this row,
            // which resized the node library. Long text ends in an ellipsis with a tooltip.
            latencyStatus.Margin = new Padding(Px(5), Px(3), 0, 0); latencyStatus.Height = buttonHeight;
            libraryActions.ClientSizeChanged += delegate { SizeLatencyStatus(libraryActions); };
            SizeLatencyStatus(libraryActions);
            logToggle.Size = new Size(logToggle.GetPreferredSize(Size.Empty).Width, buttonHeight); status.Height = buttonHeight + status.Padding.Vertical;
            SetBusy(false, "");
        }
        // A toolbar row: `left` packs from the left edge, `right` from the right,
        // and the column between them takes the slack. When the window is too
        // narrow the left group clips first, so the action buttons stay whole.
        private TableLayoutPanel Strip(Control[] left, Control[] right)
        {
            TableLayoutPanel strip = new TableLayoutPanel(); strip.BackColor = Back; strip.Margin = Padding.Empty;
            strip.ColumnCount = 2; strip.RowCount = 1;
            strip.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100)); strip.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            strip.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            strip.Controls.Add(Flow(left, DockStyle.Fill), 0, 0); strip.Controls.Add(Flow(right, DockStyle.Fill), 1, 0);
            return strip;
        }
        private FlowLayoutPanel Flow(Control[] items, DockStyle dock)
        {
            FlowLayoutPanel flow = new FlowLayoutPanel(); flow.Dock = dock; flow.WrapContents = false; flow.BackColor = Back; flow.Margin = Padding.Empty;
            flow.AutoSize = true; flow.AutoSizeMode = AutoSizeMode.GrowAndShrink;
            flow.Controls.AddRange(items); return flow;
        }
        // A one-line fact on the toolbar. Four short chips replace the old row of
        // stat cards, which spent a full band of height on four numbers.
        private Label Chip(string text, Color ink)
        {
            Label chip = new Label(); chip.AutoSize = true; chip.Text = text; chip.ForeColor = ink; chip.BackColor = Surface;
            chip.Padding = new Padding(Px(8), Px(3), Px(8), Px(3)); return chip;
        }
        // The one button that touches production gets the accent fill, so it
        // never reads as one more draft action in the row.
        private void MakePrimary(Button b)
        {
            b.BackColor = Accent; b.ForeColor = Surface; b.FlatAppearance.BorderColor = Accent; b.FlatAppearance.MouseOverBackColor = Ink.AccentDark;
            b.EnabledChanged += delegate { b.BackColor = b.Enabled ? Accent : Surface; b.FlatAppearance.BorderColor = b.Enabled ? Accent : Line; };
        }
        private ComboBox MakeChoiceBox()
        {
            ComboBox box = new ComboBox(); box.DropDownStyle = ComboBoxStyle.DropDownList; box.FlatStyle = FlatStyle.Flat; box.BackColor = Surface; box.ForeColor = TextColor;
            box.Width = Px(170); box.Margin = new Padding(0, Px(4), Px(6), Px(2)); return box;
        }
        private void ShowLog(bool visible)
        {
            logPanel.Visible = visible; logToggle.Text = visible ? "收起日志" : "展开日志";
            if (visible) { log.SelectionStart = log.TextLength; log.ScrollToCaret(); }
        }
        private Button MakeButton(string text, EventHandler click)
        {
            Button b = new Button(); b.Text = text; b.AutoSize = true; b.AutoSizeMode = AutoSizeMode.GrowAndShrink; b.FlatStyle = FlatStyle.Flat; b.FlatAppearance.BorderColor = Line; b.FlatAppearance.MouseOverBackColor = Ink.Hover; b.BackColor = Surface; b.ForeColor = TextColor; b.UseVisualStyleBackColor = false; b.Margin = new Padding(Px(3)); b.Padding = new Padding(Px(8), Px(2), Px(8), Px(2)); b.Click += click; return b;
        }
        private ListView MakeList(string[] columns, int[] weights)
        {
            ListView v = new BufferedListView(); v.View = View.Details; v.FullRowSelect = true; v.HideSelection = false; v.GridLines = false; v.BackColor = Surface; v.ForeColor = TextColor; v.BorderStyle = BorderStyle.None; v.HeaderStyle = ColumnHeaderStyle.Nonclickable; v.OwnerDraw = true; v.ShowItemToolTips = true;
            v.DrawColumnHeader += DrawColumnHeader; v.DrawSubItem += DrawSubItem;
            for (int i = 0; i < columns.Length; i++) v.Columns.Add(columns[i], 60);
            columnWeights[v] = weights;
            v.Resize += delegate { LayoutColumns(v); }; v.HandleCreated += delegate { LayoutColumns(v); };
            return v;
        }
        // Columns are weights, not pixels. A minimum-width clamp looked safer
        // but at 150% DPI the sum exceeded every pool card, so each list grew a
        // horizontal scrollbar and the exit IP column fell off the right edge.
        private void LayoutColumns(ListView v)
        {
            int[] weights; if (!columnWeights.TryGetValue(v, out weights)) return;
            // A list that scrolls reserves its vertical bar up front: ClientSize
            // read right after a refill raced the bar's appearance, and the last
            // column then pushed out a horizontal scrollbar.
            int avail = (v.Scrollable ? v.Width - SystemInformation.VerticalScrollBarWidth : v.ClientSize.Width) - 2; if (avail <= 0) return;
            int sum = 0; for (int i = 0; i < weights.Length; i++) sum += weights[i];
            if (sum <= 0) return;
            int used = 0, last = Math.Min(v.Columns.Count, weights.Length) - 1;
            for (int i = 0; i <= last; i++)
            {
                int width = i == last ? avail - used : avail * weights[i] / sum;
                if (width < Px(16)) width = Px(16);
                v.Columns[i].Width = width; used += width;
            }
        }
        private void DrawColumnHeader(object sender, DrawListViewColumnHeaderEventArgs e)
        {
            using (SolidBrush b = new SolidBrush(PanelBack)) e.Graphics.FillRectangle(b, e.Bounds);
            using (Pen p = new Pen(Line)) e.Graphics.DrawLine(p, e.Bounds.Left, e.Bounds.Bottom - 1, e.Bounds.Right, e.Bounds.Bottom - 1);
            TextRenderer.DrawText(e.Graphics, e.Header.Text, e.Font, new Rectangle(e.Bounds.X + Px(7), e.Bounds.Y, e.Bounds.Width - Px(10), e.Bounds.Height), Muted, TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
        }
        // Mouse entry can raise DrawItem without DrawSubItem. Paint neither
        // the row nor its background there: each cell owns a complete repaint.
        private void DrawSubItem(object sender, DrawListViewSubItemEventArgs e)
        {
            // Column 0 reports the whole row as its bounds, so clamp it to the
            // real column width or the first cell paints over its neighbours.
            Rectangle bounds = e.Bounds;
            if (e.ColumnIndex == 0 && e.Header != null && bounds.Width > e.Header.Width)
                bounds = new Rectangle(bounds.X, bounds.Y, e.Header.Width, bounds.Height);
            bool inUse = e.Item.BackColor == Ink.NowBack;
            Color fill = e.Item.Selected ? Selected
                : (inUse ? Ink.NowBack : (e.ItemIndex % 2 == 0 ? Surface : SurfaceAlt));
            using (SolidBrush b = new SolidBrush(fill)) e.Graphics.FillRectangle(b, bounds);
            if (inUse && e.ColumnIndex == 0) using (SolidBrush b = new SolidBrush(Ink.NowInk)) e.Graphics.FillRectangle(b, bounds.Left, bounds.Top, Px(3), bounds.Height);
            Rectangle cell = new Rectangle(bounds.X + Px(7), bounds.Y, bounds.Width - Px(9), bounds.Height);
            string header = e.Header == null ? "" : e.Header.Text;
            object mark = e.SubItem.Tag;
            int ms;
            if (mark is NodeRole) DrawNodeRole(e, cell, (NodeRole)mark, e.Item.Selected ? TextColor : e.Item.ForeColor);
            // Latency reads as a colored pill, the way every proxy client shows
            // it: the number alone makes the reader compare digits by eye.
            else if (header == "延迟" && int.TryParse(e.SubItem.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out ms) && ms > 0)
                DrawPill(e, bounds, cell, LatencyBack(ms), LatencyInk(ms));
            else if (header == "延迟" && (e.SubItem.Text == "测速中" || e.SubItem.Text == "排队"))
                DrawPill(e, bounds, cell, PanelBack, e.SubItem.Text == "测速中" ? Accent : Muted);
            else if (Config.IsNewUi && header == "延迟" && (e.SubItem.Text == "超时" || e.SubItem.Text == "失败"))
                DrawPill(e, bounds, cell, Ink.BadBack, Bad);
            // A draft-shared egress IP is allowed but highlighted for review.
            else if (mark is IpMark && (IpMark)mark == IpMark.Shared)
                DrawPill(e, bounds, cell, Ink.WarnBack, Warn);
            else if (mark is IpMark && (IpMark)mark == IpMark.Failed)
                DrawPill(e, bounds, cell, Ink.BadBack, Bad);
            else
            {
                // The "in use" pool member keeps purple ink so it reads as the
                // live pick even beside the latency pill and stale red rows.
                Color ink = inUse && e.Item.ForeColor == TextColor ? Ink.NowInk
                    : (e.Item.Selected ? TextColor : e.Item.ForeColor);
                if (mark is IpMark && e.Item.ForeColor == TextColor)
                    ink = Muted;
                TextRenderer.DrawText(e.Graphics, e.SubItem.Text, e.Item.Font, cell, ink,
                    TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
            }
            using (Pen p = new Pen(Line)) e.Graphics.DrawLine(p, bounds.Left, bounds.Bottom - 1, bounds.Right, bounds.Bottom - 1);
        }
        private void DrawPill(DrawListViewSubItemEventArgs e, Rectangle bounds, Rectangle cell, Color back, Color ink)
        {
            TextFormatFlags flags = TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding;
            Size size = TextRenderer.MeasureText(e.Graphics, e.SubItem.Text, e.Item.Font, Size.Empty, flags);
            int h = Math.Min(bounds.Height - Px(5), size.Height + Px(4));
            Rectangle pill = new Rectangle(cell.X, bounds.Y + (bounds.Height - h) / 2, Math.Min(cell.Width, size.Width + Px(4)), h);
            using (SolidBrush b = new SolidBrush(back)) e.Graphics.FillRectangle(b, pill);
            TextRenderer.DrawText(e.Graphics, e.SubItem.Text, e.Item.Font, pill, ink,
                flags | TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
        }
        // Amber up to the 1500ms median ceiling build-pool.py enforces, red past it.
        private Color LatencyBack(int ms) { return ms < 300 ? Ink.GoodBack : (ms <= 1500 ? Ink.WarnBack : Ink.BadBack); }
        private Color LatencyInk(int ms) { return ms < 300 ? Good : (ms <= 1500 ? Warn : Bad); }
        // One exit: a header strip (name and port, members/depth) above a list
        // sized to exactly its rows, so a card never grows a scrollbar of its own.
        private void SetPoolItemHeight(ListView view, int height)
        {
            if (!Config.IsNewUi || view == null || height < 1) return;
            ImageList images;
            if (!poolRowImages.TryGetValue(view, out images)) {
                images = new ImageList { ColorDepth = ColorDepth.Depth32Bit, ImageSize = new Size(1, height) };
                poolRowImages[view] = images;
                view.SmallImageList = images;
            }
            if (images.ImageSize.Height != height) {
                images.Images.Clear();
                images.ImageSize = new Size(1, height);
            }
            if (images.Images.Count == 0) {
                using (Bitmap blank = new Bitmap(1, height)) {
                    using (Graphics graphics = Graphics.FromImage(blank)) graphics.Clear(Color.Transparent);
                    images.Images.Add(blank);
                }
            }
        }

        private ExitCard PoolBox(int index)
        {
            ExitCard card = new ExitCard { Dock = DockStyle.Fill, Margin = new Padding(Px(3)), BackColor = Line, Padding = new Padding(1), DisplayName = Config.ExitName(index + 1) };
            ListView view = CreatePool(index);
            Panel head = new Panel(); head.Dock = DockStyle.Top; head.Height = Font.Height + Px(12); head.BackColor = PanelBack; head.Padding = new Padding(Px(9), 0, Px(9), 0);
            Label name = new Label { Dock = DockStyle.Fill, ForeColor = Accent, Font = cardHeadingFont, TextAlign = ContentAlignment.MiddleLeft, Text = card.DisplayName, AutoEllipsis = true };
            Label count = new Label { Dock = DockStyle.Right, AutoSize = false, ForeColor = Muted, TextAlign = ContentAlignment.MiddleRight };
            head.Controls.Add(name); head.Controls.Add(count);
            card.Members = view; card.Heading = name; card.CountLabel = count;
            view.Dock = DockStyle.Fill; card.Controls.Add(view); card.Controls.Add(head); return card;
        }
        private ListView CreatePool(int index)
        {
            // Both instances keep the address and the draft's duplicate count visible.
            ListView v = MakeList(new string[] { "#", "机场", "节点", "延迟", "上次成功 IP", "状态/池内IP", "质量" }, new int[] { 24, 68, 168, 56, 128, 86, 30 });
            v.HeaderStyle = ColumnHeaderStyle.None; v.Scrollable = false;
            v.Dock = DockStyle.Fill; v.MultiSelect = false; v.AllowDrop = true; v.Tag = index; v.ContextMenuStrip = poolMenu;
            v.ItemDrag += PoolDrag; v.DragEnter += DragEnterPool; v.DragOver += DragEnterPool; v.DragDrop += DropPool;
            v.SelectedIndexChanged += delegate {
                // One selected member across all cards: a highlight left in
                // another card used to keep showing while 移除 acted on this one.
                if (v.SelectedItems.Count > 0)
                {
                    selectedPool = (int)v.Tag;
                    foreach (ExitCard other in cards) if (other.Members != v && other.Members.SelectedItems.Count > 0) other.Members.SelectedItems.Clear();
                }
                UpdateButtons();
            };
            v.Enter += delegate { selectedPool = (int)v.Tag; UpdateButtons(); };
            v.KeyDown += delegate(object s, KeyEventArgs e) { if (e.KeyCode == Keys.Delete) { RemoveSelected(); e.Handled = true; } };
            // Right-click acts on the row under the pointer, not on whatever was
            // selected before.
            v.MouseDown += delegate(object s, MouseEventArgs e) {
                if (e.Button != MouseButtons.Right) return;
                ListViewItem hit = v.GetItemAt(e.X, e.Y);
                if (hit != null && hit.Tag != null) { hit.Selected = true; hit.Focused = true; }
            };
            return v;
        }
        // Reordering is a drag; the menu (and Delete) is the keyboard-free way to
        // nudge or drop one member without the old row of four buttons.
        private void BuildPoolMenu()
        {
            poolMenu = new ContextMenuStrip(); poolMenu.Font = Ink.Ui();
            ToolStripMenuItem up = new ToolStripMenuItem("上移", null, delegate { MoveSelected(-1); });
            ToolStripMenuItem down = new ToolStripMenuItem("下移", null, delegate { MoveSelected(1); });
            ToolStripMenuItem remove = new ToolStripMenuItem("移除", null, delegate { RemoveSelected(); });
            poolMenu.Items.AddRange(new ToolStripItem[] { up, down, new ToolStripSeparator(), remove });
            poolMenu.Opening += delegate(object s, System.ComponentModel.CancelEventArgs e) {
                ListView v = poolMenu.SourceControl as ListView;
                if (busy || v == null || v.SelectedItems.Count == 0 || v.SelectedItems[0].Tag == null) { e.Cancel = true; return; }
                int pool = (int)v.Tag, at = v.SelectedIndices[0];
                selectedPool = pool;
                up.Enabled = at > 0; down.Enabled = at < draft[pool].Count - 1;
            };
        }
        private Dictionary<string, object> Empty() { return new Dictionary<string, object>(); }
        private void RunCommand(string command, object payload, Action<Dictionary<string, object>> success, string message)
        {
            RunCommand(command, payload, success, null, message);
        }
        // The failure hook exists for the automatic draft save: every other
        // caller is a button the user pressed and can simply read the log.
        private void RunCommand(string command, object payload, Action<Dictionary<string, object>> success, Action failure, string message)
        {
            RunCommand(command, payload, success, failure, message, null);
        }
        // `refusal` sees the business reply of a rejected write, which is where
        // trial-status/confirm/rollback carry the latest trial state.
        private void RunCommand(string command, object payload, Action<Dictionary<string, object>> success, Action failure, string message, Action<Dictionary<string, object>> refusal)
        {
            if (busy) return;
            bool sourceCommand = command == "sources" || command.StartsWith("source-", StringComparison.Ordinal);
            Backend interruptedLatency = PauseLatencyForOperation();
            if (command == "draft" || command == "reset" || command == "edit" || command == "emit" || command == "apply")
            {
                Dictionary<string, object> request = payload as Dictionary<string, object>;
                if (request != null) request["expected_revision"] = draftRevision;
            }
            SetBusy(true, message);
            Thread t = new Thread(delegate() {
                if (interruptedLatency != null) interruptedLatency.Cancel();
                latencyIdle.WaitOne();
                Backend.Progress progress = null;
                if (!sourceCommand) progress = delegate(string p) { BeginInvoke((MethodInvoker)delegate { ShowProgress(p); AppendLog(p); }); };
                BackendResult result = new Backend().Run(command, payload, progress);
                BeginInvoke((MethodInvoker)delegate {
                    try
                    {
                        SetBusy(false, "");
                        // No subscription payload, child stderr, progress or raw error goes to the desktop log.
                        if (sourceCommand) {
                            if (Safe.GetBool(result.Data, "ok")) success(result.Data);
                            else { ShowSourceError(command, result.Data); if (failure != null) failure(); }
                            return;
                        }
                        string backendError = result.Error == null ? "" : result.Error.Trim();
                        if (result.Data == null)
                        {
                            if (backendError.Length > 0) AppendLog(backendError);
                            AppendLog("命令失败: " + command);
                            if (failure != null) failure();
                            return;
                        }
                        if (!Safe.GetBool(result.Data, "ok"))
                        {
                            // Put the summary before the details. The log box
                            // follows the newest line, so the actual validation
                            // errors stay at the visible end of the log.
                            AppendLog("操作未完成: " + command + ", 具体原因如下");
                            if (backendError.Length > 0) AppendLog(backendError);
                            string commandError = Safe.GetString(result.Data, "error");
                            if (commandError.Length > 0) AppendLog("错误: " + commandError);
                            LogMessages(result.Data);
                            if (command == "emit" || command == "apply" || command == "edit")
                            {
                                string errors = Safe.JoinArray(result.Data, "errors");
                                string notes = Safe.JoinArray(result.Data, "messages");
                                string warnings = Safe.JoinArray(result.Data, "warnings");
                                string detail = errors.Length > 0 ? errors : "校验未通过";
                                // The validator's own lines carry the real cause,
                                // so they belong in the dialog rather than only in
                                // the two-line log box.
                                if (notes.Length > 0) detail += "\r\n" + notes;
                                if (warnings.Length > 0) detail += "\r\n提醒: " + warnings;
                                string title = command == "apply" ? "应用被拒绝:\r\n"
                                    : command == "edit" ? "加入被拒绝:\r\n" : "生成候选被拒绝:\r\n";
                                MessageBox.Show(this, title + detail,
                                    Config.Title, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                            }
                            if (refusal != null) refusal(result.Data);
                            if (failure != null) failure();
                            return;
                        }
                        if (backendError.Length > 0) AppendLog(backendError);
                        if (success != null) success(result.Data);
                    }
                    catch (Exception ex) { Program.HandleException(ex); }
                });
            });
            t.IsBackground = true; t.Name = "backend-" + command; t.Start();
        }
        private void SetBusy(bool value, string text)
        {
            // No scroll bookkeeping here any more: StablePanel refuses the
            // focus-driven scroll that disabling the lists used to cause.
            busy = value;
            Control[] controls = new Control[] { refreshButton, syncButton, resetButton, testSelectedButton, qualitySelectedButton, testAllButton, qualityAllButton, airportLatencyButton, refreshPoolButton, emitButton, applyButton };
            foreach (Control c in controls) if (c != null) c.Enabled = !value;
            foreach (ExitCard card in cards) card.Members.Enabled = !value;
            SetSourceBusy(value);
            // The node library, search and filters stay enabled: browsing is read-only, and greying
            // them out on every automatic refresh made the right side flash. Edits and tests stay
            // behind the disabled buttons, the disabled pool lists and the busy checks.
            ShowProgress(text);
            UpdateButtons(); UseWaitCursor = value;
            // An edit that arrived mid-call queued itself. Now that the backend is
            // free, flush it: BeginInvoke so this runs after the current handler
            // returns, rather than reentering RunCommand from inside SetBusy.
            if (!value && draftSavePending) BeginInvoke((MethodInvoker)delegate { if (!busy && draftSavePending) AutoSaveDraft(); });
            if (!value && trialRefreshPending) BeginInvoke((MethodInvoker)delegate { if (!busy && trialRefreshPending) RefreshInventoryAfterTrial(); });
            if (!value && sourcesPending) BeginInvoke((MethodInvoker)LoadPendingSources);
        }
        // While a call runs the strip names it; idle, it shows the newest log
        // line, so the outcome of the last action reads without opening the log.
        private void ShowProgress(string text)
        {
            if (statusLine == null) return;
            bool running = busy && !string.IsNullOrEmpty(text);
            statusLine.Text = running ? text : lastLogLine;
            statusLine.ForeColor = running ? Accent : TextColor;
        }
        // Capacity per exit comes from state, independently of the number of exits.
        private int PoolDepth = 4;
        private void UpdateButtons()
        {
            ListView selected = selectedPool >= 0 && selectedPool < cards.Count ? cards[selectedPool].Members : null;
            bool selectedPoolItem = selected != null && selected.SelectedItems.Count > 0 && selected.SelectedItems[0].Tag != null;
            bool selectedAny = library != null && library.SelectedItems.Count > 0;
            bool editable = !busy && !TrialBlocksPublish;
            if (removeButton != null) removeButton.Enabled = editable && selectedPoolItem;
            if (testSelectedButton != null) testSelectedButton.Enabled = editable && selectedAny;
            if (qualitySelectedButton != null) qualitySelectedButton.Enabled = editable && selectedAny;
            if (testAllButton != null) testAllButton.Enabled = editable && library != null && library.Items.Count > 0;
            if (airportLatencyButton != null) airportLatencyButton.Enabled = !TrialBlocksPublish && CanQuickTest();
            if (qualityAllButton != null) qualityAllButton.Enabled = editable && library != null && library.Items.Count > 0;
            if (refreshPoolButton != null) refreshPoolButton.Enabled = editable && draft.Count > 0;
            if (resetButton != null) resetButton.Enabled = editable && draftRevision.Length > 0;
            if (addExitButton != null) addExitButton.Enabled = editable && CanAddExit;
            // Generation is the validation entry point: it must remain usable
            // for a saved but invalid draft so the backend can report its exact
            // errors. Applying remains behind the passed-validation gate.
            if (emitButton != null) emitButton.Enabled = editable && draftSaved && draftRevision.Length > 0;
            if (applyButton != null) applyButton.Enabled = editable && draftSaved && validationOk;
            if (trialConfirmButton != null) trialConfirmButton.Enabled = !busy && trial != null && trial.Phase == "pending" && TrialSecondsNow() > 0;
            if (trialRollbackButton != null) trialRollbackButton.Enabled = !busy && trial != null
                && (trial.Phase == "pending" || trial.Phase == "rollback_failed");
        }
        private string lastLogLine = "";
        private void AppendLog(string text)
        {
            text = Safe.Clean(Safe.RedactLinks(text ?? "")).Trim(); if (text.Length == 0) return;
            DateTime now = DateTime.Now;
            log.AppendText("[" + now.ToString("HH:mm:ss", CultureInfo.InvariantCulture) + "] " + text + "\r\n");
            lastLogLine = text;
            if (!busy) ShowProgress("");
            WriteLogFile(now, text);
        }
        // The same lines go to var/desktop.log, the record of what the window did
        // (validation reminders, refusals, test results) for whoever reviews it
        // later. Capped at 2 MB with one previous file kept; a failed write
        // never stops the window, it only stops further writes this run.
        private bool logFileReady, logFileFailed;
        private void WriteLogFile(DateTime now, string text)
        {
            if (logFileFailed) return;
            try
            {
                string path = Path.Combine(Config.Var, "desktop.log");
                if (!logFileReady) { Directory.CreateDirectory(Config.Var); logFileReady = true; }
                FileInfo info = new FileInfo(path);
                if (info.Exists && info.Length > 2 * 1024 * 1024)
                {
                    string previous = path + ".1";
                    if (File.Exists(previous)) File.Delete(previous);
                    File.Move(path, previous);
                }
                File.AppendAllText(path, now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) + " " + Safe.RedactLinks(text) + "\r\n", new UTF8Encoding(false));
            }
            catch (Exception ex)
            {
                logFileFailed = true;
                log.AppendText("[" + now.ToString("HH:mm:ss", CultureInfo.InvariantCulture) + "] 日志文件写入失败, 本次运行不再写: " + Safe.Clean(ex.Message) + "\r\n");
            }
        }
        private void LogMessages(Dictionary<string, object> d)
        {
            foreach (object item in Safe.GetArray(d, "errors")) AppendLog("错误: " + Safe.Clean(item));
            foreach (object item in Safe.GetArray(d, "warnings")) AppendLog("提醒: " + Safe.Clean(item));
            foreach (object item in Safe.GetArray(d, "messages")) AppendLog(Safe.Clean(item));
        }
        // Validation arrives with every state and every autosave. Its lines are
        // logged only when they change: the same reminders repeated after each
        // drag buried every other line. The 校验 chip's tooltip holds the list.
        private string validationLogged;
        private readonly List<string> validationLines = new List<string>();
        private int validationErrors;
        private void LogValidation(Dictionary<string, object> validation)
        {
            if (validation == null) return;
            validationLines.Clear();
            object[] errors = Safe.GetArray(validation, "errors");
            validationErrors = errors.Length;
            foreach (object item in errors) validationLines.Add("错误: " + Safe.Clean(item));
            foreach (object item in Safe.GetArray(validation, "warnings")) validationLines.Add("提醒: " + Safe.Clean(item));
            string joined = string.Join("\n", validationLines.ToArray());
            if (joined == validationLogged) return;
            validationLogged = joined;
            if (validationLines.Count == 0) AppendLog("草稿校验: 没有错误和提醒");
            else foreach (string line in validationLines) AppendLog("草稿校验 " + line);
        }
        private void AfterRefreshState(Dictionary<string, object> d)
        {
            AppendLog("操作完成"); RunCommand("state", Empty(), HandleState, "正在刷新池状态");
        }
        // Two shapes on purpose: the state handler knows the fresh counts, and
        // every local edit only changes the slot total, the check and the marks.
        private void ApplyStats(int airports, int endpoints)
        {
            if (statInventory != null) statInventory.Text = "机场 " + airports.ToString(CultureInfo.InvariantCulture) + " · 端点 " + endpoints.ToString(CultureInfo.InvariantCulture);
            ApplyStats();
        }
        private void ApplyStats()
        {
            if (statSlots != null) statSlots.Text = "槽位 " + UsedCount().ToString(CultureInfo.InvariantCulture) + " / " + (draft.Count * PoolDepth).ToString(CultureInfo.InvariantCulture);
            if (statCheck != null)
            {
                statCheck.Text = !draftSaved ? "草稿未保存" : (validationOk ? "校验通过"
                    : (validationErrors > 0 ? "校验 " + validationErrors.ToString(CultureInfo.InvariantCulture) + " 项错误" : "校验未通过"));
                statCheck.ForeColor = !draftSaved ? Warn : (validationOk ? Good : Bad);
                tips.SetToolTip(statCheck, validationLines.Count == 0 ? "草稿校验没有错误和提醒" : string.Join("\r\n", validationLines.ToArray()));
            }
            if (statShared != null)
            {
                List<string> lines = new List<string>();
                int missing = unknownIpSlots;
                foreach (KeyValuePair<string, List<string>> pair in ipSlots) {
                    if (pair.Value.Count > 1) lines.Add(pair.Key + ": " + string.Join("、", pair.Value.ToArray()));
                }
                statShared.Text = lines.Count > 0 ? "IP重复 " + lines.Count.ToString(CultureInfo.InvariantCulture) + " 组" : missing > 0 ? "IP 待核对" : "IP无重复";
                statShared.ForeColor = lines.Count > 0 ? Warn : missing > 0 ? Muted : Good;
                string detail = lines.Count > 0 ? "这些出口IP被多个槽位共用 (允许, 只作标记):\r\n" + string.Join("\r\n", lines.ToArray()) : "已知的出口 IP 没有重复。";
                tips.SetToolTip(statShared, missing > 0 ? detail + "\r\n另有 " + missing + " 个槽位没有 IP 结果，无法比对。" : detail);
            }
        }

        private void HandleState(Dictionary<string, object> data) { HandleState(data, null); }
        private void HandleState(Dictionary<string, object> data, string airportFilter)
        {
            // Only a full state reply may replace what the window holds; anything
            // else (a partial or error reply) would blank the pools and the library.
            object[] exits;
            string revision = Safe.GetString(data, "revision");
            if (Safe.GetDict(data, "nodes") == null || revision.Length == 0 || !ReadExitRows(data, "draft", out exits)
                || (data.ContainsKey("exit_count") && Safe.GetInt(data, "exit_count") != exits.Length))
            {
                AppendLog("状态响应不完整, 界面保持不变");
                return;
            }
            nodes.Clear();
            Dictionary<string, object> map = Safe.GetDict(data, "nodes") ?? new Dictionary<string, object>();
            foreach (KeyValuePair<string, object> pair in map)
            {
                Dictionary<string, object> row = pair.Value as Dictionary<string, object>; if (row == null) continue;
                NodeInfo n = new NodeInfo(); n.Label = Safe.Clean(pair.Key); n.Airport = Safe.GetString(row, "airport"); n.AirportName = Safe.GetString(row, "airport_name"); n.Name = Safe.GetString(row, "name"); n.Display = Safe.GetString(row, "display"); if (n.Display.Length == 0) n.Display = n.Name; n.Egress = Safe.GetString(row, "egress"); n.Grade = Safe.GetString(row, "quality_grade"); n.Median = Safe.GetInt(row, "median"); n.Present = Safe.GetBool(row, "present"); n.Stale = Safe.GetBool(row, "stale"); nodes[n.Label] = n;
                n.Key = Safe.GetString(row, "key");
                n.Egress = n.Egress.Trim(); n.EgressAt = Safe.GetString(row, "egress_at");
                n.EgressError = Safe.GetString(row, "egress_error"); n.EgressSkippedAt = Safe.GetString(row, "egress_skipped_at");
                n.StatusText = Safe.GetString(row, "status_text");
                n.MeasuredAt = Safe.GetString(row, "measured_at");
                n.HasConnectionSamples = row.ContainsKey("ok") && row["ok"] != null;
                n.EgressSource = Safe.GetString(row, "egress_source");
                ReadLastSuccess(n, row);
                n.CheckAt = Safe.GetString(row, "check_at"); n.CheckStatus = Safe.GetString(row, "check_status"); n.CheckError = Safe.GetString(row, "check_error");
                n.LatencyAt = Safe.GetString(row, "latency_at"); n.LatencyMs = Safe.GetInt(row, "latency_ms"); n.LatencyError = Safe.GetString(row, "latency_error");
                n.UnifiedDelay = Safe.GetBool(row, "unified_delay");
                // Region is inferred by pool_manager.py and only consumed here:
                // the window must not grow a second, drifting copy of that rule.
                n.Region = Safe.GetString(row, "region");
                if (n.Region.Length == 0) n.Region = "其他";
                n.SearchText = string.Join(" ", n.Label, n.AirportName, n.Region, n.Display, n.Name, n.LastIp);
            }
            int stateDepth = Safe.GetInt(data, "depth");
            if (stateDepth > 0) PoolDepth = stateDepth;
            if (draftSaved)
            {
                draftRevision = revision;
                ReplaceDraft(exits);
            }
            Dictionary<string, object> validation = Safe.GetDict(data, "validation"); validationOk = draftSaved && Safe.GetBool(validation, "ok");
            LogValidation(validation); string draftError = Safe.GetString(data, "draft_error"); if (draftError.Length > 0) AppendLog(draftError);
            int airports = 0, endpoints = 0;
            foreach (object item in Safe.GetArray(data, "sources")) { Dictionary<string, object> source = item as Dictionary<string, object>; if (source != null && Safe.GetBool(source, "present")) airports++; }
            foreach (NodeInfo node in nodes.Values) if (node.Present) endpoints++;
            if (Config.IsNewUi)
            {
                hasPublished = Safe.GetBool(data, "has_published");
                // state already carries the fresh groups: adopt silently. A
                // finished trial from an earlier window is logged, not kept as a bar.
                if (data.ContainsKey("trial")) AdoptTrialState(ParseTrial(Safe.GetDict(data, "trial")), true);
            }
            ApplyGroups(Safe.GetArray(data, "groups"), Safe.GetArray(data, "live").Length);
            IndexDraftSlots();
            ApplyStats(airports, endpoints);
            ShowChanges(data); RefreshPools(); FillAirports(airportFilter); FillRegions(); RefreshLibrary(); UpdateButtons();
            if (!latencyInitialized && library.Items.Count > 0) library.TopItem = library.Items[0];
            if (!latencyInitialized) {
                latencyInitialized = true;
                if (latencyInterval.SelectedIndex > 0 && !latencyStopped) StartLatencyRound(true);
                else PumpLatency();
            }
        }



        private void ApplyGroups(object[] groups, int liveCount)
        {
            var map = IndexGroups(groups);
            liveGeneration++; liveDue = DateTime.UtcNow.AddSeconds(LiveIntervalSeconds);
            for (int i = 0; i < cards.Count; i++)
            {
                ExitCard card = cards[i];
                Dictionary<string, object> row; map.TryGetValue(GroupId(i), out row);
                string display = Safe.GetString(row, "display");
                card.DisplayName = display.Length == 0 ? Config.ExitName(i + 1) : display;
                card.Port = Safe.GetInt(row, "port");
                card.PendingPublish = Config.IsNewUi && i >= liveCount;
                card.Now = card.Port > 0 && !card.PendingPublish ? Safe.GetString(row, "now") : "";
            }
        }
        private object[] ToArray(object value)
        {
            object[] a = value as object[]; if (a != null) return a; ArrayList list = value as ArrayList; return list == null ? new object[0] : list.ToArray();
        }
        private void ReplaceDraft(object[] exits)
        {
            draft.Clear();
            foreach (object exit in exits)
            {
                List<string> row = new List<string>();
                foreach (object label in ToArray(exit)) row.Add(Safe.Clean(label));
                draft.Add(row);
            }
            MatchPoolCount(draft.Count);
        }
        private int UsedCount() { int n = 0; foreach (List<string> row in draft) n += row.Count; return n; }
        // Subscription drift as one line of counts. It used to print every gone
        // label (hundreds) across three rows above the pools; the names now sit
        // in the tooltip and go to var/desktop.log once per change.
        private string changesLogged;
        private string draftUpdatesLogged = "";
        private string[] changesDetails = new string[0];
        private void ShowChanges(Dictionary<string, object> data)
        {
            List<string> summary = new List<string>(), detail = new List<string>();
            object[] updates = Safe.GetArray(data, "draft_updates");
            if (updates.Length > 0) summary.Add("连接参数已自动更新 " + updates.Length.ToString(CultureInfo.InvariantCulture) + " 项，草稿待检测 / 应用");
            foreach (object update in updates) detail.Add(Safe.Clean(update));
            string updateText = Safe.JoinArray(data, "draft_updates");
            if (updateText != draftUpdatesLogged)
            {
                draftUpdatesLogged = updateText;
                foreach (object update in updates) AppendLog("自动更新草稿: " + Safe.Clean(update));
            }
            AddChange(data, "new_sources", "新增机场", summary, detail);
            AddChange(data, "gone_sources", "当前未载入机场", summary, detail);
            AddChange(data, "gone_nodes", "历史旧配置", summary, detail);
            AddChange(data, "source_errors", "机场错误", summary, detail);
            changesDetails = detail.ToArray();
            if (notice != null) {
                notice.Visible = summary.Count > 0;
                changes.Text = !notice.Visible ? "" : string.Join(" · ", summary.ToArray()) + "    不改运行池；点击查看详情。";
                tips.SetToolTip(changes, string.Join("\r\n", detail.ToArray()));
            }
            string joined = string.Join("\n", detail.ToArray());
            if (joined == changesLogged) return;
            changesLogged = joined;
            DateTime now = DateTime.Now;
            foreach (string line in detail) WriteLogFile(now, "订阅变化 " + line);
        }
        private void AddChange(Dictionary<string, object> data, string key, string caption, List<string> summary, List<string> detail)
        {
            int count = Safe.GetArray(data, key).Length;
            if (count == 0) return;
            summary.Add(caption + " " + count.ToString(CultureInfo.InvariantCulture));
            detail.Add(caption + ": " + Safe.JoinArray(data, key));
        }
        // One dropdown entry: the value the filter compares, and the text the
        // reader sees. They differ because the text carries a row count.
        private sealed class Choice
        {
            public readonly string Name;
            private readonly string text;
            public Choice(string name, string display) { Name = name; text = display; }
            public override string ToString() { return text; }
        }
        private string SelectedName(ComboBox box, string allLabel)
        {
            Choice choice = box == null ? null : box.SelectedItem as Choice;
            return choice == null ? allLabel : choice.Name;
        }
        // An entry must never promise rows the list cannot show. The registry
        // holds 2 Russian endpoints and 0 live ones, so 俄罗斯 opened an empty
        // list -- 17 regions were like that, and helloProxy offered 231 dead
        // endpoints. Entries are now counted under the same availability gates
        // the library applies, and an entry with no rows is not offered at all.
        private bool Available(NodeInfo n)
        {
            if (onlyAvailable != null && onlyAvailable.Checked && (!n.Present || n.Stale)) return false;
            if (onlyUnused != null && onlyUnused.Checked && assigned.ContainsKey(n.Label)) return false;
            return true;
        }
        private void FillChoices(ComboBox box, string allLabel, int total, SortedDictionary<string, int> counts, string preferred = null)
        {
            string old = preferred ?? SelectedName(box, allLabel);
            List<Choice> wanted = new List<Choice> { new Choice(allLabel, allLabel + " (" + total.ToString(CultureInfo.InvariantCulture) + ")") };
            int index = 0;
            foreach (KeyValuePair<string, int> pair in counts)
            {
                if (pair.Key == old) index = wanted.Count;
                wanted.Add(new Choice(pair.Key, pair.Key + " (" + pair.Value.ToString(CultureInfo.InvariantCulture) + ")"));
            }
            if (index == 0 && old != allLabel) { index = wanted.Count; wanted.Add(new Choice(old, old + " (0)")); }
            // Same entries and counts: leave the box untouched so a refresh does not redraw it.
            bool same = box.Items.Count == wanted.Count && box.SelectedIndex == index;
            for (int i = 0; same && i < wanted.Count; i++) {
                Choice shown = box.Items[i] as Choice;
                same = shown != null && shown.Name == wanted[i].Name && shown.ToString() == wanted[i].ToString();
            }
            if (same) return;
            fillingChoices = true;
            box.BeginUpdate(); box.Items.Clear(); box.Items.AddRange(wanted.ToArray());
            box.SelectedIndex = index; box.EndUpdate();
            fillingChoices = false;
        }
        private void FillAirports(string preferred = null)
        {
            if (airport == null) return;
            SortedDictionary<string, int> counts = new SortedDictionary<string, int>(StringComparer.CurrentCulture);
            int total = 0;
            foreach (NodeInfo n in nodes.Values)
            {
                if (!Available(n)) continue;
                string key = n.AirportName.Length > 0 ? n.AirportName : n.Airport;
                if (key.Length == 0) continue;
                int had; counts.TryGetValue(key, out had); counts[key] = had + 1; total++;
            }
            FillChoices(airport, AllAirports, total, counts, preferred);
        }
        // Regions come from the backend row, so the dropdown only lists what the
        // current node set actually contains: no fixed country list to maintain,
        // and a country an airport stops selling disappears on its own.
        private void FillRegions()
        {
            if (region == null) return;
            SortedDictionary<string, int> counts = new SortedDictionary<string, int>(StringComparer.CurrentCulture);
            int total = 0;
            foreach (NodeInfo n in nodes.Values)
            {
                if (n.Region.Length == 0 || !Available(n)) continue;
                int had; counts.TryGetValue(n.Region, out had); counts[n.Region] = had + 1; total++;
            }
            FillChoices(region, AllRegions, total, counts);
        }
        private void RefreshPools()
        {
            for (int i = 0; i < cards.Count; i++)
            {
                ExitCard card = cards[i]; ListView members = card.Members;
                members.BeginUpdate(); members.Items.Clear();
                for (int j = 0; j < draft[i].Count; j++)
                {
                    string label = draft[i][j]; NodeInfo n; nodes.TryGetValue(label, out n);
                    string[] cells = new string[] { (j + 1).ToString(CultureInfo.InvariantCulture), n == null ? "已失效" : n.AirportName, n == null ? "" : n.Display, n == null ? "-" : ProbeLatencyText(n), "", "", n == null ? "" : n.Grade };
                    ListViewItem item = new ListViewItem(cells); item.Tag = label;
                    SetMemberRole(item, n, card.Now);
                    if (n == null || !n.Present || n.Stale) item.ForeColor = Bad;
                    SetNodeIp(item, n, true);
                    members.Items.Add(item);
                }
                // One open row is the drop target for appending; a full exit has
                // none, so a drop there lands on the row it replaces.
                if (draft[i].Count < PoolDepth)
                {
                    ListViewItem open = new ListViewItem(new string[] { "", "", draft[i].Count == 0 ? "从节点库拖入节点" : "拖到这里追加", "", "", "", "" });
                    open.ForeColor = Muted; members.Items.Add(open);
                }
                members.EndUpdate();
                string capacity = draft[i].Count.ToString(CultureInfo.InvariantCulture) + " / " + PoolDepth.ToString(CultureInfo.InvariantCulture);
                card.CountLabel.Text = Config.IsNewUi && draft[i].Count == 0 ? "待加节点   " + capacity : capacity;
                card.CountLabel.Width = TextRenderer.MeasureText(card.CountLabel.Text, Font).Width + Px(6);
                card.CountLabel.ForeColor = draft[i].Count == 0 ? (Config.IsNewUi ? Accent : Bad) : Muted;
                UpdateCardHeading(card, i);
            }
            SizePoolCards(); QueuePoolLayout();
            UpdateButtons();
        }
        // The last success is for display. A failed/skipped check is not proof for IP comparisons.
        private static string ConfirmedIp(NodeInfo n)
        {
            return n.EgressSkippedAt.Length == 0 && n.EgressError.Length == 0
                && (n.CheckStatus.Length == 0 || n.CheckStatus == "ok") ? n.Egress : "";
        }
        private string IpStatusText(NodeInfo n)
        {
            string phase = ProbeLabel(n);
            if (phase.Length > 0) return phase;
            if (n.EgressSkippedAt.Length > 0) return "IP 跳过";
            if (ConfirmedIp(n).Length > 0) return "已测";
            return n.EgressAt.Length > 0 ? "IP 失败" : "IP 未测";
        }
        // Latency, actual IP queries, and skipped queries are independent observations.
        // A skipped query leaves the last actual result (and its own timestamp) intact.
        private void SetNodeIp(ListViewItem item, NodeInfo n, bool poolRow)
        {
            bool serving = poolRow && item.BackColor == Ink.NowBack;
            if (n == null) { item.ToolTipText = (serving ? "核心正在使用 · " : "") + "该节点已不在登记表中"; return; }
            IpMark mark;
            string verdict = IpCaption(n, out mark), ip = n.LastIp;
            bool hasIp = ip.Length > 0, currentIp = mark != IpMark.Unknown && mark != IpMark.Failed;
            SetCell(item, IpColumn, hasIp ? ip : "—",
                !currentIp ? (object)IpMark.Unknown : mark == IpMark.Shared ? (object)IpMark.Shared : null);
            SetCell(item, IpStatusColumn, verdict, mark);

            List<string> lines = new List<string>();
            lines.Add(n.AirportName + " / " + n.Display);
            if (serving) lines.Add("使用中：此出口的核心当前选中该成员；不是草稿顺序或鼠标选中状态。");
            DraftMember member;
            if (!poolRow && assigned.TryGetValue(n.Label, out member)) lines.Add("已加入草稿：" + string.Join("、", member.Places));
            if (n.StatusText.Length > 0) lines.Add(n.StatusText);
            string probeDetail = ProbeDetail(n);
            if (probeDetail.Length > 0) lines.Add(probeDetail);
            if (n.CheckAt.Length > 0) lines.Add("最近联测 " + TestTime(n.CheckAt) + (n.CheckError.Length > 0 ? " · " + n.CheckError : ""));
            lines.Add(LatencyDetail(n));
            if (hasIp) lines.Add("上次成功 IP：" + ip + " · " + (n.LastIpAt.Length == 0 ? "时间未知" : TestTime(n.LastIpAt))
                + (n.LastIpSource.Length > 0 ? " · " + n.LastIpSource : ""));
            if (n.EgressSkippedAt.Length > 0) lines.Add("上次检测跳过了 IP 查询 · " + TestTime(n.EgressSkippedAt));
            else if (n.Egress.Length == 0 && n.EgressAt.Length > 0) lines.Add("上次 IP 查询失败：" + (n.EgressError.Length > 0 ? n.EgressError : "未取得地址") + " · " + TestTime(n.EgressAt));
            if (!currentIp) lines.Add(hasIp ? "保留上次成功地址，不代表本次检测成功。" : "暂无成功的出口 IP 记录。");
            else {
                List<string> where;
                if (ipSlots.TryGetValue(n.Egress, out where)) {
                    if (!assigned.ContainsKey(n.Label)) lines.Add("加入后将有 " + (where.Count + 1) + " 个草稿槽位共用此 IP。");
                    lines.Add("草稿中使用此 IP 的槽位：" + string.Join("、", where));
                } else lines.Add("草稿中没有已测槽位使用此 IP。");
                if (unknownIpSlots > 0) lines.Add("有 " + unknownIpSlots + " 个草稿槽位暂无可比 IP；仅比较已知地址。");
            }
            string tip = string.Join("\r\n", lines.ToArray());
            if (item.ToolTipText != tip) item.ToolTipText = tip;
        }
        // Writing any ListView cell rewrites and repaints its whole row, even with the same text.
        // Only a real change may touch the control; a mark-only change repaints just that cell.
        private static void SetCell(ListViewItem item, int column, string text, object tag)
        {
            ListViewItem.ListViewSubItem cell = item.SubItems[column];
            bool marked = !Equals(cell.Tag, tag);
            cell.Tag = tag;
            if (cell.Text != text) cell.Text = text;
            else if (marked && item.ListView != null && item.ListView.IsHandleCreated) item.ListView.Invalidate(cell.Bounds);
        }
        private void SetMeasuredCells(ListViewItem item, NodeInfo n, bool poolRow)
        {
            SetCell(item, LatencyColumn, ProbeLatencyText(n), null);
            SetCell(item, QualityColumn, n.Grade, null);
            SetNodeIp(item, n, poolRow);
        }
        private void SizeLatencyStatus(FlowLayoutPanel row)
        {
            int used = 0;
            foreach (Control c in new Control[] { latencyRefreshButton, latencyStopButton, latencyInterval }) used += c.Width + c.Margin.Horizontal;
            int width = Math.Max(Px(160), row.ClientSize.Width - row.Padding.Horizontal - used - latencyStatus.Margin.Horizontal - Px(4));
            if (latencyStatus.Width != width) latencyStatus.Width = width;
        }
        // Each pair of cards (one grid row) is as tall as its fuller exit: the
        // members plus the open drop row, measured from a real row so DPI and
        // font decide it. The fixed six-row card hid members 6-8 of an
        // eight-deep exit behind a scrollbar.
        private void SizePoolCards()
        {
            if (poolGrid == null) return;
            int row = PoolRowHeight(), head = Font.Height + Px(12), total = 0;
            int[] rowSlots = new int[poolGrid.RowCount];
            int natural = 0, allSlots = 0;
            for (int r = 0; r < poolGrid.RowCount; r++) {
                int right = r * 2 + 1;
                rowSlots[r] = Math.Max(PoolRows(r * 2), right < draft.Count ? PoolRows(right) : 0);
                natural += Px(3) * 2 + 2 + head + rowSlots[r] * row + Px(2);
                allSlots += rowSlots[r];
            }
            int viewport = poolScroll == null ? 0 : poolScroll.ClientSize.Height;
            int itemHeight = row;
            if (Config.IsNewUi && allSlots > 0 && viewport > natural)
                itemHeight = Math.Min(256, row + (viewport - natural) / allSlots); // WinForms ImageList limit on tall, sparsely populated boards.
            poolGrid.SuspendLayout();
            for (int r = 0; r < poolGrid.RowCount; r++)
            {
                int left = r * 2, right = left + 1;
                int rows = rowSlots[r], rowHeight = Config.IsNewUi ? itemHeight : row;
                if (Config.IsNewUi) {
                    SetPoolItemHeight(cards[left].Members, itemHeight);
                    if (right < cards.Count) SetPoolItemHeight(cards[right].Members, itemHeight);
                }
                int height = Px(3) * 2 + 2 + head + rows * rowHeight + Px(2);
                poolGrid.RowStyles[r].Height = height; total += height;
            }
            poolGrid.Height = total;
            poolGrid.ResumeLayout();
            if (Config.IsNewUi && poolScroll != null) poolScroll.SetContentExtent(total);
        }
        private void QueuePoolLayout()
        {
            if (!Config.IsNewUi || poolLayoutPending || IsDisposed || !IsHandleCreated || poolScroll == null) return;
            poolLayoutPending = true;
            BeginInvoke((MethodInvoker)delegate {
                poolLayoutPending = false;
                if (!IsDisposed && poolScroll != null && draft.Count > 0 && draft.Count == cards.Count) SizePoolCards();
            });
        }

        private void SizePoolActions()
        {
            if (!Config.IsNewUi || poolActions == null || poolActions.Controls.Count == 0) return;
            int count = poolActions.Controls.Count;
            int margin = Px(4), height = Px(58), gap = margin * 2;
            int available = Math.Max(1, poolActions.ClientSize.Width - poolActions.Padding.Horizontal);
            // Widen a cell to its own label before wrapping: with the default button padding,
            // 发布到新出口 lost its last character at normal width and "发布到" plus the rest
            // of every label was cut off in a narrow window.
            int minCell = Px(64);
            foreach (Control control in poolActions.Controls) {
                control.Font = control == applyButton ? poolPrimaryFont : poolActionFont;
                Button button = control as Button;
                if (button != null) { button.TextAlign = ContentAlignment.MiddleCenter; button.Padding = Padding.Empty; button.UseMnemonic = false; }
                int needed = TextRenderer.MeasureText(control.Text, control.Font, Size.Empty, TextFormatFlags.SingleLine).Width + Px(12) + gap;
                if (needed > minCell) minCell = needed;
            }
            int columns = Math.Max(1, Math.Min(count, available / minCell));
            int rows = (count + columns - 1) / columns;
            columns = (count + rows - 1) / rows; // balance rows so wrapping never leaves one orphan button
            int cell = Math.Max(minCell, available / columns);
            foreach (Control control in poolActions.Controls) {
                control.Margin = new Padding(margin, Px(3), margin, Px(3));
                control.AutoSize = false;
                control.Size = new Size(Math.Max(Px(64), cell - gap), height);
            }
            int wanted = poolActions.Padding.Vertical + rows * (height + Px(6));
            if (poolActions.Height != wanted) poolActions.Height = wanted;
            bool wrap = rows > 1;
            if (poolActions.WrapContents != wrap) poolActions.WrapContents = wrap;
        }

        // Rows a card shows: its members, plus the open row while there is room.
        private int PoolRows(int index)
        {
            int members = draft[index].Count;
            return members >= PoolDepth ? Math.Max(1, members) : members + 1;
        }
        private int PoolRowHeight()
        {
            foreach (ExitCard card in cards) {
                int row = MeasurePoolRow(card.Members);
                if (row > 0) return row;
            }
            return Font.Height + Px(4);
        }

        private int MeasurePoolRow(ListView view)
        {
            int cached;
            if (poolBaseItemHeights.TryGetValue(view, out cached)) return cached;
            int height = 0;
            if (view.IsHandleCreated && view.Items.Count > 0) {
                try { height = view.GetItemRect(0).Height; } catch (ArgumentException) { }
            }
            if (height <= 0) height = Font.Height + Px(4);
            poolBaseItemHeights[view] = height;
            return height;
        }
        private void RefreshLibrary()
        {
            if (library == null) return; string query = search.Text.Trim();
            string selectedAirport = SelectedName(airport, AllAirports);
            string selectedRegion = SelectedName(region, AllRegions);
            // Selection follows node identity. The viewport follows its position,
            // never a node whose new latency may move it to the opposite end.
            HashSet<string> keepSelected = new HashSet<string>(StringComparer.Ordinal);
            foreach (ListViewItem item in library.SelectedItems)
            { string sel = item.Tag as string; if (sel != null) keepSelected.Add(sel); }
            string keepFocus = library.FocusedItem == null ? null : library.FocusedItem.Tag as string;
            LibraryViewport viewport = CaptureLibraryViewport();
            List<NodeInfo> all = new List<NodeInfo>();
            foreach (NodeInfo n in nodes.Values) if (LibraryShows(n, selectedAirport, selectedRegion, query)) all.Add(n);
            all.Sort(CompareNodes);
            librarySortPending = false;
            library.BeginUpdate();
            try {
                library.Items.Clear();
                foreach (NodeInfo n in all)
                {
                    string availability = (!n.Present || n.Stale) ? " [旧配置]" : "";
                    ListViewItem item = new ListViewItem(new string[] { n.AirportName + availability, n.Region, n.Display, ProbeLatencyText(n), "", "", n.Grade }); item.Tag = n.Label;
                    if (assigned.ContainsKey(n.Label)) SetNodeTitle(item, n, NodeRole.Assigned);
                    SetNodeIp(item, n, false);
                    if (!n.Present || n.Stale) item.ForeColor = Bad;
                    library.Items.Add(item);
                    if (keepSelected.Contains(n.Label)) item.Selected = true;
                    if (n.Label == keepFocus) item.Focused = true;
                }
                // Scroll back while drawing is suspended: the one repaint is already at the reader's place.
                RestoreLibraryViewport(viewport);
            } finally { library.EndUpdate(); }
            if (airportLatencyButton != null) {
                quickCount = all.Count(n => n.Present && !n.Stale);
                airportLatencyButton.Text = "快测延迟 (" + quickCount + ")";
            }
            UpdateButtons();
            if (libraryHeading != null) {
                libraryHeading.Text = all.Count == 0 ? "节点库  ·  无匹配，可清空搜索或调整筛选"
                    : "节点库  ·  " + all.Count + " 个匹配     /     Ctrl+F 搜索";
                tips.SetToolTip(libraryHeading, "已加入按节点标签标记；IP 状态与当前草稿的已测地址比对，不计算其他未加入候选。黄色表示草稿重复。");
            }
        }
        private bool LibraryShows(NodeInfo n, string selectedAirport, string selectedRegion, string query)
        {
            return Available(n)
                && (selectedAirport == AllAirports || selectedAirport == n.AirportName || selectedAirport == n.Airport)
                && (selectedRegion == AllRegions || selectedRegion == n.Region)
                && (query.Length == 0 || n.SearchText.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0);
        }
        private bool LibraryMembershipChanged(ICollection<string> labels)
        {
            string selectedAirport = SelectedName(airport, AllAirports), selectedRegion = SelectedName(region, AllRegions), query = search.Text.Trim();
            HashSet<string> shown = new HashSet<string>(StringComparer.Ordinal);
            foreach (ListViewItem item in library.Items) { string label = item.Tag as string; if (label != null) shown.Add(label); }
            foreach (string label in labels) {
                NodeInfo n;
                if (nodes.TryGetValue(label, out n) && LibraryShows(n, selectedAirport, selectedRegion, query) != shown.Contains(label)) return true;
            }
            return false;
        }
        // Streaming results never move rows; when a round ends the list is re-sorted once,
        // scrolled back before the single repaint.
        private bool librarySortPending;
        private void SettleLibraryOrder()
        {
            if (!librarySortPending || library == null) return;
            librarySortPending = false;
            LibraryViewport viewport = CaptureLibraryViewport();
            library.BeginUpdate();
            try {
                library.ListViewItemSorter = new LibraryLatencyComparer(this); library.ListViewItemSorter = null;
                RestoreLibraryViewport(viewport);
            } finally { library.EndUpdate(); }
        }
        private struct LibraryViewport
        {
            public int Index, Top, Horizontal;
        }
        private LibraryViewport CaptureLibraryViewport()
        {
            ListViewItem top = library.TopItem;
            return new LibraryViewport {
                Index = top == null ? 0 : top.Index, Top = top == null ? 0 : top.Bounds.Top,
                Horizontal = library.IsHandleCreated ? Native.GetScrollPos(library.Handle, 0) : 0
            };
        }
        private void RestoreLibraryViewport(LibraryViewport viewport)
        {
            if (library.Items.Count == 0 || !library.IsHandleCreated) return;
            int index = Math.Min(viewport.Index, library.Items.Count - 1);
            library.TopItem = library.Items[index];
            int dy = viewport.Index == 0 ? 0 : library.Items[index].Bounds.Top - viewport.Top;
            int dx = viewport.Horizontal - Native.GetScrollPos(library.Handle, 0);
            if (dx != 0 || dy != 0) Native.SendMessage(library.Handle, 0x1014, (IntPtr)dx, (IntPtr)dy); // LVM_SCROLL
        }
        // Both windows start with ascending numeric latency, missing samples last.
        // A user header click changes the order; background refresh never does.
        private int CompareNodes(NodeInfo x, NodeInfo y)
        {
            int result;
            switch (sortColumn)
            {
                case 0: result = string.Compare(x.AirportName, y.AirportName, StringComparison.CurrentCulture); break;
                case 1: result = string.Compare(x.Region, y.Region, StringComparison.CurrentCulture); break;
                case NodeNameColumn: result = string.Compare(x.Display, y.Display, StringComparison.CurrentCulture); break;
                case LatencyColumn: result = CompareMeasured(DisplayLatency(x), DisplayLatency(y)); break;
                case IpColumn: result = string.CompareOrdinal(x.LastIp, y.LastIp); break;
                case IpStatusColumn: IpMark mark; result = string.Compare(IpCaption(x, out mark), IpCaption(y, out mark), StringComparison.CurrentCulture); break;
                case QualityColumn: result = CompareGrade(x.Grade, y.Grade); break;
                default: result = 0; break;
            }
            if (result != 0) return sortDescending ? -result : result;
            // Ties fall back to label so the order is total and a refresh cannot
            // reshuffle equal rows under the pointer.
            return string.Compare(x.Label, y.Label, StringComparison.CurrentCulture);
        }
        // Unmeasured sorts last whichever direction is active: it is unknown, not
        // zero. sortDescending is undone here so the negation above cannot lift
        // an unmeasured row to the top.
        private int CompareMeasured(int a, int b)
        {
            bool ha = a > 0, hb = b > 0;
            if (ha != hb) return (ha ? -1 : 1) * (sortDescending ? -1 : 1);
            return ha ? a.CompareTo(b) : 0;
        }
        // A is best, F is worst, blank is unmeasured and sorts last.
        private int CompareGrade(string a, string b)
        {
            bool ha = a != null && a.Length > 0, hb = b != null && b.Length > 0;
            if (ha != hb) return (ha ? -1 : 1) * (sortDescending ? -1 : 1);
            return ha ? string.Compare(a, b, StringComparison.Ordinal) : 0;
        }
        private void SortLibrary(object sender, ColumnClickEventArgs e)
        {
            if (e.Column == sortColumn) sortDescending = !sortDescending;
            else { sortColumn = e.Column; sortDescending = false; }
            string name = e.Column >= 0 && e.Column < library.Columns.Count
                ? library.Columns[e.Column].Text : e.Column.ToString(CultureInfo.InvariantCulture);
            AppendLog("按" + name + (sortDescending ? " 降序" : " 升序") + "排序");
            RefreshLibrary();
            if (library.Items.Count > 0) library.TopItem = library.Items[0];
        }
        // What the two dropdowns show while nothing is narrowed down. The filter
        // chain compares against these, so they cannot be retyped per call site.
        private const string AllAirports = "全部机场";
        private const string AllRegions = "全部地区";
        // Every filter that is currently narrowing the library, for the batch-test
        // confirmation: "23 nodes" alone does not say which 23.
        private string FilterSummary()
        {
            List<string> parts = new List<string>();
            string selectedAirport = SelectedName(airport, AllAirports);
            string selectedRegion = SelectedName(region, AllRegions);
            if (selectedRegion != AllRegions) parts.Add("地区=" + selectedRegion);
            if (selectedAirport != AllAirports) parts.Add("机场=" + selectedAirport);
            string query = search == null ? "" : search.Text.Trim();
            if (query.Length > 0) parts.Add("搜索=" + query);
            if (onlyAvailable != null && onlyAvailable.Checked) parts.Add("仅可用");
            if (onlyUnused != null && onlyUnused.Checked) parts.Add("仅未分配");
            return parts.Count == 0 ? "无筛选" : string.Join(" ", parts.ToArray());
        }
        // The draft only ever lived in memory until the operator pressed save,
        // and that press was the one step nobody could explain. Every edit now
        // goes straight to disk; draftSaved stays false until the backend agrees.
        private void MarkDraftChanged()
        {
            draftSaved = false; validationOk = false; IndexDraftSlots(); RefreshPools(); FillAirports(); FillRegions(); RefreshLibrary(); ApplyStats(); AutoSaveDraft();
        }
        private void AutoSaveDraft()
        {
            if (draftRevision.Length == 0) return;
            // A drag during a backend call cannot write now, but it must not be
            // lost either: remember it and let SetBusy flush it, so 自动保存 never
            // quietly means "saved everything except your last move".
            if (busy) { draftSavePending = true; AppendLog("后台正在忙, 这次改动排队等待落盘。"); return; }
            draftSavePending = false;
            // Only the draft call. It used to chain a full `state` refresh, which
            // re-ran the whole window -- 345 library rows, both dropdowns and all
            // pool cards -- for every single drag: that was the flash, and the
            // rebuild threw away the library scroll position and the selection.
            // The draft response already carries `validation`, which is the only
            // thing that actually changed, so nothing here needs the round trip.
            RunCommand("draft", DraftPayload(),
                delegate(Dictionary<string, object> d) {
                    object[] saved;
                    bool refreshed = !ReadExitRows(d, "exits", out saved) || !MatchesDraft(saved)
                        || Safe.JoinArray(d, "draft_updates") != draftUpdatesLogged;
                    draftSaved = true;
                    draftRevision = Safe.GetString(d, "revision");
                    Dictionary<string, object> validation = Safe.GetDict(d, "validation");
                    validationOk = Safe.GetBool(validation, "ok");
                    LogValidation(validation);
                    ApplyStats(); UpdateButtons();
                    if (refreshed) RunCommand("state", Empty(), HandleState, "正在显示自动更新的草稿");
                },
                delegate { draftSaved = false; validationOk = false; AppendLog("草稿自动保存失败, 改动只在内存里, 请修正后重试。"); ApplyStats(); UpdateButtons(); },
                "正在自动保存草稿");
        }

        private void LibraryDrag(object sender, ItemDragEventArgs e)
        {
            if (library.SelectedItems.Count == 0) return;
            if (library.SelectedItems.Count > PoolDepth)
            { AppendLog("一次最多拖入" + PoolDepth.ToString(CultureInfo.InvariantCulture) + "个节点, 当前选了" + library.SelectedItems.Count.ToString(CultureInfo.InvariantCulture) + "个"); return; }
            List<DragInfo> items = new List<DragInfo>();
            foreach (ListViewItem item in library.SelectedItems)
            {
                string label = item.Tag as string; NodeInfo n;
                if (label == null || !nodes.TryGetValue(label, out n) || !n.Present || n.Stale) continue;
                items.Add(new DragInfo { Label = label, Pool = -1, Position = -1 });
            }
            if (items.Count > 0) library.DoDragDrop(items.ToArray(), DragDropEffects.Move);
        }
        private void PoolDrag(object sender, ItemDragEventArgs e)
        {
            ListView v = sender as ListView; if (v == null || v.SelectedItems.Count == 0 || v.SelectedItems[0].Tag == null) return;
            int pos = v.SelectedIndices[0]; DragInfo info = new DragInfo { Label = draft[(int)v.Tag][pos], Pool = (int)v.Tag, Position = pos };
            v.DoDragDrop(new DragInfo[] { info }, DragDropEffects.Move);
        }
        private DragInfo[] DragItems(IDataObject data) { return data.GetData(typeof(DragInfo[])) as DragInfo[]; }
        private void DragEnterPool(object sender, DragEventArgs e)
        {
            DragInfo[] info = DragItems(e.Data); e.Effect = info != null && info.Length > 0 ? DragDropEffects.Move : DragDropEffects.None;
        }
        private void DropPool(object sender, DragEventArgs e)
        {
            ListView target = sender as ListView; DragInfo[] items = DragItems(e.Data); if (target == null || items == null) return;
            int pool = (int)target.Tag; Point point = target.PointToClient(new Point(e.X, e.Y)); ListViewItem hit = target.GetItemAt(point.X, point.Y);
            int position = hit == null ? draft[pool].Count : hit.Index;
            // Reordering inside one exit is purely local: it only changes failover
            // priority, so it needs no probe and no admission.
            bool reordered = false;
            List<string> incoming = new List<string>();
            foreach (DragInfo item in items)
            {
                if (item.Pool == pool)
                {
                    if (ReorderInPool(item, position)) { reordered = true; position = Math.Min(position + 1, draft[pool].Count); }
                    continue;
                }
                incoming.Add(item.Label);
            }
            if (incoming.Count > 0)
            {
                // Anything arriving from the library or another exit goes through
                // the backend, which measures what is missing and refuses only on
                // a real conflict such as a stale node identity.
                SendPoolEdit(pool, incoming, position, items.Length == 1 ? items[0].Pool : -1);
                return;
            }
            if (reordered) MarkDraftChanged();
        }
        // Dragging inside one pool sets the member order, and that order is the
        // failover priority the core walks, so it is a real edit, not cosmetics.
        private bool ReorderInPool(DragInfo item, int position)
        {
            List<string> row = draft[item.Pool];
            if (item.Position < 0 || item.Position >= row.Count) return false;
            int to = item.Position < position ? position - 1 : position;
            to = Math.Max(0, Math.Min(to, row.Count - 1));
            if (to == item.Position) return false;
            row.RemoveAt(item.Position); row.Insert(to, item.Label);
            return true;
        }
        // One shape for every add, drag and swap: hand the current draft plus the
        // labels to the backend and let it do the admission. It probes only what
        // is missing, and on refusal the draft on screen is exactly what is on
        // disk, so a rejected drop cannot quietly change the pool.
        private void SendPoolEdit(int pool, List<string> labels, int position, int source = -1)
        {
            if (busy) { AppendLog("后台正在忙, 请等这一步完成再改池子。"); return; }
            if (pool < 0 || pool >= draft.Count || labels == null || labels.Count == 0) return;
            Dictionary<string, object> identities = new Dictionary<string, object>(StringComparer.Ordinal);
            foreach (string label in labels)
            {
                NodeInfo node;
                if (!nodes.TryGetValue(label, out node) || string.IsNullOrEmpty(node.Key))
                { AppendLog("节点目录已变化, 请刷新后再加入: " + label); return; }
                identities[label] = new Dictionary<string, object> { { "airport", node.Airport }, { "key", node.Key } };
            }
            List<object> exits = new List<object>();
            foreach (List<string> row in draft) exits.Add(row.ToArray());
            Dictionary<string, object> payload = new Dictionary<string, object> {
                { "exits", exits.ToArray() }, { "labels", labels.ToArray() },
                { "target", pool }, { "expected_nodes", identities },
            };
            if (position >= 0) payload["position"] = position;
            if (source >= 0) payload["source"] = source;
            selectedPool = pool;
            RunCommand("edit", payload, delegate(Dictionary<string, object> d) {
                draftSaved = true; LogMessages(d); HandleState(d);
            }, ReloadTestState, "正在加入并按需补测");
        }
        private void MoveSelected(int delta)
        {
            if (busy || selectedPool < 0 || selectedPool >= cards.Count) return;
            ListView members = cards[selectedPool].Members;
            if (members.SelectedIndices.Count == 0) return;
            int from = members.SelectedIndices[0], to = from + delta;
            if (from >= draft[selectedPool].Count) return;
            if (to < 0 || to >= draft[selectedPool].Count) return; string label = draft[selectedPool][from]; draft[selectedPool].RemoveAt(from); draft[selectedPool].Insert(to, label); MarkDraftChanged(); members.Items[to].Selected = true;
        }
        private void RemoveSelected()
        {
            if (busy || selectedPool < 0 || selectedPool >= cards.Count) return;
            ListView members = cards[selectedPool].Members;
            if (members.SelectedIndices.Count == 0 || members.SelectedIndices[0] >= draft[selectedPool].Count) return;
            draft[selectedPool].RemoveAt(members.SelectedIndices[0]); MarkDraftChanged();
        }
        private List<string> SelectedLibraryLabels()
        {
            List<string> labels = new List<string>(); HashSet<string> seen = new HashSet<string>(StringComparer.Ordinal);
            if (library == null) return labels;
            foreach (ListViewItem item in library.SelectedItems)
            {
                string label = item.Tag as string; NodeInfo node;
                if (label != null && seen.Add(label) && nodes.TryGetValue(label, out node) && node.Present && !node.Stale) labels.Add(label);
            }
            return labels;
        }
        private object DraftPayload()
        {
            List<object> exits = new List<object>(); foreach (List<string> row in draft) exits.Add(row.ToArray()); return new Dictionary<string, object> { { "exits", exits.ToArray() } };
        }
        private void TestLibrarySelected(bool quality)
        {
            List<string> labels = SelectedLibraryLabels();
            if (labels.Count == 0) { AppendLog("请先在右侧节点库选择节点"); return; }
            RunBatchTests(labels, quality);
        }
        private void TestAll(bool quality)
        {
            List<string> labels = new List<string>(); HashSet<string> seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (ListViewItem item in library.Items)
            {
                string label = item.Tag as string; NodeInfo node;
                if (label != null && seen.Add(label) && nodes.TryGetValue(label, out node) && node.Present && !node.Stale) labels.Add(label);
            }
            if (labels.Count == 0) { AppendLog("当前筛选结果没有可检测节点"); return; }
            string kind = quality ? "全量 IP/质量检测" : "全量延迟/IP检测";
            string detail = "测量连接延迟，有有效样本就查询同一节点的出口 IP。" + (quality ? "三次采样全部通过后再评估站点质量。" : "不做站点质量评分。");
            string scope = FilterSummary();
            if (MessageBox.Show(this, "即将" + kind + " " + scope + " 的 " + labels.Count.ToString(CultureInfo.InvariantCulture) + " 个节点?\r\n" + detail, Config.Title, MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
            AppendLog("准备" + kind + ": " + scope + " / " + labels.Count.ToString(CultureInfo.InvariantCulture) + " 个节点");
            RunBatchTests(labels, quality);
        }
        private void RunBatchTests(List<string> labels, bool quality)
        {
            if (busy || labels == null || labels.Count == 0) return;
            List<string> work = new List<string>(labels);
            Dictionary<string, object> identities = new Dictionary<string, object>(StringComparer.Ordinal);
            foreach (string label in work)
            {
                NodeInfo node;
                if (!nodes.TryGetValue(label, out node) || string.IsNullOrEmpty(node.Key))
                {
                    AppendLog("节点目录已变化, 请刷新后再测: " + label);
                    return;
                }
                identities[label] = new Dictionary<string, object> { { "airport", node.Airport }, { "key", node.Key } };
            }
            work.Sort(delegate(string a, string b) { return CompareProbePriority(nodes[a], nodes[b]); });
            Backend interruptedLatency = PauseLatencyForOperation();
            SetBusy(true, (quality ? "正在 IP/质量检测 " : "正在延迟/IP检测 ") + "0/" + work.Count.ToString(CultureInfo.InvariantCulture));
            // One backend for the whole run, so closing the window can stop the
            // batch in flight (process tree) and keep the next one from starting.
            Backend backend = new Backend();
            batchBackend = backend;
            ProbeRound checks = BeginProbeRound(work);
            Thread t = new Thread(delegate()
            {
                try
                {
                    if (interruptedLatency != null) interruptedLatency.Cancel();
                    latencyIdle.WaitOne();
                    int done = 0;
                    while (done < work.Count)
                    {
                        if (backend.Cancelled) break;
                        int limit = quality ? 25 : 200;
                        int count = Math.Min(limit, work.Count - done);
                        List<string> batch = work.GetRange(done, count);
                        Dictionary<string, object> expected = new Dictionary<string, object>(StringComparer.Ordinal);
                        foreach (string label in batch) expected[label] = identities[label];
                        BackendResult result = backend.Run("test", new Dictionary<string, object> {
                            { "labels", batch.ToArray() }, { "quality", quality }, { "expected_nodes", expected }, { "with_ip", true }, { "stream_events", true }
                        }, delegate(string p) { BeginInvoke((MethodInvoker)delegate { AppendLog(p); }); },
                        delegate(Dictionary<string, object> message) { PostLatency(delegate { if (batchBackend == backend && !backend.Cancelled) HandleProbeEvent(checks, message); }); });
                        if (backend.Cancelled) break;
                        bool completed = result.Data != null && Safe.GetBool(result.Data, "ok");
                        Invoke((MethodInvoker)delegate
                        {
                            HandleProbeReply(checks, result.Data, batch);
                            if (!string.IsNullOrEmpty(result.Error)) AppendLog(result.Error);
                            if (result.Data == null) AppendLog("检测没有返回有效结果, 已停止后续批次。");
                            else
                            {
                                LogMessages(result.Data);
                                ShowTestResults(result.Data);
                                if (!completed) AppendLog("检测已停止, 上方是具体原因。请修正后再测。");
                            }
                        });
                        if (!completed) break;
                        done += count;
                        int finished = done;
                        BeginInvoke((MethodInvoker)delegate { ShowProgress("已检测 " + finished.ToString(CultureInfo.InvariantCulture) + "/" + work.Count.ToString(CultureInfo.InvariantCulture)); });
                    }
                }
                catch (Exception ex) { BeginInvoke((MethodInvoker)delegate { AppendLog("检测线程失败: " + Safe.Clean(ex.Message)); }); }
                finally
                {
                    BeginInvoke((MethodInvoker)delegate {
                        FinishProbeRound(checks, backend.Cancelled);
                        batchBackend = null;
                        SetBusy(false, "");
                        if (backend.Cancelled) AppendLog("检测已取消, 已测完的节点结果已写入登记表。");
                        // The close the user confirmed waited for the child tree
                        // to die; OnClosing now sees an idle window.
                        if (closeAfterCancel) { Close(); return; }
                        ReloadTestState();
                    });
                }
            });
            t.IsBackground = true; t.Name = quality ? "quality-all" : "test-all"; t.Start();
        }
        // A refused edit or interrupted batch may already have saved node measurements.
        private void ReloadTestState() { RunCommand("state", Empty(), HandleState, "正在刷新检测结果"); }
        private void ShowTestResults(Dictionary<string, object> d)
        {
            foreach (object item in Safe.GetArray(d, "results"))
            {
                Dictionary<string, object> row = item as Dictionary<string, object>; if (row == null) continue;
                Dictionary<string, object> q = Safe.GetDict(row, "quality");
                int median = Safe.GetInt(row, "median");
                string ip = Safe.GetString(row, "egress");
                string check = Safe.GetString(row, "check_status");
                string ipResult = check == "connection_failed" ? "连接失败，未发起 IP 查询"
                    : check == "error" ? "检测失败：" + Safe.GetString(row, "check_error")
                    : check == "ip_failed" ? "IP 失败：" + Safe.GetString(row, "egress_error")
                    : ip.Length > 0 ? "出口 IP " + ip : "没有出口 IP 结果";
                AppendLog(Safe.GetString(row, "label") + ": " + Safe.GetInt(row, "ok") + " 次连接通过，" + (median > 0 ? "中位数 " + median + " ms" : "无有效延迟") + "，" + ipResult + (q == null ? "" : "，质量 " + Safe.GetString(q, "grade") + " " + Safe.GetInt(q, "score")));
                LogMessages(row);
            }
        }
        private void ApplyCandidate(object sender, EventArgs e)
        {
            if (busy || !draftSaved || !validationOk) return;
            if (Config.IsNewUi && TrialBlocksPublish) return;
            string destination = Config.IsNewUi ? "新出口" : "运行池";
            // The first new-instance publish has no old configuration to fall
            // back to, so it is an ordinary confirmed publish with no countdown.
            bool timed = Config.IsNewUi && hasPublished;
            string nodes = draft.Count.ToString(CultureInfo.InvariantCulture);
            string question = "发布到" + destination + "？\r\n将重新校验 " + nodes + " 组节点，使用这些出口的现有连接可能中断。";
            if (Config.IsNewUi) question += timed
                ? "\r\n新出口会重启。请在 2 分钟内检查业务并点「保留本次发布」，否则自动回退。也可点「立即回退」。"
                : "\r\n首次发布没有旧配置可回退，验证通过后将直接生效。";
            else question += "取消不会发布。";
            if (MessageBox.Show(this, question, "确认发布", MessageBoxButtons.OKCancel, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.OK) return;
            Dictionary<string, object> payload = new Dictionary<string, object> { { "confirm", true }, { "expected_revision", draftRevision } };
            if (timed) payload["trial_seconds"] = 120;
            RunCommand("apply", payload, delegate(Dictionary<string, object> d) {
                if (!Config.IsNewUi)
                {
                    AppendLog("已发布到" + destination);
                    RunCommand("state", Empty(), HandleState, "正在刷新池状态");
                    return;
                }
                Dictionary<string, object> next = Safe.GetDict(d, "trial");
                if (timed) AdoptTrialReply(d);
                else AppendLog("已发布到" + destination);
                // Refresh inventory without letting a plain successful state reply
                // overwrite the trial outcome we just received.
                RunCommand("state", Empty(), delegate(Dictionary<string, object> state) {
                    HandleState(state);
                    if (!state.ContainsKey("trial") && next != null) AdoptTrial(next);
                }, ReloadTestState, "正在刷新池状态");
            }, ReloadTestState, "正在发布到" + destination);
        }

        private void OnClosing(object sender, FormClosingEventArgs e)
        {
            if (busy)
            {
                e.Cancel = true;
                Backend running = batchBackend;
                // Only a node test is safe to abandon: every finished node is
                // already merged into the registry. Draft, emit and apply calls
                // write shared files and must be allowed to finish.
                if (running == null) { AppendLog("操作进行中, 完成后可关闭窗口。"); return; }
                if (closeAfterCancel) { AppendLog("正在停止检测, 停止后窗口自动关闭。"); return; }
                if (MessageBox.Show(this, "节点检测还在进行。停止检测并关闭窗口吗?\r\n已完成的逐节点结果会保留，未完成节点将中断。", Config.Title, MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
                // The batch may have ended while the dialog was open.
                if (batchBackend != running) { AppendLog("检测已结束, 请再次关闭窗口。"); return; }
                closeAfterCancel = true;
                ShowProgress("正在停止检测");
                AppendLog("正在停止检测, 停止后窗口自动关闭。");
                // taskkill waits for the tree; keep the UI thread free meanwhile.
                ThreadPool.QueueUserWorkItem(delegate { running.Cancel(); });
                return;
            }
            if (!closingAllowed && !draftSaved) {
                if (MessageBox.Show(this, "上一次改动没有成功落盘, 只在内存里。确定关闭吗?", Config.Title, MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes) { e.Cancel = true; latencyClosePending = false; return; }
                closingAllowed = true;
            }
            if (latencyBackend != null) {
                e.Cancel = true; latencyClosePending = true; StopLatencyRound(); return;
            }
            // A pending trial lives in the backend and its rollback runs detached,
            // so closing the window neither cancels nor confirms it. Tell the
            // operator once instead of blocking the close.
            if (Config.IsNewUi && trial != null && (trial.Phase == "preparing" || trial.Phase == "pending")) {
                if (!trialCloseNoted) {
                    trialCloseNoted = true;
                    string note = trial.Phase == "pending"
                        ? "试发布仍在计时，关闭窗口后照常回退；重开窗口可继续确认或回退。"
                        : "发布正在上线，关闭窗口不会中止本次发布；请重开窗口查看计时并确认保留。";
                    AppendLog(note);
                    MessageBox.Show(this, note, Config.Title, MessageBoxButtons.OK, MessageBoxIcon.Information);
                }
            }
            latencyClosing = true; latencyGeneration++; latencyRound = false; latencyTimer.Stop();
        }
    }
    internal static class Program
    {
        [STAThread]
        private static void Main(string[] args)
        {
            try { Config.Initialize(args); }
            catch (Exception error) { MessageBox.Show(error.Message, "出口台面", MessageBoxButtons.OK, MessageBoxIcon.Error); return; }
            try { Native.SetProcessDPIAware(); } catch { }
            Application.EnableVisualStyles(); Application.SetCompatibleTextRenderingDefault(false);
            Application.ThreadException += delegate(object sender, ThreadExceptionEventArgs e) { HandleException(e.Exception); };
            AppDomain.CurrentDomain.UnhandledException += delegate(object sender, UnhandledExceptionEventArgs e) { HandleException(e.ExceptionObject as Exception ?? new Exception("未知异常")); };
            IntPtr live = Native.FindByExactTitle(Config.Title);
            if (live != IntPtr.Zero) { if (Native.IsIconic(live)) Native.ShowWindow(live, Native.SW_RESTORE); Native.SetForegroundWindow(live); return; }
            string missing = Preflight(); if (missing != null) { MessageBox.Show(missing, Config.Title, MessageBoxButtons.OK, MessageBoxIcon.Error); return; }
            Application.Run(new MainForm());
        }
        private static string Preflight()
        {
            string[] paths = new string[] { Config.Python, Config.Board, Config.Manager }; List<string> missing = new List<string>(); foreach (string path in paths) if (!File.Exists(path)) missing.Add(path);
            return missing.Count == 0 ? null : "缺少必需文件:\r\n" + string.Join("\r\n", missing.ToArray());
        }
        public static void HandleException(Exception ex)
        {
            string path = ""; try { Directory.CreateDirectory(Config.Var); path = Path.Combine(Config.Var, "crash-" + DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + ".log"); File.WriteAllText(path, Safe.RedactLinks(ex.ToString()), new UTF8Encoding(false)); } catch { }
            MessageBox.Show("程序发生未处理异常。\r\n" + Safe.Clean(Safe.RedactLinks(ex.Message)) + (path.Length > 0 ? "\r\n日志: " + path : ""), Config.Title, MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }
}