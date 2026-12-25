// CampusNet.cs -- 校园网重连启动器
//
// campus-net-ui.py 自己是个 tkinter 窗口，本程序不重画界面，只做三件
// 快捷方式做不到的事：
//   1. 单实例。payload 自己没有任何保护；本程序按窗口标题找已开的界面，
//      并用命名互斥量把「找窗口 → 起 payload → 等窗口出现」串起来，
//      快速连点也只开一个。
//   2. 缺依赖时点名具体路径。快捷方式指向的 pythonw 找不到脚本时什么都不说。
//   3. 早死诊断。pythonw 没有控制台，脚本启动即崩时屏幕上一个字都不留；
//      这里用 python.exe 原样重跑一次把 traceback 捞出来给人看。
//
// 编译器是 Windows 自带的 .NET Framework csc.exe，只支持 C# 5：
// 不能用字符串插值、?. 、nameof、async。改动本文件时注意。
//
// 编译：先 python assets\make_icon.py，再 build.cmd

using System;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;

namespace CampusNet
{
    internal static class Config
    {
        // 项目外的依赖，写绝对路径并预检。缺了就报错，绝不静默换一个解释器。
        public const string PythonW = @"D:\APP\Python\pythonw.exe";
        public const string PythonC = @"D:\APP\Python\python.exe";

        // payload 的窗口标题，单实例判据。tkinter 设的就是这四个字。
        public const string WindowTitle = "校园网重连";

        // 启动闸：同一会话里同时只有一个启动器在「找窗口 → 起 payload」。
        public const string LaunchGate = @"Local\OMP.CampusNet.Launcher";
        // 等前一个启动器放闸的上限；超时就照常往下走，不让人一直干等。
        public const int GateWaitMs = 15000;
        // 等 tkinter 窗口出现的上限，之后不再挡后来的启动器。
        public const int WindowWaitMs = 15000;
        // 早死判据：这么久内非 0 退出就用 python.exe 复现 traceback。
        public const int EarlyExitMs = 3000;

        // exe 在 bin\ 里，上一级是项目根。整目录搬走也能自己找到，
        // 不像 upgrade-center 那样把 D:\APP\... 焊死在源码里。
        public static string AppRoot
        {
            get
            {
                string bin = AppDomain.CurrentDomain.BaseDirectory;
                return Path.GetFullPath(Path.Combine(bin, ".."));
            }
        }

        public static string UiScript { get { return Path.Combine(AppRoot, "campus-net-ui.py"); } }
        public static string SrunModule { get { return Path.Combine(AppRoot, "srun.py"); } }
        public static string DataDir { get { return Path.Combine(AppRoot, "data"); } }
        public static string LogDir { get { return Path.Combine(AppRoot, "logs"); } }
    }

    internal static class Native
    {
        [DllImport("user32.dll")]
        public static extern bool SetProcessDPIAware();

        // 标题是中文，必须用 Unicode 版；ANSI 版在非 936 代码页下匹配不上。
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        public static extern int GetWindowTextLength(IntPtr hWnd);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        public static extern int GetWindowText(IntPtr hWnd, StringBuilder buf, int max);

        [DllImport("user32.dll")]
        public static extern bool IsWindowVisible(IntPtr hWnd);

        [DllImport("user32.dll")]
        public static extern bool ShowWindow(IntPtr hWnd, int cmd);

        [DllImport("user32.dll")]
        public static extern bool SetForegroundWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        public static extern bool IsIconic(IntPtr hWnd);

        public delegate bool EnumProc(IntPtr hWnd, IntPtr param);

        [DllImport("user32.dll")]
        public static extern bool EnumWindows(EnumProc cb, IntPtr param);

        public const int SW_RESTORE = 9;

        // 找标题恰好等于 title 的可见顶层窗口。前缀匹配会误伤
        // 「校园网重连 - 设置账号」这类子对话框，所以要求完全相等。
        public static IntPtr FindByExactTitle(string title)
        {
            IntPtr found = IntPtr.Zero;
            EnumProc cb = delegate(IntPtr h, IntPtr p)
            {
                if (!IsWindowVisible(h)) return true;
                int len = GetWindowTextLength(h);
                if (len != title.Length) return true;   // 先比长度，省掉绝大多数取字符串
                StringBuilder sb = new StringBuilder(len + 1);
                GetWindowText(h, sb, sb.Capacity);
                if (string.Equals(sb.ToString(), title, StringComparison.Ordinal))
                {
                    found = h;
                    return false;                        // 找到就停
                }
                return true;
            };
            EnumWindows(cb, IntPtr.Zero);
            return found;
        }
    }

    internal static class Ui
    {
        public static void Error(string text)
        {
            MessageBox.Show(text, "校园网重连", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }

        // traceback 可能几十行。MessageBox 不能选中复制也不能滚动，
        // 所以自己搭一个只读多行框。
        public static void ShowText(string title, string head, string body)
        {
            Form f = new Form();
            f.Text = title;
            f.StartPosition = FormStartPosition.CenterScreen;
            f.Width = 760;
            f.Height = 520;
            f.Font = new Font("Microsoft YaHei UI", 9f);

            Label lab = new Label();
            lab.Text = head;
            lab.Dock = DockStyle.Top;
            lab.Height = 52;
            lab.Padding = new Padding(10, 10, 10, 0);
            lab.AutoSize = false;

            TextBox tb = new TextBox();
            tb.Multiline = true;
            tb.ReadOnly = true;
            tb.ScrollBars = ScrollBars.Both;
            tb.WordWrap = false;
            tb.Dock = DockStyle.Fill;
            tb.Font = new Font("Consolas", 9f);
            tb.Text = body;
            tb.Select(0, 0);

            Button ok = new Button();
            ok.Text = "关闭";
            ok.Dock = DockStyle.Bottom;
            ok.Height = 34;
            ok.Click += delegate(object s, EventArgs e) { f.Close(); };

            f.Controls.Add(tb);
            f.Controls.Add(lab);
            f.Controls.Add(ok);
            f.ShowDialog();
        }
    }

    internal static class Program
    {
        [STAThread]
        private static int Main(string[] args)
        {
            // The desktop switch changes the logon task, never the current daemon.
            if (args.Length > 0 && args[0] == "--startup") return StartupCommand(args);
            try { Native.SetProcessDPIAware(); } catch { }
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            AppDomain.CurrentDomain.UnhandledException += delegate(object s, UnhandledExceptionEventArgs e)
            {
                ReportCrash(e.ExceptionObject as Exception);
            };

            try { return Run(); }
            catch (Exception ex) { ReportCrash(ex); return 1; }
        }

        private static int StartupCommand(string[] args)
        {
            var startup = DesktopStartup.ForTask("CampusNetwork-Logon");
            string error = null;
            try
            {
                if (args.Length != 2 || (args[1] != "status" && args[1] != "on" && args[1] != "off"))
                    throw new ArgumentException("用法：CampusNet.exe --startup status|on|off");
                if (args[1] == "on" && (!File.Exists(Config.PythonW) || !File.Exists(Config.SrunModule)))
                    throw new FileNotFoundException("自启所需的 Python 或 srun.py 不存在。");
                if (args[1] != "status") startup.SetEnabled(args[1] == "on");
            }
            catch (Exception ex) { error = DesktopStartup.ErrorMessage(ex); }
            DesktopStartup.State state = startup.Read();
            string json = new JavaScriptSerializer().Serialize(new { enabled = state.Enabled, canToggle = state.CanToggle, text = state.Text, error = error });
            // WinExe has no console. Write UTF-8 to the caller's redirected
            // pipe; Console.OutputEncoding would fail with CREATE_NO_WINDOW.
            byte[] bytes = Encoding.UTF8.GetBytes(json + "\n");
            using (Stream output = Console.OpenStandardOutput()) output.Write(bytes, 0, bytes.Length);
            return error == null ? 0 : 1;
        }

        private static int Run()
        {
            // python 起来到 tkinter 建好窗口要一两秒。只在开头找一次窗口的话，
            // 这段时间里再双击，第二个启动器也找不到窗口，于是起第二个 python
            // (2026-10-30 实测连点两下开出两个界面)。用命名互斥量把整段串起来，
            // 后来的启动器排队，轮到它时窗口已经在了，只拉到前台。
            Process p;
            Stopwatch clock;
            using (Mutex gate = new Mutex(false, Config.LaunchGate))
            {
                bool held;
                try { held = gate.WaitOne(Config.GateWaitMs); }
                catch (AbandonedMutexException) { held = true; }   // 前一个启动器死在闸里
                try
                {
                    // 1. 已经开着就把它拉到前台，不起第二个 python。
                    IntPtr live = Native.FindByExactTitle(Config.WindowTitle);
                    if (live != IntPtr.Zero)
                    {
                        if (Native.IsIconic(live)) Native.ShowWindow(live, Native.SW_RESTORE);
                        Native.SetForegroundWindow(live);
                        return 0;
                    }

                    // 2. 预检。缺什么就说缺哪个绝对路径。
                    string missing = Preflight();
                    if (missing != null) { Ui.Error(missing); return 1; }

                    // 3. 起 payload。pythonw 没有控制台，不重定向任何流。
                    p = new Process();
                    p.StartInfo.FileName = Config.PythonW;
                    p.StartInfo.Arguments = "\"" + Config.UiScript + "\"";
                    p.StartInfo.WorkingDirectory = Config.AppRoot;
                    p.StartInfo.UseShellExecute = false;
                    p.StartInfo.CreateNoWindow = true;
                    p.Start();
                    clock = Stopwatch.StartNew();

                    // 窗口出现或进程退出前一直占着闸。
                    while (clock.ElapsedMilliseconds < Config.WindowWaitMs)
                    {
                        if (p.WaitForExit(100)) break;
                        if (Native.FindByExactTitle(Config.WindowTitle) != IntPtr.Zero) break;
                    }
                }
                finally
                {
                    if (held) gate.ReleaseMutex();
                }
            }

            // 4. 早死诊断。窗口出现前就退出，或起来 3 秒内退出，都算早死；
            //    之后还活着就算起来了。
            if (!p.HasExited)
            {
                long left = Config.EarlyExitMs - clock.ElapsedMilliseconds;
                if (left <= 0 || !p.WaitForExit((int)left)) return 0;
            }
            if (p.ExitCode == 0) return 0;   // 正常自行退出，不打扰

            Diagnose(p.ExitCode);
            return 1;
        }

        private static string Preflight()
        {
            if (!File.Exists(Config.PythonW))
                return "找不到 Python 解释器：\r\n" + Config.PythonW
                     + "\r\n\r\n校园网重连界面靠它启动。";
            if (!File.Exists(Config.PythonC))
                return "找不到控制台版 Python：\r\n" + Config.PythonC
                     + "\r\n\r\n启动失败时要用它复现错误。";
            if (!File.Exists(Config.UiScript))
                return "找不到界面脚本：\r\n" + Config.UiScript;
            // campus-net-ui.py 把自己所在目录插进 sys.path 后 import srun，
            // 所以 srun.py 必须与它同目录，缺了会在 import 时就崩。
            if (!File.Exists(Config.SrunModule))
                return "找不到 srun.py：\r\n" + Config.SrunModule
                     + "\r\n\r\n界面脚本要从同目录 import 它，缺了启动即失败。";
            try { Directory.CreateDirectory(Config.DataDir); }
            catch (Exception ex)
            {
                return "建不出数据目录：\r\n" + Config.DataDir + "\r\n\r\n" + ex.Message;
            }
            return null;
        }

        // 用控制台版 python.exe 原样重跑一次，把 traceback 捞出来。
        // 上一个进程已经死了，所以不会出现两个窗口。
        private static void Diagnose(int firstExit)
        {
            string captured;
            try
            {
                Process p = new Process();
                p.StartInfo.FileName = Config.PythonC;
                p.StartInfo.Arguments = "\"" + Config.UiScript + "\"";
                p.StartInfo.WorkingDirectory = Config.AppRoot;
                p.StartInfo.UseShellExecute = false;
                p.StartInfo.CreateNoWindow = true;
                p.StartInfo.RedirectStandardOutput = true;
                p.StartInfo.RedirectStandardError = true;
                p.StartInfo.StandardOutputEncoding = Encoding.UTF8;
                p.StartInfo.StandardErrorEncoding = Encoding.UTF8;

                StringBuilder buf = new StringBuilder();
                // 两个流都必须异步收。同步地先 ReadToEnd 一个再读另一个，
                // 子进程把另一个流的缓冲区写满时双方会互等，这里就卡死。
                DataReceivedEventHandler sink = delegate(object s, DataReceivedEventArgs e)
                {
                    if (e.Data != null) lock (buf) buf.AppendLine(e.Data);
                };
                p.OutputDataReceived += sink;
                p.ErrorDataReceived += sink;
                p.Start();
                p.BeginOutputReadLine();
                p.BeginErrorReadLine();
                if (!p.WaitForExit(15000))
                {
                    // 15 秒没退出说明它这次跑起来了，第一次的失败不可复现。
                    try { p.Kill(); } catch { }
                    lock (buf) buf.AppendLine("[复现进程 15 秒未退出，已终止]");
                }
                lock (buf) captured = buf.ToString();
            }
            catch (Exception ex)
            {
                captured = "复现时又出错：" + ex.Message;
            }

            if (captured.Trim().Length == 0)
                captured = "（python.exe 什么也没输出，只有退出码 "
                         + firstExit.ToString(CultureInfo.InvariantCulture) + "）";

            Ui.ShowText("校园网重连启动失败",
                "界面进程刚启动就退出了，退出码 "
                + firstExit.ToString(CultureInfo.InvariantCulture)
                + "。下面是用 python.exe 复现出来的输出：",
                captured);
        }

        private static void ReportCrash(Exception ex)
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
            try
            {
                Ui.Error("校园网重连启动器出错了：\r\n\r\n" + text
                    + (path != null ? ("\r\n\r\n已写入 " + path) : ""));
            }
            catch { }
        }
    }
}
