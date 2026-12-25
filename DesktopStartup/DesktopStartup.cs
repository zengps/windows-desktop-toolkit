using System;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Microsoft.Win32;

// Per-user Windows logon registration. Does not start or stop the application itself.
internal sealed class DesktopStartup
{
    private const string ApprovalKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\StartupFolder";
    private readonly string[] names;
    private readonly string target, arguments, workingDirectory, taskName;

    internal sealed class State
    {
        public readonly string Text;
        public readonly bool Enabled, CanToggle;
        internal State(string text, bool enabled, bool canToggle = true)
        { Text = text; Enabled = enabled; CanToggle = canToggle; }
    }

    public DesktopStartup(string linkName, string target, string arguments, string workingDirectory, params string[] legacyLinkNames)
    {
        names = new string[1 + legacyLinkNames.Length];
        names[0] = LinkFileName(linkName);
        for (int i = 0; i < legacyLinkNames.Length; i++) names[i + 1] = LinkFileName(legacyLinkNames[i]);
        this.target = target;
        this.arguments = arguments ?? "";
        this.workingDirectory = workingDirectory ?? "";
    }

    private DesktopStartup(string taskName) { this.taskName = taskName; }
    public static DesktopStartup ForTask(string taskName) { return new DesktopStartup(taskName); }

    private static string LinkFileName(string name)
    {
        if (String.IsNullOrWhiteSpace(name) || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            throw new ArgumentException("无效的启动项名称。", "name");
        return name + ".lnk";
    }

    private static string StartupDirectory()
    {
        string path = Environment.GetFolderPath(Environment.SpecialFolder.Startup, Environment.SpecialFolderOption.DoNotVerify);
        if (String.IsNullOrWhiteSpace(path)) throw new IOException("无法定位当前用户的 Windows 启动文件夹。");
        return path;
    }

    private static object Com(string id) { return Activator.CreateInstance(Type.GetTypeFromProgID(id, true)); }
    private static object Call(object obj, string name, params object[] args)
    { return obj.GetType().InvokeMember(name, BindingFlags.InvokeMethod, null, obj, args); }
    private static object Get(object obj, string name)
    { return obj.GetType().InvokeMember(name, BindingFlags.GetProperty, null, obj, null); }
    private static void Put(object obj, string name, object value)
    { obj.GetType().InvokeMember(name, BindingFlags.SetProperty, null, obj, new object[] { value }); }
    private static void Release(object obj) { if (obj != null) Marshal.ReleaseComObject(obj); }

    private bool TaskEnabled(bool? enable)
    {
        object service = null, root = null, task = null;
        try
        {
            service = Com("Schedule.Service");
            Call(service, "Connect");
            root = Call(service, "GetFolder", @"\");
            task = Call(root, "GetTask", taskName);
            if (enable.HasValue) Put(task, "Enabled", enable.Value);
            return (bool)Get(task, "Enabled");
        }
        finally { Release(task); Release(root); Release(service); }
    }

    private static bool Disabled(RegistryKey key, string name)
    {
        byte[] approval = key == null ? null : key.GetValue(name) as byte[];
        return approval != null && approval.Length == 12 && (approval[0] == 3 || approval[0] == 7);
    }

    private static bool Registered(string path)
    {
        try { return (File.GetAttributes(path) & FileAttributes.Directory) == 0; }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
    }

    private State ReadActual()
    {
        if (taskName != null)
            return TaskEnabled(null) ? new State("开机自启：已开启", true) : new State("开机自启：已关闭", false);

        string folder = StartupDirectory();
        bool disabled = false;
        using (RegistryKey approved = Registry.CurrentUser.OpenSubKey(ApprovalKey))
        {
            foreach (string name in names)
            {
                if (!Registered(Path.Combine(folder, name))) continue;
                if (Disabled(approved, name)) { disabled = true; continue; }
                return new State("开机自启：已开启", true);
            }
        }
        return disabled ? new State("开机自启：已关闭（Windows 已禁用）", false) : new State("开机自启：已关闭", false);
    }

    public State Read()
    {
        try { return ReadActual(); }
        catch (Exception error) { return new State("开机自启：读取失败 · " + ErrorMessage(error), false, false); }
    }

    public void SetEnabled(bool enabled)
    {
        if (taskName != null)
        {
            if (TaskEnabled(null) == enabled) return;
            if (TaskEnabled(enabled) != enabled) throw new IOException("计划任务未保存所选状态。");
            return;
        }

        string folder = StartupDirectory();
        if (enabled)
        {
            if (!File.Exists(target)) throw new FileNotFoundException("自启所需的程序不存在：" + target);
            if (workingDirectory.Length > 0 && !Directory.Exists(workingDirectory))
                throw new DirectoryNotFoundException("自启工作目录不存在：" + workingDirectory);
            Directory.CreateDirectory(folder);
            SaveShortcut(folder);
            // Windows Task Manager may retain a disabled approval even after the shortcut was recreated.
            using (RegistryKey approved = Registry.CurrentUser.OpenSubKey(ApprovalKey, true))
            {
                if (Disabled(approved, names[0]))
                    approved.SetValue(names[0], new byte[] { 2, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 }, RegistryValueKind.Binary);
            }
        }
        for (int i = enabled ? 1 : 0; i < names.Length; i++)
        {
            string path = Path.Combine(folder, names[i]);
            if (Registered(path)) File.Delete(path);
        }
        if (ReadActual().Enabled != enabled) throw new IOException("Windows 未保存所选的开机自启状态。");
    }

    private void SaveShortcut(string folder)
    {
        string path = Path.Combine(folder, names[0]);
        // Create outside Startup, then move it into place so logon never observes a partial link.
        string temp = Path.Combine(Path.GetDirectoryName(folder), ".startup-" + Guid.NewGuid().ToString("N") + ".lnk");
        object shell = null, shortcut = null;
        try
        {
            shell = Com("WScript.Shell");
            shortcut = Call(shell, "CreateShortcut", temp);
            Put(shortcut, "TargetPath", target);
            Put(shortcut, "Arguments", arguments);
            Put(shortcut, "WorkingDirectory", workingDirectory);
            Call(shortcut, "Save");
            if (Registered(path)) File.Replace(temp, path, null);
            else File.Move(temp, path);
        }
        finally
        {
            Release(shortcut);
            Release(shell);
            if (File.Exists(temp)) File.Delete(temp);
        }
    }

    internal static string ErrorMessage(Exception error)
    {
        while (error is TargetInvocationException && error.InnerException != null) error = error.InnerException;
        return error.Message;
    }

    public void Bind(Label status, Button toggle)
    {
        State current = null;
        Action refresh = delegate
        {
            State next = Read();
            if (current != null && current.Text == next.Text && current.CanToggle == next.CanToggle && current.Enabled == next.Enabled) return;
            current = next;
            status.Text = next.Text;
            toggle.Text = next.Enabled ? "关闭自启" : "开启自启";
            toggle.Enabled = next.CanToggle;
        };
        toggle.Click += delegate
        {
            State actual = Read();
            if (!actual.CanToggle || (current != null && current.Enabled != actual.Enabled)) { refresh(); return; }
            try { SetEnabled(!actual.Enabled); }
            catch (Exception error)
            {
                MessageBox.Show(toggle.FindForm(), ErrorMessage(error), "无法修改开机自启", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            refresh();
        };
        var timer = new Timer { Interval = 3000 };
        timer.Tick += delegate { if (status.Visible) refresh(); };
        status.Disposed += delegate { timer.Dispose(); };
        status.VisibleChanged += delegate { if (status.Visible) refresh(); };
        refresh();
        timer.Start();
    }
}
