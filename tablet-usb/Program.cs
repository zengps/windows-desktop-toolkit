using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

internal static class Program
{
    internal const string ToolDirectory = @"D:\APP\Android\tablet-usb";
    internal static readonly string Executable = Path.Combine(ToolDirectory, @"bin\TabletUsb.exe");
    internal static readonly string LogDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TabletUsbInternet");
    internal static readonly string LogPath = Path.Combine(LogDirectory, "desktop.log");

    [STAThread]
    private static int Main(string[] args)
    {
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        try
        {
            if (args.Length == 1 && args[0] == "--startup")
            {
                // A logon attempt is real repair, never stop and never a UAC request.
                using (var lease = new OperationLease())
                using (var journal = new Journal(null))
                {
                    journal.Write("Windows 登录：尝试开启 USB 联网（不请求管理员权限）。");
                    int result = Engine.Run("repair", true, null, null, journal.Write);
                    journal.Write("登录联网尝试结束，退出码 " + result + "。需要管理员修复 ICS 时，请在页面点启动 / 修复。");
                    return result;
                }
            }
            if (args.Length > 0 && args[0] == "--elevated") return RunElevated(args);
            if (args.Length != 0 && !(args.Length == 1 && args[0] == "--stop"))
                throw new ArgumentException("仅支持无参数打开页面、--stop 或 --startup。");
            Application.Run(new TabletForm(args.Length == 1));
            return 0;
        }
        catch (Exception error)
        {
            TryLog(error.Message);
            if (!(args.Length > 0 && (args[0] == "--startup" || args[0] == "--elevated")))
                MessageBox.Show(error.Message, "平板 USB 联网", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return 1;
        }
    }

    private static int RunElevated(string[] args)
    {
        // Fixed internal protocol, not a generic command runner. No persistent
        // elevation task: this directory is writable by ordinary local users.
        if (args.Length != 4 && args.Length != 6) throw new ArgumentException("无效的内部提权参数。");
        string op = args[1];
        if (op != "RepairIcs") throw new ArgumentException("无效的内部提权操作。");
        if (args[2] != "--result" || (args.Length == 6 && args[4] != "--serial"))
            throw new ArgumentException("无效的内部提权参数。");
        string result = Path.GetFullPath(args[3]);
        string prefix = "usbnet-elev-" + op + "-";
        string name = Path.GetFileName(result);
        Guid runId;
        if (!String.Equals(Path.GetDirectoryName(result).TrimEnd('\\'), Path.GetTempPath().TrimEnd('\\'), StringComparison.OrdinalIgnoreCase) ||
            !name.StartsWith(prefix, StringComparison.Ordinal) || !name.EndsWith(".json", StringComparison.Ordinal) ||
            !Guid.TryParseExact(name.Substring(prefix.Length, name.Length - prefix.Length - 5), "N", out runId))
            throw new ArgumentException("内部结果文件必须是本次运行的临时 JSON 文件。");
        using (var identity = WindowsIdentity.GetCurrent())
        {
            if (!new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
                throw new InvalidOperationException("管理员授权未生效。");
        }
        // The non-elevated owner retains the operation mutex until this child
        // publishes its result; acquiring it here would deadlock its parent.
        return Engine.Run("status", false, op, result, null, args.Length == 6 ? args[5] : null);
    }

    internal static void TryLog(string text)
    {
        try
        {
            Directory.CreateDirectory(LogDirectory);
            using (var stream = new FileStream(LogPath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite))
            using (var writer = new StreamWriter(stream, new UTF8Encoding(false)))
                writer.WriteLine("[{0:yyyy-MM-dd HH:mm:ss}] {1}", DateTime.Now, text);
        }
        catch { /* A log failure must not cause an unattended dialog at logon. */ }
    }
}

internal sealed class OperationLease : IDisposable
{
    private readonly Mutex mutex;
    internal OperationLease()
    {
        using (var identity = WindowsIdentity.GetCurrent())
            mutex = new Mutex(false, @"Local\TabletUsbInternet.Action." + identity.User.Value);
        bool owned;
        try { owned = mutex.WaitOne(0); }
        catch (AbandonedMutexException) { owned = true; }
        if (!owned)
        {
            mutex.Dispose();
            throw new InvalidOperationException("另一个平板 USB 操作正在进行，请等待其完成后重试。");
        }
    }
    public void Dispose() { mutex.ReleaseMutex(); mutex.Dispose(); }
}

internal sealed class Journal : IDisposable
{
    private readonly StreamWriter writer;
    private readonly Action<string> display;
    private readonly object gate = new object();
    internal Journal(Action<string> display)
    {
        this.display = display;
        Directory.CreateDirectory(Program.LogDirectory);
        // A bounded current + previous log keeps login errors visible without
        // accumulating an unbounded daily archive.
        if (File.Exists(Program.LogPath) && new FileInfo(Program.LogPath).Length > 1024 * 1024)
        {
            string previous = Path.Combine(Program.LogDirectory, "desktop.previous.log");
            if (File.Exists(previous)) File.Delete(previous);
            File.Move(Program.LogPath, previous);
        }
        writer = new StreamWriter(new FileStream(Program.LogPath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite), new UTF8Encoding(false));
        writer.AutoFlush = true;
    }
    internal void Write(string line)
    {
        string text = "[" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "] " + line;
        lock (gate) { writer.WriteLine(text); }
        if (display != null) display(text);
    }
    public void Dispose() { writer.Dispose(); }
}

internal static class Engine
{
    private static string ResolvePowerShell()
    {
        string[] candidates = {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), @"PowerShell\7\pwsh.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Microsoft\WindowsApps\pwsh.exe")
        };
        foreach (string candidate in candidates) if (File.Exists(candidate)) return candidate;
        foreach (string directory in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
        {
            if (String.IsNullOrWhiteSpace(directory)) continue;
            string candidate = Path.Combine(directory.Trim('"'), "pwsh.exe");
            if (File.Exists(candidate)) return candidate;
        }
        throw new FileNotFoundException("未找到 PowerShell 7.2+（pwsh.exe）。");
    }

    // .NET Framework lacks ArgumentList. Apply Windows argv escaping once,
    // never cmd.exe or a hand-built PowerShell -Command expression.
    private static string Quote(string value)
    {
        var escaped = new StringBuilder("\"");
        int slashes = 0;
        foreach (char c in value)
        {
            if (c == '\\') { slashes++; continue; }
            if (c == '"') escaped.Append('\\', slashes * 2 + 1);
            else escaped.Append('\\', slashes);
            escaped.Append(c);
            slashes = 0;
        }
        escaped.Append('\\', slashes * 2).Append('"');
        return escaped.ToString();
    }

    internal static int Run(string action, bool unattended, string elevatedOp, string resultFile, Action<string> output, string serial = null)
    {
        string script = Path.Combine(Program.ToolDirectory, "tablet-usb.ps1");
        if (!File.Exists(script)) throw new FileNotFoundException("未找到 USB 联网引擎。", script);
        var args = new StringBuilder("-NoLogo -NoProfile -NonInteractive -ExecutionPolicy Bypass -File ");
        args.Append(Quote(script)).Append(" -Action ").Append(Quote(action));
        if (unattended) args.Append(" -Unattended");
        if (elevatedOp == null) args.Append(" -Desktop");
        else
            args.Append(" -Quiet -ElevatedOp ").Append(Quote(elevatedOp)).Append(" -ElevatedResultFile ").Append(Quote(resultFile));
        if (!String.IsNullOrEmpty(serial)) args.Append(" -Serial ").Append(Quote(serial));
        var info = new ProcessStartInfo(ResolvePowerShell(), args.ToString());
        info.WorkingDirectory = Program.ToolDirectory;
        info.UseShellExecute = false;
        info.CreateNoWindow = true; // CREATE_NO_WINDOW at creation, not SW_HIDE after a console flash.
        info.RedirectStandardOutput = true;
        info.RedirectStandardError = true;
        info.StandardOutputEncoding = Encoding.UTF8;
        info.StandardErrorEncoding = Encoding.UTF8;
        return RunProcess(info, output);
    }

    internal static int RunProcess(ProcessStartInfo info, Action<string> output)
    {
        using (var process = new Process())
        {
            process.StartInfo = info;
            var stdoutClosed = new TaskCompletionSource<bool>();
            var stderrClosed = new TaskCompletionSource<bool>();
            var gate = new object();
            bool acceptingOutput = true;
            Exception outputError = null;
            Action<string> emit = delegate(string line)
            {
                lock (gate)
                {
                    if (!acceptingOutput || outputError != null || output == null) return;
                    try { output(line); }
                    catch (Exception ex) { outputError = ex; }
                }
            };
            process.OutputDataReceived += delegate(object sender, DataReceivedEventArgs e)
            {
                if (e.Data == null) stdoutClosed.TrySetResult(true);
                else emit(e.Data);
            };
            process.ErrorDataReceived += delegate(object sender, DataReceivedEventArgs e)
            {
                if (e.Data == null) stderrClosed.TrySetResult(true);
                else emit(e.Data);
            };
            if (!process.Start()) throw new InvalidOperationException("无法启动 USB 联网引擎。");
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            // The parameterless WaitForExit also waits for redirected EOF.
            // A detached ADB server can inherit the writers after pwsh exits.
            // Wait for the actual operation, never kill an ICS/USB writer.
            while (!process.WaitForExit(1000)) { }
            int exitCode = process.ExitCode;
            bool drained = Task.WhenAll(stdoutClosed.Task, stderrClosed.Task).Wait(2000);
            // Stop callbacks before the caller disposes its journal. Late EOF
            // may still arrive from an inherited pipe; it must not retain busy.
            lock (gate) { acceptingOutput = false; }
            process.CancelOutputRead();
            process.CancelErrorRead();
            if (outputError != null) throw outputError;
            if (!drained && output != null)
                output("引擎已退出（退出码 " + exitCode + "），后台进程仍持有日志管道；已结束日志读取，未终止后台进程。");
            return exitCode;
        }
    }

}

internal sealed partial class TabletForm : Form
{
    private readonly DesktopStartup startup = new DesktopStartup("平板USB联网", Program.Executable, "--startup", Program.ToolDirectory);
    private readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer();
    private bool busy;

    internal TabletForm(bool requestStop)
    {
        BuildView();
        openLog.Click += delegate
        {
            try
            {
                Directory.CreateDirectory(Program.LogDirectory);
                Process.Start(new ProcessStartInfo("explorer.exe", Program.LogDirectory) { UseShellExecute = true });
            }
            catch (Exception ex) { Notice("无法打开日志目录：" + ex.Message, true); }
        };
        start.Click += async delegate { await Perform("repair"); };
        stop.Click += async delegate { await Perform("stop"); };
        refresh.Click += async delegate { await Perform("status"); };
        toggleStartup.Click += async delegate { await ChangeStartup(); };
        timer.Interval = 3000;
        timer.Tick += delegate { if (!busy && WindowState != FormWindowState.Minimized) RefreshStartup(); };
        timer.Start();
        FormClosing += delegate(object sender, FormClosingEventArgs e)
        {
            if (busy && e.CloseReason == CloseReason.UserClosing)
            {
                e.Cancel = true;
                Notice(WaitNotice, true);
            }
        };
        RefreshStartup(); // Read only: do not enable absent or disabled startup registrations.
        Shown += async delegate
        {
            try
            {
                if (File.Exists(Program.LogPath))
                    using (var reader = new StreamReader(new FileStream(Program.LogPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite), Encoding.UTF8))
                        log.Text = reader.ReadToEnd();
                log.Select(log.TextLength, 0);
            }
            catch (Exception ex) { Append("历史日志读取失败：" + ex.Message); }
            await Perform(requestStop ? "stop" : "status");
        };
    }

    private void RefreshStartup()
    {
        DesktopStartup.State state = startup.Read();
        toggleStartup.IsOn = state.Enabled;
        toggleStartup.Text = !state.CanToggle ? "未知" : state.Enabled ? "已开启" : "已关闭";
        toggleStartup.AccessibleName = "登录自启，" + toggleStartup.Text;
        toggleStartup.Enabled = !busy && state.CanToggle;
        string detail = !state.CanToggle || state.Text.Contains("Windows 已禁用")
            ? state.Text : "每次登录尝试一次，不会改变当前连接。";
        if (startupHint.Text != detail)
        {
            startupHint.Text = detail;
            tips.SetToolTip(startupHint, detail);
        }
    }

    private void BeginWork(UsbButton button)
    {
        busy = true;
        Notice(DefaultNotice, false);
        activeButton = button;
        start.Enabled = stop.Enabled = refresh.Enabled = toggleStartup.Enabled = false;
        if (button.Action == UsbAction.Login)
            banner.UpdateState(LinkState.Working, "正在保存登录自启", "只修改登录自启，不会改变当前 USB 联网状态。");
        else if (button.Action == UsbAction.Refresh) ShowLink(LinkState.Working, "正在检查连接", "正在读取电脑和平板的网络状态。");
        else if (button.Action == UsbAction.Pause) ShowLink(LinkState.Working, "正在暂停联网", "文件传输和 USB 调试将保留。");
        else ShowLink(LinkState.Working, "正在启动或修复", "如需修复电脑网络共享，Windows 会请求管理员授权。");
        elapsed.Restart();
        Animate();
        motion.Start();
    }

    private void EndWork()
    {
        motion.Stop();
        elapsed.Stop();
        if (notice.Text == WaitNotice) Notice(DefaultNotice, false);
        bool login = activeButton == toggleStartup;
        activeButton.Spin = -1;
        activeButton = null;
        busy = false;
        start.Enabled = refresh.Enabled = true;
        if (login) banner.UpdateState(connectionState, connectionTitle, connectionHint);
        ApplyStateButtons();
        RefreshStartup();
    }

    private void Append(string line)
    {
        if (IsDisposed || Disposing || !IsHandleCreated) return;
        try
        {
            BeginInvoke(new Action(delegate
            {
                if (IsDisposed) return;
                // A refresh should not destroy a selection being copied from the log.
                if (log.TextLength > 1024 * 1024) log.Clear();
                int pos = log.SelectionStart, length = log.SelectionLength;
                bool follow = !log.Visible || (length == 0 && pos == log.TextLength);
                log.AppendText(line + Environment.NewLine);
                if (!follow) log.Select(pos, length);
                else if (log.Visible) log.ScrollToCaret();
            }));
        }
        catch (InvalidOperationException) { /* Windows may close the UI at logoff while output is draining. */ }
    }

    private async Task ChangeStartup()
    {
        if (busy) return;
        DesktopStartup.State state = startup.Read();
        if (!state.CanToggle || state.Enabled != toggleStartup.IsOn)
        {
            RefreshStartup();
            Notice("登录自启状态已变化，请核对后再操作。", true);
            return;
        }
        BeginWork(toggleStartup);
        try
        {
            await Task.Run(delegate
            {
                using (var lease = new OperationLease())
                using (var journal = new Journal(Append))
                {
                    // Shared helper changes only the current-user login .lnk;
                    // neither enabling nor disabling executes a network action.
                    startup.SetEnabled(!state.Enabled);
                    journal.Write(!state.Enabled ? "已开启 Windows 登录自启（仅联网尝试，无 UAC）。" : "已关闭 Windows 登录自启；当前 USB 联网未停止。");
                }
            });
        }
        catch (Exception ex) { Notice("登录自启设置失败：" + ex.Message, true); Append("错误：" + ex.Message); }
        finally { EndWork(); }
    }

    private async Task Perform(string action)
    {
        if (busy) return;
        bool checking = action == "status", stopping = action == "stop";
        ShowLink(LinkState.Working,
            checking ? "正在检查连接" : stopping ? "正在暂停联网" : "正在启动或修复",
            checking ? "正在读取电脑和平板的网络状态。" : stopping ? "文件传输和 USB 调试将保留。" : "如需修复电脑网络共享，Windows 会请求管理员授权。");
        BeginWork(checking ? refresh : stopping ? stop : start);
        var hints = new LinkHints();
        try
        {
            int code = await Task.Run(delegate
            {
                using (var lease = new OperationLease())
                using (var journal = new Journal(Append))
                {
                    journal.Write("执行 " + action + "。");
                    int result = Engine.Run(action, false, null, null, delegate(string line)
                    {
                        hints.Observe(line);
                        journal.Write(line);
                    });
                    journal.Write("操作结束，退出码 " + result + "。");
                    return result;
                }
            });
            if (code == 0 && !stopping)
                ShowLink(LinkState.Online, "已通过 USB 联网", "平板正在使用电脑网络，文件传输和 USB 调试均可用。");
            else if ((code == 0 && stopping) || (checking && hints.Paused))
                ShowLink(LinkState.Paused, "本次联网已暂停", "点击「恢复联网」或重新插线即可恢复。");
            else
            {
                ShowLink(LinkState.Attention, hints.Title, hints.Help);
                if (!checking) Notice((stopping ? "暂停" : "启动或修复") + "未成功，请展开运行日志查看详情。", true);
            }
            string resultLabel = checking ? "检查" : stopping ? "暂停" : "启动 / 修复";
            lastResult.Text = DateTime.Now.ToString("HH:mm:ss") + "  " + resultLabel + (code == 0 ? "完成" : " · 退出码 " + code);
        }
        catch (Exception ex)
        {
            ShowLink(LinkState.Attention, checking ? "未能读取连接状态" : "操作未完成", "请展开运行日志查看原因。");
            Notice(ex.Message, true);
            lastResult.Text = DateTime.Now.ToString("HH:mm:ss") + "  操作异常";
            Append("错误：" + ex.Message);
            Program.TryLog(ex.Message);
        }
        finally { EndWork(); }
    }
}

// Text from this operation only supplies guidance. Connectivity still requires
// a successful status/repair exit, never a line in a previous log.
internal sealed class LinkHints
{
    internal string Title = "USB 联网尚未就绪";
    internal string Help = "检查 USB 连接后点击「启动 / 修复」，或展开运行日志查看原因。";
    internal bool Paused;

    internal void Observe(string line)
    {
        string text = line.Trim();
        if (text.StartsWith("module state") && text.Contains("paused (pid live=True, boot live=True)"))
        {
            Paused = true;
            return;
        }
        if (text.Contains("no devices/emulators found") || text.Contains("No tablet on adb"))
        {
            Title = "未检测到平板";
            Help = "请用数据线连接平板，解锁后开启 USB 调试，再刷新状态。";
        }
        else if (text.Contains("unauthorized") || text.Contains("not authorised for USB debugging"))
        {
            Title = "等待平板授权";
            Help = "请解锁平板并确认 USB 调试授权，然后刷新状态。";
        }
        else if (text.Contains("more than one device") || text.Contains("Multiple USB devices"))
        {
            Title = "检测到多台设备";
            Help = "请只连接需要联网的平板，再刷新状态。";
        }
        else if (text.Contains("Choosing File transfer"))
        {
            Title = "请切换 USB 模式";
            Help = "在平板上选择「文件传输」，保持 USB 调试开启。";
        }
        else if (text.Contains("ICS not serving DHCP"))
        {
            Title = "电脑网络共享未就绪";
            Help = "点击「启动 / 修复」重新检查共享设置，可能需要管理员授权。";
        }
        else if (text.Contains("needs administrator rights") || text.Contains("UAC was declined") || text.Contains("not answered within 60 seconds"))
        {
            Title = "需要管理员授权";
            Help = "Windows 管理员授权被取消或超时。再次点击「启动 / 修复」，在 UAC 提示中选择「是」。";
        }
        else if (text.Contains("already serving a different adapter pair"))
        {
            Title = "已有其他网络共享";
            Help = "电脑的 ICS 正共享给其他网卡，本工具不会打断它。请到 Windows 网络设置核对共享，或重启电脑后再试。";
        }
        else if (text.Contains("previously shared adapter is absent"))
        {
            Title = "网络共享仍绑定旧网卡";
            Help = "旧共享网卡已不在，需先在 Windows 网络设置中取消旧共享，再重新插线并点「启动 / 修复」。";
        }
        else if (text.Contains("No default route found"))
        {
            Title = "电脑没有可共享的网络";
            Help = "电脑当前没有可用的默认网络连接，先恢复电脑联网后再点「启动 / 修复」。";
        }
        else if (text.Contains("did not become Up within 30 seconds") || text.Contains("No uniquely identified tablet NCM adapter") || text.Contains("did not become Up within"))
        {
            Title = "未识别到平板网卡";
            Help = "USB 网络成员未出现或存在多台平板。请只连一台平板，确认「文件传输」和 USB 调试已开启，再重试。";
        }
        else if (text.Contains("Root (su) was refused") || text.Contains("Root refused the module command"))
        {
            Title = "需要平板 root 授权";
            Help = "请在平板上打开 Magisk，允许 USB 调试 shell 的 su 请求，再重试当前操作。";
        }
        else if (text.Contains("Pause was not confirmed"))
        {
            Title = "暂停未确认";
            Help = "平板未在 30 秒内确认暂停。请展开运行日志查看状态，稍后刷新状态或重新插线。";
        }
        else if (text.Contains("adb.exe not found"))
        {
            Title = "未找到 ADB 工具";
            Help = "缺少 adb.exe（platform-tools），无法连接平板。请安装 platform-tools 后重新打开页面。";
        }
    }
}
