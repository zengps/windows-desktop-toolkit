// omp 监工控制页（WinExe）。无参显示监工、自启状态和实时会话。
// 页面里的启动按钮不打开终端；仅显式 --launch 保留后台监工 + 真控制台查看器。
// sessions.js 在终端用 ANSI 刷新；GUI 另取单次 JSON 快照。
// 不重定向查看器的 stdio，Ctrl+C 继续直接落到子进程。
//
// 不用计划任务、不提权（与 claude-monitor 相反）：omp 会话以普通用户权限运行，
// 2026-08-25 实测普通权限 shell 成功 attach 到 omp 的 pid 33076 与 43632，
// 所以普通权限监工足够。反过来提权是错的——提权后 monitor.log 会写满
// "screen-unreadable: AttachConsole failed"，那行字才是「该换成 RunLevel=Highest
// 计划任务」的信号。
//
// 打包注意：本项目不自包含。monitor.js 不自带 Win32 读屏/发送助手，它直接执行
// claude-monitor 目录里的 send-console-input.ps1 与 read-console-screen.ps1，
// 目录取 config.json 的 helperDir，没配就默认 D:\APP\claude-monitor
// （当前 config.json 没配，所以生效的就是这个默认值）。缺任一个脚本，
// monitor.js 会 log("FATAL: helper script missing: <path>") 然后 exit 1。
// 整目录搬走时这条跨项目依赖必须跟着走，--check 会把它点出来。
//
// --check 退出码：0 全部通过，1 致命缺失，2 未知参数，3 只有非致命警告
// （读屏助手缺失属于第 3 档：查看器还能跑，读屏那半废掉）。

using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using System.Collections.Generic;
using System.Management;
using System.Web.Script.Serialization;
using Microsoft.Win32.SafeHandles;

[assembly: System.Runtime.Versioning.TargetFramework(".NETFramework,Version=v4.8")]

namespace OmpMonitor
{
    // 项目内路径全部从 exe 位置推算，整个目录搬到别处照样跑。
    internal static class Layout
    {
        // 项目外依赖，只能写绝对路径，并且必须预检。
        // 系统 node 归 omp 这条链用。绝不回退到 D:\APP\ClaudeCode\node\node.exe——
        // 那是 Claude Code 自带的 node，属于另一条链，交叉使用会把两条链的故障搅在一起。
        internal const string NodeExe = "C:\\Program Files\\nodejs\\node.exe";
        internal static string DefaultHelperDir { get { return Path.GetFullPath(Path.Combine(AppRoot, "..", "claude-monitor")); } }

        internal static readonly string AppRoot = ResolveAppRoot();
        internal static readonly string MonitorJs = Path.Combine(AppRoot, "monitor.js");
        internal static readonly string SessionsJs = Path.Combine(AppRoot, "sessions.js");
        internal static readonly string OrcaJs = Path.Combine(AppRoot, "orca.js");
        internal static readonly string ConfigStoreJs = Path.Combine(AppRoot, "config-store.js");
        internal static readonly string RescuePolicyJs = Path.Combine(AppRoot, "rescue-policy.js");
        internal static readonly string ExtensionTs = Path.Combine(AppRoot, "extension", "index.ts");
        internal static readonly string ConfigJson = Path.Combine(AppRoot, "config.json");
        internal static readonly string LaunchVbs = Path.Combine(AppRoot, "launch-hidden.vbs");
        internal static readonly string LockFile = Path.Combine(AppRoot, "monitor.lock");
        internal static readonly string StatusFile = Path.Combine(AppRoot, "monitor-status.json");
        internal static readonly string LogDir = Path.Combine(AppRoot, "logs");
        internal const string DefaultOrcaCli = "D:\\APP\\Orca\\resources\\bin\\orca.exe";

        // exe 装在 <root>\bin\ 里，所以项目根是 BaseDirectory 的上一级。
        // 手工把 exe 丢在项目根旁边调试时，就用它自己所在的目录。
        private static string ResolveAppRoot()
        {
            string baseDir = AppDomain.CurrentDomain.BaseDirectory;
            if (File.Exists(Path.Combine(baseDir, "monitor.js")))
                return Path.GetFullPath(baseDir);
            return Path.GetFullPath(Path.Combine(baseDir, ".."));
        }
    }

    // 只从 JSON 文本里取单个字段，不做完整解析。
    // .NET Framework 没有 System.Text.Json，而为了一两个字段自己写 JSON 解析器
    // 是纯粹的负担：它能出的错比它省下的事多。
    internal static class Json
    {
        // 连引号一起找 key，所以 "_helperDirNote" 这类同前缀键匹配不上，
        // 注释文本里被转义的 \"helperDir\" 也匹配不上。
        private static int FindValueStart(string text, string key)
        {
            if (string.IsNullOrEmpty(text)) return -1;
            string token = "\"" + key + "\"";
            int i = text.IndexOf(token, StringComparison.Ordinal);
            if (i < 0) return -1;
            i = text.IndexOf(':', i + token.Length);
            if (i < 0) return -1;
            i++;
            while (i < text.Length && char.IsWhiteSpace(text[i])) i++;
            return i < text.Length ? i : -1;
        }

        internal static string GetString(string text, string key)
        {
            int i = FindValueStart(text, key);
            // 值不是字符串（例如 null）时直接放弃，不去抓下一个键的引号。
            if (i < 0 || text[i] != '"') return null;
            StringBuilder sb = new StringBuilder();
            for (int p = i + 1; p < text.Length; p++)
            {
                char c = text[p];
                if (c == '"') return sb.ToString();
                if (c == '\\' && p + 1 < text.Length)
                {
                    p++;
                    char e = text[p];
                    if (e == 'n') sb.Append('\n');
                    else if (e == 'r') sb.Append('\r');
                    else if (e == 't') sb.Append('\t');
                    else sb.Append(e); // \\ \" \/ 都落在这里
                    continue;
                }
                sb.Append(c);
            }
            return null;
        }

        // monitorPid 是数字，用来跟 monitor.lock 里的 PID 对一下是不是同一个进程。
        internal static long GetNumber(string text, string key)
        {
            int i = FindValueStart(text, key);
            if (i < 0) return -1;
            int end = i;
            while (end < text.Length && (char.IsDigit(text[end]) || (end == i && text[end] == '-'))) end++;
            if (end == i) return -1;
            long v;
            if (!long.TryParse(text.Substring(i, end - i), NumberStyles.Integer,
                    CultureInfo.InvariantCulture, out v)) return -1;
            return v;
        }
    }

    // 一条依赖：Name 给 --check 的表格用，Problem 给启动时的点名报错用。
    internal sealed class Dep
    {
        internal string Name;
        internal string Problem;
        internal string Path;
        internal string Note;
        internal bool Fatal;
        internal bool Exists;

        internal static Dep Make(string name, string problem, string path, string note, bool fatal)
        {
            Dep d = new Dep();
            d.Name = name;
            d.Problem = problem;
            d.Path = path;
            d.Note = note;
            d.Fatal = fatal;
            bool ok;
            try { ok = File.Exists(path); }
            catch (Exception) { ok = false; }
            d.Exists = ok;
            return d;
        }
    }

    internal static class Program
    {
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr GetStdHandle(int nStdHandle);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetConsoleMode(IntPtr handle, out int mode);

        private const int STD_INPUT = -10;
        private const int STD_OUTPUT = -11;

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool AttachConsole(uint processId);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool AllocConsole();

        [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr CommandLineToArgvW(string command, out int count);

        [DllImport("kernel32.dll")]
        private static extern IntPtr LocalFree(IntPtr memory);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern SafeProcessHandle OpenProcess(uint access, bool inherit, int pid);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetProcessTimes(SafeProcessHandle process, out long created,
            out long exited, out long kernel, out long user);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool TerminateProcess(SafeProcessHandle process, uint exitCode);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern uint WaitForSingleObject(SafeProcessHandle handle, uint milliseconds);

        private const uint StopAccess = 0x100000 | 0x1000 | 0x0001; // SYNCHRONIZE | QUERY_LIMITED_INFORMATION | TERMINATE
        private const int ErrorInvalidParameter = 87;
        private const uint WaitSignaled = 0;

        private static void PrepareConsole(bool interactive)
        {
            IntPtr output = GetStdHandle(STD_OUTPUT);
            if (interactive || output == IntPtr.Zero || output == new IntPtr(-1))
            {
                AttachConsole(unchecked((uint)-1));
                if (interactive && !IsConsoleHandle(STD_OUTPUT) && !AllocConsole())
                    throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
            }
            if (interactive) SetUtf8Console();
            // A WinExe must preserve the caller's pipe; OutputEncoding can reopen it incorrectly.
            Console.SetOut(new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true });
            Console.SetError(new StreamWriter(Console.OpenStandardError(), new UTF8Encoding(false)) { AutoFlush = true });
        }

        private static DesktopStartup StartupRegistration()
        {
            return new DesktopStartup("omp监工", Path.Combine(Environment.SystemDirectory, "wscript.exe"),
                "\"" + Layout.LaunchVbs + "\"", Layout.AppRoot);
        }

        // 两组裁判共用一个限权的本机密钥，只检查存在性。
        private const string JudgeKey = "MAGPIE_MONITOR_JUDGE_API_KEY";

        [STAThread]
        private static int Main(string[] args)
        {
            bool gui = args.Length == 0;
            try
            {
                if (gui)
                {
                    Application.EnableVisualStyles();
                    Application.SetCompatibleTextRenderingDefault(false);
                    using (Form page = CreateControlPage()) Application.Run(page);
                    return 0;
                }
                bool check = args.Length == 1 && string.Equals(args[0], "--check", StringComparison.OrdinalIgnoreCase);
                bool launch = args.Length == 1 && string.Equals(args[0], "--launch", StringComparison.OrdinalIgnoreCase);
                PrepareConsole(launch);
                if (check) return RunCheck();
                if (launch) return RunLaunch();
                Console.WriteLine("只支持无参控制页、--check（只读自检）、--launch（启动监工并打开查看器）。");
                return 2;
            }
            catch (Exception ex)
            {
                if (!gui) return ReportCrash(ex);
                MessageBox.Show(ex.Message, "omp 监工控制页", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return 1;
            }
        }

        internal sealed class RescuePolicy
        {
            public bool DesktopRescueEnabled { get; set; }
            public bool OrcaEnabled { get; set; }
            public bool OrcaRescueEnabled { get; set; }
            public bool JudgeEnabled { get; set; }
            public int MaxConsecutive { get; set; }
            public int MaxSendsPerWindow { get; set; }
            public string OrcaCliPath { get; set; }
        }

        internal static RescuePolicy LoadRescuePolicy()
        {
            string text = MonitorPage.Run(Layout.NodeExe,
                "\"" + Layout.ConfigStoreJs + "\" --get", Layout.AppRoot, 15000);
            return ParsePolicyJson(text);
        }

        internal static RescuePolicy SaveRescuePolicy(bool desktopRescue, bool orcaRescue, bool judgeEnabled,
            int maxConsecutive, int maxSendsPerWindow)
        {
            var payload = new Dictionary<string, object>();
            payload["desktopRescueEnabled"] = desktopRescue;
            payload["orcaRescueEnabled"] = orcaRescue;
            payload["judgeEnabled"] = judgeEnabled;
            payload["maxConsecutive"] = maxConsecutive;
            payload["maxSendsPerWindow"] = maxSendsPerWindow;
            string json = new JavaScriptSerializer().Serialize(payload);
            string patchPath = Path.Combine(Path.GetTempPath(), "omp-monitor-policy-" + Guid.NewGuid().ToString("N") + ".json");
            try
            {
                File.WriteAllText(patchPath, json, new UTF8Encoding(false));
                string text = MonitorPage.Run(Layout.NodeExe,
                    "\"" + Layout.ConfigStoreJs + "\" --set-file \"" + patchPath + "\"", Layout.AppRoot, 15000);
                return ParsePolicyJson(text);
            }
            finally
            {
                try { if (File.Exists(patchPath)) File.Delete(patchPath); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }

        private static RescuePolicy ParsePolicyJson(string text)
        {
            var map = new JavaScriptSerializer().DeserializeObject(text) as IDictionary<string, object>;
            if (map == null) throw new InvalidDataException("config-store.js 返回格式无效。");
            var policy = new RescuePolicy();
            policy.DesktopRescueEnabled = BoolValue(map, "desktopRescueEnabled", true);
            policy.OrcaEnabled = BoolValue(map, "orcaEnabled", true);
            policy.OrcaRescueEnabled = BoolValue(map, "orcaRescueEnabled", false);
            policy.JudgeEnabled = BoolValue(map, "judgeEnabled", true);
            policy.MaxConsecutive = IntValue(map, "maxConsecutive", 3);
            policy.MaxSendsPerWindow = IntValue(map, "maxSendsPerWindow", 12);
            policy.OrcaCliPath = ValueText(map, "orcaCliPath") ?? Layout.DefaultOrcaCli;
            return policy;
        }

        private static bool BoolValue(IDictionary<string, object> map, string key, bool fallback)
        {
            object v;
            return map != null && map.TryGetValue(key, out v) && v is bool ? (bool)v : fallback;
        }

        private static int IntValue(IDictionary<string, object> map, string key, int fallback)
        {
            object v;
            if (map == null || !map.TryGetValue(key, out v) || v == null) return fallback;
            try { return Convert.ToInt32(v, CultureInfo.InvariantCulture); }
            catch (Exception) { return fallback; }
        }

        private static Form CreateControlPage()
        {
            return new MonitorPage("omp 监工与救援", StartupRegistration(), ReadMonitorState,
                StartMonitor, StopMonitor,
                new string[] { "来源", "PID", "状态", "模型", "上下文", "工作目录", "任务", "监工", "裁判" },
                LoadSessions, null);
        }

        // Running means the exact process exists, not that its heartbeat is healthy.
        // A stuck or newly started monitor still needs to be stoppable.
        private static MonitorState ReadMonitorState()
        {
            List<MonitorProcess> monitors = FindMonitorProcesses();
            if (monitors.Count == 0) return new MonitorState(false, "监工未运行（未发现固定启动命令）");
            if (monitors.Count > 1) return new MonitorState(true, "发现多个匹配的监工进程，停止前须确认唯一实例");

            MonitorProcess monitor = monitors[0];
            string text = "监工进程 PID " + monitor.Pid.ToString(CultureInfo.InvariantCulture);
            try
            {
                var status = new JavaScriptSerializer().DeserializeObject(File.ReadAllText(Layout.StatusFile, Encoding.UTF8))
                    as IDictionary<string, object>;
                if (status == null) return new MonitorState(true, text + " · 心跳格式无效");
                DateTime updated;
                if (ValueText(status, "monitorPid") != monitor.Pid.ToString(CultureInfo.InvariantCulture)
                    || !DateTime.TryParse(ValueText(status, "updatedAt"), CultureInfo.InvariantCulture,
                        DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out updated)
                    || updated < monitor.CreatedUtc)
                    return new MonitorState(true, text + " · 尚无本实例心跳");
                double age = (DateTime.UtcNow - updated).TotalSeconds;
                text += age >= 0 && age <= 30 ? " · 心跳正常" : " · 心跳过期或时间异常";
                object dryRun, value;
                if (status.TryGetValue("dryRun", out dryRun) && object.Equals(dryRun, true)) text += " · 试运行";
                if (status.TryGetValue("network", out value))
                {
                    var network = value as IDictionary<string, object>;
                    string checkedAt = ValueText(network, "checkedAt");
                    object ok;
                    text += network == null || string.IsNullOrEmpty(checkedAt) || checkedAt == "0"
                        || !network.TryGetValue("ok", out ok) || !(ok is bool)
                        ? " · 网络未探测" : (bool)ok ? " · 网络正常" : " · 网络不可用";
                }
            }
            catch (IOException) { text += " · 暂无可读心跳"; }
            catch (UnauthorizedAccessException) { text += " · 暂无可读心跳"; }
            catch (ArgumentException) { text += " · 心跳格式无效"; }
            catch (InvalidOperationException) { text += " · 心跳格式无效"; }
            return new MonitorState(true, text);
        }

        private static void StartMonitor()
        {
            if (FindMonitorProcesses().Count != 0) return;
            string helperSource;
            string helperDir = ResolveHelperDir(out helperSource);
            Dep[] deps = BuildDeps(helperDir);
            string sendHelper = Path.Combine(helperDir, "send-console-input.ps1");
            string screenHelper = Path.Combine(helperDir, "read-console-screen.ps1");
            StringBuilder missing = new StringBuilder();
            foreach (Dep dep in deps)
            {
                // Unlike --launch, the GUI button only starts the supervisor, so
                // the viewer is not needed. The two screen helpers are optional
                // for --check but fatal to monitor.js, while the Orca CLI and
                // extension are genuinely optional for desktop rescue.
                if (dep.Exists || dep.Path == Layout.SessionsJs) continue;
                if (!dep.Fatal && dep.Path != sendHelper && dep.Path != screenHelper) continue;
                if (missing.Length > 0) missing.AppendLine();
                missing.Append(dep.Path);
            }
            if (missing.Length > 0)
                throw new InvalidOperationException("监工依赖缺失：\n" + missing.ToString());

            LaunchHiddenMonitor();
        }

        private static void LaunchHiddenMonitor()
        {
            // wscript and the VBS both stay hidden. The VBS copies judge keys and
            // starts node without a console; this path never opens a terminal.
            ProcessStartInfo info = new ProcessStartInfo(
                Path.Combine(Environment.SystemDirectory, "wscript.exe"),
                "\"" + Layout.LaunchVbs + "\" 0");
            info.UseShellExecute = false;
            info.CreateNoWindow = true;
            info.WorkingDirectory = Layout.AppRoot;
            using (Process child = Process.Start(info)) { }
        }

        private sealed class MonitorProcess
        {
            internal readonly int Pid;
            internal readonly DateTime CreatedUtc;
            internal MonitorProcess(int pid, DateTime createdUtc) { Pid = pid; CreatedUtc = createdUtc; }
        }

        private static void StopMonitor()
        {
            List<MonitorProcess> monitors = FindMonitorProcesses();
            if (monitors.Count == 0) return;
            if (monitors.Count != 1)
                throw new InvalidOperationException("拒绝停止：有多个符合固定启动命令的监工进程。");
            MonitorProcess monitor = monitors[0];

            using (SafeProcessHandle handle = OpenProcess(StopAccess, false, monitor.Pid))
            {
                if (handle.IsInvalid)
                {
                    int error = Marshal.GetLastWin32Error();
                    if (error == ErrorInvalidParameter) return; // exited before OpenProcess
                    throw new Win32Exception(error, "无法打开监工进程句柄。");
                }
                long created, exited, kernel, user;
                if (!GetProcessTimes(handle, out created, out exited, out kernel, out user))
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "无法核验监工进程创建时间。");
                // CIM has microsecond precision; the handle has 100 ns precision.
                // A reused PID must not redirect this termination to a new process.
                if (DateTime.FromFileTimeUtc(created).Ticks / 10 != monitor.CreatedUtc.Ticks / 10)
                    throw new InvalidOperationException("拒绝停止：PID 已被重用。");

                if (WaitForSingleObject(handle, 0) == WaitSignaled) return;
                // Recheck the exact command after opening the handle. Terminate
                // this same handle, never look the PID up again to kill it.
                List<MonitorProcess> confirmed = FindMonitorProcesses(monitor.Pid);
                if (confirmed.Count != 1 || confirmed[0].CreatedUtc != monitor.CreatedUtc)
                {
                    if (WaitForSingleObject(handle, 0) == WaitSignaled) return;
                    throw new InvalidOperationException("拒绝停止：监工命令行或进程身份已变化。");
                }
                if (!TerminateProcess(handle, 1))
                {
                    int error = Marshal.GetLastWin32Error();
                    if (WaitForSingleObject(handle, 0) != WaitSignaled)
                        throw new Win32Exception(error, "无法停止监工进程。");
                }
            }
        }

        private static List<MonitorProcess> FindMonitorProcesses(int? pid = null)
        {
            string query = "SELECT ProcessId, ExecutablePath, CommandLine, CreationDate FROM Win32_Process WHERE Name='node.exe'";
            if (pid.HasValue) query += " AND ProcessId=" + pid.Value.ToString(CultureInfo.InvariantCulture);
            List<MonitorProcess> matches = new List<MonitorProcess>();
            using (ManagementObjectSearcher searcher = new ManagementObjectSearcher(query))
            using (ManagementObjectCollection rows = searcher.Get())
            {
                foreach (ManagementObject row in rows)
                using (row)
                {
                    if (!string.Equals(row["ExecutablePath"] as string, Layout.NodeExe, StringComparison.OrdinalIgnoreCase)
                        || !IsFixedMonitorCommandLine(row["CommandLine"] as string)) continue;
                    string created = row["CreationDate"] as string;
                    if (string.IsNullOrEmpty(created))
                        throw new InvalidOperationException("无法核验匹配监工的创建时间。");
                    matches.Add(new MonitorProcess(Convert.ToInt32(row["ProcessId"], CultureInfo.InvariantCulture),
                        ManagementDateTimeConverter.ToDateTime(created).ToUniversalTime()));
                }
            }
            return matches;
        }

        private static bool IsFixedMonitorCommandLine(string command)
        {
            if (string.IsNullOrWhiteSpace(command)) return false;
            int count;
            IntPtr argv = CommandLineToArgvW(command, out count);
            if (argv == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());
            try
            {
                // Only the two exact absolute paths are accepted: no extra
                // arguments, relative scripts, other Node installs or suffixes.
                return count == 2
                    && string.Equals(Marshal.PtrToStringUni(Marshal.ReadIntPtr(argv)), Layout.NodeExe, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(Marshal.PtrToStringUni(Marshal.ReadIntPtr(argv, IntPtr.Size)), Layout.MonitorJs, StringComparison.OrdinalIgnoreCase);
            }
            finally { LocalFree(argv); }
        }

        private static SessionRow[] LoadSessions()
        {
            string text = MonitorPage.Run(Layout.NodeExe,
                "\"" + Layout.SessionsJs + "\" --json", Layout.AppRoot, 120000);
            var serializer = new JavaScriptSerializer();
            var root = serializer.DeserializeObject(text) as IDictionary<string, object>;
            object rawRows;
            var items = root != null && root.TryGetValue("rows", out rawRows) ? rawRows as object[] : null;
            if (items == null) throw new InvalidDataException("sessions.js JSON 缺少会话列表。");
            SessionRow[] result = new SessionRow[items.Length];
            for (int i = 0; i < items.Length; i++)
            {
                var row = items[i] as IDictionary<string, object>;
                object rawCells;
                var values = row != null && row.TryGetValue("cells", out rawCells) ? rawCells as object[] : null;
                string key = ValueText(row, "key");
                if (values == null || values.Length != 9 || string.IsNullOrEmpty(key))
                    throw new InvalidDataException("sessions.js JSON 中的会话行格式无效。");
                result[i] = serializer.ConvertToType<SessionRow>(row);
            }
            return result;
        }

        private static string ValueText(IDictionary<string, object> row, string key)
        {
            object value;
            return row != null && row.TryGetValue(key, out value) ? ValueText(value) : null;
        }

        private static string ValueText(object value)
        {
            return value == null ? null : Convert.ToString(value, CultureInfo.InvariantCulture);
        }

        // monitor.log 与 status 里有中文；控制台默认 GBK 会把它们打成问号。
        // 失败只警告：编码设不上不影响启动监工。
        private static void SetUtf8Console()
        {
            try { Console.OutputEncoding = new UTF8Encoding(false); }
            catch (Exception ex) { Console.WriteLine("警告：stdout 设不成 UTF-8：" + ex.Message); }
            try { Console.InputEncoding = new UTF8Encoding(false); }
            catch (Exception ex) { Console.WriteLine("警告：stdin 设不成 UTF-8：" + ex.Message); }
        }

        // helperDir 决定读屏能不能用，所以解析来源也要报出来，
        // 否则「为什么找的是这个目录」得翻 monitor.js 才知道。
        private static string ResolveOrcaCliPath()
        {
            string configured = null;
            try
            {
                if (File.Exists(Layout.ConfigJson))
                    configured = Json.GetString(File.ReadAllText(Layout.ConfigJson, Encoding.UTF8), "orcaCliPath");
            }
            catch (Exception) { configured = null; }
            return !string.IsNullOrEmpty(configured) ? configured : Layout.DefaultOrcaCli;
        }

        private static string ResolveHelperDir(out string source)
        {
            string configured = null;
            try
            {
                if (File.Exists(Layout.ConfigJson))
                    configured = Json.GetString(File.ReadAllText(Layout.ConfigJson, Encoding.UTF8), "helperDir");
            }
            catch (Exception) { configured = null; }
            if (!string.IsNullOrEmpty(configured))
            {
                source = "config.json 里的 helperDir";
                return configured;
            }
            source = "内置默认值（config.json 没配 helperDir）";
            return Layout.DefaultHelperDir;
        }

        private static Dep[] BuildDeps(string helperDir)
        {
            string helperNote = "跨项目依赖，解析出的 helperDir：" + helperDir;
            return new Dep[]
            {
                Dep.Make("node.exe（系统 node，omp 链）", "找不到 node 可执行文件", Layout.NodeExe,
                    "omp 链只用系统 node，绝不回退到 D:\\APP\\ClaudeCode\\node\\node.exe——那是 Claude Code 那条链的", true),
                Dep.Make("monitor.js（后台监工）", "找不到后台监工脚本", Layout.MonitorJs,
                    "sessions.js 把它当库 require()，缺了查看器起不来", true),
                Dep.Make("sessions.js（前台查看器）", "找不到会话查看器脚本", Layout.SessionsJs, null, true),
                Dep.Make("orca.js（Orca 会话接入模块）", "找不到 Orca 接入模块", Layout.OrcaJs,
                    "用于识别 Orca ACP 会话并通过官方 CLI 读取/救援", true),
                Dep.Make("config-store.js（配置读写器）", "找不到配置读写器", Layout.ConfigStoreJs,
                    "负责无 BOM 原子保存监工策略配置", true),
                Dep.Make("rescue-policy.js（不可重试错误判据）", "找不到不可重试错误判据", Layout.RescuePolicyJs,
                    "monitor.js 启动时 require 它：缺少时监工直接起不来", true),
                Dep.Make("extension/index.ts（OMP 状态扩展）", "找不到 OMP 结构化状态扩展", Layout.ExtensionTs,
                    "供 Orca ACP 进程上报实时状态，缺了 Orca 会话只能显示待接入", false),
                Dep.Make("orca.exe（Orca 官方 CLI）", "找不到 Orca 官方 CLI", ResolveOrcaCliPath(),
                    "仅影响 Orca 聊天读取与官方 agent send 救援，不影响桌面 OMP", false),
                Dep.Make("config.json", "找不到监工配置", Layout.ConfigJson,
                    "monitor.js 启动时 JSON.parse 它；写成带 BOM 会直接抛，监工起不来", true),
                Dep.Make("launch-hidden.vbs（隐藏启动后台）", "找不到隐藏启动脚本", Layout.LaunchVbs,
                    "它同时把评审 key 从用户环境搬进隐藏进程——隐藏 wscript 启动不继承登录 shell 的环境", true),
                Dep.Make("judge-stats.js（共享裁判统计）", "找不到共享裁判统计模块", Path.Combine(helperDir, "judge-stats.js"),
                    helperNote + "；monitor.js 与查看器都依赖此模块", true),
                Dep.Make("send-console-input.ps1", "找不到读屏助手", Path.Combine(helperDir, "send-console-input.ps1"),
                    helperNote, false),
                Dep.Make("read-console-screen.ps1", "找不到读屏助手", Path.Combine(helperDir, "read-console-screen.ps1"),
                    helperNote, false)
            };
        }

        // 真控制台判据：GetConsoleMode 只在句柄确实是控制台时成功，
        // 管道或文件重定向都会失败——而那正是 ANSI 清屏码变噪声的场合。
        private static bool IsConsoleHandle(int which)
        {
            try
            {
                IntPtr h = GetStdHandle(which);
                if (h == IntPtr.Zero || h == new IntPtr(-1)) return false;
                int mode;
                return GetConsoleMode(h, out mode);
            }
            catch (Exception) { return false; }
        }

        // 2026-09-03：非 ArgumentException 以前一律 return false，那是错的方向。
        // GetProcessById 没抛 ArgumentException 就说明这个 pid 存在，只是拿不到
        // 句柄（提权进程就是这样）。判 false 会把活监工报成"锁是残的"。
        // monitor.js 的 isAlive 早就是这个语义（EPERM 视为存活），claude 侧也是。
        private static bool ProcessAlive(int pid)
        {
            if (pid <= 0) return false;
            try
            {
                using (Process p = Process.GetProcessById(pid))
                {
                    return !p.HasExited;
                }
            }
            catch (ArgumentException) { return false; } // 没有这个 pid
            catch (Exception) { return true; }          // 存在但读不了：多半是提权进程
        }

        // 只读诊断，什么都不启动、什么都不改。也是本 exe 的冒烟入口。
        private static int RunCheck()
        {
            string helperSource;
            string helperDir = ResolveHelperDir(out helperSource);
            Dep[] deps = BuildDeps(helperDir);

            Console.WriteLine("omp 监工启动器 自检");
            Console.WriteLine("  exe 目录    " + AppDomain.CurrentDomain.BaseDirectory);
            Console.WriteLine("  项目根      " + Layout.AppRoot);
            Console.WriteLine();

            Console.WriteLine("[依赖]");
            int fatalMissing = 0;
            int warnMissing = 0;
            for (int i = 0; i < deps.Length; i++)
            {
                Dep d = deps[i];
                string tag = d.Exists ? "在  " : (d.Fatal ? "缺失" : "警告");
                if (!d.Exists)
                {
                    if (d.Fatal) fatalMissing++;
                    else warnMissing++;
                }
                Console.WriteLine("  [" + tag + "] " + d.Name);
                Console.WriteLine("         " + d.Path);
            }
            Console.WriteLine();

            Console.WriteLine("[Windows 登录自启] " + StartupRegistration().Read().Text);
            Console.WriteLine();
            Console.WriteLine("[读屏助手]（omp 监工在这一项上不是自包含的）");
            Console.WriteLine("  助手目录    " + helperDir);
            Console.WriteLine("  解析来源    " + helperSource);
            bool sendOk = File.Exists(Path.Combine(helperDir, "send-console-input.ps1"));
            bool screenOk = File.Exists(Path.Combine(helperDir, "read-console-screen.ps1"));
            Console.WriteLine("  send-console-input.ps1  : " + (sendOk ? "在" : "缺失"));
            Console.WriteLine("  read-console-screen.ps1 : " + (screenOk ? "在" : "缺失"));
            if (!sendOk || !screenOk)
                Console.WriteLine("  -> 读屏不可用：monitor.js 会记 "
                    + "\"FATAL: helper script missing: <path>\" 然后 exit 1");
            Console.WriteLine();
            Console.WriteLine("[单实例]（只读；本程序绝不写也绝不删这个锁）");
            if (!File.Exists(Layout.LockFile))
            {
                Console.WriteLine("  monitor.lock ：不存在（监工没起过，或干净退出了）");
            }
            else
            {
                string raw = "";
                try { raw = File.ReadAllText(Layout.LockFile).Trim(); }
                catch (Exception ex) { Console.WriteLine("  monitor.lock ：读不了：" + ex.Message); }
                int pid;
                if (int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out pid) && pid > 0)
                    Console.WriteLine("  monitor.lock ：pid " + pid + " -> "
                        + (ProcessAlive(pid) ? "存活" : "不在跑（锁是残的）"));
                else if (raw.Length > 0)
                    Console.WriteLine("  monitor.lock ：内容不是裸十进制 pid，长度 " + raw.Length);
                // mtime 是启动时刻，不是心跳；把这点写在输出里，免得有人拿它判活。
                try
                {
                    Console.WriteLine("  锁的 mtime   "
                        + File.GetLastWriteTime(Layout.LockFile).ToString("yyyy-MM-dd HH:mm:ss",
                            CultureInfo.InvariantCulture) + "（启动时刻，不是心跳）");
                }
                catch (Exception) { }
                Console.WriteLine("  说明         ：monitor.js 除锁之外还会扫 Win32_Process 找属于本目录的"
                    + "其它 monitor.js，所以锁丢了也不会产生重复实例");
            }
            Console.WriteLine();

            // 真正的存活判据。查看器自己就是把超过 30 秒叫 STALE，这里沿用同一条线。
            Console.WriteLine("[存活]（monitor-status.json 的 updatedAt 才是真心跳）");
            if (!File.Exists(Layout.StatusFile))
            {
                Console.WriteLine("  monitor-status.json ：不存在");
            }
            else
            {
                string txt = "";
                try { txt = File.ReadAllText(Layout.StatusFile, Encoding.UTF8); }
                catch (Exception ex) { Console.WriteLine("  monitor-status.json ：读不了：" + ex.Message); }
                string updated = Json.GetString(txt, "updatedAt");
                if (updated == null)
                {
                    Console.WriteLine("  updatedAt ：文件里找不到这个字段");
                }
                else
                {
                    Console.WriteLine("  updatedAt ：" + updated);
                    DateTime t;
                    if (DateTime.TryParse(updated, CultureInfo.InvariantCulture,
                            DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out t))
                    {
                        double age = (DateTime.UtcNow - t).TotalSeconds;
                        Console.WriteLine("  距今      ：" + age.ToString("0.0", CultureInfo.InvariantCulture) + " 秒");
                        Console.WriteLine("  判定      ：" + (age <= 30.0 ? "存活（30 秒内）" : "过期（超过 30 秒）"));
                    }
                    else
                    {
                        Console.WriteLine("  距今      ：时间戳解析不了");
                    }
                }
                long statusPid = Json.GetNumber(txt, "monitorPid");
                if (statusPid > 0) Console.WriteLine("  monitorPid：" + statusPid);
            }
            Console.WriteLine();
            Console.WriteLine("[评审 key]（只报在不在，绝不打印也绝不写进日志）");
            string judgeValue = Environment.GetEnvironmentVariable(JudgeKey, EnvironmentVariableTarget.User);
            Console.WriteLine("  " + JudgeKey + " : " + (string.IsNullOrEmpty(judgeValue) ? "缺失" : "在"));
            Console.WriteLine();

            Console.WriteLine("[终端]");
            Console.WriteLine("  stdout 是真控制台  " + (IsConsoleHandle(STD_OUTPUT) ? "是" : "否"));
            Console.WriteLine("  stdin  是真控制台  " + (IsConsoleHandle(STD_INPUT) ? "是" : "否"));
            Console.WriteLine("  sessions.js 靠 ANSI 转义刷屏，没有真控制台就只是一堆噪声");
            Console.WriteLine();

            // 退出码只反映依赖缺失。监工没在跑不算 check 失败：首次启动前、
            // 或刚被手动停掉，都是合法状态，那样报 FAIL 就没法拿 --check 当装机自检用。
            // 1 = 致命缺失（启动器起不来）；3 = 只有非致命警告（读屏废了，查看器还能跑）。
            if (fatalMissing > 0)
            {
                Console.WriteLine("自检结果：失败 —— 有 " + fatalMissing + " 个致命缺失"
                    + (warnMissing > 0 ? ("，另有 " + warnMissing + " 个警告") : ""));
                return 1;
            }
            if (warnMissing > 0)
            {
                Console.WriteLine("自检结果：通过（有 " + warnMissing + " 个非致命警告，退出码 3）");
                return 3;
            }
            Console.WriteLine("自检结果：全部通过");
            return 0;
        }

        private static int RunLaunch()
        {
            string helperSource;
            string helperDir = ResolveHelperDir(out helperSource);
            Dep[] deps = BuildDeps(helperDir);

            Console.WriteLine("omp 监工：" + Layout.AppRoot);

            // 缺什么就把绝对路径原样点出来，并说清属于哪条链路。
            // 绝不静默换一个解释器或另一个目录顶上。
            int fatal = 0;
            for (int i = 0; i < deps.Length; i++)
            {
                Dep d = deps[i];
                if (d.Exists) continue;
                if (d.Fatal) fatal++;
                Console.WriteLine((d.Fatal ? "致命：" : "警告：") + d.Problem + ": " + d.Path);
                if (d.Note != null) Console.WriteLine("       " + d.Note);
            }
            if (fatal > 0)
            {
                Console.WriteLine();
                Console.WriteLine("什么都没启动。把上面的路径修好再跑一次。");
                WaitKey();
                return 1;
            }
            // 两个 .ps1 缺失不致命：只是读屏那半废掉，监工进程本身还是会起来，
            // 然后自己以 FATAL: helper script missing 退出 1，日志里看得见。
            string sendHelper = Path.Combine(helperDir, "send-console-input.ps1");
            string screenHelper = Path.Combine(helperDir, "read-console-screen.ps1");
            bool helperMissing = (!File.Exists(sendHelper) || !File.Exists(screenHelper));
            if (helperMissing)
                Console.WriteLine("       仍然继续：查看器照样能用，只是读屏废掉了");

            // 后台那半：wscript 隐藏窗口起 monitor.js，普通用户权限，不提权。
            // 不用 schtasks（理由见文件头）。每次都调是安全的：幂等——
            // 第二个实例看到 monitor.lock 里的监工还活着就自己退，而且 monitor.js
            // 还有第二道闸（扫 Win32_Process 找同目录的另一个 monitor.js），
            // 所以启动器不需要自己造单实例机制，也不该去删 monitor.lock。
            //
            // 传 0 是等待秒数：手工启动时 Magpie 要么已经起了要么故意没起，
            // 在那儿烧 45 秒是无声的监控盲区。开机自启那条路（启动文件夹里的
            // lnk 直接调 vbs，不带参数）保留默认 45 秒的礼貌等待。
            bool launched = false;
            try
            {
                LaunchHiddenMonitor();
                launched = true;
                Console.WriteLine("后台监工：已请求启动（隐藏窗口，普通用户权限）");
            }
            catch (Exception ex)
            {
                Console.WriteLine("警告：起不来 " + Layout.LaunchVbs + ": " + ex.Message);
                Console.WriteLine("      下面的查看器照样跑，只是显示的是已经在跑的那个监工");
            }

            // 2026-09-03：以前是 Sleep(1000) 就开前台，从不验心跳，所以 monitor.js
            // 因配置或 helper 失效立刻 exit 1 时，屏幕上仍写着"已请求启动"而
            // 实际无人监工。claude 侧一直有 WaitForHeartbeat，这里补上同一条。
            if (launched) WaitForHeartbeat();

            // 前台查看器：同一个控制台，不重定向任何流。接了管道，ANSI 清屏码
            // 就变成一屏噪声；Ctrl+C 也是靠这条原样的路直接落到子进程。
            ProcessStartInfo view = new ProcessStartInfo(Layout.NodeExe, "\"" + Layout.SessionsJs + "\"");
            view.UseShellExecute = false;
            view.CreateNoWindow = false;
            view.WorkingDirectory = Layout.AppRoot;
            Console.WriteLine("会话查看器：" + Layout.SessionsJs + "  （Ctrl+C 退出）");
            Console.WriteLine();

            Process child = Process.Start(view);
            child.WaitForExit();
            int code = child.ExitCode;
            if (code != 0)
            {
                Console.WriteLine();
                Console.WriteLine("会话查看器退出，退出码 " + code);
                WaitKey();
            }
            return code;
        }

        // monitor-status.json 的 updatedAt 是唯一的真心跳：锁的 mtime 只是启动
        // 时刻，进程存在也不代表 tick 还在跑。--check 用的是同一条 30 秒线。
        private static bool HeartbeatFresh()
        {
            try
            {
                if (!File.Exists(Layout.StatusFile)) return false;
                string txt = File.ReadAllText(Layout.StatusFile, Encoding.UTF8);
                string updated = Json.GetString(txt, "updatedAt");
                if (updated == null) return false;
                DateTime t;
                if (!DateTime.TryParse(updated, CultureInfo.InvariantCulture,
                        DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out t))
                    return false;
                return (DateTime.UtcNow - t).TotalSeconds <= 30.0;
            }
            catch (Exception) { return false; }
        }

        // 后台起来了没有，用心跳验而不是用"Process.Start 没抛异常"验。
        // 已经有一个活监工时第一次探测就命中，这条路不花时间。
        private static void WaitForHeartbeat()
        {
            for (int i = 0; i < 20; i++)
            {
                if (HeartbeatFresh())
                {
                    Console.WriteLine("后台监工：心跳正常");
                    return;
                }
                Thread.Sleep(500);
            }
            Console.WriteLine("[warn] 后台监工没有在 10 秒内写出新的心跳。");
            Console.WriteLine("       monitor-status.json 的 updatedAt 仍是旧的："
                + Layout.StatusFile);
            Console.WriteLine("       看 monitor.log 末尾（多半是 FATAL: helper script missing"
                + " 或 config.json 解析失败）。查看器照样打开。");
        }

        // 控制台程序不弹 MessageBox：出错信息留在窗口里，等一次按键别让它闪掉。
        //
        // 只在 stdin 真的是控制台时才等。实测（.NET Framework 4.x）stdin 被重定向到
        // 文件或 NUL 时 Console.ReadKey 不抛异常而是直接阻塞，脚本里调这个 exe
        // 就会永久挂住、拿不到退出码。所以先判句柄，非控制台一律不等。
        private static void WaitKey()
        {
            if (!IsConsoleHandle(STD_INPUT))
            {
                Console.WriteLine("（stdin 不是控制台，不等按键）");
                return;
            }
            try
            {
                Console.WriteLine("按任意键关闭...");
                Console.ReadKey(true);
            }
            catch (Exception) { }
        }

        // 未捕获异常只留一条事件查看器记录的话，排查要绕一大圈。
        // 崩溃日志写 UTF-8 with BOM，记事本打开中文不会花。
        private static int ReportCrash(Exception ex)
        {
            string text = ex == null ? "unknown error" : ex.ToString();
            string path = null;
            try
            {
                Directory.CreateDirectory(Layout.LogDir);
                path = Path.Combine(Layout.LogDir,
                    "crash-" + DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + ".log");
                File.WriteAllText(path, text, new UTF8Encoding(true));
            }
            catch (Exception) { path = null; }
            try
            {
                Console.WriteLine();
                Console.WriteLine("omp 监工启动器崩了：");
                Console.WriteLine(text);
                Console.WriteLine(path != null
                    ? ("崩溃日志：" + path)
                    : "（崩溃日志写不出来）");
            }
            catch (Exception) { }
            WaitKey();
            return 1;
        }
    }
}
