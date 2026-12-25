// Claude 监工控制页（WinExe）；显式 --launch 保留原来的交互救援终端。
//
// 无参控制页只读锁、心跳和 sessions.js --json --page；筛选/排序由共用 MonitorPage 完成。
// 启停为独立显式操作，只运行两个固定任务，不把页面、PID、脚本或会话数据作为高权限参数。
// --launch 是保留的“请求启动后台监工，再打开前台救援 TUI”入口。
//
// 控制页与 --check 不分配控制台，避免桌面/后台入口短闪终端。
// --launch 才附着或创建真控制台：claude-rescue\sessions.js 是 raw-mode +
// 备用屏幕的 TUI，要求 stdin/stdout 为 TTY，不能重定向后冒充 GUI。
//
// 为什么后台那半必须走计划任务 "ClaudeMonitorLLM AutoStart"（RunLevel=HighestAvailable,
// MultipleInstancesPolicy=IgnoreNew），绝不能自己 wscript 起：
// Claude Code 会话在本机是管理员权限，普通权限的监工
//   (a) 被 UIPI 拦住无法 AttachConsole 读屏，
//   (b) 读不到那个管理员进程的 CommandLine，
// 于是误判「没有监工在跑」，抢走 monitor.lock 变成第二个实例、重复发送继续指令。
// 这事 2026-07-28 10:22 真实发生过。任务是 IgnoreNew，监工也有自己的锁。
//
// 手工启动时跳过 45 秒网关等待。
// schtasks /run 不能另传参数，所以 0（跳过等待）写在任务动作里：
//   wscript.exe "<MonitorRoot>\launch-hidden.vbs" 0
// 登录时的礼貌等待改由触发器 <Delay>PT45S</Delay> 承担。vbs 仍认这个参数，
// 默认 45，好让有人直接 wscript 它时行为与改之前一致。
//
// --check 退出码：0 全部通过，1 致命缺失，2 未知参数，3 只有非致命警告。
//
// 单实例与健康判据一律只读：
//   - monitor.lock 内容是裸十进制 PID，无换行无 JSON。它的 mtime 是启动时刻，不是心跳。
//   - 锁 PID 已退出即不在运行；对应进程的心跳过期表示失联，不等于它已退出。
//   - 绝对不要删 monitor.lock：删它正是制造重复监工的手法。

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Drawing;
using System.Windows.Forms;
using System.Web.Script.Serialization;

[assembly: System.Runtime.Versioning.TargetFramework(".NETFramework,Version=v4.8")]

namespace ClaudeMonitor
{
    // 判断标准输出/标准输入是不是真控制台。与 node 的 isTTY 判据一致：
    // 对句柄调用 GetConsoleMode 成功才是控制台，被重定向到管道或文件时会失败。
    internal static class Native
    {
        internal const int STD_INPUT_HANDLE = -10;
        internal const int STD_OUTPUT_HANDLE = -11;

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr GetStdHandle(int nStdHandle);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetConsoleMode(IntPtr hConsoleHandle, out uint lpMode);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool AttachConsole(uint processId);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool AllocConsole();

        internal static void PrepareConsole(bool interactive)
        {
            IntPtr output = GetStdHandle(STD_OUTPUT_HANDLE);
            if (interactive || output == IntPtr.Zero || output == new IntPtr(-1))
            {
                // Preserve redirected --check output; only --launch may allocate a window.
                AttachConsole(unchecked((uint)-1));
                if (interactive && !IsTty(STD_OUTPUT_HANDLE) && !AllocConsole())
                    throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
            }
        }

        internal static bool IsTty(int stdHandle)
        {
            try
            {
                IntPtr h = GetStdHandle(stdHandle);
                if (h == IntPtr.Zero || h == new IntPtr(-1))
                {
                    return false;
                }
                uint mode;
                return GetConsoleMode(h, out mode);
            }
            catch
            {
                return false;
            }
        }
    }

    // 全部自身路径都从 BaseDirectory 往上推算，整个目录搬到别处也能跑。
    internal static class Paths
    {
        // 指向项目外部的依赖：只有这几条写绝对路径，并且一律预检。
        // claude-monitor / claude-rescue 用的是 Claude Code 自带的 node，
        // 与系统 node（C:\Program Files\nodejs\node.exe）是故意分开的两条链，
        // 任何情况下不许交叉回退——缺了就报错。
        internal const string ClaudeCodeDir = @"D:\APP\ClaudeCode";
        internal const string NodeDir = @"D:\APP\ClaudeCode\node";
        internal const string NodeExe = @"D:\APP\ClaudeCode\node\node.exe";
        internal const string ClaudeCmd = @"D:\APP\ClaudeCode\claude.cmd";
        internal const string RescueFallback = @"D:\APP\claude-rescue";

        internal const string TaskName = "ClaudeMonitorLLM AutoStart";
        internal const string StopTaskName = "ClaudeMonitorLLM Stop";
        internal static readonly string Schtasks = Path.Combine(Environment.SystemDirectory, "schtasks.exe");

        internal static readonly string MonitorRoot;
        internal static readonly string LogDir;
        internal static readonly string LaunchHiddenVbs;
        internal static readonly string MonitorJs;
        internal static readonly string LockFile;
        internal static readonly string StatusFile;

        // claude-rescue 优先按兄弟目录找，找不到再退到绝对路径。
        internal static readonly string RescueSibling;
        internal static readonly string RescueRoot;
        internal static readonly bool RescueFound;
        internal static readonly string SessionsJs;

        static Paths()
        {
            // BaseDirectory 是 bin\，上一级才是项目根。
            MonitorRoot = Path.GetFullPath(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, ".."));
            LogDir = Path.Combine(MonitorRoot, "logs");
            LaunchHiddenVbs = Path.Combine(MonitorRoot, "launch-hidden.vbs");
            MonitorJs = Path.Combine(MonitorRoot, "monitor.js");
            LockFile = Path.Combine(MonitorRoot, "monitor.lock");
            StatusFile = Path.Combine(MonitorRoot, "monitor-status.json");

            RescueSibling = Path.GetFullPath(Path.Combine(MonitorRoot, "..", "claude-rescue"));
            if (File.Exists(Path.Combine(RescueSibling, "sessions.js")))
            {
                RescueRoot = RescueSibling;
                RescueFound = true;
            }
            else if (File.Exists(Path.Combine(RescueFallback, "sessions.js")))
            {
                RescueRoot = RescueFallback;
                RescueFound = true;
            }
            else
            {
                // 两个候选都没有。留兄弟目录做报错时的点名对象，另一个在报错文本里另行点名。
                RescueRoot = RescueSibling;
                RescueFound = false;
            }
            SessionsJs = Path.Combine(RescueRoot, "sessions.js");
        }
    }

    // Read one heartbeat snapshot, so its timestamp and monitorPid cannot come from different ticks.
    internal static class Status
    {
        internal static bool TryReadHeartbeat(string path, out int pid, out DateTime utc, out string raw, out string error)
        {
            pid = 0; utc = DateTime.MinValue; raw = null; error = null;
            try
            {
                Dictionary<string, object> status;
                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var reader = new StreamReader(fs, Encoding.UTF8))
                    status = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(reader.ReadToEnd());
                object value;
                if (status == null || !status.TryGetValue("monitorPid", out value) || !(value is int) || (pid = (int)value) <= 0)
                    throw new InvalidDataException("状态文件缺少有效 monitorPid");
                if (!status.TryGetValue("updatedAt", out value) || !DateTime.TryParse(raw = value as string,
                        CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out utc))
                    throw new InvalidDataException("状态文件缺少有效 updatedAt");
                return true;
            }
            catch (Exception ex) { error = ex.Message; return false; }
        }

        // 30 秒是健康阈值，不是进程存在阈值。
        internal const double AliveSeconds = 30.0;
    }

    internal static class Program
    {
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
                Native.PrepareConsole(launch);
                if (launch) SetupConsoleEncoding();
                // Preserve a redirected --check pipe; never reset its handles via OutputEncoding.
                Console.SetOut(new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true });
                Console.SetError(new StreamWriter(Console.OpenStandardError(), new UTF8Encoding(false)) { AutoFlush = true });
                if (!check && !launch)
                {
                    Console.Error.WriteLine("只支持无参控制页、--check（只读自检）、--launch（启动监工并打开救援）。");
                    return 2;
                }
                return check ? RunCheck() : RunLaunch();
            }
            catch (Exception ex)
            {
                if (gui) MessageBox.Show(ex.Message, "Claude 监工控制页", MessageBoxButtons.OK, MessageBoxIcon.Error);
                else ReportCrash(ex);
                return 1;
            }
        }

        private static readonly string[] SessionHeaders = { "名称", "会话 ID", "进程", "状态", "PID", "最后活动", "目录", "裁判调用" };
        private const int SessionDirectoryColumn = 6;

        private static Form CreateControlPage()
        {
            DesktopStartup startup = DesktopStartup.ForTask(Paths.TaskName);
            return new MonitorPage(
                "Claude 监工与救援",
                startup,
                ReadMonitorState,
                StartMonitorForPage,
                StopMonitorForPage,
                SessionHeaders,
                LoadSessionRows,
                TakeoverSession);
        }

        private static MonitorState ReadMonitorState()
        {
            bool fresh;
            return ReadMonitorState(out fresh);
        }

        private static MonitorState ReadMonitorState(out bool fresh)
        {
            fresh = false;
            string content;
            try { content = File.ReadAllText(Paths.LockFile, Encoding.ASCII); }
            catch (FileNotFoundException) { return new MonitorState(false, "监工未运行（无进程登记）"); }
            int pid;
            if (!int.TryParse(content.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out pid) || pid <= 0)
                throw new InvalidDataException("monitor.lock 不是有效的 PID，无法确认运行状态。");

            DateTime started = DateTime.MinValue;
            try
            {
                using (Process p = Process.GetProcessById(pid))
                {
                    if (p.HasExited) return new MonitorState(false, "监工已退出");
                    started = p.StartTime.ToUniversalTime();
                    if (!string.Equals(p.ProcessName, "node", StringComparison.OrdinalIgnoreCase) || started > File.GetLastWriteTimeUtc(Paths.LockFile).AddSeconds(1))
                        return new MonitorState(false, "监工已退出（原 PID 已复用）");
                }
            }
            catch (ArgumentException) { return new MonitorState(false, "监工已退出"); }
            catch (InvalidOperationException) { return new MonitorState(false, "监工已退出"); }
            catch (System.ComponentModel.Win32Exception ex)
            {
                // A lower token cannot always inspect the elevated process. It can
                // still request the fixed Stop task, which checks actual identity.
                if (ex.NativeErrorCode != 5) throw;
            }
            string text = "监工登记 PID " + pid.ToString(CultureInfo.InvariantCulture);
            int beatPid; DateTime utc; string raw, error;
            if (!Status.TryReadHeartbeat(Paths.StatusFile, out beatPid, out utc, out raw, out error))
                return new MonitorState(true, text + " · 暂无可读心跳：" + error);
            if (beatPid != pid || utc < started) return new MonitorState(true, text + " · 尚无本实例心跳");
            double age = (DateTime.UtcNow - utc).TotalSeconds;
            fresh = age >= 0 && age <= Status.AliveSeconds;
            return new MonitorState(true, text + (fresh ? " · 心跳正常 · " : " · 心跳过期或时钟异常 · ") + utc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"));
        }

        private static void StartMonitorForPage()
        {
            RunFixedTask(Paths.TaskName, true);
        }

        private static void StopMonitorForPage()
        {
            RunFixedTask(Paths.StopTaskName, false);
        }

        // schtasks /run only acknowledges a request. Follow the returned task
        // instance: never disable a queued wscript before it launches the worker,
        // or report a failed Stop helper as successful just because it was queued.
        private static void RunFixedTask(string name, bool forStart)
        {
            dynamic service = null, root = null, task = null, instance = null;
            bool restoreDisabled = false;
            try
            {
                service = Activator.CreateInstance(Type.GetTypeFromProgID("Schedule.Service", true));
                service.Connect();
                root = service.GetFolder(@"\");
                task = root.GetTask(name);
                if (!(bool)task.Enabled)
                {
                    if (!forStart) throw new InvalidOperationException("停止任务已禁用。");
                    restoreDisabled = true;
                    task.Enabled = true;
                }
                // No task parameters, no registration and no elevation of this application.
                instance = task.Run(null);
                if (instance == null) throw new InvalidOperationException("任务计划程序未返回运行实例。");
                var elapsed = Stopwatch.StartNew();
                while (true)
                {
                    bool finished;
                    try
                    {
                        instance.Refresh();
                        int state = (int)instance.State;
                        finished = state == 3; // TASK_STATE_READY
                    }
                    catch (COMException ex)
                    {
                        // Task Scheduler discards a short-lived IRunningTask after completion.
                        if (ex.ErrorCode != unchecked((int)0x8004130B) && ex.ErrorCode != unchecked((int)0x80070002)) throw;
                        finished = true;
                    }
                    int registeredState = (int)task.State;
                    if (finished && registeredState == 3) break;
                    if (elapsed.Elapsed.TotalSeconds >= 75) throw new TimeoutException("等待任务实例完成超时，未确认请求生效。");
                    Thread.Sleep(150);
                }
                int result = (int)task.LastTaskResult;
                if (result != 0) throw new InvalidOperationException("任务返回 0x" + result.ToString("X8"));
            }
            catch (Exception ex)
            {
                string hint = forStart ? "请检查原任务和当前账户的运行权限。" :
                    "若尚未登记，请按 " + Path.Combine(Paths.MonitorRoot, "install-claude-monitor-stop.ps1")
                    + " 的说明用普通权限预览；不要以管理员身份运行项目脚本。若已登记，请检查任务权限、运行结果与身份校验。";
                throw new InvalidOperationException("计划任务「" + name + "」失败：" + ex.Message + Environment.NewLine + hint, ex);
            }
            finally
            {
                try
                {
                    if (restoreDisabled)
                    {
                        if ((bool)task.Enabled) task.Enabled = false;
                        if ((bool)task.Enabled) throw new IOException("任务计划程序未保存禁用状态。");
                    }
                }
                catch (Exception ex)
                {
                    throw new InvalidOperationException("未能恢复原来的关闭自启状态，请立即检查「" + name + "」的 Enabled：" + ex.Message, ex);
                }
                finally
                {
                    ReleaseTaskObject((object)instance); ReleaseTaskObject((object)task);
                    ReleaseTaskObject((object)root); ReleaseTaskObject((object)service);
                }
            }
        }

        private static void ReleaseTaskObject(object obj) { if (obj != null) Marshal.ReleaseComObject(obj); }

        private static SessionRow[] LoadSessionRows()
        {
            string snapshot = MonitorPage.Run(Paths.NodeExe, "\"" + Paths.SessionsJs + "\" --json --page", Paths.RescueRoot, 15000);
            var rows = new JavaScriptSerializer { MaxJsonLength = 16 * 1024 * 1024 }.Deserialize<SessionRow[]>(snapshot);
            if (rows == null) throw new InvalidDataException("会话数据不是列表。");
            foreach (var row in rows)
                if (row == null || String.IsNullOrEmpty(row.Key) || row.Cells == null || row.Cells.Length != SessionHeaders.Length || row.Detail == null)
                    throw new InvalidDataException("救援程序返回的会话字段不完整，请核对 sessions.js 版本。");
            return rows;
        }

        private static void TakeoverSession(SessionRow row)
        {
            if (row == null || String.IsNullOrEmpty(row.CopyId)) throw new InvalidOperationException("该会话没有 sessionId，无法接管。");
            if (!File.Exists(Paths.ClaudeCmd)) throw new FileNotFoundException("找不到 Claude 启动器：" + Paths.ClaudeCmd);
            using (var dialog = new Form { Text = "确认接管会话", StartPosition = FormStartPosition.CenterParent,
                AutoScaleMode = AutoScaleMode.Dpi, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
                FormBorderStyle = FormBorderStyle.FixedDialog, MinimizeBox = false, MaximizeBox = false, ShowInTaskbar = false })
            {
                Form owner = Form.ActiveForm;
                if (owner != null) dialog.Font = owner.Font;
                var panel = new FlowLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
                    Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false, Padding = new Padding(12) };
                dialog.Controls.Add(panel);
                panel.Controls.Add(new Label { AutoSize = true, MaximumSize = new Size(475, 0), UseMnemonic = false,
                    Text = "将在以下目录打开新的 Claude 终端，用选中的完整 ID 询问进度。不会恢复或关闭原会话。\n\n"
                    + row.Cells[SessionDirectoryColumn] + "\n会话 ID：" + row.CopyId });
                panel.Controls.Add(new Label { AutoSize = true, Text = "新会话名称（可留空）" });
                var name = new TextBox { Width = 350, MaxLength = 80 }; panel.Controls.Add(name);
                var skip = new CheckBox { AutoSize = true, Text = "跳过新会话的权限确认（默认关闭）" }; panel.Controls.Add(skip);
                var buttons = new FlowLayoutPanel { AutoSize = true, WrapContents = false };
                var cancel = new Button { Text = "取消", AutoSize = true, DialogResult = DialogResult.Cancel };
                var open = new Button { Text = "确认接管", AutoSize = true };
                buttons.Controls.Add(cancel); buttons.Controls.Add(open); panel.Controls.Add(buttons);
                dialog.AcceptButton = dialog.CancelButton = cancel;
                bool opening = false;
                dialog.FormClosing += delegate(object sender, FormClosingEventArgs e) { if (opening) e.Cancel = true; };
                open.Click += async delegate
                {
                    if (opening) return;
                    var data = new { key = row.Key, id = row.CopyId, skipPermissions = skip.Checked, name = name.Text.Trim() };
                    string payload = Convert.ToBase64String(Encoding.UTF8.GetBytes(new JavaScriptSerializer().Serialize(data)));
                    opening = true; panel.Enabled = false;
                    try
                    {
                        await System.Threading.Tasks.Task.Run(() => MonitorPage.Run(Paths.NodeExe,
                            "\"" + Paths.SessionsJs + "\" --takeover " + payload, Paths.RescueRoot, 15000));
                        opening = false; dialog.DialogResult = DialogResult.OK;
                    }
                    catch (Exception ex) { MessageBox.Show(dialog, ex.Message, "接管失败", MessageBoxButtons.OK, MessageBoxIcon.Warning); }
                    finally { opening = false; panel.Enabled = true; }
                };
                dialog.ShowDialog(owner);
            }
        }

        // 等价于旧 .cmd 里的 chcp 65001。InputEncoding 在个别环境（无真控制台时）会抛，
        // 那种情况只警告不中断：编码设不上不影响启动链路本身。
        // --check 是诊断模式，编码失败必须打出来，不能反过来静音。
        private static void SetupConsoleEncoding()
        {
            try
            {
                Console.OutputEncoding = new UTF8Encoding(false);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("[warn] 设置控制台输出编码为 UTF-8 失败：" + ex.Message);
            }
            try
            {
                Console.InputEncoding = new UTF8Encoding(false);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("[warn] 设置控制台输入编码为 UTF-8 失败：" + ex.Message);
            }
        }

        // --check：只做只读诊断，什么都不启动。
        // 退出码：0 全过，1 致命缺失（装机自检失败），3 只有非致命警告（能用但有降级）。
        // 2 留给未知参数，build.cmd 把 0 和 3 都当冒烟通过。
        private static int RunCheck()
        {
            int fatal = 0;
            int warn = 0;

            Console.WriteLine("Claude 监工启动器 自检");
            Console.WriteLine("================================");
            Console.WriteLine("exe 目录          " + AppDomain.CurrentDomain.BaseDirectory);
            Console.WriteLine("监工项目根        " + Paths.MonitorRoot);
            Console.WriteLine();

            Console.WriteLine("[路径]");
            TallyPath(ref fatal, ref warn, "node 可执行文件", Paths.NodeExe, true);
            // claude.cmd 只服务救援界面的可选「接管」动作。缺了不挡监工，也不挡只读查看。
            TallyPath(ref fatal, ref warn, "claude.cmd（接管功能可选）", Paths.ClaudeCmd, false);
            TallyPath(ref fatal, ref warn, "launch-hidden.vbs", Paths.LaunchHiddenVbs, true);
            TallyPath(ref fatal, ref warn, "monitor.js", Paths.MonitorJs, true);
            TallyPath(ref fatal, ref warn, "judge-stats.js（裁判统计）", Path.Combine(Paths.MonitorRoot, "judge-stats.js"), true);

            bool siblingOk = File.Exists(Path.Combine(Paths.RescueSibling, "sessions.js"));
            bool fallbackOk = File.Exists(Path.Combine(Paths.RescueFallback, "sessions.js"));
            bool samePath = string.Equals(
                Path.GetFullPath(Paths.RescueSibling),
                Path.GetFullPath(Paths.RescueFallback),
                StringComparison.OrdinalIgnoreCase);
            if (samePath)
            {
                Console.WriteLine("  救援目录           " + Paths.RescueSibling
                    + (siblingOk ? "  [存在]" : "  [缺失]"));
                Console.WriteLine("  （兄弟目录与绝对路径解析成同一处，不再列两次）");
            }
            else
            {
                Console.WriteLine("  救援目录候选(兄弟) " + Paths.RescueSibling
                    + (siblingOk ? "  [存在]" : "  [缺失]"));
                Console.WriteLine("  救援目录候选(绝对) " + Paths.RescueFallback
                    + (fallbackOk ? "  [存在]" : "  [缺失]"));
            }
            if (Paths.RescueFound)
            {
                Console.WriteLine("  实际采用           " + Paths.RescueRoot);
            }
            else
            {
                Console.WriteLine("  实际采用           无（两个候选都没有 sessions.js）");
            }
            TallyPath(ref fatal, ref warn, "sessions.js", Paths.SessionsJs, true);
            Console.WriteLine();

            Console.WriteLine("[计划任务]");
            bool taskExists = ScheduledTaskExists(Paths.TaskName);
            Console.WriteLine("  \"" + Paths.TaskName + "\"  " + (taskExists ? "[存在]" : "[缺失]"));
            if (!taskExists)
            {
                Console.WriteLine("  缺了它就无法以管理员权限启动后台监工，"
                    + "普通权限的监工会误判无人在跑并制造重复监工。");
                fatal++;
            }
            else
            {
                CheckTaskShape(ref warn);
            }
            if (!ScheduledTaskExists(Paths.StopTaskName))
            {
                Console.WriteLine("  [警告] 找不到或无权查询「" + Paths.StopTaskName
                    + "」；停止功能不可用。请以普通权限查看 install-claude-monitor-stop.ps1 的预览说明。");
                warn++;
            }
            Console.WriteLine();
            Console.WriteLine("[Windows 登录自启] " + DesktopStartup.ForTask(Paths.TaskName).Read().Text);
            Console.WriteLine();

            Console.WriteLine("[单实例锁]（只读，绝不删）");
            Console.WriteLine("  " + Paths.LockFile);
            // 2026-09-03：监工没在跑不再算自检失败。首次装机、刚手动停掉、
            // 或正要用这个 exe 起它，都是合法状态；报 FAIL 会让退出码长期为 1,
            // 那样 --check 就没法当装机自检与构建后冒烟用了。omp 侧一直是这个语义。
            if (!File.Exists(Paths.LockFile))
            {
                Console.WriteLine("  [无] 没有 lock 文件：当前没有监工登记在跑（合法状态，不算失败）。");
            }
            else
            {
                string lockRaw = null;
                try
                {
                    lockRaw = File.ReadAllText(Paths.LockFile, Encoding.ASCII);
                }
                catch (Exception ex)
                {
                    Console.WriteLine("  读取失败：" + ex.Message);
                    warn++;
                }
                if (lockRaw != null)
                {
                    // 内容是裸十进制 PID，无换行无 JSON。
                    int pid;
                    if (!int.TryParse(lockRaw.Trim(), NumberStyles.Integer,
                            CultureInfo.InvariantCulture, out pid))
                    {
                        Console.WriteLine("  内容不是十进制 PID：" + lockRaw.Trim());
                        warn++;
                    }
                    else
                    {
                        // 残锁同理：只是上一次没干净退出，不是本 exe 的依赖问题。
                        bool alive = ProcessAlive(pid);
                        Console.WriteLine("  PID " + pid.ToString(CultureInfo.InvariantCulture)
                            + "  " + (alive ? "[存活]" : "[已不存在，锁是残的；启动器不删锁]"));
                    }
                }
            }
            Console.WriteLine();

            Console.WriteLine("[心跳]（monitor-status.json 的 updatedAt 才是存活判据，"
                + "lock 的 mtime 只是启动时刻）");
            Console.WriteLine("  " + Paths.StatusFile);
            if (!File.Exists(Paths.StatusFile))
            {
                Console.WriteLine("  [无] 状态文件还没写过（监工从未在这个目录跑过）。");
            }
            else
            {
                int beatPid; DateTime utc;
                string raw;
                string err;
                if (!Status.TryReadHeartbeat(Paths.StatusFile, out beatPid, out utc, out raw, out err))
                {
                    // 文件在但读不出时间戳是真的坏了：格式变了或写坏了。
                    // 这是运行态损坏，不是装机依赖缺失，所以记警告不记致命。
                    Console.WriteLine("  " + err);
                    warn++;
                }
                else
                {
                    double age = (DateTime.UtcNow - utc).TotalSeconds;
                    bool fresh = age >= 0 && age <= Status.AliveSeconds;
                    Console.WriteLine("  updatedAt  " + raw);
                    Console.WriteLine("  距今       " + age.ToString("F1", CultureInfo.InvariantCulture) + " 秒");
                    Console.WriteLine("  PID " + beatPid + " 的心跳  " + (fresh ? "[新鲜]" : "[过期或时钟异常，不等于进程已退出]"));
                }
            }
            Console.WriteLine();

            // TUI 判据：sessions.js 检查 process.stdout.isTTY && process.stdin.isTTY，
            // 为假就静默降级成一次性文本 dump。这里如实报告本进程看到的情况。
            bool outTty = Native.IsTty(Native.STD_OUTPUT_HANDLE);
            bool inTty = Native.IsTty(Native.STD_INPUT_HANDLE);
            Console.WriteLine("[终端]");
            Console.WriteLine("  stdout 是真控制台  " + (outTty ? "是" : "否"));
            Console.WriteLine("  stdin  是真控制台  " + (inTty ? "是" : "否"));
            if (!outTty || !inTty)
            {
                Console.WriteLine("  当前不是真终端，救援 TUI 在这种环境下会降级成一次性文本输出。"
                    + "这不计入自检失败。");
            }
            Console.WriteLine();

            if (fatal > 0)
            {
                Console.WriteLine("自检结果：失败 —— " + fatal.ToString(CultureInfo.InvariantCulture)
                    + " 个致命缺失"
                    + (warn > 0 ? ("，另有 " + warn.ToString(CultureInfo.InvariantCulture) + " 个警告") : ""));
                return 1;
            }
            if (warn > 0)
            {
                Console.WriteLine("自检结果：通过（有 " + warn.ToString(CultureInfo.InvariantCulture)
                    + " 个非致命警告，退出码 3）");
                return 3;
            }
            Console.WriteLine("自检结果：全部通过");
            return 0;
        }

        // 控制台按显示宽度对齐：CJK 与全角标点占两列，string.PadRight 按字符数算，
        // 直接用它会把带中文的那一行推歪。
        private static string Pad(string s, int width)
        {
            int w = 0;
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                w += (c >= 0x1100 && (c <= 0x115F
                        || (c >= 0x2E80 && c <= 0xA4CF)
                        || (c >= 0xAC00 && c <= 0xD7A3)
                        || (c >= 0xF900 && c <= 0xFAFF)
                        || (c >= 0xFE30 && c <= 0xFE6F)
                        || (c >= 0xFF00 && c <= 0xFF60)
                        || (c >= 0xFFE0 && c <= 0xFFE6))) ? 2 : 1;
            }
            return w >= width ? s : s + new string(' ', width - w);
        }

        private static bool ReportPath(string label, string path, bool fatal)
        {
            bool exists = File.Exists(path);
            Console.WriteLine("  " + Pad(label, 28) + " " + path
                + (exists ? "  [存在]" : (fatal ? "  [缺失，致命]" : "  [缺失]")));
            return exists;
        }

        private static void TallyPath(ref int fatal, ref int warn, string label, string path, bool isFatal)
        {
            if (ReportPath(label, path, isFatal)) return;
            if (isFatal) fatal++;
            else warn++;
        }

        // 正常启动：先通过计划任务把后台监工拉起来，再在本控制台里前台运行救援 TUI。
        private static int RunLaunch()
        {
            string missing = FindFatalMissing();
            if (missing != null)
            {
                Console.Error.WriteLine(missing);
                WaitKey();
                return 1;
            }

            if (!File.Exists(Paths.LaunchHiddenVbs))
            {
                Console.WriteLine("[warn] 找不到 " + Paths.LaunchHiddenVbs
                    + "，计划任务如果指向它会起不来。继续尝试。");
            }
            if (!File.Exists(Paths.MonitorJs))
            {
                Console.WriteLine("[warn] 找不到 " + Paths.MonitorJs
                    + "，后台监工缺少入口脚本。继续尝试。");
            }

            StartMonitorViaScheduledTask();
            WaitForHeartbeat();
            return RunRescueForeground();
        }

        // 致命缺失点名具体路径，不静默回退到别的解释器或别的目录。
        private static string FindFatalMissing()
        {
            if (!File.Exists(Paths.NodeExe))
            {
                // 绝不回退到 C:\Program Files\nodejs\node.exe：那是 omp 那条链的 node，交叉即错。
                return "Node executable not found: " + Paths.NodeExe + Environment.NewLine
                    + "这是 Claude Code 自带的 node，claude-monitor 与 claude-rescue 两条链都靠它。"
                    + Environment.NewLine
                    + "不会改用系统 node（C:\\Program Files\\nodejs\\node.exe）：那属于 omp 监工链路，交叉即错。";
            }
            if (!Paths.RescueFound)
            {
                return "Claude Rescue entry not found: " + Path.Combine(Paths.RescueSibling, "sessions.js")
                    + Environment.NewLine
                    + "备用位置也没有: " + Path.Combine(Paths.RescueFallback, "sessions.js")
                    + Environment.NewLine
                    + "救援 TUI 属于兄弟项目 claude-rescue，缺了它就没有前台交互界面。";
            }
            if (!File.Exists(Paths.SessionsJs))
            {
                return "Claude Rescue entry not found: " + Paths.SessionsJs;
            }
            // claude.cmd only serves the rescue UI's optional "take over" action.
            // A Claude Code updater may replace its shim, but monitoring and the
            // read-only rescue view remain useful; do not reject the whole chain.
            if (!File.Exists(Paths.ClaudeCmd))
            {
                Console.WriteLine("[warn] Claude Code launcher missing; 接管功能不可用："
                    + Paths.ClaudeCmd);
            }
            return null;
        }

        private static void StartMonitorViaScheduledTask()
        {
            Console.WriteLine("正在通过计划任务启动后台监工：" + Paths.TaskName);
            try { StartMonitorForPage(); }
            catch (Exception ex) { Console.WriteLine("[warn] " + ex.Message + Environment.NewLine + "继续打开救援界面……"); }
        }

        // 已经有一个活监工时第一次探测就命中，这条路不花时间。
        // 任务动作已经带 0，vbs 不再先烧 45 秒，所以 10 秒窗口够用。
        private static void WaitForHeartbeat()
        {
            for (int i = 0; i < 20; i++)
            {
                if (HeartbeatFresh())
                {
                    Console.WriteLine("监工心跳正常。");
                    return;
                }
                Thread.Sleep(500);
            }
            Console.WriteLine("[warn] 监工状态文件仍是旧的（" + Paths.StatusFile
                + " 的 updatedAt 超过 " + Status.AliveSeconds.ToString("F0", CultureInfo.InvariantCulture)
                + " 秒）。继续打开救援界面。");
        }

        private static bool HeartbeatFresh()
        {
            bool fresh;
            try { ReadMonitorState(out fresh); return fresh; }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
        }

        // 在同一个控制台里前台运行救援 TUI。
        // UseShellExecute=false 且不重定向任何流，子进程才能继承本控制台的句柄，
        // sessions.js 的 isTTY 判据才为真，TUI 才不会降级成文本 dump。
        private static int RunRescueForeground()
        {
            ProcessStartInfo psi = new ProcessStartInfo(Paths.NodeExe, "\"" + Paths.SessionsJs + "\"");
            psi.WorkingDirectory = Paths.RescueRoot;
            psi.UseShellExecute = false;
            psi.CreateNoWindow = false;

            string path = psi.EnvironmentVariables.ContainsKey("PATH")
                ? psi.EnvironmentVariables["PATH"]
                : "";
            psi.EnvironmentVariables["PATH"] = Paths.ClaudeCodeDir + ";" + Paths.NodeDir
                + (string.IsNullOrEmpty(path) ? "" : (";" + path));
            psi.EnvironmentVariables["CLAUDE_RESCUE_CLAUDE_CMD"] = Paths.ClaudeCmd;

            using (Process p = Process.Start(psi))
            {
                p.WaitForExit();
                int code = p.ExitCode;
                if (code != 0)
                {
                    // 控制台窗口会随本进程退出关闭，不等按键的话错误一闪而过。
                    Console.WriteLine();
                    Console.WriteLine("救援界面以退出码 " + code.ToString(CultureInfo.InvariantCulture) + " 退出。");
                    WaitKey();
                }
                return code;
            }
        }

        // schtasks /query /xml 走 UTF-16LE。把 stdout 当字节读、丢掉 0x00，
        // 剩下的就是 ASCII 骨架，再在里面搜标记串。不依赖控制台代码页。
        private static string QueryTaskXml()
        {
            ProcessStartInfo psi = new ProcessStartInfo(Paths.Schtasks,
                "/query /tn \"" + Paths.TaskName + "\" /xml ONE");
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            psi.RedirectStandardOutput = true;
            psi.RedirectStandardError = true;
            using (Process p = Process.Start(psi))
            {
                MemoryStream ms = new MemoryStream();
                p.StandardOutput.BaseStream.CopyTo(ms);
                p.StandardError.ReadToEnd();
                p.WaitForExit();
                if (p.ExitCode != 0 || ms.Length == 0) return null;
                byte[] buf = ms.ToArray();
                StringBuilder sb = new StringBuilder(buf.Length);
                for (int i = 0; i < buf.Length; i++)
                {
                    if (buf[i] != 0) sb.Append((char)buf[i]);
                }
                return sb.ToString();
            }
        }

        // 只看 schtasks /query 的退出码，输出丢弃。
        private static bool ScheduledTaskExists(string name)
        {
            try
            {
                return RunQuiet(Paths.Schtasks, "/query /tn \"" + name + "\"") == 0;
            }
            catch
            {
                return false;
            }
        }

        // 手工启动依赖动作参数里的那个 0；登录礼貌等待依赖触发器 Delay。
        // 任务被人用 GUI 重建时这两项最容易丢，所以 --check 点出来。
        private static void CheckTaskShape(ref int warn)
        {
            string xml;
            try { xml = QueryTaskXml(); }
            catch (Exception ex)
            {
                Console.WriteLine("  读任务 XML 失败：" + ex.Message + "（只警告）");
                warn++;
                return;
            }
            if (string.IsNullOrEmpty(xml))
            {
                Console.WriteLine("  读不到任务 XML（只警告）");
                warn++;
                return;
            }
            bool hasZero = xml.IndexOf("launch-hidden.vbs\" 0", StringComparison.OrdinalIgnoreCase) >= 0
                || xml.IndexOf("launch-hidden.vbs' 0", StringComparison.OrdinalIgnoreCase) >= 0
                || xml.IndexOf("launch-hidden.vbs 0", StringComparison.OrdinalIgnoreCase) >= 0;
            bool hasDelay = xml.IndexOf("PT45S", StringComparison.OrdinalIgnoreCase) >= 0;
            Console.WriteLine("  动作带 0（跳过 Magpie 等待）   " + (hasZero ? "[是]" : "[否]"));
            Console.WriteLine("  登录触发器 Delay=PT45S        " + (hasDelay ? "[是]" : "[否]"));
            if (!hasZero)
            {
                Console.WriteLine("  -> 手工 schtasks /run 会再走 vbs 默认的 45 秒等待");
                warn++;
            }
            if (!hasDelay)
            {
                Console.WriteLine("  -> 登录时没有礼貌等待，Docker 还没起来时裁判会暂时不可用");
                warn++;
            }
        }

        private static int RunQuiet(string exe, string arguments)
        {
            ProcessStartInfo psi = new ProcessStartInfo(exe, arguments);
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            psi.RedirectStandardOutput = true;
            psi.RedirectStandardError = true;
            using (Process p = Process.Start(psi))
            {
                p.StandardOutput.ReadToEnd();
                p.StandardError.ReadToEnd();
                p.WaitForExit();
                return p.ExitCode;
            }
        }

        private static bool ProcessAlive(int pid)
        {
            if (pid <= 0)
            {
                return false;
            }
            try
            {
                using (Process p = Process.GetProcessById(pid))
                {
                    return !p.HasExited;
                }
            }
            catch (ArgumentException)
            {
                // 没有这个 PID 的进程。
                return false;
            }
            catch
            {
                // 权限不足等情况下拿不到句柄。既然 GetProcessById 没抛 ArgumentException，
                // 说明进程存在。
                return true;
            }
        }

        private static void WaitKey()
        {
            // 控制台程序不弹 MessageBox：出错信息留在窗口里，等一次按键别让它闪掉。
            //
            // 2026-09-03：以前只 try/catch 就调 ReadKey。实测（.NET Framework 4.x）
            // stdin 被重定向到文件或 NUL 时 ReadKey 不抛异常而是直接阻塞，
            // 脚本里跑这个 exe 一旦报错就永久挂住、拿不到退出码。
            // omp 侧早就先判句柄了，这里补齐同一条。
            if (!Native.IsTty(Native.STD_INPUT_HANDLE))
            {
                Console.WriteLine("（stdin 不是控制台，不等按键）");
                return;
            }
            try
            {
                Console.WriteLine();
                Console.Write("按任意键关闭……");
                Console.ReadKey(true);
                Console.WriteLine();
            }
            catch
            {
            }
        }

        private static void ReportCrash(Exception ex)
        {
            string text = ex == null ? "unknown error" : ex.ToString();
            string path = null;
            try
            {
                Directory.CreateDirectory(Paths.LogDir);
                path = Path.Combine(Paths.LogDir,
                    "crash-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".log");
                File.WriteAllText(path, text, new UTF8Encoding(true));
            }
            catch
            {
            }
            try
            {
                Console.Error.WriteLine();
                Console.Error.WriteLine("Claude 监工启动器出错了：");
                Console.Error.WriteLine(text);
                if (path != null)
                {
                    Console.Error.WriteLine();
                    Console.Error.WriteLine("已写入 " + path);
                }
            }
            catch
            {
            }
            WaitKey();
        }
    }
}

// Claude 监工与救援专属控制页呈现层（通过共用 MonitorPage.CreatePresentation 扩展）。
// 仅负责视觉层级、布局、DPI 与交互反馈；不改动监工启停、会话采集或接管业务逻辑。
internal sealed partial class MonitorPage
{
    private static readonly Color ClaudeCanvas = SystemInformation.HighContrast ? SystemColors.Window : Color.FromArgb(246, 242, 235);
    private static readonly Color ClaudeSurface = SystemInformation.HighContrast ? SystemColors.Window : Color.FromArgb(255, 253, 249);
    private static readonly Color ClaudeSubtle = SystemInformation.HighContrast ? SystemColors.Control : Color.FromArgb(239, 234, 224);
    private static readonly Color ClaudeAltRow = SystemInformation.HighContrast ? SystemColors.Window : Color.FromArgb(252, 249, 244);
    private static readonly Color ClaudeInk = SystemInformation.HighContrast ? SystemColors.WindowText : Color.FromArgb(38, 35, 31);
    private static readonly Color ClaudeMuted = SystemInformation.HighContrast ? SystemColors.GrayText : Color.FromArgb(107, 101, 93);
    private static readonly Color ClaudeRule = SystemInformation.HighContrast ? SystemColors.WindowFrame : Color.FromArgb(223, 216, 204);
    private static readonly Color ClaudeRowRule = SystemInformation.HighContrast ? SystemColors.WindowFrame : Color.FromArgb(236, 230, 220);
    private static readonly Color ClaudeAccent = SystemInformation.HighContrast ? SystemColors.Highlight : Color.FromArgb(185, 86, 52);
    private static readonly Color ClaudeAccentHover = SystemInformation.HighContrast ? SystemColors.Highlight : Color.FromArgb(158, 69, 39);
    private static readonly Color ClaudeAccentDown = SystemInformation.HighContrast ? SystemColors.Highlight : Color.FromArgb(138, 59, 32);
    private static readonly Color ClaudeAccentInk = SystemInformation.HighContrast ? SystemColors.HighlightText : Color.White;
    private static readonly Color ClaudeAccentSoft = SystemInformation.HighContrast ? SystemColors.Highlight : Color.FromArgb(247, 232, 225);
    private static readonly Color ClaudeAccentSoftInk = SystemInformation.HighContrast ? SystemColors.HighlightText : Color.FromArgb(38, 35, 31);
    private static readonly Color ClaudeOkBg = SystemInformation.HighContrast ? SystemColors.Control : Color.FromArgb(230, 241, 234);
    private static readonly Color ClaudeOkInk = SystemInformation.HighContrast ? SystemColors.WindowText : Color.FromArgb(31, 94, 59);
    private static readonly Color ClaudeWarnBg = SystemInformation.HighContrast ? SystemColors.Control : Color.FromArgb(249, 239, 224);
    private static readonly Color ClaudeWarnInk = SystemInformation.HighContrast ? SystemColors.WindowText : Color.FromArgb(138, 83, 18);
    private static readonly Color ClaudeWarnBorder = SystemInformation.HighContrast ? SystemColors.WindowFrame : Color.FromArgb(221, 186, 134);
    private static readonly Color ClaudeErrBg = SystemInformation.HighContrast ? SystemColors.Control : Color.FromArgb(251, 234, 230);
    private static readonly Color ClaudeErrInk = SystemInformation.HighContrast ? SystemColors.WindowText : Color.FromArgb(159, 54, 34);
    private static readonly Color ClaudeErrBorder = SystemInformation.HighContrast ? SystemColors.WindowFrame : Color.FromArgb(228, 175, 162);

    private sealed class ClaudeCardPanel : Panel
    {
        public ClaudeCardPanel()
        {
            DoubleBuffered = true;
            ResizeRedraw = true;
        }
    }

    private sealed class ClaudeStatusPill : Control
    {
        private Color pillBack = ClaudeSubtle;
        private Color pillFore = ClaudeMuted;
        private Color dotColor = ClaudeMuted;

        public ClaudeStatusPill()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer
                | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
            TabStop = false;
            AccessibleRole = AccessibleRole.StaticText;
            Margin = new Padding(0, 0, 8, 0);
            Anchor = AnchorStyles.Left;
        }

        public void SetState(string label, Color back, Color fore, Color dot)
        {
            if (Text == label && pillBack == back && pillFore == fore && dotColor == dot) return;
            Text = label;
            AccessibleName = "监工状态：" + label;
            pillBack = back;
            pillFore = fore;
            dotColor = dot;
            Size = MeasurePreferred();
            Invalidate();
        }

        private Size MeasurePreferred()
        {
            Size textSize = TextRenderer.MeasureText(Text ?? "", Font, new Size(int.MaxValue, int.MaxValue), TextFormatFlags.NoPrefix);
            int padX = Math.Max(10, Font.Height / 2 + 2);
            int dotGap = Math.Max(12, Font.Height - 2);
            int h = Math.Max(24, textSize.Height + 8);
            return new Size(textSize.Width + padX * 2 + dotGap, h);
        }

        protected override void OnFontChanged(EventArgs e)
        {
            base.OnFontChanged(e);
            Size = MeasurePreferred();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            Graphics g = e.Graphics;
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            float scale = g.DpiX / 96f;
            Rectangle rect = new Rectangle(0, 0, Width - 1, Height - 1);
            int radius = Math.Max(6, Height / 2);

            using (var path = CreateRoundedRect(rect, radius))
            using (var fill = new SolidBrush(pillBack))
            using (var border = new Pen(SystemInformation.HighContrast ? SystemColors.WindowFrame : BlendColor(pillBack, pillFore, 0.22f), 1f))
            {
                g.FillPath(fill, path);
                g.DrawPath(border, path);
            }

            int dotSize = Math.Max(6, (int)Math.Round(7f * scale));
            int dotX = Math.Max(8, (int)Math.Round(9f * scale));
            int dotY = (Height - dotSize) / 2;
            using (var dotBrush = new SolidBrush(dotColor))
            {
                g.FillEllipse(dotBrush, dotX, dotY, dotSize, dotSize);
            }

            Rectangle textBounds = new Rectangle(dotX + dotSize + (int)Math.Round(5f * scale), 0,
                Math.Max(0, Width - (dotX + dotSize + (int)Math.Round(10f * scale))), Height);
            TextRenderer.DrawText(g, Text ?? "", Font, textBounds, pillFore,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis);
        }
    }

    private readonly List<IDisposable> claudeOwned = new List<IDisposable>();
    private ToolTip claudeTip;
    private ClaudeStatusPill claudeMonitorPill;
    private ClaudeCardPanel claudeServiceCard;
    private Color claudeServiceAccent = ClaudeRule;
    private Label claudeSelectedHint;
    private Label claudeDetailHeader;
    private string presentedKey;
    private Label claudeShortcutHint;
    private ClaudeCardPanel claudeDetailCard;
    private TableLayoutPanel claudePage;
    private Control claudeComparisonHost;
    private bool claudeDetailOpen, claudeSizingDetail;

    private static System.Drawing.Drawing2D.GraphicsPath CreateRoundedRect(Rectangle bounds, int radius)
    {
        var path = new System.Drawing.Drawing2D.GraphicsPath();
        int d = Math.Min(radius * 2, Math.Min(bounds.Width, bounds.Height));
        if (d <= 0)
        {
            path.AddRectangle(bounds);
            return path;
        }
        path.AddArc(bounds.X, bounds.Y, d, d, 180, 90);
        path.AddArc(bounds.Right - d, bounds.Y, d, d, 270, 90);
        path.AddArc(bounds.Right - d, bounds.Bottom - d, d, d, 0, 90);
        path.AddArc(bounds.X, bounds.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    private static Color BlendColor(Color a, Color b, float amount)
    {
        int r = (int)Math.Round(a.R + (b.R - a.R) * amount);
        int g = (int)Math.Round(a.G + (b.G - a.G) * amount);
        int bl = (int)Math.Round(a.B + (b.B - a.B) * amount);
        return Color.FromArgb(
            Math.Max(0, Math.Min(255, r)),
            Math.Max(0, Math.Min(255, g)),
            Math.Max(0, Math.Min(255, bl)));
    }

    private T Own<T>(T item) where T : IDisposable
    {
        claudeOwned.Add(item);
        return item;
    }

    private static void StylePrimaryButton(Button btn)
    {
        btn.FlatStyle = FlatStyle.Flat;
        btn.Cursor = btn.Enabled ? Cursors.Hand : Cursors.Default;
        btn.FlatAppearance.BorderSize = 1;
        if (btn.Enabled)
        {
            btn.BackColor = ClaudeAccent;
            btn.ForeColor = ClaudeAccentInk;
            btn.FlatAppearance.BorderColor = ClaudeAccent;
            btn.FlatAppearance.MouseOverBackColor = ClaudeAccentHover;
            btn.FlatAppearance.MouseDownBackColor = ClaudeAccentDown;
        }
        else
        {
            btn.BackColor = ClaudeSubtle;
            btn.ForeColor = ClaudeMuted;
            btn.FlatAppearance.BorderColor = ClaudeRule;
            btn.FlatAppearance.MouseOverBackColor = ClaudeSubtle;
            btn.FlatAppearance.MouseDownBackColor = ClaudeSubtle;
        }
    }

    private static void StyleSecondaryButton(Button btn, bool warmAlert)
    {
        btn.FlatStyle = FlatStyle.Flat;
        btn.Cursor = btn.Enabled ? Cursors.Hand : Cursors.Default;
        btn.FlatAppearance.BorderSize = 1;
        if (!btn.Enabled)
        {
            btn.BackColor = ClaudeCanvas;
            btn.ForeColor = ClaudeMuted;
            btn.FlatAppearance.BorderColor = ClaudeRule;
            btn.FlatAppearance.MouseOverBackColor = ClaudeCanvas;
            btn.FlatAppearance.MouseDownBackColor = ClaudeCanvas;
            return;
        }
        if (warmAlert)
        {
            btn.BackColor = ClaudeErrBg;
            btn.ForeColor = ClaudeErrInk;
            btn.FlatAppearance.BorderColor = ClaudeErrBorder;
            btn.FlatAppearance.MouseOverBackColor = BlendColor(ClaudeErrBg, ClaudeErrInk, 0.08f);
            btn.FlatAppearance.MouseDownBackColor = BlendColor(ClaudeErrBg, ClaudeErrInk, 0.14f);
        }
        else
        {
            btn.BackColor = ClaudeSurface;
            btn.ForeColor = ClaudeInk;
            btn.FlatAppearance.BorderColor = ClaudeRule;
            btn.FlatAppearance.MouseOverBackColor = ClaudeSubtle;
            btn.FlatAppearance.MouseDownBackColor = BlendColor(ClaudeSubtle, ClaudeInk, 0.06f);
        }
    }

    private static void StylePauseButton(Button btn, bool isPaused)
    {
        btn.FlatStyle = FlatStyle.Flat;
        btn.Cursor = btn.Enabled ? Cursors.Hand : Cursors.Default;
        btn.FlatAppearance.BorderSize = 1;
        if (isPaused)
        {
            btn.BackColor = ClaudeWarnBg;
            btn.ForeColor = ClaudeWarnInk;
            btn.FlatAppearance.BorderColor = ClaudeWarnBorder;
            btn.FlatAppearance.MouseOverBackColor = BlendColor(ClaudeWarnBg, ClaudeWarnInk, 0.08f);
            btn.FlatAppearance.MouseDownBackColor = BlendColor(ClaudeWarnBg, ClaudeWarnInk, 0.14f);
        }
        else
        {
            StyleSecondaryButton(btn, false);
        }
    }

    private static void StyleButtonMetrics(Button btn, int minWidth)
    {
        btn.AutoSize = true;
        btn.MinimumSize = new Size(minWidth, 30);
        btn.Padding = new Padding(8, 0, 8, 0);
        btn.Margin = new Padding(6, 0, 0, 0);
        btn.Anchor = AnchorStyles.Right;
    }

    private void UpdateMonitorBadge()
    {
        if (claudeMonitorPill == null) return;
        string text = monitor.Text ?? "";
        string badge;
        Color bg, fg, dot;

        if (text.IndexOf("无法读取", StringComparison.Ordinal) >= 0)
        {
            badge = "读取异常";
            bg = ClaudeErrBg; fg = ClaudeErrInk; dot = ClaudeErrInk;
        }
        else if (text.IndexOf("正在启动", StringComparison.Ordinal) >= 0
            || text.IndexOf("正在停止", StringComparison.Ordinal) >= 0
            || text.IndexOf("正在完成", StringComparison.Ordinal) >= 0)
        {
            badge = "切换中";
            bg = ClaudeWarnBg; fg = ClaudeWarnInk; dot = ClaudeWarnInk;
        }
        else if (text.IndexOf("读取监工状态", StringComparison.Ordinal) >= 0)
        {
            badge = "读取中";
            bg = ClaudeSubtle; fg = ClaudeMuted; dot = ClaudeMuted;
        }
        else if (text.IndexOf("未运行", StringComparison.Ordinal) >= 0
            || text.IndexOf("已退出", StringComparison.Ordinal) >= 0)
        {
            badge = "未运行";
            bg = ClaudeSubtle; fg = ClaudeMuted; dot = ClaudeMuted;
        }
        else if (text.IndexOf("心跳正常", StringComparison.Ordinal) >= 0)
        {
            badge = "运行中";
            bg = ClaudeOkBg; fg = ClaudeOkInk; dot = ClaudeOkInk;
        }
        else if (text.IndexOf("心跳过期", StringComparison.Ordinal) >= 0
            || text.IndexOf("暂无可读心跳", StringComparison.Ordinal) >= 0
            || text.IndexOf("尚无本实例心跳", StringComparison.Ordinal) >= 0)
        {
            badge = "心跳异常";
            bg = ClaudeWarnBg; fg = ClaudeWarnInk; dot = ClaudeWarnInk;
        }
        else if (current != null && current.Running)
        {
            badge = "运行中";
            bg = ClaudeOkBg; fg = ClaudeOkInk; dot = ClaudeOkInk;
        }
        else
        {
            badge = "状态未知";
            bg = ClaudeSubtle; fg = ClaudeMuted; dot = ClaudeMuted;
        }

        claudeMonitorPill.SetState(badge, bg, fg, dot);
        if (claudeServiceAccent != dot)
        {
            claudeServiceAccent = dot;
            if (claudeServiceCard != null) claudeServiceCard.Invalidate();
        }
        if (claudeTip != null) claudeTip.SetToolTip(monitor, text);
    }

    private void UpdateStampStyle()
    {
        string text = stamp.Text ?? "";
        bool err = text.StartsWith("刷新失败", StringComparison.Ordinal);
        stamp.ForeColor = err ? ClaudeErrInk : ClaudeMuted;
        if (claudeTip != null) claudeTip.SetToolTip(stamp, text);
    }

    private void UpdateDetailHeight()
    {
        if (claudePage == null || claudeSizingDetail) return;
        claudeSizingDetail = true;
        try { SizeDetailPanel(); } finally { claudeSizingDetail = false; }
    }

    private void SizeDetailPanel()
    {
        float scale = DeviceDpi / 96f;
        // Short pages must give the detail panel readable room; while it is open
        // cap the judge table at one row (it scrolls) instead of letting the
        // detail body collapse into a single clipped line.
        bool compact = claudeDetailOpen && claudePage.ClientSize.Height < (int)Math.Round(560f * scale);
        if (comparison != null)
        {
            if (compact)
            {
                int rowHeight = comparison.Rows.Count > 0 ? comparison.Rows[0].Height : (int)Math.Ceiling(35f * scale);
                int cap = comparison.ColumnHeadersHeight + Math.Max(1, rowHeight) + 1;
                comparison.MaximumSize = new Size(0, cap);
                if (comparison.Height > cap) comparison.Height = cap;
            }
            else if (!comparison.MaximumSize.IsEmpty)
            {
                comparison.MaximumSize = Size.Empty;
                if (comparison.Parent != null && comparison.Parent.Visible)
                {
                    int height = comparison.ColumnHeadersHeight;
                    for (int i = 0; i < Math.Min(comparison.Rows.Count, 4); i++) height += comparison.Rows[i].Height;
                    comparison.Height = height;
                }
            }
        }
        if (!claudeDetailOpen)
        {
            claudePage.RowStyles[4].SizeType = SizeType.Absolute;
            claudePage.RowStyles[4].Height = 0;
            return;
        }
        // Fixed chrome must fit the tallest possible details block so the grid
        // row can never be squeezed to zero when the window is at minimum size.
        claudePage.RowStyles[3].SizeType = SizeType.Absolute;
        claudePage.RowStyles[3].Height = (int)Math.Round(41f * scale);
        int fixedHeight = claudePage.Padding.Vertical;
        foreach (Control c in claudePage.Controls)
        {
            int row = claudePage.GetRow(c);
            if (row == 2 || row == 4 || !c.Visible) continue;
            // The comparison host autosizes after the cap changes; measure the
            // grid we just sized, not a stale host height.
            if (c == claudeComparisonHost && comparison != null)
                fixedHeight += comparison.Height + c.Padding.Vertical + c.Margin.Vertical;
            else
                fixedHeight += c.Height + c.Margin.Vertical;
        }
        int shared = Math.Max(0, claudePage.ClientSize.Height - fixedHeight);
        int rowHeightNow = grid.RowCount > 0 ? grid.Rows[0].Height : (int)Math.Ceiling(35f * scale);
        int gridFloor = Math.Max((int)Math.Round(70f * scale), grid.ColumnHeadersHeight + Math.Max(1, rowHeightNow) + 2);
        int budget = Math.Max(0, shared - gridFloor);
        int preferred = Math.Max((int)Math.Round(116f * scale), Math.Min((int)Math.Round(152f * scale), (int)(shared * 0.36f)));
        int want = Math.Min(preferred, budget);
        claudePage.RowStyles[4].SizeType = SizeType.Absolute;
        claudePage.RowStyles[4].Height = Math.Max((int)Math.Round(46f * scale), want);
        claudePage.RowStyles[2] = new RowStyle(SizeType.Percent, 100);
        claudePage.PerformLayout();
    }

    private void ToggleDetailPanel(bool show)
    {
        if (claudeDetailCard == null || claudePage == null) return;
        if (claudeDetailOpen == show && claudeDetailCard.Visible == show) return;
        claudeDetailOpen = show;
        claudePage.SuspendLayout();
        UpdateDetailHeight();
        claudeDetailCard.Visible = show;
        detail.Visible = show;
        more.Text = show ? "收起详情" : "展开详情";
        more.Enabled = Selected() != null || show;
        claudePage.ResumeLayout(true);
    }

    private static string ShortSessionId(string id)
    {
        if (string.IsNullOrEmpty(id)) return "";
        return id.Length <= 14 ? id : id.Substring(0, 8) + "…" + id.Substring(id.Length - 4);
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (keyData == (Keys.Control | Keys.F))
        {
            filter.Focus();
            filter.SelectAll();
            return true;
        }
        if (keyData == Keys.F5)
        {
            if (refresh.Enabled) refresh.PerformClick();
            return true;
        }
        if (keyData == Keys.Escape && filter.Focused && filter.TextLength > 0)
        {
            filter.Text = "";
            return true;
        }
        return base.ProcessCmdKey(ref msg, keyData);
    }

    partial void SelectionPresented(SessionRow selected)
    {
        if (claudeSelectedHint == null) return;
        string key = selected == null ? null : selected.Key;
        if (key != presentedKey) { presentedKey = key; claudeSelectedHint.AccessibleName = key == null ? "未选择会话" : "选中会话"; }
        if (selected == null)
        {
            string msg = !hasSnapshot ? "尚未取得会话列表" : rows.Length == 0 ? "当前没有可管理的会话" : "没有符合筛选条件的会话";
            claudeSelectedHint.Text = msg;
            claudeSelectedHint.ForeColor = ClaudeMuted;
            if (claudeDetailHeader != null) claudeDetailHeader.Text = "选中会话详情";
            if (claudeTip != null) claudeTip.SetToolTip(claudeSelectedHint, msg);
            return;
        }

        string name = selected.Cells != null && selected.Cells.Length > 0 ? (selected.Cells[0] ?? "").Trim() : "";
        string state = selected.Cells != null && selected.Cells.Length > 3 ? (selected.Cells[3] ?? "").Trim() : "";
        string pid = selected.Cells != null && selected.Cells.Length > 4 ? (selected.Cells[4] ?? "").Trim() : "";
        string dir = selected.Cells != null && selected.Cells.Length > 6 ? (selected.Cells[6] ?? "").Trim() : "";

        var parts = new List<string>();
        if (name.Length > 0) parts.Add(name);
        if (state.Length > 0) parts.Add(state);
        if (pid.Length > 0 && pid != "-") parts.Add("PID " + pid);
        string summary = parts.Count > 0 ? "已选：" + string.Join(" · ", parts.ToArray()) : "已选会话";
        claudeSelectedHint.Text = summary;
        claudeSelectedHint.ForeColor = ClaudeInk;

        string tip = summary;
        if (dir.Length > 0) tip += Environment.NewLine + "目录：" + dir;
        if (!string.IsNullOrEmpty(selected.CopyId)) tip += Environment.NewLine + "会话 ID：" + selected.CopyId;
        if (claudeTip != null) claudeTip.SetToolTip(claudeSelectedHint, tip);

        if (claudeDetailHeader != null)
        {
            string head = "选中会话详情";
            if (name.Length > 0) head += "  ·  " + name;
            if (!string.IsNullOrEmpty(selected.CopyId)) head += "  (" + ShortSessionId(selected.CopyId) + ")";
            claudeDetailHeader.Text = head;
        }
    }

    partial void CreatePresentation(ref bool created, DesktopStartup startup)
    {
        created = true;
        BackColor = ClaudeCanvas;
        ForeColor = ClaudeInk;
        ClientSize = new Size(1040, 660);
        MinimumSize = new Size(760, 520);

        claudeTip = Own(new ToolTip { AutoPopDelay = 8000, InitialDelay = 350, ReshowDelay = 150, ShowAlways = true });

        Font sectionFont = Own(new Font(Font.FontFamily, 12F, FontStyle.Bold));
        Font boldFont = Own(new Font(Font.FontFamily, Font.Size, FontStyle.Bold));
        Font smallFont = Own(new Font(Font.FontFamily, 8.5F, FontStyle.Regular));
        Font badgeFont = Own(new Font(Font.FontFamily, 8.5F, FontStyle.Bold));
        Font gridHeaderFont = Own(new Font(Font.FontFamily, 9F, FontStyle.Bold));
        Font detailFont = Own(new Font("Consolas", 9.5F, FontStyle.Regular));

        claudePage = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 8,
            Padding = new Padding(18, 14, 18, 12),
            BackColor = ClaudeCanvas
        };
        claudePage.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        claudePage.RowStyles.Add(new RowStyle(SizeType.AutoSize));     // 0: 监工与自启条
        claudePage.RowStyles.Add(new RowStyle(SizeType.AutoSize));     // 1: 会话列表标题与筛选栏
        claudePage.RowStyles.Add(new RowStyle(SizeType.Percent, 100)); // 2: 会话表格（主工作区）
        claudePage.RowStyles.Add(new RowStyle(SizeType.AutoSize));     // 3: 选中会话操作栏
        claudePage.RowStyles.Add(new RowStyle(SizeType.Absolute, 0));  // 4: 可展开会话详情
        claudePage.RowStyles.Add(new RowStyle(SizeType.AutoSize));     // 5: 裁判统计标题与范围
        claudePage.RowStyles.Add(new RowStyle(SizeType.AutoSize));     // 6: 裁判统计表（无数据时收起）
        claudePage.RowStyles.Add(new RowStyle(SizeType.AutoSize));     // 7: 底部更新状态与提示
        claudePage.Layout += delegate { if (claudeDetailOpen && !claudeSizingDetail) UpdateDetailHeight(); };
        Controls.Add(claudePage);

        // 0. 顶部服务状态与登录自启条（明确分离运行时启停与开机自启）
        claudeServiceCard = new ClaudeCardPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Padding = new Padding(4, 1, 1, 1),
            Margin = new Padding(0, 0, 0, 4),
            BackColor = ClaudeRule
        };
        claudeServiceCard.Paint += delegate(object sender, PaintEventArgs e)
        {
            var card = (Control)sender;
            using (var accentBrush = new SolidBrush(claudeServiceAccent))
            {
                e.Graphics.FillRectangle(accentBrush, 1, 1, 3, Math.Max(0, card.Height - 2));
            }
        };

        var serviceInner = new TableLayoutPanel
        {
            ColumnCount = 6,
            RowCount = 1,
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Padding = new Padding(11, 8, 10, 8),
            Margin = Padding.Empty,
            BackColor = ClaudeSurface
        };
        serviceInner.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        serviceInner.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        serviceInner.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        serviceInner.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        serviceInner.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        serviceInner.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

        claudeMonitorPill = new ClaudeStatusPill { Font = badgeFont };
        claudeMonitorPill.SetState("读取中", ClaudeSubtle, ClaudeMuted, ClaudeMuted);

        monitor.Dock = DockStyle.Fill;
        monitor.AutoSize = false;
        monitor.TextAlign = ContentAlignment.MiddleLeft;
        monitor.AutoEllipsis = true;
        monitor.Font = boldFont;
        monitor.ForeColor = ClaudeInk;
        monitor.Margin = new Padding(0, 0, 8, 0);

        StyleButtonMetrics(start, 78);
        StyleButtonMetrics(stop, 78);
        StylePrimaryButton(start);
        StyleSecondaryButton(stop, true);
        start.EnabledChanged += delegate { StylePrimaryButton(start); };
        stop.EnabledChanged += delegate { StyleSecondaryButton(stop, true); };

        var serviceDivider = new Panel
        {
            Width = 1,
            Height = 24,
            BackColor = ClaudeRule,
            Margin = new Padding(12, 3, 12, 3),
            Anchor = AnchorStyles.None
        };

        reg.BackColor = ClaudeSurface;
        reg.Margin = Padding.Empty;
        reg.Anchor = AnchorStyles.Right;
        var regText = Caption("");
        regText.ForeColor = ClaudeMuted;
        regText.Font = smallFont;
        regText.Margin = new Padding(0, 0, 6, 0);
        regText.Anchor = AnchorStyles.Left;
        var regButton = Btn("开启自启");
        StyleButtonMetrics(regButton, 76);
        StyleSecondaryButton(regButton, false);
        regButton.EnabledChanged += delegate { StyleSecondaryButton(regButton, false); };
        reg.EnabledChanged += delegate { StyleSecondaryButton(regButton, false); };
        reg.Controls.Add(regText, 0, 0);
        reg.Controls.Add(regButton, 1, 0);
        startup.Bind(regText, regButton);

        serviceInner.Controls.Add(claudeMonitorPill, 0, 0);
        serviceInner.Controls.Add(monitor, 1, 0);
        serviceInner.Controls.Add(start, 2, 0);
        serviceInner.Controls.Add(stop, 3, 0);
        serviceInner.Controls.Add(serviceDivider, 4, 0);
        serviceInner.Controls.Add(reg, 5, 0);
        claudeServiceCard.Controls.Add(serviceInner);
        claudePage.Controls.Add(claudeServiceCard, 0, 0);

        monitor.TextChanged += delegate { UpdateMonitorBadge(); };
        UpdateMonitorBadge();

        // 1. 会话列表标题与筛选工具栏（与裁判统计共用左右边界与标题间距）
        Padding sectionPadding = new Padding(0, 10, 0, 6);
        var sessionBar = new TableLayoutPanel
        {
            ColumnCount = 4,
            RowCount = 1,
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Padding = sectionPadding,
            Margin = Padding.Empty,
            BackColor = ClaudeCanvas
        };
        sessionBar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        sessionBar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        sessionBar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        sessionBar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

        listTitle.Font = sectionFont;
        listTitle.ForeColor = ClaudeInk;
        listTitle.Margin = new Padding(0, 3, 12, 2);
        listTitle.Anchor = AnchorStyles.Left;

        // 温暖纸感搜索框：左侧矢量放大镜 + 边框焦点反馈 + 一键清除
        var searchBox = new ClaudeCardPanel
        {
            Width = 196,
            Height = 30,
            BackColor = ClaudeSurface,
            Padding = new Padding(26, 5, 4, 4),
            Margin = new Padding(0, 0, 2, 0),
            Anchor = AnchorStyles.Right,
            Cursor = Cursors.IBeam
        };
        searchBox.Paint += delegate(object sender, PaintEventArgs e)
        {
            var box = (Control)sender;
            Graphics g = e.Graphics;
            float scale = g.DpiX / 96f;
            Color borderColor = filter.Focused ? ClaudeAccent : ClaudeRule;
            using (var pen = new Pen(borderColor, 1f))
            {
                g.DrawRectangle(pen, 0, 0, box.Width - 1, box.Height - 1);
            }
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            int iconSize = Math.Max(9, (int)Math.Round(10f * scale));
            int ix = Math.Max(8, (int)Math.Round(9f * scale));
            int iy = (box.Height - iconSize) / 2 - 1;
            using (var iconPen = new Pen(filter.Focused ? ClaudeAccent : ClaudeMuted, Math.Max(1.3f, 1.3f * scale)))
            {
                g.DrawEllipse(iconPen, ix, iy, iconSize - 2, iconSize - 2);
                int hx = ix + iconSize - 3;
                int hy = iy + iconSize - 3;
                g.DrawLine(iconPen, hx, hy, hx + (int)Math.Round(3.5f * scale), hy + (int)Math.Round(3.5f * scale));
            }
        };

        var clearFilter = new Button
        {
            Text = "×",
            Width = 22,
            Dock = DockStyle.Right,
            FlatStyle = FlatStyle.Flat,
            BackColor = ClaudeSurface,
            ForeColor = ClaudeMuted,
            Cursor = Cursors.Hand,
            TabStop = false,
            AccessibleName = "清除筛选",
            Margin = Padding.Empty,
            Padding = Padding.Empty
        };
        clearFilter.FlatAppearance.BorderSize = 0;
        clearFilter.FlatAppearance.MouseOverBackColor = ClaudeSubtle;
        clearFilter.Click += delegate { filter.Text = ""; filter.Focus(); };
        claudeTip.SetToolTip(clearFilter, "清除筛选 (Esc)");

        filter.BorderStyle = BorderStyle.None;
        filter.BackColor = ClaudeSurface;
        filter.ForeColor = ClaudeInk;
        filter.Dock = DockStyle.Fill;
        filter.Margin = Padding.Empty;
        filter.GotFocus += delegate { searchBox.Invalidate(); };
        filter.LostFocus += delegate { searchBox.Invalidate(); };
        filter.TextChanged += delegate { clearFilter.Visible = filter.TextLength > 0; };
        searchBox.Click += delegate { filter.Focus(); };
        claudeTip.SetToolTip(filter, "按名称、状态、目录、PID 或会话 ID 筛选 (Ctrl+F)");

        searchBox.Controls.Add(filter);
        searchBox.Controls.Add(clearFilter);

        StyleButtonMetrics(pause, 82);
        StyleButtonMetrics(refresh, 74);
        StylePauseButton(pause, false);
        StyleSecondaryButton(refresh, false);
        pause.TextChanged += delegate { StylePauseButton(pause, paused); };
        refresh.EnabledChanged += delegate
        {
            refresh.Text = refresh.Enabled ? "刷新" : "刷新中…";
            StyleSecondaryButton(refresh, false);
        };
        claudeTip.SetToolTip(refresh, "立即刷新监工状态与会话列表 (F5)");

        sessionBar.Controls.Add(listTitle, 0, 0);
        sessionBar.Controls.Add(searchBox, 1, 0);
        sessionBar.Controls.Add(pause, 2, 0);
        sessionBar.Controls.Add(refresh, 3, 0);
        claudePage.Controls.Add(sessionBar, 0, 1);

        // 2. 会话表格卡片（视觉中心）
        var gridCard = new ClaudeCardPanel
        {
            Dock = DockStyle.Fill,
            Padding = new Padding(1),
            Margin = Padding.Empty,
            BackColor = ClaudeRule
        };
        gridCard.Layout += delegate { if (claudeDetailOpen) UpdateDetailHeight(); };

        grid.BackgroundColor = ClaudeSurface;
        grid.GridColor = ClaudeRowRule;
        grid.ShowCellToolTips = true;
        var gHead = grid.ColumnHeadersDefaultCellStyle;
        gHead.BackColor = ClaudeSubtle;
        gHead.ForeColor = ClaudeMuted;
        gHead.SelectionBackColor = ClaudeSubtle;
        gHead.SelectionForeColor = ClaudeMuted;
        gHead.Font = gridHeaderFont;
        gHead.Padding = new Padding(8, 7, 8, 7);

        var gCell = grid.DefaultCellStyle;
        gCell.BackColor = ClaudeSurface;
        gCell.ForeColor = ClaudeInk;
        gCell.SelectionBackColor = ClaudeAccentSoft;
        gCell.SelectionForeColor = ClaudeAccentSoftInk;
        gCell.Padding = new Padding(8, 6, 8, 6);
        grid.AlternatingRowsDefaultCellStyle.BackColor = ClaudeAltRow;
        grid.AlternatingRowsDefaultCellStyle.ForeColor = ClaudeInk;
        grid.AlternatingRowsDefaultCellStyle.SelectionBackColor = ClaudeAccentSoft;
        grid.AlternatingRowsDefaultCellStyle.SelectionForeColor = ClaudeAccentSoftInk;

        foreach (DataGridViewColumn col in grid.Columns)
        {
            if (col.Name == "名称") { col.FillWeight = 135; col.MinimumWidth = 88; }
            else if (col.Name == "进程") { col.FillWeight = 62; col.MinimumWidth = 52; col.DefaultCellStyle.Alignment = DataGridViewContentAlignment.MiddleCenter; col.HeaderCell.Style.Alignment = DataGridViewContentAlignment.MiddleCenter; }
            else if (col.Name == "状态") { col.FillWeight = 78; col.MinimumWidth = 64; col.DefaultCellStyle.Alignment = DataGridViewContentAlignment.MiddleCenter; col.HeaderCell.Style.Alignment = DataGridViewContentAlignment.MiddleCenter; }
            else if (col.Name == "PID") { col.FillWeight = 62; col.MinimumWidth = 54; col.DefaultCellStyle.Alignment = DataGridViewContentAlignment.MiddleRight; col.HeaderCell.Style.Alignment = DataGridViewContentAlignment.MiddleRight; }
            else if (col.Name == "最后活动") { col.FillWeight = 115; col.MinimumWidth = 86; }
            else if (col.Name == "目录") { col.FillWeight = 185; col.MinimumWidth = 110; }
            else if (col.Name == "裁判调用") { col.FillWeight = 72; col.MinimumWidth = 66; col.DefaultCellStyle.Alignment = DataGridViewContentAlignment.MiddleCenter; col.HeaderCell.Style.Alignment = DataGridViewContentAlignment.MiddleCenter; }
        }

        grid.CellFormatting += delegate(object sender, DataGridViewCellFormattingEventArgs e)
        {
            if (e.RowIndex < 0 || e.ColumnIndex < 0 || SystemInformation.HighContrast) return;
            string colName = grid.Columns[e.ColumnIndex].Name;
            string val = e.Value == null ? "" : e.Value.ToString();
            if (colName == "状态")
            {
                if (val.IndexOf("异常", StringComparison.Ordinal) >= 0
                    || val.IndexOf("报错", StringComparison.Ordinal) >= 0
                    || val.IndexOf("错误", StringComparison.Ordinal) >= 0
                    || val.IndexOf("不可读", StringComparison.Ordinal) >= 0
                    || val.IndexOf("超时", StringComparison.Ordinal) >= 0
                    || val.IndexOf("失败", StringComparison.Ordinal) >= 0
                    || val.IndexOf("失联", StringComparison.Ordinal) >= 0
                    || val.IndexOf("退出", StringComparison.Ordinal) >= 0
                    || val.IndexOf("卡死", StringComparison.Ordinal) >= 0)
                {
                    e.CellStyle.ForeColor = ClaudeErrInk;
                    e.CellStyle.SelectionForeColor = ClaudeErrInk;
                }
                else if (val.IndexOf("等待", StringComparison.Ordinal) >= 0
                    || val.IndexOf("空闲", StringComparison.Ordinal) >= 0
                    || val.IndexOf("暂停", StringComparison.Ordinal) >= 0
                    || val.IndexOf("过期", StringComparison.Ordinal) >= 0)
                {
                    e.CellStyle.ForeColor = ClaudeWarnInk;
                    e.CellStyle.SelectionForeColor = ClaudeWarnInk;
                }
                else if (val.IndexOf("运行", StringComparison.Ordinal) >= 0
                    || val.IndexOf("活跃", StringComparison.Ordinal) >= 0
                    || val.IndexOf("正常", StringComparison.Ordinal) >= 0
                    || val.IndexOf("工作", StringComparison.Ordinal) >= 0)
                {
                    e.CellStyle.ForeColor = ClaudeOkInk;
                    e.CellStyle.SelectionForeColor = ClaudeOkInk;
                }
            }
            else if (colName == "PID" || colName == "最后活动")
            {
                e.CellStyle.ForeColor = ClaudeMuted;
                e.CellStyle.SelectionForeColor = ClaudeInk;
            }
        };

        grid.CurrentCellChanged += delegate
        {
            if (!changingRows) ShowDetail();
        };
        grid.CellDoubleClick += delegate(object sender, DataGridViewCellEventArgs e)
        {
            if (e.RowIndex >= 0 && Selected() != null) ToggleDetailPanel(!claudeDetailOpen);
        };

        gridCard.Controls.Add(grid);
        claudePage.Controls.Add(gridCard, 0, 2);

        // 3. 选中会话操作栏（紧贴表格下方，明确动作归属当前选中行）
        var actionBar = new TableLayoutPanel
        {
            ColumnCount = takeover == null ? 2 : 4,
            RowCount = 1,
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Padding = new Padding(0, 8, 0, 2),
            Margin = Padding.Empty,
            BackColor = ClaudeCanvas
        };
        actionBar.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        actionBar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        actionBar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        if (takeover != null)
        {
            actionBar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            actionBar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        }

        // A one-line ellipsizing Label inside an auto-sized row reports its
        // wrapped text height as preferred size, which stretched this bar to
        // 100px and pushed it over the table. Give it a fixed-height host, as
        // the search box uses.
        var hintHost = new Panel { Dock = DockStyle.Fill, Height = 30, Margin = new Padding(0, 0, 10, 0), BackColor = ClaudeCanvas };
        claudeSelectedHint = new Label
        {
            Text = "正在读取会话…",
            Dock = DockStyle.Fill,
            AutoSize = false,
            TextAlign = ContentAlignment.MiddleLeft,
            AutoEllipsis = true,
            ForeColor = ClaudeMuted,
            Margin = Padding.Empty,
            UseMnemonic = false
        };
        hintHost.Controls.Add(claudeSelectedHint);

        StyleButtonMetrics(more, 82);
        StyleSecondaryButton(more, false);
        more.EnabledChanged += delegate { StyleSecondaryButton(more, false); };
        grid.CellDoubleClick += delegate(object sender, DataGridViewCellEventArgs e)
        {
            if (e.RowIndex >= 0 && Selected() != null) ToggleDetailPanel(!claudeDetailOpen);
        };
        more.Click += delegate { ToggleDetailPanel(!claudeDetailOpen); };

        actionBar.Controls.Add(hintHost, 0, 0);
        actionBar.Controls.Add(more, 1, 0);

        if (takeover != null)
        {
            StyleButtonMetrics(copy, 78);
            StyleButtonMetrics(rescue, 92);
            StyleSecondaryButton(copy, false);
            StylePrimaryButton(rescue);
            copy.EnabledChanged += delegate { StyleSecondaryButton(copy, false); };
            rescue.EnabledChanged += delegate { StylePrimaryButton(rescue); };

            claudeTip.SetToolTip(copy, "复制所选会话的完整 ID");
            claudeTip.SetToolTip(rescue, "核对所选会话后，在原目录打开新的 Claude 终端，不关闭原会话。");
            actionBar.Controls.Add(copy, 2, 0);
            actionBar.Controls.Add(rescue, 3, 0);
        }
        claudePage.Controls.Add(actionBar, 0, 3);

        // 4. 可展开会话详情阅读区（温暖纸面卡片 + 等宽可读详情文本）
        claudeDetailCard = new ClaudeCardPanel
        {
            Dock = DockStyle.Fill,
            Padding = new Padding(1),
            Margin = new Padding(0, 6, 0, 2),
            BackColor = ClaudeRule,
            Visible = false
        };
        var detailLayout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 2,
            Margin = Padding.Empty,
            Padding = Padding.Empty,
            BackColor = ClaudeSurface
        };
        detailLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        detailLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        detailLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

        var detailHeaderBar = new Panel
        {
            Dock = DockStyle.Top,
            Height = 24,
            Padding = new Padding(10, 3, 10, 3),
            BackColor = ClaudeSubtle
        };
        claudeDetailHeader = new Label
        {
            Text = "选中会话详情",
            Dock = DockStyle.Fill,
            AutoSize = false,
            TextAlign = ContentAlignment.MiddleLeft,
            AutoEllipsis = true,
            Font = smallFont,
            ForeColor = ClaudeMuted,
            UseMnemonic = false
        };
        detailHeaderBar.Controls.Add(claudeDetailHeader);

        var detailBodyPad = new Panel
        {
            Dock = DockStyle.Fill,
            Padding = new Padding(10, 6, 8, 6),
            BackColor = ClaudeSurface
        };
        detail.BorderStyle = BorderStyle.None;
        detail.BackColor = ClaudeSurface;
        detail.ForeColor = ClaudeInk;
        detail.Font = detailFont;
        detail.Visible = false;
        detailBodyPad.Controls.Add(detail);

        detailLayout.Controls.Add(detailHeaderBar, 0, 0);
        detailLayout.Controls.Add(detailBodyPad, 0, 1);
        claudeDetailCard.Controls.Add(detailLayout);
        claudeDetailCard.Layout += delegate { if (claudeDetailOpen) UpdateDetailHeight(); };
        claudePage.Controls.Add(claudeDetailCard, 0, 4);

        // 5. 裁判统计标题栏（与会话列表共用左右边界与标题间距；累计次数紧贴标题旁）
        var judgeHead = new TableLayoutPanel
        {
            ColumnCount = 3,
            RowCount = 1,
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Padding = sectionPadding,
            Margin = Padding.Empty,
            BackColor = ClaudeCanvas
        };
        judgeHead.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        judgeHead.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        judgeHead.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        judgeHead.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

        var judgeTitle = Caption("裁判统计");
        judgeTitle.Font = sectionFont;
        judgeTitle.ForeColor = ClaudeInk;
        judgeTitle.Margin = new Padding(0, 3, 10, 2);
        judgeTitle.Anchor = AnchorStyles.Left;

        var periodHost = new Panel { Dock = DockStyle.Fill, Height = 26, Margin = new Padding(0, 2, 12, 2), BackColor = ClaudeCanvas };
        period.Dock = DockStyle.Fill;
        period.AutoSize = false;
        period.TextAlign = ContentAlignment.MiddleLeft;
        period.AutoEllipsis = true;
        period.ForeColor = ClaudeMuted;
        period.Margin = Padding.Empty;
        period.TextChanged += delegate { if (claudeTip != null) claudeTip.SetToolTip(period, period.Text); };
        periodHost.Layout += delegate { if (claudeTip != null) claudeTip.SetToolTip(period, period.Text); };
        periodHost.Controls.Add(period);

        scope.Width = 142;
        scope.BackColor = ClaudeSurface;
        scope.ForeColor = ClaudeInk;
        scope.Margin = new Padding(0, 2, 0, 2);
        scope.Anchor = AnchorStyles.Right;

        judgeHead.Controls.Add(judgeTitle, 0, 0);
        judgeHead.Controls.Add(periodHost, 1, 0);
        judgeHead.Controls.Add(scope, 2, 0);
        claudePage.Controls.Add(judgeHead, 0, 5);

        // 6. 裁判统计表（直接放进主布局以保持 UpdateJudges 的 comparison.Parent.Visible 无数据收起契约）
        Control comparisonHost = BuildComparison();
        comparisonHost.Padding = new Padding(1);
        comparisonHost.BackColor = ClaudeRule;
        comparisonHost.Margin = Padding.Empty;
        claudeComparisonHost = comparisonHost;

        comparison.BackgroundColor = ClaudeSurface;
        comparison.GridColor = ClaudeRowRule;
        var cHead = comparison.ColumnHeadersDefaultCellStyle;
        cHead.BackColor = ClaudeSubtle;
        cHead.ForeColor = ClaudeMuted;
        cHead.SelectionBackColor = ClaudeSubtle;
        cHead.SelectionForeColor = ClaudeMuted;
        cHead.Font = gridHeaderFont;
        cHead.Padding = new Padding(8, 6, 8, 6);

        var cCell = comparison.DefaultCellStyle;
        cCell.BackColor = ClaudeSurface;
        cCell.ForeColor = ClaudeInk;
        cCell.SelectionBackColor = ClaudeSurface;
        cCell.SelectionForeColor = ClaudeInk;
        cCell.Padding = new Padding(8, 5, 8, 5);
        claudePage.Controls.Add(comparisonHost, 0, 6);

        // 7. 底部更新状态与快捷键提示
        var footer = new TableLayoutPanel
        {
            ColumnCount = 2,
            RowCount = 1,
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Padding = new Padding(0, 8, 0, 0),
            Margin = Padding.Empty,
            BackColor = ClaudeCanvas
        };
        footer.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        footer.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        footer.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

        var stampHost = new Panel { Dock = DockStyle.Fill, Height = 22, Margin = new Padding(0, 2, 10, 0), BackColor = ClaudeCanvas };
        stamp.Dock = DockStyle.Fill;
        stamp.AutoSize = false;
        stamp.TextAlign = ContentAlignment.MiddleLeft;
        stamp.AutoEllipsis = true;
        stamp.Font = smallFont;
        stamp.ForeColor = ClaudeMuted;
        stamp.Margin = Padding.Empty;
        stamp.TextChanged += delegate { UpdateStampStyle(); };
        stampHost.Controls.Add(stamp);
        UpdateStampStyle();

        claudeShortcutHint = new Label
        {
            Text = "Ctrl+F 筛选 · F5 刷新 · Ctrl+Space 排序",
            AutoSize = true,
            Font = smallFont,
            ForeColor = ClaudeMuted,
            Anchor = AnchorStyles.Right,
            Margin = new Padding(0, 2, 0, 0),
            UseMnemonic = false
        };

        footer.Controls.Add(stampHost, 0, 0);
        footer.Controls.Add(claudeShortcutHint, 1, 0);
        claudePage.Controls.Add(footer, 0, 7);

        // 窄窗自适应：优先保障状态信息与主表格空间，窄窗隐藏辅助快捷键提示
        Resize += delegate
        {
            claudeShortcutHint.Visible = ClientSize.Width * 96 >= 840 * DeviceDpi;
            if (claudeDetailOpen) UpdateDetailHeight();
        };

        FormClosed += delegate
        {
            for (int i = 0; i < claudeOwned.Count; i++)
            {
                claudeOwned[i].Dispose();
            }
            claudeOwned.Clear();
        };
    }
}
