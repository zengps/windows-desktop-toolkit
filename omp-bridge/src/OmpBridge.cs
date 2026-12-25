// OmpBridge.cs -- omp 桥接选择器
//
// 一个窗口管 18995 上那一座桥：现在跑的是哪一版、要不要换成另一版。
// 桌面只留 omp桥接.lnk（开本窗口），
// 启动文件夹的 omp桥接-AxonHub.lnk 改为运行 bin\OmpBridge.exe --ensure axonhub。
// omp-bridge.lnk.replaced 仍是旧的 pythonw 命令行，只因扩展名不是 .lnk 才不执行；
// 它没有被本程序删除或接管。
//
// 设计取舍：
//   1. AxonHub 和 Octopus 的脚本留在原处（默认 D:\APP\bridge-payloads），只引用不复制。
//      共用设备指纹盐 omp-bridge-device-salt 也留在那里，重新生成会改变账号的 device_id。
//      路径写在 omp-bridge.ini 里；三个 axo 目标共用本工程 payload 目录的脚本。
//   2. 停桥只按确切 PID 打，而且这个 PID 必须既是 18995 的监听者（TCP 表），
//      又是唯一一个按命令行认得出的桥脚本；对不上就拒绝，不猜。旧的
//      restart-omp-bridge.ps1 按 *omp-bridge*.py* 模式匹配，两版一起杀，
//      且只会启回 AxonHub 版——本程序不复用它。
//   3. 默认只读。开窗只探测不动作；在界面选中目标后点切换立即执行，成功仅在
//      状态栏与日志记录、不弹窗，失败弹窗提示；命令行快捷方式与重启仍需确认。
//   4. --ensure 只在端口空着时才起桥，永不杀已在跑的那一版，给开机自启用。
//      端口被认不出的进程占着时也不起，只报占用者。
//
// 编译器是 Windows 自带的 .NET Framework csc.exe，只支持 C# 5：
// 不能用字符串插值、?. 、nameof、async。改动本文件时注意。
// 探测、停桥、起桥都把端口作参数，好让自检程序编入本文件后在空闲端口上演练；
// 正式程序始终传 Config.Port。
//
// 编译：build.cmd

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Management;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using System.Security.Cryptography;
using System.Threading;
using System.Windows.Forms;
using System.Web.Script.Serialization;

namespace OmpBridge
{
    // ------------------------------------------------------------------ 配置

    // 一版桥：脚本名、它的上游、/health 里用来认出它的那个词。
    internal sealed class Target
    {
        public string Id;            // 命令行用的短名
        public string Label;         // 界面显示名
        public string ScriptName;    // 脚本文件名，与 PayloadDir 拼成绝对路径
        public string Upstream;      // 上游 host:port；临时副本也显式传给 payload
        public string HealthToken;   // /health 的 upstream 字段值
        public string Note;          // 副标题
        public string ArgumentSuffix = ""; // 监听端口之后的参数，非空时含开头空格

        // 各目标单独写日志，脚本在 stdout/stderr 为 None 时（pythonw 下）自己打开。
        public string LogName;
        public string ErrName;
        public bool IsAxoServerDev { get { return Id == "axo-server-dev"; } }
        public bool IsAxoCopy { get { return Id == "axo-copy"; } }
        public bool IsAxo { get { return Id == "axo" || IsAxoCopy || IsAxoServerDev; } }
        public string PayloadDir
        {
            get { return IsAxo ? Path.Combine(Config.AppRoot, "payload") : Config.PayloadDir; }
        }
        public string Endpoint
        {
            get { return IsAxoServerDev ? Config.AxoServerDevEndpoint : Upstream; }
        }

        public string ScriptPath
        {
            get { return Path.Combine(PayloadDir, ScriptName); }
        }

        public string ScriptArguments(int port)
        {
            return "\"" + ScriptPath + "\" " + port.ToString(CultureInfo.InvariantCulture) + ArgumentSuffix;
        }

        // 起桥失败时报给人看的两份日志：输出与异常（导入失败的 traceback 在 .err）。
        public string LogPaths
        {
            get
            {
                return Path.Combine(PayloadDir, LogName) + " / "
                     + Path.Combine(PayloadDir, ErrName);
            }
        }
    }
    internal static class Config
    {
        // 所有目标共用这一个端口，所以永远只能有一版在跑。
        // omp 自己就是往这里说话的。
        public const int Port = 18995;

        // AxonHub 与 Octopus 的脚本默认放在旧工作区。那里还保留共用的设备指纹盐
        // omp-bridge-device-salt，所以不复制、只引用。omp-bridge.ini 可覆盖。
        public const string DefaultPayloadDir = @"D:\APP\bridge-payloads";
        public const string DefaultPythonW = @"D:\APP\Python\pythonw.exe";
        public const int AxoCopyPort = 18893;
        public const string AxoCopyUpstream = "127.0.0.1:18893";
        public const string AxoCopyDb = @"D:\APP\axo-copy\runtime\data\axo.db";
        public const string AxoCopyConfig = @"D:\APP\axo-copy\runtime\data\axo.json";
        public const string AxoServerDevUpstream = "gateway.example.invalid:443";
        public const string AxoServerDevEndpoint = "https://gateway.example.invalid";
        public static string AxoServerDevKeyPath
        {
            get
            {
                return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    @"OmpBridge\axo-server-dev-key.dpapi");
            }
        }

        private static string _payloadDir;
        private static string _pythonW;

        // exe 在 bin\ 里，上一级是项目根。整目录搬走也能自己找到。
        public static string AppRoot
        {
            get
            {
                string bin = AppDomain.CurrentDomain.BaseDirectory;
                return Path.GetFullPath(Path.Combine(bin, ".."));
            }
        }

        public static string IniPath { get { return Path.Combine(AppRoot, "omp-bridge.ini"); } }
        public static string LogDir { get { return Path.Combine(AppRoot, "logs"); } }
        public static string ControllerLogPath { get { return Path.Combine(LogDir, "controller.log"); } }
        public static string FeaturesPath { get { return Path.Combine(PayloadDir, "omp-bridge-features.json"); } }

        // AxonHub 与 Octopus 共用的历史过滤模块，预检也要编译它。
        public static string HistoryModulePath { get { return Path.Combine(PayloadDir, "omp_bridge_history.py"); } }

        public static string Endpoint
        {
            get { return "127.0.0.1:" + Port.ToString(CultureInfo.InvariantCulture); }
        }

        public static string PayloadDir
        {
            get { if (_payloadDir == null) Load(); return _payloadDir; }
        }

        public static string PythonW
        {
            get { if (_pythonW == null) Load(); return _pythonW; }
        }

        public static readonly Target[] Targets = new Target[]
        {
            new Target {
                Id = "axonhub", Label = "AxonHub",
                ScriptName = "omp-bridge.py",
                Upstream = "127.0.0.1:8090",
                HealthToken = "axonhub",
                LogName = "omp-bridge.log",
                ErrName = "omp-bridge.err",
                Note = "账号取自 AxonHub 的 sqlite，不依赖 Docker"
            },
            new Target {
                Id = "octopus", Label = "Octopus 二开",
                ScriptName = "omp-bridge-octopus.py",
                Upstream = "127.0.0.1:18890",
                HealthToken = "octopus",
                LogName = "omp-bridge-octopus.log",
                ErrName = "omp-bridge-octopus.err",
                Note = "omp 兼容与伪装都在网关里做，key 取自 Octopus 的 omp key"
            },
            new Target {
                Id = "axo", Label = "axo 二开",
                ScriptName = "omp-bridge-axo.py",
                Upstream = "127.0.0.1:18892",
                HealthToken = "axo",
                LogName = "omp-bridge-axo.log",
                ErrName = "omp-bridge-axo.err",
                Note = "仅换为 axo 的 omp Key；历史兼容与身份改写由 axo 按实际渠道管理"
            },
            new Target {
                Id = "axo-copy", Label = "axo 临时副本",
                ScriptName = "omp-bridge-axo.py",
                Upstream = AxoCopyUpstream,
                HealthToken = "axo-copy",
                ArgumentSuffix = " " + AxoCopyUpstream + " --target axo-copy --db \"" + AxoCopyDb
                    + "\" --config \"" + AxoCopyConfig + "\"",
                LogName = "omp-bridge-axo-copy.log",
                ErrName = "omp-bridge-axo-copy.err",
                Note = "临时、独立数据库的 axo 副本；不启动网关，不自动同步或回切"
            },
            new Target {
                Id = "axo-server-dev", Label = "AXO 服务器开发版",
                ScriptName = "omp-bridge-axo.py",
                Upstream = AxoServerDevUpstream,
                HealthToken = "axo-server-dev",
                ArgumentSuffix = " " + AxoServerDevUpstream + " --target axo-server-dev --https --server-key-stdin",
                LogName = "omp-bridge-axo-server-dev.log",
                ErrName = "omp-bridge-axo-server-dev.err",
                Note = "固定连接服务器公网模型入口；使用本机 DPAPI 加密的普通服务 Key，不访问管理隧道"
            },
        };

        public static Target ById(string id)
        {
            foreach (Target t in Targets)
                if (string.Equals(t.Id, id, StringComparison.OrdinalIgnoreCase)) return t;
            return null;
        }

        public static Target ByHealthToken(string token)
        {
            if (string.IsNullOrEmpty(token)) return null;
            foreach (Target t in Targets)
                if (string.Equals(t.HealthToken, token, StringComparison.OrdinalIgnoreCase)) return t;
            return null;
        }

        public static byte[] ReadAxoServerDevKey()
        {
            string path = AxoServerDevKeyPath;
            if (!File.Exists(path))
                throw new InvalidDataException("找不到本用户的 AXO 服务器服务 Key 加密文件：" + path);
            byte[] encrypted = File.ReadAllBytes(path);
            byte[] key = null;
            try
            {
                key = ProtectedData.Unprotect(encrypted, null, DataProtectionScope.CurrentUser);
            }
            catch (CryptographicException)
            {
                throw new InvalidDataException("无法解密本用户的 AXO 服务器服务 Key 文件。");
            }
            finally { Array.Clear(encrypted, 0, encrypted.Length); }
            if (key == null || key.Length < 16)
            {
                if (key != null) Array.Clear(key, 0, key.Length);
                throw new InvalidDataException("AXO 服务器服务 Key 文件内容无效。");
            }
            foreach (byte b in key)
            {
                if (b < 0x21 || b > 0x7e)
                {
                    Array.Clear(key, 0, key.Length);
                    throw new InvalidDataException("AXO 服务器服务 Key 文件内容无效。");
                }
            }
            return key;
        }

        // ini 保留原来的两个路径键, 功能开关另存共享 JSON, 不重复记状态。
        private static void Load()
        {
            _payloadDir = DefaultPayloadDir;
            _pythonW = DefaultPythonW;
            try
            {
                if (!File.Exists(IniPath)) return;
                foreach (string raw in File.ReadAllLines(IniPath, Encoding.UTF8))
                {
                    string line = raw.Trim();
                    if (line.Length == 0 || line[0] == '#' || line[0] == ';' || line[0] == '[') continue;
                    int eq = line.IndexOf('=');
                    if (eq <= 0) continue;
                    string key = line.Substring(0, eq).Trim();
                    string val = line.Substring(eq + 1).Trim();
                    if (val.Length == 0) continue;
                    if (string.Equals(key, "payload_dir", StringComparison.OrdinalIgnoreCase)) _payloadDir = val;
                    else if (string.Equals(key, "pythonw", StringComparison.OrdinalIgnoreCase)) _pythonW = val;
                }
            }
            catch { /* 配置读不出来就用默认值，不因为一个 ini 打不开就罢工 */ }
        }
    }

    internal static class FeatureSettings
    {
        private const string HistoryKey = "history_compatibility";

        private static Dictionary<string, object> ReadObject()
        {
            string json;
            try { json = File.ReadAllText(Config.FeaturesPath, Encoding.UTF8); }
            catch (FileNotFoundException) { return new Dictionary<string, object>(); }
            catch (DirectoryNotFoundException) { return new Dictionary<string, object>(); }

            Dictionary<string, object> values;
            try { values = new JavaScriptSerializer().DeserializeObject(json) as Dictionary<string, object>; }
            catch (ArgumentException)
            {
                throw new InvalidDataException("功能设置不是有效的 JSON 对象, 请修复设置文件后重新探测。");
            }
            if (values == null)
                throw new InvalidDataException("功能设置必须是 JSON 对象。");
            object value;
            if (values.TryGetValue(HistoryKey, out value) && !(value is bool))
                throw new InvalidDataException("history_compatibility 必须是 JSON 布尔值 true 或 false。");
            return values;
        }

        public static bool ReadHistoryCompatibility()
        {
            object value;
            return ReadObject().TryGetValue(HistoryKey, out value) && (bool)value;
        }

        public static void SaveHistoryCompatibility(bool enabled)
        {
            // 每次保存重读整个对象, 保留其他功能字段。只替换同目录的完整文件,
            // 让逐请求读取的桥看见旧版或新版, 而不是写到一半的 JSON。
            Dictionary<string, object> values = ReadObject();
            values[HistoryKey] = enabled;
            string json = new JavaScriptSerializer().Serialize(values);
            string path = Config.FeaturesPath;
            string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (FileStream stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                using (StreamWriter writer = new StreamWriter(stream, new UTF8Encoding(false)))
                {
                    writer.Write(json);
                    writer.Flush();
                    stream.Flush(true);
                }
                if (File.Exists(path)) File.Replace(temporary, path, null);
                else File.Move(temporary, path);
            }
            finally
            {
                try { if (File.Exists(temporary)) File.Delete(temporary); }
                catch { /* 替换结果不被临时文件的清理失败覆盖。 */ }
            }
        }
    }
    // ------------------------------------------------------------------ 记录

    // 开机自启的 --ensure 没有控制台，这个文件是它唯一的痕迹；GUI 的切换、重启
    // 结果也记一行。超过 1 MiB 时在打开前挪成 controller.log.1，只留一代。
    internal static class ControllerLog
    {
        private const long MaxBytes = 1024 * 1024;
        private static readonly object Gate = new object();

        public static void Append(string line)
        {
            lock (Gate)
            {
                string path = Config.ControllerLogPath;
                try
                {
                    Directory.CreateDirectory(Config.LogDir);
                    FileInfo info = new FileInfo(path);
                    if (info.Exists && info.Length > MaxBytes)
                    {
                        string old = path + ".1";
                        if (File.Exists(old)) File.Delete(old);
                        File.Move(path, old);
                    }
                }
                catch { /* 轮转失败也照样追加，宁可文件大一点也不丢这一行 */ }
                try
                {
                    File.AppendAllText(path, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)
                        + "  " + line + "\r\n", new UTF8Encoding(false));
                }
                catch { /* 记录失败不能反过来让起桥失败 */ }
            }
        }
    }

    // ------------------------------------------------------------------ 端口归属

    // 谁在听这个端口，直接问 TCP 表（iphlpapi）。/health 只能说明「有人答话」，
    // 分不出「端口空着」和「被别的东西占着但不答 HTTP」，所以停桥、起桥都以这里为准。
    internal static class Net
    {
        [DllImport("iphlpapi.dll", SetLastError = true)]
        private static extern uint GetExtendedTcpTable(IntPtr table, ref int size, bool order,
            int af, int tableClass, int reserved);

        private const int AF_INET = 2;
        private const int TCP_TABLE_OWNER_PID_LISTENER = 3;
        private const uint NO_ERROR = 0;
        private const uint ERROR_INSUFFICIENT_BUFFER = 122;
        private const int RowSize = 24;              // MIB_TCPROW_OWNER_PID：6 个 DWORD
        private const int Loopback = 0x0100007F;     // 127.0.0.1，内存里是网络字节序

        // 在 127.0.0.1 或 0.0.0.0 上监听 port 的所有 PID，127.0.0.1 的排在前面。
        // 空表就是端口空着；读表失败抛 Win32Exception，调用方不能把失败当成空闲。
        public static List<int> ListenerPids(int port)
        {
            List<int> loop = new List<int>();
            List<int> any = new List<int>();
            IntPtr buf = IntPtr.Zero;
            try
            {
                int size = 0;
                uint rc = ERROR_INSUFFICIENT_BUFFER;
                for (int attempt = 0; attempt < 5 && rc == ERROR_INSUFFICIENT_BUFFER; attempt++)
                {
                    if (buf != IntPtr.Zero) { Marshal.FreeHGlobal(buf); buf = IntPtr.Zero; }
                    if (size > 0) buf = Marshal.AllocHGlobal(size);
                    rc = GetExtendedTcpTable(buf, ref size, false, AF_INET, TCP_TABLE_OWNER_PID_LISTENER, 0);
                }
                if (rc != NO_ERROR) throw new Win32Exception((int)rc);
                if (buf == IntPtr.Zero) return loop;

                int count = Marshal.ReadInt32(buf);
                for (int i = 0; i < count; i++)
                {
                    IntPtr row = new IntPtr(buf.ToInt64() + 4 + (long)i * RowSize);
                    int addr = Marshal.ReadInt32(row, 4);
                    int raw = Marshal.ReadInt32(row, 8);
                    // dwLocalPort 只用低两个字节，且是网络字节序。
                    int local = ((raw & 0xFF) << 8) | ((raw >> 8) & 0xFF);
                    if (local != port) continue;
                    int pid = Marshal.ReadInt32(row, 20);
                    if (addr == Loopback) { if (!loop.Contains(pid)) loop.Add(pid); }
                    else if (addr == 0) { if (!any.Contains(pid)) any.Add(pid); }
                }
            }
            finally
            {
                if (buf != IntPtr.Zero) Marshal.FreeHGlobal(buf);
            }
            foreach (int pid in any)
                if (!loop.Contains(pid)) loop.Add(pid);
            return loop;
        }

        // 占用者的映像名，给人认是谁占了端口。拿不到（已退出、无权限）返回 null。
        public static string ImageName(int pid)
        {
            if (pid == 0) return "System Idle Process";
            if (pid == 4) return "System";
            try
            {
                using (Process p = Process.GetProcessById(pid))
                    return p.ProcessName + ".exe";
            }
            catch { return null; }
        }
    }

    // 一次 --ensure、切换或重启的结局，界面和 controller.log 都用它。
    internal sealed class Outcome
    {
        public bool Ok;
        public string Result;        // 一句话结局
        public string Detail;        // 预检失败等需要整段给人看的原因
        public int Pid = -1;         // 已在跑或新起的桥
        public int? ExitCode;        // 新起的桥提前退出时的退出码

        public static Outcome Fail(string result)
        {
            Outcome o = new Outcome();
            o.Result = result;
            return o;
        }

        public string LogLine(string source)
        {
            StringBuilder sb = new StringBuilder();
            sb.Append(source).Append(" | ").Append(Ok ? "成功" : "失败").Append(" | ").Append(Result);
            sb.Append(" | pid=").Append(Pid > 0 ? Pid.ToString(CultureInfo.InvariantCulture) : "-");
            sb.Append(" | 桥退出码=").Append(ExitCode.HasValue
                ? ExitCode.Value.ToString(CultureInfo.InvariantCulture) : "-");
            if (!string.IsNullOrEmpty(Detail))
            {
                string flat = Detail.Replace("\r", " ").Replace("\n", " ").Trim();
                if (flat.Length > 400) flat = flat.Substring(0, 400) + "...";
                sb.Append(" | ").Append(flat);
            }
            return sb.ToString();
        }
    }

    // ------------------------------------------------------------------ 探测

    // 端口只有三种状态。空着只认 TCP 表里没有监听者（且 /health 连不上）；
    // 「连上了但答得不对」（HTTP 错误、不是 JSON、连接被重置）是被占用，不是没桥。
    internal enum PortState
    {
        Free,              // TCP 表里没有监听者
        OurBridge,         // 监听者是认得出的桥脚本，且 /health 答了 JSON
        UnknownOccupant    // 其余一切：别的进程、答话不对的桥、读不出 TCP 表
    }

    // 某个端口上那座桥的一次快照。
    internal sealed class Snapshot
    {
        public int Port;
        public PortState State;
        public int ListenerPid = -1;        // TCP 表里的监听者，没有为 -1
        public int ListenerCount;           // 不同监听 PID 的个数，正常是 0 或 1
        public string ListenerImage;        // 监听者的映像名
        public bool TableFailed;            // TCP 表读不出来
        public bool Connected;              // /health 连上了（不管答得对不对）
        public bool Answered;               // /health 答了 200 且是 JSON 对象
        public string Token;                // /health 里的 upstream 值，未应答为 null
        public Target Which;                // 显示用：应答时只按 upstream 认，未应答时按进程认
        public Target ScriptTarget;         // 监听者（或唯一候选）命令行里认出的那一版
        public int Pid = -1;                // 桥脚本进程：优先取监听者，否则取唯一候选
        public string CommandLine;          // 该进程的命令行，供人眼核对
        public bool ScriptPathMatches;      // 命令行实际脚本参数是本工程对应绝对路径
        public int Candidates;              // 命令行认得出的桥脚本进程个数
        public string Error;                // 探测过程中的错误，多条用分号连起来
        public int HistoryFilterVersion;
        public bool? HistoryCompatibility;
        public string HistoryCompatibilityError;       // 判定用：桥报的原文，或桥没报状态
        public string HistoryCompatibilityErrorRaw;    // 桥在 health 里报的原文
        public string OmpKey;
        public string ClientProfile;
        public string HistoryManagedBy;
        public string AxoConfigurationError;
        public string UpstreamEndpoint;     // 临时副本 health 确认的实际转发地址
        public string ServerServiceKey;
        public bool? UpstreamTls;
        public long? ActiveRequests;        // 可选 health 字段，仅作诊断；未上报不等于零

        public string Endpoint
        {
            get { return "127.0.0.1:" + Port.ToString(CultureInfo.InvariantCulture); }
        }

        public string ActiveRequestsText
        {
            get { return State == PortState.OurBridge && ActiveRequests.HasValue
                ? ActiveRequests.Value.ToString(CultureInfo.InvariantCulture) : "未知"; }
        }

        public string StopWarning()
        {
            const string risk = "切换或重启不会迁移在途请求；停掉旧桥时，这些请求可能中断。";
            if (State != PortState.OurBridge) return risk;
            return (ActiveRequests > 0 ? "建议先取消，等待在途请求结束后重新探测。\r\n" : "")
                + "本次探测在途请求：" + ActiveRequestsText
                + "。这只是瞬时快照，即使为 0，停桥前仍可能有新请求进入。\r\n" + risk;
        }

        public void AddError(string message)
        {
            Error = Error == null ? message : (Error + "；" + message);
        }

        // 端口上是谁：pid 加映像名，给「被占用」的提示用。
        public string Occupant()
        {
            if (TableFailed) return "读不出 TCP 监听表，无法确认占用者";
            if (ListenerPid < 0) return "TCP 表里没有监听者，但 " + Endpoint + " 有连接应答";
            string text = "pid " + ListenerPid.ToString(CultureInfo.InvariantCulture)
                        + "（" + (ListenerImage != null ? ListenerImage : "映像名读不到") + "）";
            if (ListenerCount > 1) text += " 等 " + ListenerCount.ToString(CultureInfo.InvariantCulture) + " 个监听者";
            return text;
        }

        public string Describe()
        {
            if (State == PortState.Free)
            {
                if (Pid > 0)
                    return "端口空着；桥脚本进程在（pid " + Pid.ToString(CultureInfo.InvariantCulture) + "）但没监听";
                return "没有桥在跑";
            }
            if (State == PortState.UnknownOccupant)
                return "端口被占用：" + Occupant();
            string name = Which != null ? Which.Label : ("未知版本（upstream=" + Token + "）");
            return name + "，pid " + ListenerPid.ToString(CultureInfo.InvariantCulture);
        }

        // 能不能停当前桥（切换或重启的前一半）。只停「既是端口监听者、
        // 又是唯一一个命令行认得出的桥脚本」的那个 PID；返回 null 表示可以停。
        public string StopRefusal()
        {
            if (State == PortState.UnknownOccupant)
                return "端口被认不出的进程占着：" + Occupant()
                     + "。它不是本工程认得出的桥，或者没有正常应答，不会停它，也不会启动新桥。";
            if (State != PortState.OurBridge)
                return "端口上没有桥在监听。";
            if (Candidates != 1)
                return "有 " + Candidates.ToString(CultureInfo.InvariantCulture)
                     + " 个进程的命令行像桥脚本，无法唯一确认要停哪一个。";
            if (Pid != ListenerPid || ScriptTarget == null)
                return "监听端口的 pid " + ListenerPid.ToString(CultureInfo.InvariantCulture)
                     + " 与认得出的桥脚本进程对不上。";
            return null;
        }

        // 重启另外要求 health 认出的版本、监听者跑的脚本绝对路径、功能状态三者一致。
        public string RestartRefusal()
        {
            string stop = StopRefusal();
            if (stop != null) return stop;
            Target byHealth = Config.ByHealthToken(Token);
            if (byHealth == null)
                return "健康检查报的上游 upstream=" + (Token != null ? Token : "（无）") + " 认不出。";
            if (byHealth != ScriptTarget)
                return "健康检查报的是 " + byHealth.Label + "，监听进程跑的却是 " + ScriptTarget.ScriptName + "。";
            if (!ScriptPathMatches)
                return "监听进程的脚本参数不是绝对路径 " + ScriptTarget.ScriptPath + "。";
            if (ScriptTarget.IsAxo && AxoConfigurationError != null)
                return "axo 配置检查失败：" + AxoConfigurationError;
            if (HistoryCompatibilityError != null)
                return "当前桥的功能状态异常：" + HistoryCompatibilityError;
            if (Error != null)
                return "探测出错：" + Error;
            return null;
        }

        public bool CanRestart
        {
            get { return RestartRefusal() == null; }
        }
    }

    internal static class Bridge
    {
        public static Snapshot Probe()
        {
            return Probe(Config.Port);
        }

        // 先看 TCP 表谁在听，再问 /health，最后找命令行认得出的桥脚本进程。
        public static Snapshot Probe(int port)
        {
            Snapshot s = new Snapshot();
            s.Port = port;
            ReadListener(s);
            ProbeHealth(s);
            // 表里没人却连上了：可能是刚好在两步之间起来的，再看一次表。
            if (s.Connected && s.ListenerPid < 0 && !s.TableFailed) ReadListener(s);
            FillProcess(s);
            Classify(s);
            return s;
        }

        private static void ReadListener(Snapshot s)
        {
            s.TableFailed = false;
            s.ListenerPid = -1;
            s.ListenerCount = 0;
            s.ListenerImage = null;
            try
            {
                List<int> pids = Net.ListenerPids(s.Port);
                s.ListenerCount = pids.Count;
                if (pids.Count > 0)
                {
                    s.ListenerPid = pids[0];
                    s.ListenerImage = Net.ImageName(pids[0]);
                }
            }
            catch (Exception ex)
            {
                s.TableFailed = true;
                s.AddError("读取 TCP 监听表失败: " + ex.Message);
            }
        }

        private static void Classify(Snapshot s)
        {
            // axo 两个目标共用同一脚本；health 身份或副本地址对不上时不能按文件名停桥。
            if (s.Answered && s.ScriptTarget != null
                    && (s.ScriptTarget.IsAxo || (s.Which != null && s.Which.IsAxoCopy))
                    && (s.Which != s.ScriptTarget || (s.ScriptTarget.IsAxoCopy
                        && !string.Equals(s.UpstreamEndpoint, s.ScriptTarget.Upstream, StringComparison.Ordinal))))
            {
                s.State = PortState.UnknownOccupant;
                s.AddError("axo 命令行目标 " + s.ScriptTarget.Id + " 与 health 不一致：upstream="
                    + (s.Token ?? "（无）") + "，upstream_endpoint=" + (s.UpstreamEndpoint ?? "（无）"));
                return;
            }
            if (!s.TableFailed && s.ListenerCount == 0 && !s.Connected)
                s.State = PortState.Free;
            else if (!s.TableFailed && s.ListenerCount == 1 && s.Answered
                    && s.ScriptTarget != null && s.Pid == s.ListenerPid)
                s.State = PortState.OurBridge;
            else
                s.State = PortState.UnknownOccupant;
        }

        // /health 的应答形如 {"ok":"bridge","upstream":"axonhub"}。
        // 各版共用 18995，一版应答而另一版没绑上会长得和成功一模一样，
        // 所以认版本只看 upstream 字段，不看状态码。HTTP 错误、不是 JSON、连接被重置
        // 都说明有东西接了连接，Connected 记为真，交给 Classify 判占用。超时不算：
        // Windows 上连一个没人听的回环端口要重试约 2 秒才被拒，1.5 秒的探测
        // 报的是超时而不是被拒，这时由 TCP 表决定端口是否空着。
        private static void ProbeHealth(Snapshot s)
        {
            try
            {
                string url = "http://" + s.Endpoint + "/health";
                HttpWebRequest req = (HttpWebRequest)WebRequest.Create(url);
                req.Method = "GET";
                req.Timeout = 1500;
                req.ReadWriteTimeout = 1500;
                // 本机 Clash 在 7897 上。不清掉代理，这个回环请求会被它吞掉。
                req.Proxy = null;
                using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse())
                using (Stream st = resp.GetResponseStream())
                using (StreamReader rd = new StreamReader(st, Encoding.UTF8))
                {
                    s.Connected = true;
                    string body = rd.ReadToEnd();
                    if (resp.StatusCode != HttpStatusCode.OK)
                        throw new InvalidDataException("健康检查返回 HTTP " + ((int)resp.StatusCode).ToString(CultureInfo.InvariantCulture) + "。");
                    ReadHealth(s, body);
                    s.Answered = true;
                }
            }
            catch (WebException ex)
            {
                s.Answered = false;
                s.Connected = ex.Status != WebExceptionStatus.ConnectFailure
                           && ex.Status != WebExceptionStatus.Timeout;
                if (ex.Response != null) { try { ex.Response.Close(); } catch { } }
                s.AddError(ex.Message);
            }
            catch (Exception ex)
            {
                s.Answered = false;
                s.AddError(ex.Message);
            }
        }

        private static void ReadHealth(Snapshot s, string body)
        {
            Dictionary<string, object> fields = new JavaScriptSerializer().DeserializeObject(body)
                as Dictionary<string, object>;
            if (fields == null) throw new InvalidDataException("健康检查未返回 JSON 对象。");
            object value;
            if (fields.TryGetValue("upstream", out value)) s.Token = value as string;
            s.Which = Config.ByHealthToken(s.Token);
            if (fields.TryGetValue("upstream_endpoint", out value)) s.UpstreamEndpoint = value as string;
            if (fields.TryGetValue("active_requests", out value) && (value is int || value is long))
            {
                long count = value is int ? (int)value : (long)value;
                if (count >= 0) s.ActiveRequests = count;
            }
            if (fields.TryGetValue("omp_key", out value)) s.OmpKey = value as string;
            if (fields.TryGetValue("client_profile", out value)) s.ClientProfile = value as string;
            if (fields.TryGetValue("history_managed_by", out value)) s.HistoryManagedBy = value as string;
            if (fields.TryGetValue("server_service_key", out value)) s.ServerServiceKey = value as string;
            if (fields.TryGetValue("upstream_tls", out value) && value is bool) s.UpstreamTls = (bool)value;
            if (s.Which != null && s.Which.IsAxoServerDev && s.AxoConfigurationError == null
                    && (s.ServerServiceKey != "ok" || s.ClientProfile != "public-unified"
                        || s.HistoryManagedBy != "channel" || s.UpstreamTls != true
                        || !string.Equals(s.UpstreamEndpoint, s.Which.Endpoint, StringComparison.Ordinal)))
                s.AxoConfigurationError = "服务器开发版 health 未确认普通服务 Key、public-unified profile、渠道历史管理或固定 HTTPS 入口。";
            else if (s.Which != null && s.Which.IsAxo && !s.Which.IsAxoServerDev && s.AxoConfigurationError == null
                    && (s.OmpKey != "ok" || s.ClientProfile != "omp" || s.HistoryManagedBy != "channel"))
                s.AxoConfigurationError = "axo 桥未确认唯一 omp Key、client_profile=omp 或渠道历史兼容。";
            if (s.Which != null && s.Which.IsAxoCopy && s.AxoConfigurationError == null
                    && !string.Equals(s.UpstreamEndpoint, s.Which.Endpoint, StringComparison.Ordinal))
                s.AxoConfigurationError = "axo 临时副本 health 未确认上游 " + s.Which.Upstream + "。";
            if (fields.TryGetValue("history_filter_version", out value) && value is int)
                s.HistoryFilterVersion = (int)value;
            if (fields.TryGetValue("history_compatibility", out value) && value is bool)
                s.HistoryCompatibility = (bool)value;
            // 原样转述桥报的错误（如 must be a JSON boolean），人才知道该修设置的哪一处。
            if (fields.TryGetValue("history_compatibility_error", out value) && value is string)
            {
                s.HistoryCompatibilityErrorRaw = (string)value;
                s.HistoryCompatibilityError = "当前桥读取功能设置失败: " + (string)value;
            }
            else if (s.HistoryFilterVersion >= 1 && !s.HistoryCompatibility.HasValue)
                s.HistoryCompatibilityError = "当前桥未返回有效的功能状态。";
        }

        // 找出跑着桥脚本的 python 进程，优先取端口监听者。停桥必须按确切 PID 打：
        // 旧的 restart-omp-bridge.ps1 按 *omp-bridge*.py* 模式匹配，两版一起杀。
        private static void FillProcess(Snapshot s)
        {
            bool listenerFound = false;
            try
            {
                string query = "SELECT ProcessId, CommandLine FROM Win32_Process "
                             + "WHERE Name = 'pythonw.exe' OR Name = 'python.exe'";
                using (ManagementObjectSearcher search = new ManagementObjectSearcher(query))
                using (ManagementObjectCollection got = search.Get())
                {
                    foreach (ManagementObject mo in got)
                    {
                        using (mo)
                        {
                            object cmdObj = mo["CommandLine"];
                            if (cmdObj == null) continue;
                            string cmd = cmdObj.ToString();
                            string scriptPath;
                            Target hit = MatchScript(cmd, out scriptPath);
                            if (hit == null) continue;
                            s.Candidates++;
                            if (listenerFound) continue;
                            int pid = Convert.ToInt32(mo["ProcessId"], CultureInfo.InvariantCulture);
                            // 监听者优先；没有监听者时先记下第一个候选，下面再看是否唯一。
                            if (pid == s.ListenerPid) listenerFound = true;
                            else if (s.Pid > 0) continue;
                            s.Pid = pid;
                            s.CommandLine = cmd;
                            s.ScriptTarget = hit;
                            s.ScriptPathMatches = SameAbsolutePath(scriptPath, hit.ScriptPath);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                s.AddError("枚举进程失败: " + ex.Message);
            }
            // 监听者不是桥脚本时，候选不唯一就不报具体 PID，免得让人以为就是它。
            if (!listenerFound && s.Candidates != 1)
            {
                s.Pid = -1;
                s.CommandLine = null;
                s.ScriptTarget = null;
                s.ScriptPathMatches = false;
            }
            // 应答了就只按 upstream 认版本；没应答时才按进程认，好让人看到
            // 「进程在但端口没绑上」这种状态。
            if (!s.Answered) s.Which = s.ScriptTarget;
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr CommandLineToArgvW(string commandLine, out int argc);

        [DllImport("kernel32.dll")]
        private static extern IntPtr LocalFree(IntPtr memory);

        // 按 Windows argv 的实际脚本/参数识别，不能把路径里的 axo-copy 或 --check 当运行桥。
        internal static Target MatchScript(string cmd, out string scriptPath)
        {
            scriptPath = null;
            if (cmd == null || cmd.IndexOf("omp-bridge", StringComparison.OrdinalIgnoreCase) < 0) return null;
            int count;
            IntPtr argv = CommandLineToArgvW(cmd, out count);
            if (argv == IntPtr.Zero) return null;
            try
            {
                string[] args = new string[count];
                for (int i = 0; i < count; i++)
                    args[i] = Marshal.PtrToStringUni(Marshal.ReadIntPtr(argv, i * IntPtr.Size));
                int script = 1;
                while (script < count && args[script].StartsWith("-", StringComparison.Ordinal))
                {
                    string option = args[script++];
                    if (option.StartsWith("-m", StringComparison.Ordinal) || option.StartsWith("-c", StringComparison.Ordinal)
                            || option == "-") return null;
                    if (option == "--") break;
                    if (option == "-W" || option == "-X") script++;
                }
                if (script >= count) return null;
                scriptPath = args[script];
                string name;
                try { name = Path.GetFileName(scriptPath); }
                catch (ArgumentException) { return null; }
                if (string.Equals(name, "omp-bridge-axo.py", StringComparison.OrdinalIgnoreCase))
                    return MatchAxoArguments(args, script + 1);
                foreach (Target t in Config.Targets)
                    if (!t.IsAxo && string.Equals(name, t.ScriptName, StringComparison.OrdinalIgnoreCase)) return t;
                return null;
            }
            finally { LocalFree(argv); }
        }

        internal static bool SameAbsolutePath(string actual, string expected)
        {
            if (string.IsNullOrEmpty(actual)) return false;
            try
            {
                if (!Path.IsPathRooted(actual)) return false;
                return string.Equals(Path.GetFullPath(actual), Path.GetFullPath(expected), StringComparison.OrdinalIgnoreCase);
            }
            catch (ArgumentException) { return false; }
            catch (NotSupportedException) { return false; }
            catch (PathTooLongException) { return false; }
        }
        private static Target MatchAxoArguments(string[] args, int start)
        {
            string target = "axo";
            string upstream = Config.ById("axo").Upstream;
            string db = null;
            string config = null;
            bool targetSet = false;
            bool https = false;
            bool keyStdin = false;
            bool options = true;
            int positional = 0;
            for (int i = start; i < args.Length; i++)
            {
                string word = args[i];
                if (options && word == "--") { options = false; continue; }
                if (options && word.StartsWith("--", StringComparison.Ordinal))
                {
                    int eq = word.IndexOf('=');
                    string option = eq < 0 ? word : word.Substring(0, eq);
                    if (option == "--https" || option == "--server-key-stdin")
                    {
                        if (eq >= 0) return null;
                        if (option == "--https") { if (https) return null; https = true; }
                        else { if (keyStdin) return null; keyStdin = true; }
                        continue;
                    }
                    if (option != "--target" && option != "--db" && option != "--config") return null;
                    string value;
                    if (eq >= 0) value = word.Substring(eq + 1);
                    else if (++i < args.Length) value = args[i];
                    else return null;
                    if (value.Length == 0) return null;
                    if (option == "--target")
                    {
                        if (targetSet) return null;
                        target = value;
                        targetSet = true;
                    }
                    else if (option == "--db")
                    {
                        if (db != null) return null;
                        db = value;
                    }
                    else
                    {
                        if (config != null) return null;
                        config = value;
                    }
                }
                else
                {
                    if (options && word.StartsWith("-", StringComparison.Ordinal)) return null;
                    if (positional == 0)
                    {
                        int port;
                        if (!int.TryParse(word, NumberStyles.Integer, CultureInfo.InvariantCulture, out port)
                                || port < 0 || port > 65535) return null;
                    }
                    else if (positional == 1) upstream = word;
                    else return null;
                    positional++;
                }
            }
            if (target == "axo-copy")
            {
                if (https || keyStdin || upstream != Config.AxoCopyUpstream
                        || !SameAbsolutePath(db, Config.AxoCopyDb) || !SameAbsolutePath(config, Config.AxoCopyConfig)) return null;
                return Config.ById("axo-copy");
            }
            if (target == "axo-server-dev")
            {
                if (!https || !keyStdin || upstream != Config.AxoServerDevUpstream || db != null || config != null) return null;
                return Config.ById("axo-server-dev");
            }
            if (target != "axo" || https || keyStdin || upstream != Config.ById("axo").Upstream
                    || SameAbsolutePath(db, Config.AxoCopyDb) || SameAbsolutePath(config, Config.AxoCopyConfig)) return null;
            return Config.ById("axo");
        }

        // 停旧桥前编译目标；AxonHub 与 Octopus 另编译历史模块，axo 按目标检查配置与 Key。
        public static string Preflight(Target t)
        {
            return Preflight(t, CompileTimeoutMs);
        }

        public const int CompileTimeoutMs = 20000;

        internal static string Preflight(Target t, int timeoutMs)
        {
            if (!File.Exists(Config.PythonW))
                return "找不到 Python 解释器：" + Config.PythonW;
            if (!Directory.Exists(t.PayloadDir))
                return "找不到桥脚本目录：" + t.PayloadDir;
            if (!File.Exists(t.ScriptPath))
                return "找不到桥脚本：" + t.ScriptPath;
            if (!t.IsAxo && !File.Exists(Config.HistoryModulePath))
                return "找不到共用的历史模块：" + Config.HistoryModulePath;
            string python;
            try { python = Path.Combine(Path.GetDirectoryName(Config.PythonW), "python.exe"); }
            catch (Exception ex) { return "无法从 " + Config.PythonW + " 推出 python.exe 的位置：" + ex.Message; }
            if (!File.Exists(python))
                return "找不到与 pythonw 同目录的 python.exe：" + python
                     + "。预检要用它做语法检查，缺了就不切换，没有停止任何进程。";
            string bad = CompileCheck(python, t.ScriptPath, timeoutMs);
            if (bad != null) return bad;
            if (t.IsAxo)
            {
                byte[] serverKey = null;
                try
                {
                    string arguments;
                    if (t.IsAxoServerDev)
                    {
                        serverKey = Config.ReadAxoServerDevKey();
                        arguments = t.ScriptArguments(Config.Port) + " --check";
                    }
                    else arguments = t.IsAxoCopy ? t.ScriptArguments(Config.Port) + " --check" : "\"" + t.ScriptPath + "\" --check";
                    bad = RunPythonCheck(python, arguments, t.ScriptPath,
                        t.IsAxoCopy ? "axo 临时副本配置检查"
                            : (t.IsAxoServerDev ? "AXO 服务器开发版入口检查" : "axo 配置检查"),
                        timeoutMs, serverKey);
                }
                catch (Exception ex) { return ex.Message; }
                finally { if (serverKey != null) Array.Clear(serverKey, 0, serverKey.Length); }
                if (bad != null) return bad;
                return t.IsAxoCopy ? CheckAxoCopyUpstream(t) : null;
            }
            return CompileCheck(python, Config.HistoryModulePath, timeoutMs);
        }

        // 临时副本网关必须事先由部署方启动；不跳转到其他地址，不用桥自己的 health 代替它。
        internal static string CheckAxoCopyUpstream(Target t)
        {
            string prefix = "axo 临时副本 " + t.Upstream + " 预检未通过，没有停止任何桥进程：";
            try
            {
                List<int> owners = Net.ListenerPids(Config.AxoCopyPort);
                if (owners.Count != 1)
                    return prefix + "需要唯一监听者，实际为 " + owners.Count.ToString(CultureInfo.InvariantCulture) + " 个。请先启动副本网关。";
                HttpWebRequest req = (HttpWebRequest)WebRequest.Create("http://" + t.Upstream + "/health");
                req.Method = "GET";
                req.Proxy = null;
                req.AllowAutoRedirect = false;
                req.Timeout = 1500;
                req.ReadWriteTimeout = 1500;
                using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse())
                using (Stream stream = resp.GetResponseStream())
                using (StreamReader reader = new StreamReader(stream, Encoding.UTF8))
                {
                    if (resp.StatusCode != HttpStatusCode.OK)
                        return prefix + "网关 /health 返回 HTTP " + ((int)resp.StatusCode).ToString(CultureInfo.InvariantCulture) + "。";
                    Dictionary<string, object> fields = new JavaScriptSerializer().DeserializeObject(reader.ReadToEnd())
                        as Dictionary<string, object>;
                    object status;
                    object buildValue;
                    object commit;
                    Dictionary<string, object> build = fields != null && fields.TryGetValue("build", out buildValue)
                        ? buildValue as Dictionary<string, object> : null;
                    if (fields == null || !fields.TryGetValue("status", out status) || !string.Equals(status as string, "healthy", StringComparison.Ordinal)
                            || build == null || !build.TryGetValue("commit", out commit) || !(commit is string)
                            || !((string)commit).StartsWith("axo-", StringComparison.Ordinal))
                        return prefix + "网关 /health 必须报告 status=healthy 且 build.commit 以 axo- 开头。";
                }
                List<int> after = Net.ListenerPids(Config.AxoCopyPort);
                if (after.Count != 1 || after[0] != owners[0])
                    return prefix + "健康检查期间监听 PID 已变化，请重新探测后再试。";
            }
            catch (WebException ex)
            {
                if (ex.Response != null) { try { ex.Response.Close(); } catch { } }
                return prefix + "无法取得 axo 网关健康应答：" + ex.Message;
            }
            catch (Exception ex) { return prefix + ex.Message; }
            return null;
        }

        // python.exe -m py_compile 只编译不运行，会写 __pycache__。两条管道异步读，
        // 否则子进程卡住时同步 ReadToEnd 会让超时分支永远走不到。输出按 UTF-8 解，
        // 子进程也用 PYTHONIOENCODING=utf-8 写，中文路径才不乱码。
        internal static string CompileCheck(string python, string script, int timeoutMs)
        {
            return RunPythonCheck(python, "-m py_compile \"" + script + "\"", script, "语法检查", timeoutMs);
        }

        private static string RunPythonCheck(string python, string arguments, string script,
            string description, int timeoutMs, byte[] stdinData = null, bool supplyStdin = false)
        {
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo();
                psi.FileName = python;
                psi.Arguments = arguments;
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                psi.RedirectStandardError = true;
                psi.RedirectStandardOutput = true;
                psi.StandardErrorEncoding = new UTF8Encoding(false);
                psi.StandardOutputEncoding = new UTF8Encoding(false);
                psi.EnvironmentVariables["PYTHONIOENCODING"] = "utf-8";
                psi.RedirectStandardInput = supplyStdin;

                StringBuilder err = new StringBuilder();
                StringBuilder outText = new StringBuilder();
                // 不放进 using：超时杀掉后读线程可能稍晚才收到 EOF 再 Set。
                ManualResetEvent errDone = new ManualResetEvent(false);
                ManualResetEvent outDone = new ManualResetEvent(false);
                using (Process p = new Process())
                {
                    p.StartInfo = psi;
                    p.ErrorDataReceived += delegate(object sender, DataReceivedEventArgs e)
                    {
                        if (e.Data == null) { errDone.Set(); return; }
                        lock (err) err.AppendLine(e.Data);
                    };
                    p.OutputDataReceived += delegate(object sender, DataReceivedEventArgs e)
                    {
                        if (e.Data == null) { outDone.Set(); return; }
                        lock (outText) outText.AppendLine(e.Data);
                    };
                    p.Start();
                    p.BeginErrorReadLine();
                    p.BeginOutputReadLine();
                    if (supplyStdin)
                    {
                        if (stdinData == null || stdinData.Length == 0)
                            throw new InvalidDataException("AXO 服务器服务 Key 输入为空。");
                        p.StandardInput.BaseStream.Write(stdinData, 0, stdinData.Length);
                        p.StandardInput.BaseStream.WriteByte((byte)'\n');
                        p.StandardInput.Close();
                    }
                    if (!p.WaitForExit(timeoutMs))
                    {
                        try { p.Kill(); } catch { }
                        try { p.WaitForExit(5000); } catch { }
                        return description + "超时（" + (timeoutMs / 1000).ToString(CultureInfo.InvariantCulture)
                             + " 秒），已结束检查进程，没有停止任何桥进程：" + script;
                    }
                    // 进程退了，管道里剩下的几行最多再等一会儿。
                    errDone.WaitOne(3000);
                    outDone.WaitOne(3000);
                    if (p.ExitCode != 0)
                    {
                        string text;
                        lock (err) text = err.ToString().Trim();
                        if (text.Length == 0) lock (outText) text = outText.ToString().Trim();
                        return description + "不通过（" + script + "），没有停止任何桥进程：\r\n" + text;
                    }
                }
            }
            catch (Exception ex)
            {
                return "无法完成" + description + "，没有停止任何桥进程：" + script + "：" + ex.Message;
            }
            return null;
        }

        // 按确切 PID 停，停之前再看一次 TCP 表：要停的必须仍是端口监听者。
        // 不按名字或通配符匹配：两版脚本名互为子串，模式匹配会把另一版一起杀掉。
        public static bool Stop(int pid, int port, Action<string> log)
        {
            string pidText = pid.ToString(CultureInfo.InvariantCulture);
            List<int> owners;
            try { owners = Net.ListenerPids(port); }
            catch (Exception ex)
            {
                log("停止前读取 TCP 监听表失败，没有停止任何进程：" + ex.Message);
                return false;
            }
            if (owners.Count != 1 || owners[0] != pid)
            {
                log("停止前复核：端口 " + port.ToString(CultureInfo.InvariantCulture) + " 的监听者已不是 pid "
                    + pidText + "，没有停止任何进程。请重新探测。");
                return false;
            }
            try
            {
                using (Process p = Process.GetProcessById(pid))
                {
                    log("停止 pid " + pidText);
                    try { p.Kill(); }
                    catch (InvalidOperationException) { }
                    if (!p.WaitForExit(10000))
                    {
                        log("pid " + pidText + " 10 秒内没有退出");
                        return false;
                    }
                }
            }
            catch (ArgumentException)
            {
                log("pid " + pidText + " 已经不在了");
            }
            catch (Exception ex)
            {
                log("停止失败：" + ex.Message);
                return false;
            }
            return WaitPortFree(port, log);
        }

        // 端口没彻底放开时新的一版绑不上会直接退出，
        // 所以停完必须等到 TCP 表里没有监听者为止。
        private static bool WaitPortFree(int port, Action<string> log)
        {
            for (int i = 0; i < 10; i++)
            {
                try { if (Net.ListenerPids(port).Count == 0) return true; }
                catch { }
                Thread.Sleep(500);
            }
            log("等了 5 秒，端口 " + port.ToString(CultureInfo.InvariantCulture) + " 仍有监听者");
            return false;
        }

        // 起桥。-u 关掉缓冲，日志才会即时落盘；工作目录必须是 payload 目录，
        // 日志在对应脚本目录，旧工作区另有共用设备指纹盐。通常走 ShellExecute（隐藏窗口）而不是
        // CreateProcess 继承句柄：否则常驻的 pythonw 会继承调用方的 stdout/stderr
        // 管道，捕获 --ensure 输出的调用方要一直等到桥退出。返回的 Process 留着，
        // 等待时一旦它退出就立刻报退出码。
        public static Process Start(Target t, int port, Action<string> log)
        {
            byte[] serverKey = null;
            Process child = null;
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo();
                psi.FileName = Config.PythonW;
                psi.Arguments = "-u " + t.ScriptArguments(port);
                psi.WorkingDirectory = t.PayloadDir;
                if (t.IsAxoServerDev)
                {
                    serverKey = Config.ReadAxoServerDevKey();
                    psi.UseShellExecute = false;
                    psi.CreateNoWindow = true;
                    psi.RedirectStandardInput = true;
                }
                else
                {
                    psi.UseShellExecute = true;
                    psi.WindowStyle = ProcessWindowStyle.Hidden;
                }
                child = Process.Start(psi);
                if (child == null)
                {
                    log("启动失败：系统没有返回进程");
                    return null;
                }
                if (t.IsAxoServerDev)
                {
                    child.StandardInput.BaseStream.Write(serverKey, 0, serverKey.Length);
                    child.StandardInput.BaseStream.WriteByte((byte)'\n');
                    child.StandardInput.Close();
                }
                log("已启动 " + t.Label + "，pid " + child.Id.ToString(CultureInfo.InvariantCulture));
                return child;
            }
            catch (Exception ex)
            {
                if (child != null)
                {
                    try { if (!child.HasExited) child.Kill(); } catch { }
                    try { child.Dispose(); } catch { }
                }
                log(t.IsAxoServerDev
                    ? "启动服务器开发版失败：无法提供本机加密服务 Key 或启动进程（未记录密钥）。"
                    : "启动失败：" + ex.Message);
                return null;
            }
            finally { if (serverKey != null) Array.Clear(serverKey, 0, serverKey.Length); }
        }

        // 轮询到目标版本自己在 /health 里报出名字、且监听者是认得出的桥脚本为止。
        // 只看 upstream 字段：端口被另一版占着时也会答 200，光看状态码会把失败读成成功。
        // 子进程一退出就返回，带上退出码和日志位置，不空等到超时。端口还没人监听时
        // 只看 TCP 表、不发 HTTP：连空端口要约 2 秒才被拒，会拖慢发现子进程退出。
        public static bool WaitForToken(Target t, Process child, int port, int timeoutMs,
            Action<string> log, out int? exitCode)
        {
            exitCode = null;
            DateTime deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
            while (DateTime.UtcNow < deadline)
            {
                if (child.WaitForExit(250)) break;
                int listeners;
                try { listeners = Net.ListenerPids(port).Count; }
                catch { listeners = 1; }   // 表读不出就照常问 /health
                if (listeners == 0) continue;
                Snapshot s = Probe(port);
                if (s.State == PortState.OurBridge && s.Which == t)
                {
                    if (t.IsAxo && s.AxoConfigurationError != null)
                    {
                        log("axo 桥已应答但配置检查失败：" + s.AxoConfigurationError);
                        return false;
                    }
                    log(t.Label + " 已在 " + s.Endpoint + " 应答，pid " + s.ListenerPid.ToString(CultureInfo.InvariantCulture)
                        + (s.ListenerPid == child.Id ? ""
                            : ("（不是刚起的 pid " + child.Id.ToString(CultureInfo.InvariantCulture) + "）")));
                    return true;
                }
                if (s.Answered)
                {
                    log("应答的不是要起的 " + t.Label + "：" + s.Describe());
                    return false;
                }
            }
            if (child.HasExited)
            {
                exitCode = child.ExitCode;
                log(t.Label + "（pid " + child.Id.ToString(CultureInfo.InvariantCulture) + "）已退出，退出码 "
                    + exitCode.Value.ToString(CultureInfo.InvariantCulture) + "。日志在 " + t.LogPaths);
                return false;
            }
            log("等了 " + (timeoutMs / 1000).ToString(CultureInfo.InvariantCulture)
                + " 秒，" + t.Label + " 没有应答，进程仍在。日志在 " + t.LogPaths);
            return false;
        }

        // 起桥前最后看一眼 TCP 表：有任何监听者就不起，报出占用者。
        public static Process StartIfFree(Target t, int port, Action<string> log)
        {
            Snapshot s = new Snapshot();
            s.Port = port;
            ReadListener(s);
            if (s.TableFailed || s.ListenerCount > 0)
            {
                log("没有启动 " + t.Label + "：" + (s.TableFailed ? "" : "端口已被占用，") + s.Occupant());
                return null;
            }
            return Start(t, port, log);
        }

        // 切换和重启共用：先确认能停、预检、停旧的、起新的、等新的自己报名。
        // before 必须是确认框之后刚重新探测的快照。起不来时不自动切回去：
        // 回退动作同样要停一次桥，失败两次比失败一次更难查。
        // 宁可把链路留在明确的「没有桥」状态，让人看着日志决定。
        public static Outcome Switch(Target t, Snapshot before, Action<string> log)
        {
            if (before.State != PortState.Free)
            {
                string refuse = before.StopRefusal();
                if (refuse != null)
                {
                    log(refuse);
                    return Outcome.Fail("拒绝动作：" + refuse);
                }
            }

            log("预检 " + t.Label + "：编译 " + t.ScriptName
                + (t.IsAxo ? "，检查 axo 唯一 omp Key 与 client_profile=omp" : " 与 omp_bridge_history.py")
                + (t.IsAxoCopy ? "，核对 18893 监听与 axo 网关 /health" : ""));
            string bad = Preflight(t);
            if (bad != null)
            {
                log(bad);
                Outcome o = Outcome.Fail("预检未通过，没有停止任何进程");
                o.Detail = bad;
                return o;
            }

            if (before.State == PortState.OurBridge)
            {
                if (!Stop(before.ListenerPid, before.Port, log))
                {
                    log("旧桥没停干净，没有启动新的——两版共用 " + before.Endpoint + "，硬起会绑不上端口直接退出");
                    Outcome o = Outcome.Fail("旧桥没停干净，没有启动新桥");
                    o.Pid = before.ListenerPid;
                    return o;
                }
            }
            else
            {
                log("没有在跑的桥，直接启动");
            }
            return StartAndWait(t, before.Port, log);
        }

        // 给开机自启用。永不杀已经在跑的那一版：自启时机不确定，抢着杀会把手动起好的桥掐掉。
        // 端口被认不出的进程占着时也不起：硬起只会绑不上端口退出。
        public static Outcome Ensure(Target t, int port, Action<string> log)
        {
            Snapshot s = Probe(port);
            if (s.State == PortState.OurBridge)
            {
                string name = s.Which != null ? s.Which.Label : ("upstream=" + s.Token);
                if (s.Which != null && s.Which.IsAxo && s.AxoConfigurationError != null)
                {
                    log("已有 axo 桥配置异常，不动它：" + s.AxoConfigurationError);
                    Outcome failed = Outcome.Fail("已有 axo 桥配置异常，不动它");
                    failed.Pid = s.ListenerPid;
                    failed.Detail = s.AxoConfigurationError;
                    return failed;
                }
                log("已有桥在应答（" + name + "，pid " + s.ListenerPid.ToString(CultureInfo.InvariantCulture) + "），不动它");
                Outcome o = new Outcome();
                o.Ok = true;
                o.Result = "已有桥在应答（" + name + "），不动它";
                o.Pid = s.ListenerPid;
                return o;
            }
            if (s.State == PortState.UnknownOccupant)
            {
                log("端口被认不出的进程占着：" + s.Occupant() + "，不启动 " + t.Label);
                Outcome o = Outcome.Fail("端口被占用，没有启动：" + s.Occupant());
                o.Pid = s.ListenerPid;
                return o;
            }

            string bad = Preflight(t);
            if (bad != null)
            {
                log(bad);
                Outcome o = Outcome.Fail("预检未通过，没有启动");
                o.Detail = bad;
                return o;
            }
            return StartAndWait(t, port, log);
        }

        private static Outcome StartAndWait(Target t, int port, Action<string> log)
        {
            using (Process child = StartIfFree(t, port, log))
            {
                if (child == null) return Outcome.Fail("没有启动 " + t.Label);
                Outcome o = new Outcome();
                o.Pid = child.Id;
                o.Ok = WaitForToken(t, child, port, 20000, log, out o.ExitCode);
                o.Result = o.Ok ? (t.Label + " 已应答")
                                : (t.Label + " 没有在 127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + " 应答");
                return o;
            }
        }
    }
    // ------------------------------------------------------------------ 界面

    internal enum Glyph
    {
        Conversation, Window, Route, Settings, Search, Folder, Layers, Clock, Dot, Unknown,
        Check, Refresh, Log, Forward, Warning, Power, Info
    }

    internal static class Skin
    {
        public static readonly Color Bg      = Color.FromArgb(239, 244, 243);
        public static readonly Color Card    = Color.White;
        public static readonly Color Border  = Color.FromArgb(202, 217, 215);
        public static readonly Color Ink     = Color.FromArgb(24, 47, 51);
        public static readonly Color InkSoft = Color.FromArgb(74, 98, 102);
        public static readonly Color Accent  = Color.FromArgb(5, 108, 96);
        public static readonly Color Tint    = Color.FromArgb(223, 246, 239);
        public static readonly Color Hover   = Color.FromArgb(241, 251, 248);
        public static readonly Color Report  = Color.FromArgb(246, 250, 250);
        public static readonly Color Observed = Color.FromArgb(34, 87, 141);
        public static readonly Color Observation = Color.FromArgb(229, 240, 252);
        public static readonly Color Rail    = Color.FromArgb(19, 42, 46);
        public static readonly Color RailInk = Color.FromArgb(244, 251, 250);
        public static readonly Color RailSoft = Color.FromArgb(184, 208, 207);
        public static readonly Color RailHover = Color.FromArgb(35, 65, 69);
        public static readonly Color RailSelected = Color.FromArgb(30, 86, 81);
        public static readonly Color RailMarker = Color.FromArgb(111, 228, 199);
        public static readonly Color Green   = Color.FromArgb(24, 108, 76);
        public static readonly Color Red     = Color.FromArgb(167, 48, 48);
        public static readonly Color Amber   = Color.FromArgb(131, 78, 13);
        public static readonly Color Warm    = Color.FromArgb(252, 245, 231);
        public static readonly Color Positive = Color.FromArgb(231, 245, 235);
        public static readonly Color Negative = Color.FromArgb(253, 237, 235);

        public const string UiFont = "Microsoft YaHei UI";
        public const TextFormatFlags Line = TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding
            | TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis;

        // A single 20-unit stroke grid for the controller. Gateway and app identities use their original artwork.
        private static readonly Point[] Conversation = { new Point(3, 3), new Point(17, 3), new Point(17, 14),
            new Point(9, 14), new Point(5, 17), new Point(5, 14), new Point(3, 14) };
        private static readonly Point[] Folder = { new Point(2, 4), new Point(8, 4), new Point(10, 6),
            new Point(18, 6), new Point(18, 16), new Point(2, 16) };
        private static readonly Point[] Layer = { new Point(2, 7), new Point(10, 3), new Point(18, 7), new Point(10, 11) };
        private static readonly Point[] Warning = { new Point(10, 2), new Point(19, 17), new Point(1, 17) };

        public static void DrawGlyph(Graphics g, Glyph symbol, Color ink, int left, int centerY, int size)
        {
            var state = g.Save();
            g.TranslateTransform(left, centerY - size / 2f);
            g.ScaleTransform(size / 20f, size / 20f);
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            using (var p = new Pen(ink, 1.65f))
            {
                p.StartCap = p.EndCap = System.Drawing.Drawing2D.LineCap.Round;
                p.LineJoin = System.Drawing.Drawing2D.LineJoin.Round;
                switch (symbol)
                {
                    case Glyph.Conversation:
                        g.DrawPolygon(p, Conversation); g.DrawLine(p, 7, 7, 13, 7); g.DrawLine(p, 7, 10, 10, 10); break;
                    case Glyph.Window:
                        g.DrawRectangle(p, 2, 3, 16, 14); g.DrawLine(p, 2, 7, 18, 7); break;
                    case Glyph.Route:
                        g.DrawEllipse(p, 2, 2, 5, 5); g.DrawEllipse(p, 13, 13, 5, 5);
                        g.DrawLine(p, 7, 4.5f, 13, 4.5f); g.DrawArc(p, 10, 4.5f, 6, 5.5f, -90, 180);
                        g.DrawLine(p, 13, 10, 7, 10); g.DrawArc(p, 4, 10, 6, 5.5f, 90, 180); g.DrawLine(p, 7, 15.5f, 13, 15.5f); break;
                    case Glyph.Settings:
                        g.DrawLine(p, 2, 6, 5, 6); g.DrawEllipse(p, 5, 3.5f, 5, 5); g.DrawLine(p, 10, 6, 18, 6);
                        g.DrawLine(p, 2, 14, 10, 14); g.DrawEllipse(p, 10, 11.5f, 5, 5); g.DrawLine(p, 15, 14, 18, 14); break;
                    case Glyph.Search:
                        g.DrawEllipse(p, 2, 2, 12, 12); g.DrawLine(p, 12.5f, 12.5f, 18, 18); break;
                    case Glyph.Folder:
                        g.DrawPolygon(p, Folder); g.DrawLine(p, 2, 9, 18, 9); break;
                    case Glyph.Layers:
                        g.DrawPolygon(p, Layer); g.DrawLine(p, 2, 11, 10, 15); g.DrawLine(p, 10, 15, 18, 11); break;
                    case Glyph.Clock:
                        g.DrawEllipse(p, 2, 2, 16, 16); g.DrawLine(p, 10, 5, 10, 10); g.DrawLine(p, 10, 10, 14, 12); break;
                    case Glyph.Dot:
                        using (var b = new SolidBrush(ink)) g.FillEllipse(b, 4, 4, 12, 12); break;
                    case Glyph.Unknown:
                        g.DrawEllipse(p, 2, 2, 16, 16); g.DrawLine(p, 6, 10, 14, 10); break;
                    case Glyph.Check:
                        p.Width = 2.4f; g.DrawLine(p, 3, 10, 8, 15); g.DrawLine(p, 8, 15, 17, 5); break;
                    case Glyph.Refresh:
                        g.DrawArc(p, 3, 3, 14, 14, -35, 294); g.DrawLine(p, 16, 2, 16, 7); g.DrawLine(p, 16, 7, 11, 7); break;
                    case Glyph.Log:
                        g.DrawRectangle(p, 4, 2, 12, 16); g.DrawLine(p, 7, 7, 13, 7); g.DrawLine(p, 7, 11, 13, 11); break;
                    case Glyph.Forward:
                        g.DrawLine(p, 2, 10, 17, 10); g.DrawLine(p, 11, 4, 17, 10); g.DrawLine(p, 11, 16, 17, 10); break;
                    case Glyph.Warning:
                        g.DrawPolygon(p, Warning); g.DrawLine(p, 10, 8, 10, 11); g.DrawLine(p, 10, 14, 10, 14.2f); break;
                    case Glyph.Power:
                        g.DrawArc(p, 3, 3, 14, 14, -53, 286); g.DrawLine(p, 10, 2, 10, 10); break;
                    case Glyph.Info:
                        g.DrawEllipse(p, 2, 2, 16, 16); g.DrawLine(p, 10, 6, 10, 6.2f); g.DrawLine(p, 10, 9, 10, 14); break;
                }
            }
            g.Restore(state);
        }

        public static void Surface(Graphics g, Rectangle bounds, int radius, Color fill, Color edge, int stroke)
        {
            if (bounds.Width <= stroke || bounds.Height <= stroke) return;
            float x = bounds.X + stroke / 2f, y = bounds.Y + stroke / 2f;
            int w = bounds.Width - stroke, h = bounds.Height - stroke, d = Math.Min(2 * radius, Math.Min(w, h));
            var smoothing = g.SmoothingMode;
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            using (var path = new System.Drawing.Drawing2D.GraphicsPath())
            {
                path.AddArc(x, y, d, d, 180, 90); path.AddArc(x + w - d, y, d, d, 270, 90);
                path.AddArc(x + w - d, y + h - d, d, d, 0, 90); path.AddArc(x, y + h - d, d, d, 90, 90);
                path.CloseFigure();
                using (var brush = new SolidBrush(fill)) g.FillPath(brush, path);
                if (stroke > 0) using (var pen = new Pen(edge, stroke)) g.DrawPath(pen, path);
            }
            g.SmoothingMode = smoothing;
        }

        public static int TextWidth(Graphics g, string text, Font font)
        {
            return TextRenderer.MeasureText(g, text, font, Size.Empty,
                TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix).Width;
        }

        // A status capsule reports telemetry; a check marks the user's selection.
        public static int PaintStatus(Graphics g, string text, Font font, int right, int centerY, Color ink, Color fill, Glyph symbol)
        {
            int pad = Dpi.S(10), icon = Dpi.S(15), gap = Dpi.S(5);
            int w = TextWidth(g, text, font) + 2 * pad + icon + gap, h = font.Height + Dpi.S(9);
            var r = new Rectangle(right - w, centerY - h / 2, w, h);
            Surface(g, r, h, fill, fill, 0);
            DrawGlyph(g, symbol, ink, r.Left + pad, centerY, icon);
            r.X += pad + icon + gap; r.Width -= pad + icon + gap;
            TextRenderer.DrawText(g, text, font, r, ink, Line);
            return w;
        }

        public static int PaintSelection(Graphics g, Font font, int right, int centerY, Color ink)
        {
            const string label = "已选中";
            int text = TextWidth(g, label, font) + Dpi.S(2), icon = Dpi.S(17), width = text + icon + Dpi.S(4);
            DrawGlyph(g, Glyph.Check, ink, right - width, centerY, icon);
            TextRenderer.DrawText(g, label, font, new Rectangle(right - text, centerY - font.Height / 2, text, font.Height), ink, Line);
            return width;
        }
    }

    // 进程声明为 DPI aware 后字号自动放大，像素坐标要自己乘系数，
    // 否则高 DPI 下控件会挤在一起。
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
    }

    internal sealed class DesignMethodBadge : Control
    {
        public DesignMethodBadge()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.SupportsTransparentBackColor, true);
            Name = "DesignMethodBadge"; Text = "设计参考 · 阿里云 Playbook";
            AccessibleName = "设计参考：阿里云 Vibe Designing Playbook"; AccessibleRole = AccessibleRole.StaticText;
            TabStop = false; BackColor = Color.Transparent; ForeColor = Skin.InkSoft;
            Font = new Font(Skin.UiFont, 9f);
        }
        public override Size GetPreferredSize(Size proposedSize)
        {
            Size label = TextRenderer.MeasureText(Text, Font);
            return new Size(label.Width + Dpi.S(32), Math.Max(Dpi.S(36), label.Height + Dpi.S(12)));
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            e.Graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            var r = new Rectangle(1, 1, Math.Max(1, Width - 3), Math.Max(1, Height - 3));
            int d = r.Height;
            using (var path = new System.Drawing.Drawing2D.GraphicsPath())
            {
                path.AddArc(r.Left, r.Top, d, d, 90, 180);
                path.AddArc(r.Right - d, r.Top, d, d, 270, 180); path.CloseFigure();
                using (var brush = new SolidBrush(SystemInformation.HighContrast ? SystemColors.Window : Skin.Report)) e.Graphics.FillPath(brush, path);
            }
            TextRenderer.DrawText(e.Graphics, Text, Font, r, SystemInformation.HighContrast ? SystemColors.WindowText : ForeColor,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
        }
    }

    internal sealed partial class MainForm : Form
    {
        private Panel _pages;
        private Control[] _workspaceViews;
        private RadioButton[] _navigation;
        private Label _workspaceTitle, _workspaceNote;
        private readonly string[] _workspaceNames = { "会话总览", "桥接路由", "设置与诊断" };
        private readonly string[] _workspaceNotes = { "下方操作只影响所选会话。", "选卡仅预览。点击「切换」立即执行，结果见状态栏和日志。", "查看本机探测结果，管理登录自启和历史兼容。" };
        private Label _routeMeta;
        private string _probeTime;
        private readonly Func<Snapshot> _observe;
        private readonly Func<Target, Snapshot, Action<string>, Outcome> _switch;
        private Label _state;
        private Label _detail;
        private Label _startupStatus;
        private Button _startupToggle;
        private DesktopStartup _startup;
        private Button _refresh;
        private Button _restart;
        private CheckBox _history;
        private Label _historyNote;
        private Label _historyStatus;
        private readonly ToolTip _tips = new ToolTip();
        private readonly System.Windows.Forms.Timer _sessionTimer = new System.Windows.Forms.Timer();
        private ListView _sessions;
        private TextBox _sessionSearch;
        private Label _sessionTitle, _sessionIdentity, _sessionListStatus;
        private readonly Font _sessionMetaFont = new Font(Skin.UiFont, 9f);
        private FrontdeskSession _selectedSnapshot;
        private ChoiceStrip _frontendModel, _backendModel;
        private Button _normal, _front, _saveModels;
        private Label _actual, _receipt, _activity;
        private List<FrontdeskSession> _live = new List<FrontdeskSession>();
        private string _modelSelectionKey;
        private string _scanNotice, _selectedKey;
        private bool _scanning, _reconciling;
        private sealed class ModelDraft
        {
            public string Frontend, Backend;
            public bool FrontendDirty, BackendDirty;
        }
        private readonly Dictionary<string, ModelDraft> _modelDrafts = new Dictionary<string, ModelDraft>(StringComparer.Ordinal);
        // Receipts and drafts belong to a manifest, never to its current row index.
        private sealed class Receipt
        {
            public string Id;
            public bool Desired, Waiting, Models;
            public string Frontend, Backend;
            public readonly Stopwatch Age = new Stopwatch();
            public string Text;
            public Color Ink = Skin.InkSoft;
        }
        private readonly Dictionary<string, Receipt> _receipts = new Dictionary<string, Receipt>(StringComparer.Ordinal);
        private bool _historyUpdating;
        private bool _historySetting;
        private bool _historySaved;
        private string _historyConfigError;
        private volatile bool _busy;
        // 停、起、切换、重启进行中。这期间关窗会把后台线程一起带走，
        // 链路可能停在「旧的停了、新的没起」，所以要拦住关窗。
        private volatile bool _operation;
        private Snapshot _last;

        // 第二个实例按这个标题加进程号找已有窗口，见 Program.ActivateExisting。
        public const string WindowTitle = "omp 桥接";

        public MainForm() : this(Bridge.Probe) { }

        internal MainForm(Func<Snapshot> observe) : this(observe, null, Bridge.Switch) { }

        internal MainForm(Func<Snapshot> observe, Target launchReview) : this(observe, launchReview, Bridge.Switch) { }

        internal MainForm(Func<Snapshot> observe, Target launchReview, Func<Target, Snapshot, Action<string>, Outcome> switcher)
        {
            _observe = observe;
            _switch = switcher ?? Bridge.Switch;
            Text = WindowTitle;
            BackColor = Skin.Bg;
            Font = new Font(Skin.UiFont, 9f);
            AutoScaleMode = AutoScaleMode.None;   // 缩放自己算，见 Dpi.S
            StartPosition = FormStartPosition.CenterScreen;
            Rectangle area = Screen.FromPoint(Control.MousePosition).WorkingArea;
            Size fit = SizeFromClientSize(new Size(Dpi.S(800), Dpi.S(640)));
            MinimumSize = new Size(Math.Min(fit.Width, area.Width), Math.Min(fit.Height, area.Height));
            Size preferred = SizeFromClientSize(new Size(Dpi.S(1200), Dpi.S(800)));
            Size = new Size(Math.Min(preferred.Width, area.Width), Math.Min(preferred.Height, area.Height));

            try
            {
                string ico = Path.Combine(Config.AppRoot, @"assets\omp-bridge.ico");
                if (File.Exists(ico)) Icon = new Icon(ico);
            }
            catch { }
            BuildUi();
            FormClosing += OnFormClosing;
            Shown += delegate {
                _sessionTimer.Start(); ScanSessions();
                if (launchReview == null) Refresh_Click(null, null);
                else { LoadHistorySetting(); ReviewRoute(launchReview); }
            };
        }
        // Native controls retain keyboard behavior; dimensions follow the existing DPI scale.
        private static Padding Space(int all) { return new Padding(Dpi.S(all)); }
        private const int ActionHeight = 44;
        private const int ActionRow = 52;


        private static void WrapLabels(TableLayoutPanel layout)
        {
            layout.ClientSizeChanged += delegate
            {
                int width = Math.Max(1, layout.ClientSize.Width - layout.Padding.Horizontal);
                layout.SuspendLayout();
                foreach (Control child in layout.Controls)
                    if (child is Label && child.AutoSize)
                        child.MaximumSize = new Size(Math.Max(1, width - child.Margin.Horizontal), 0);
                layout.ResumeLayout(true);
            };
        }


        private static TableLayoutPanel Grid(string name, int columns, int rows)
        {
            TableLayoutPanel g = new TableLayoutPanel();
            g.Name = name;
            g.ColumnCount = columns; g.RowCount = rows;
            g.Dock = DockStyle.Fill; g.Margin = Padding.Empty;
            g.GrowStyle = TableLayoutPanelGrowStyle.FixedSize;
            return g;
        }

        private static void Col(TableLayoutPanel g, int width)
        {
            g.ColumnStyles.Add(width == 0 ? new ColumnStyle(SizeType.Percent, 100f)
                : new ColumnStyle(SizeType.Absolute, Dpi.S(width)));
        }

        private static void Row(TableLayoutPanel g, int height)
        {
            g.RowStyles.Add(height == 0 ? new RowStyle(SizeType.Percent, 100f)
                : new RowStyle(SizeType.Absolute, Dpi.S(height)));
        }

        private static Label Caption(string name, string text, Color ink)
        {
            return new Label { Name = name, Text = text, Dock = DockStyle.Fill, Margin = Padding.Empty,
                ForeColor = ink, TextAlign = ContentAlignment.MiddleLeft, AutoEllipsis = true, UseMnemonic = false };
        }

        private static Label Heading(string text)
        {
            Label label = Caption(null, text, Skin.Ink);
            label.Font = new Font(Skin.UiFont, 12f, FontStyle.Bold);
            label.MinimumSize = new Size(0, label.Font.Height + Dpi.S(4));
            return label;
        }

        private static Label WithIcon(Label label, Glyph symbol, Color ink)
        {
            label.Padding = new Padding(Dpi.S(25), 0, 0, 0);
            label.Paint += delegate(object sender, PaintEventArgs e) {
                int cy = label.TextAlign == ContentAlignment.TopLeft ? label.Font.Height / 2 : label.Height / 2;
                Skin.DrawGlyph(e.Graphics, symbol, SystemInformation.HighContrast ? label.ForeColor : ink, 0, cy, Dpi.S(18));
            };
            return label;
        }

        // Let the real ButtonBase keep its native focus, keyboard and pressed-state behavior.
        private static void ActionIcon(ButtonBase b, Glyph symbol)
        {
            b.Padding = new Padding(Dpi.S(24), 0, 0, 0);
            b.Paint += delegate(object sender, PaintEventArgs e) {
                int left = (b.ClientSize.Width - Skin.TextWidth(e.Graphics, b.Text, b.Font) - b.Padding.Left) / 2;
                Color ink = b.Enabled ? b.ForeColor : b.BackColor == Skin.Rail ? Skin.RailSoft : SystemColors.GrayText;
                Skin.DrawGlyph(e.Graphics, symbol, ink, Math.Max(Dpi.S(4), left), b.ClientSize.Height / 2, Dpi.S(17));
            };
        }

        // Let Button own pressing, focus, accessibility and activation. Only paint its face.
        private sealed class FlowButton : Button
        {
            internal Glyph? Symbol;
            internal bool Current;
            private bool hot;
            public FlowButton() { DoubleBuffered = true; ResizeRedraw = true; }
            protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); hot = true; Invalidate(); }
            protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); hot = false; Invalidate(); }
            protected override void OnPaint(PaintEventArgs e)
            {
                var g = e.Graphics;
                bool hc = SystemInformation.HighContrast;
                Color face = Enabled && hot ? (Capture ? FlatAppearance.MouseDownBackColor : FlatAppearance.MouseOverBackColor) : BackColor;
                Color ink = Enabled || Current ? ForeColor : BackColor == Skin.Rail ? Skin.RailSoft : Color.FromArgb(117,134,136);
                if (hc) {
                    face = Current || (Enabled && hot) ? SystemColors.Highlight : SystemColors.Control;
                    ink = face == SystemColors.Highlight ? SystemColors.HighlightText : Enabled ? SystemColors.ControlText : SystemColors.GrayText;
                }
                g.Clear(Parent.BackColor);
                var r = Rectangle.Inflate(ClientRectangle,-1,-1);
                if (face != Parent.BackColor || hc) Skin.Surface(g,r,Dpi.S(11),face,ink,hc ? 1 : 0);
                if (Symbol.HasValue) {
                    int indent = Padding.Left;
                    int x = Math.Max(Dpi.S(3), (Width - Skin.TextWidth(g, Text, Font) - indent) / 2);
                    Skin.DrawGlyph(g,Symbol.Value,ink,x,Height/2,Dpi.S(17));
                    r.X += indent; r.Width -= indent;
                }
                TextRenderer.DrawText(g,Text,Font,r,ink,Skin.Line | TextFormatFlags.HorizontalCenter);
                if (Focused && ShowFocusCues) ControlPaint.DrawFocusRectangle(g, Rectangle.Inflate(ClientRectangle,-5,-5),ink,face);
            }
        }

        private static Button ActionButton(string name, string text, Glyph? symbol = null, bool primary = false)
        {
            Button b = new FlowButton { Name = name, Text = text, Dock = DockStyle.Fill, Symbol = symbol,
                MinimumSize = new Size(Dpi.S(112), Dpi.S(ActionHeight)),
                Font = new Font(Skin.UiFont, 10.5f), Cursor = Cursors.Hand,
                FlatStyle = FlatStyle.Flat, BackColor = Skin.Card, ForeColor = Skin.Ink,
                UseVisualStyleBackColor = false, Margin = Space(4) };
            if (symbol.HasValue) b.Padding = new Padding(Dpi.S(24),0,0,0);
            b.FlatAppearance.BorderSize = 0;
            b.FlatAppearance.MouseOverBackColor = primary ? Color.FromArgb(4, 91, 83) : Skin.Hover;
            b.FlatAppearance.MouseDownBackColor = primary ? Color.FromArgb(5, 72, 66) : Skin.Tint;
            if (primary)
            {
                Action paint = delegate {
                    b.BackColor = b.Enabled ? Skin.Accent : Skin.Bg;
                    b.ForeColor = b.Enabled ? Color.White : Skin.InkSoft;
                };
                b.EnabledChanged += delegate { paint(); }; paint();
            }
            return b;
        }

        private void BuildUi()
        {
            var shell = Grid("ControllerShell", 2, 1); Col(shell, 168); Col(shell, 0); Row(shell, 0);
            var content = Grid("WorkspaceContent", 1, 3);
            Col(content, 0); Row(content, 80); Row(content, 0); Row(content, 36);
            content.Padding = new Padding(Dpi.S(16), 0, Dpi.S(16), 0); content.TabIndex = 1;
            content.Controls.Add(BuildHeader(), 0, 0);
            _pages = new Panel { Name = "WorkbenchPages", Dock = DockStyle.Fill, Margin = Padding.Empty, TabIndex = 0 };
            _workspaceViews = new Control[] { BuildModeArea(), BuildGatewayTargets(), BuildGatewayStatus() };
            for (int i = 0; i < _workspaceViews.Length; ++i)
            {
                _workspaceViews[i].Visible = false; _pages.Controls.Add(_workspaceViews[i]);
            }
            content.Controls.Add(_pages, 0, 1);
            _activity = Caption("ActivityStatus", "就绪。关闭窗口不会停止后台桥。", Skin.InkSoft);
            _activity.Padding = new Padding(Dpi.S(27), 0, 0, 0);
            _activity.Paint += delegate(object sender, PaintEventArgs e) {
                Glyph symbol = _activity.ForeColor == Skin.Green ? Glyph.Check : _activity.ForeColor == Skin.Red ? Glyph.Warning : Glyph.Info;
                Skin.DrawGlyph(e.Graphics, symbol, _activity.ForeColor, Dpi.S(5), _activity.Height / 2, Dpi.S(16));
            };
            content.Controls.Add(_activity, 0, 2);
            shell.Controls.Add(BuildNavigationRail(), 0, 0); shell.Controls.Add(content, 1, 0); Controls.Add(shell);
            _navigation[0].Checked = true;
            _sessionTimer.Interval = 1000;
            _sessionTimer.Tick += delegate { ScanSessions(); };
            FormClosed += delegate { _sessionTimer.Dispose(); _tips.Dispose(); _sessionMetaFont.Dispose(); };
            RenderMode();
        }

        private Control BuildNavigationRail()
        {
            var rail = Grid("NavigationRail", 1, 7); Col(rail, 0);
            Row(rail, 92); Row(rail, 52); Row(rail, 52); Row(rail, 52); Row(rail, 0);
            rail.RowStyles.Add(new RowStyle(SizeType.AutoSize)); Row(rail, 68);
            rail.BackColor = Skin.Rail; rail.Padding = Space(12); rail.TabIndex = 0;
            var identity = Grid("ControllerIdentity", 2, 2); Col(identity, 40); Col(identity, 0); Row(identity, 46); Row(identity, 0);
            var mark = new PictureBox { Name = "BridgeEmblem", Size = new Size(Dpi.S(32), Dpi.S(32)), Margin = Padding.Empty, Anchor = AnchorStyles.Left, TabStop = false };
            mark.Paint += delegate(object sender, PaintEventArgs e) { if (Icon != null) e.Graphics.DrawIcon(Icon, mark.ClientRectangle); };
            identity.Controls.Add(mark, 0, 0);
            var brand = Caption(null, "OMP 桥接", Skin.RailInk); brand.Font = new Font(Skin.UiFont, 12.5f, FontStyle.Bold);
            identity.Controls.Add(brand, 1, 0);
            var subtitle = Caption(null, "会话与网关控制器", Skin.RailSoft); subtitle.TextAlign = ContentAlignment.TopLeft;
            identity.Controls.Add(subtitle, 0, 1); identity.SetColumnSpan(subtitle, 2);
            rail.Controls.Add(identity, 0, 0);
            _navigation = new RadioButton[3];
            Glyph[] symbols = { Glyph.Conversation, Glyph.Route, Glyph.Settings };
            for (int i = 0; i < _navigation.Length; ++i)
            {
                int index = i;
                var button = new RadioButton { Name = "NavigateWorkspace" + i, Text = _workspaceNames[i],
                    AccessibleName = _workspaceNames[i], AccessibleDescription = "Alt+" + (i + 1), Appearance = Appearance.Button,
                    Dock = DockStyle.Fill, Margin = new Padding(0, Dpi.S(4), 0, Dpi.S(4)), FlatStyle = FlatStyle.Flat,
                    TextAlign = ContentAlignment.MiddleLeft, Padding = new Padding(Dpi.S(38), 0, 0, 0), Cursor = Cursors.Hand,
                    Font = new Font(Skin.UiFont, 10.5f, FontStyle.Bold), ForeColor = Skin.RailSoft, BackColor = Skin.Rail, TabIndex = i };
                button.FlatAppearance.BorderSize = 0;
                button.FlatAppearance.CheckedBackColor = Skin.RailSelected;
                button.FlatAppearance.MouseOverBackColor = Skin.RailHover;
                button.FlatAppearance.MouseDownBackColor = Skin.Accent;
                button.Paint += delegate(object sender, PaintEventArgs e) {
                    Color ink = button.Checked && !SystemInformation.HighContrast ? Skin.RailMarker : button.ForeColor;
                    if (button.Checked) using (var brush = new SolidBrush(ink))
                        e.Graphics.FillRectangle(brush, 0, Dpi.S(7), Dpi.S(3), button.Height - Dpi.S(14));
                    Skin.DrawGlyph(e.Graphics, symbols[index], ink, Dpi.S(12), button.Height / 2, Dpi.S(19));
                };
                _tips.SetToolTip(button, _workspaceNames[i] + "  ·  Alt+" + (i + 1));
                button.CheckedChanged += delegate { if (button.Checked) NavigateWorkspace(index); };
                _navigation[i] = button; rail.Controls.Add(button, 0, i + 1);
            }
            var status = Grid("RailBridgeStatus", 1, 5); status.AutoSize = true; status.AutoSizeMode = AutoSizeMode.GrowAndShrink;
            Col(status, 0); status.RowStyles.Add(new RowStyle(SizeType.AutoSize)); status.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            status.RowStyles.Add(new RowStyle(SizeType.AutoSize)); Row(status, ActionRow); Row(status, ActionRow);
            status.Padding = new Padding(0, Dpi.S(16), 0, 0);
            status.Paint += delegate(object sender, PaintEventArgs e) {
                using (var line = new Pen(Skin.RailSelected)) e.Graphics.DrawLine(line, 0, 0, status.Width, 0);
            };
            _routeMeta = WithIcon(WrappedCaption("RouteSampleTime", "最近探测\r\n尚未读取", Skin.RailSoft), Glyph.Clock, Skin.RailSoft);
            _state = WrappedCaption("GatewayState", "尚未探测", Skin.RailInk);
            _state.Font = new Font(Skin.UiFont, 10f, FontStyle.Bold); _state.Margin = new Padding(0, Dpi.S(8), 0, Dpi.S(8));
            status.Controls.Add(_routeMeta, 0, 0); status.Controls.Add(_state, 0, 1);
            var local = WrappedCaption("BridgeLocalEndpoint", Config.Endpoint, Skin.RailSoft);
            local.Margin = new Padding(0, 0, 0, Dpi.S(12)); status.Controls.Add(local, 0, 2);
            _refresh = ActionButton("RefreshGateway", "重新探测", Glyph.Refresh); _refresh.Click += Refresh_Click;
            RailAction(_refresh); _tips.SetToolTip(_refresh, "F5：只读本机监听与 /health，不切换或重启。");
            status.Controls.Add(_refresh, 0, 3);
            var log = ActionButton("ViewControllerLog", "查看日志", Glyph.Log); RailAction(log); log.Click += delegate { OpenLog(); };
            status.Controls.Add(log, 0, 4); WrapLabels(status); rail.Controls.Add(status, 0, 5);
            var note = Caption(null, "关闭此窗口\r\n不会停止后台桥", Skin.RailSoft); note.Padding = new Padding(0, Dpi.S(12), 0, 0);
            rail.Controls.Add(note, 0, 6); return rail;
        }

        private static void RailAction(Button button)
        {
            button.BackColor = Skin.Rail; button.ForeColor = Skin.RailInk;
            button.Margin = new Padding(0, Dpi.S(4), 0, Dpi.S(4));
            button.FlatAppearance.MouseOverBackColor = Skin.RailSelected;
            button.FlatAppearance.MouseDownBackColor = Skin.Accent;
        }

        private void NavigateWorkspace(int index)
        {
            _pages.SuspendLayout();
            for (int i = 0; i < _workspaceViews.Length; ++i)
            {
                _workspaceViews[i].Visible = i == index;
                _navigation[i].ForeColor = i == index ? Skin.RailInk : Skin.RailSoft;
                _navigation[i].AccessibleDescription = (i == index ? "当前工作区。" : "") + "Alt+" + (i + 1);
            }
            _workspaceViews[index].BringToFront(); _workspaceTitle.Text = _workspaceNames[index];
            _workspaceNote.Text = _workspaceNotes[index]; _pages.ResumeLayout(true);
        }

        // Both list workspaces reserve the matrix first. Its action sheet has one explicit,
        // width-measured document; a hidden page never measures children at zero width.
        private sealed class ActionDock : Panel
        {
            public readonly Panel Paper;
            private readonly TableLayoutPanel _page;
            private readonly int _row, _reserve;
            private Func<int, int> _arrange;
            private bool _queued;

            public ActionDock(TableLayoutPanel page, int row, int reserve, string name, string content, Color fill)
            {
                _page = page; _row = row; _reserve = reserve;
                Name = name; AutoScroll = true; Dock = DockStyle.Fill; TabIndex = 2;
                Margin = new Padding(0, Dpi.S(8), 0, 0); BackColor = fill;
                Paper = new Panel { Name = content, BackColor = fill, Margin = Padding.Empty };
                Controls.Add(Paper); page.Controls.Add(this, 0, row);
            }

            public void Bind(Func<int, int> arrange)
            {
                _arrange = arrange; Observe(Paper);
                _page.ClientSizeChanged += delegate { QueueFit(); };
                VisibleChanged += delegate { QueueFit(); }; HandleCreated += delegate { QueueFit(); };
                QueueFit();
            }

            private void Observe(Control c)
            {
                c.TextChanged += delegate { QueueFit(); }; c.FontChanged += delegate { QueueFit(); };
                c.VisibleChanged += delegate { QueueFit(); };
                foreach (Control child in c.Controls) Observe(child);
            }

            private void QueueFit()
            {
                if (_queued || !Visible || !IsHandleCreated || IsDisposed) return;
                _queued = true;
                BeginInvoke((MethodInvoker)delegate {
                    _queued = false;
                    if (IsDisposed || !Visible || _page.ClientSize.Width < Dpi.S(120)) return;
                    int w = _page.ClientSize.Width - _page.Padding.Horizontal - Margin.Horizontal;
                    int max = Math.Max(1, _page.ClientSize.Height - Dpi.S(_reserve) - Margin.Vertical);
                    int y = -AutoScrollPosition.Y;
                    int h = _arrange(w);
                    if (h > max) { w = Math.Max(1, w - SystemInformation.VerticalScrollBarWidth); h = _arrange(w); }
                    int rowHeight = Math.Min(max, h) + Margin.Vertical;
                    if ((int)_page.RowStyles[_row].Height != rowHeight) _page.RowStyles[_row].Height = rowHeight;
                    Size natural = new Size(w, h);
                    if (Paper.Size != natural) Paper.Size = natural;
                    if (AutoScrollMinSize.Height != h) AutoScrollMinSize = new Size(0, h);
                    y = Math.Max(0, Math.Min(y, h - ClientSize.Height));
                    if (-AutoScrollPosition.Y != y || AutoScrollPosition.X != 0) AutoScrollPosition = new Point(0, y);
                });
            }
        }

        private static Panel DockGroup(Control root, string name, Color fill)
        {
            var group = new Panel { Name = name, BackColor = fill, Margin = Padding.Empty };
            root.Controls.Add(group); return group;
        }

        private static Label DockLabel(Control root, string name, string text, Color ink, float points, bool bold)
        {
            var label = Caption(name, text, ink); label.Dock = DockStyle.None; label.AutoEllipsis = false;
            label.TextAlign = ContentAlignment.TopLeft;
            if (bold || points != 9f) label.Font = new Font(Skin.UiFont, points, bold ? FontStyle.Bold : FontStyle.Regular);
            root.Controls.Add(label); return label;
        }

        private static int PlaceText(Label label, int x, int y, int w)
        {
            if (!label.Visible || String.IsNullOrEmpty(label.Text)) { label.SetBounds(x, y, Math.Max(1, w), 0); return 0; }
            w = Math.Max(1, w);
            int h = TextRenderer.MeasureText(label.Text, label.Font, new Size(Math.Max(1, w - label.Padding.Horizontal), Int32.MaxValue),
                TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix | TextFormatFlags.TextBoxControl).Height + label.Padding.Vertical + Dpi.S(2);
            label.SetBounds(x, y, w, h); return h;
        }

        private TableLayoutPanel BuildHeader()
        {
            var method = new DesignMethodBadge { Anchor = AnchorStyles.Right, Margin = Padding.Empty };
            method.Size = method.GetPreferredSize(Size.Empty);
            var bar = Grid("WorkspaceHeader", 2, 1); Col(bar, 0);
            bar.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, method.Width + Dpi.S(12))); Row(bar, 0);
            var titles = Grid("WorkspaceHeading", 1, 2); Col(titles, 0); Row(titles, 0); Row(titles, 26);
            titles.Padding = new Padding(0, Dpi.S(12), 0, Dpi.S(8));
            _workspaceTitle = Caption("WorkspaceTitle", "会话总览", Skin.Ink);
            _workspaceTitle.Font = new Font(Skin.UiFont, 19f, FontStyle.Bold);
            _workspaceNote = Caption("WorkspaceScope", "", Skin.InkSoft);
            titles.Controls.Add(_workspaceTitle, 0, 0); titles.Controls.Add(_workspaceNote, 0, 1); bar.Controls.Add(titles, 0, 0);
            _tips.SetToolTip(method, "本轮交互参考阿里云设计中心 Vibe Designing Playbook；不是阿里云产品或认证。");
            bar.Controls.Add(method, 1, 0); return bar;
        }


        protected override bool ProcessCmdKey(ref Message msg, Keys keys)
        {
            if (keys == (Keys.Control | Keys.F))
            {
                _navigation[0].Checked = true; _sessionSearch.Focus(); _sessionSearch.SelectAll(); return true;
            }
            if (keys == Keys.F5) { Refresh_Click(this, EventArgs.Empty); return true; }
            if (keys == (Keys.Alt | Keys.D1) || keys == (Keys.Alt | Keys.D2) || keys == (Keys.Alt | Keys.D3))
            {
                int index = (int)(keys & Keys.KeyCode) - (int)Keys.D1;
                _navigation[index].Checked = true; _navigation[index].Focus(); return true;
            }
            return base.ProcessCmdKey(ref msg, keys);
        }

        private void MarkProbing()
        {
            _routeMeta.Text = _probeTime == null ? "正在探测本机入口…" : "正在重新探测…\r\n保留 " + _probeTime + " 快照";
        }

        private void SetRouteSnapshot(Snapshot s)
        {
            _probeTime = DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
            _routeMeta.Text = "最近探测  " + _probeTime;
            string destination;
            if (s.State == PortState.Free) destination = "端口空闲";
            else if (s.TableFailed) destination = "无法读取监听状态";
            else if (s.State != PortState.OurBridge || s.Which == null || s.Which != s.ScriptTarget) destination = "未确认占用者";
            else destination = s.Which.Label + (s.AxoConfigurationError == null ? "" : " · 配置异常");
            _state.Text = destination;
            _state.ForeColor = Skin.RailInk;
            _tips.SetToolTip(_state, _state.Text + "。这是最近一次探测，不代表模型请求已验证。");
        }

        private static Label WrappedCaption(string name, string text, Color ink)
        {
            Label label = Caption(name, text, ink);
            label.AutoSize = true; label.AutoEllipsis = false; label.TextAlign = ContentAlignment.TopLeft;
            label.Margin = new Padding(0, Dpi.S(2), 0, Dpi.S(4));
            return label;
        }

        private static string SessionTitle(FrontdeskSession session)
        {
            return string.IsNullOrWhiteSpace(session.SessionName) ? session.ProjectName : session.SessionName;
        }

        private static string SessionIdentity(FrontdeskSession session)
        {
            string id = session.SessionId ?? "未知";
            string shortId = id.Substring(0, Math.Min(8, id.Length));
            return SessionTitle(session) + "\r\n项目：" + (session.Cwd ?? session.ProjectName)
                + "\r\nPID " + session.Pid.ToString(CultureInfo.InvariantCulture) + "  ·  ID " + shortId + "\r\n完整 ID：" + id;
        }

        private FrontdeskSession SelectedSession()
        {
            FrontdeskSession selected = _sessions.SelectedItems.Count == 1 ? (FrontdeskSession)_sessions.SelectedItems[0].Tag : null;
            return selected == null || selected.StatusKey != _selectedKey ? null : LiveSession(_selectedKey);
        }

        private static readonly string[] ModelFamilies = { "any", "opus", "ds", "glm", "gpt", "kk", "mm" };
        private static readonly string[] Selectors = Array.ConvertAll(ModelFamilies, family => family + "/" + family);
        private static string FamilySelection(string selector)
        {
            if (selector == null) return null;
            if (selector == "@frontdesk") return "kk/kk";
            int effort = selector.LastIndexOf(':');
            return effort >= 0 ? selector.Substring(0, effort) : selector;
        }

        private ModelDraft DraftFor(FrontdeskSession session)
        {
            ModelDraft draft;
            if (!_modelDrafts.TryGetValue(session.StatusKey, out draft))
            {
                draft = new ModelDraft(); _modelDrafts.Add(session.StatusKey, draft);
            }
            if (!draft.FrontendDirty) draft.Frontend = FamilySelection(session.FrontendSelection ?? "kk/kk");
            if (!draft.BackendDirty) draft.Backend = FamilySelection(session.BackendModel ?? session.WorkingModel);
            return draft;
        }

        private void SaveModelDraft(bool frontend)
        {
            if (_modelSelectionKey == null || _modelSelectionKey != _selectedKey) return;
            ModelDraft draft;
            if (!_modelDrafts.TryGetValue(_modelSelectionKey, out draft)) return;
            if (frontend) { draft.Frontend = _frontendModel.Model; draft.FrontendDirty = true; }
            else { draft.Backend = _backendModel.Model; draft.BackendDirty = true; }
            FrontdeskSession session = SelectedSession();
            Receipt receipt;
            bool waiting = _receipts.TryGetValue(_modelSelectionKey, out receipt) && receipt.Waiting;
            _saveModels.Enabled = SessionFresh(session) && !session.Busy && session.ModelsReported && !waiting
                && _frontendModel.Model != null && _backendModel.Model != null;
        }

        private void PopulateModelSelectors(FrontdeskSession session)
        {
            _modelSelectionKey = session == null ? null : session.StatusKey;
            ModelDraft draft = session == null ? null : DraftFor(session);
            int available = 0;
            if (session != null && session.ModelsReported && session.Models != null)
                foreach (FrontdeskModelOption model in session.Models) {
                    int index = Array.IndexOf(Selectors, model.Selector);
                    if (index >= 0) available |= 1 << index;
                }
            _frontendModel.Bind(available, draft == null ? -1 : Array.IndexOf(Selectors, draft.Frontend));
            _backendModel.Bind(available, draft == null ? -1 : Array.IndexOf(Selectors, draft.Backend));
        }

        private void RequestModels()
        {
            FrontdeskSession session = SelectedSession();
            if (session == null) { RenderMode(); return; }
            if (!SessionFresh(session) || session.Busy || !session.ModelsReported)
            {
                RejectSessionRequest(session, !SessionFresh(session) ? "未提交：会话心跳过期，请等待新心跳。"
                    : session.Busy ? "未提交：会话正忙，请等待空闲；不会中断当前工作。"
                    : "未提交：请退出该OMP进程后重新启动并恢复原会话；/reload-plugins不会重载扩展。");
                return;
            }
            Receipt receipt;
            if (_receipts.TryGetValue(session.StatusKey, out receipt) && receipt.Waiting) return;
            ModelDraft draft = DraftFor(session);
            string frontend = draft.Frontend;
            string backend = draft.Backend;
            if (frontend == null || backend == null || _frontendModel.Model == null || _backendModel.Model == null)
            {
                RejectSessionRequest(session, "未提交：请选择目录中的前台模型和后台模型后再应用。");
                return;
            }
            receipt = new Receipt { Desired = session.Enabled, Models = true, Frontend = frontend, Backend = backend,
                Waiting = true, Text = "正在提交前台和后台模型选择…" };
            _receipts[session.StatusKey] = receipt; RenderMode();
            ThreadPool.QueueUserWorkItem(delegate
            {
                string id = null, error = null;
                bool sent;
                try { sent = FrontdeskControl.Send(session, session.Enabled, frontend, backend, out id, out error); }
                catch (Exception ex) { sent = false; error = "无法提交模型选择：" + ex.Message; }
                if (sent) receipt.Age.Start();
                PostUi(delegate
                {
                    receipt.Id = id; receipt.Waiting = sent;
                    receipt.Text = sent ? "模型选择已发送，等待所选会话回执…" : error;
                    receipt.Ink = sent ? Skin.InkSoft : Skin.Red;
                    CheckReceipts(); RenderMode(); ScanSessions();
                });
            });
        }

        private Button ModeButton(string name, string text, bool desired)
        {
            Button b = ActionButton(name, text);
            b.AccessibleName = desired ? "切到沟通前台" : "切回正常模式";
            b.Margin = Space(4);
            b.Enabled = false;
            b.Click += delegate { RequestMode(desired); };
            b.Leave += delegate { PostUi(RenderMode); };
            return b;
        }

        private void PostUi(MethodInvoker action)
        {
            try { if (!IsDisposed && IsHandleCreated) BeginInvoke((MethodInvoker)delegate { if (!IsDisposed) action(); }); }
            catch (InvalidOperationException) { /* Handle disposed during close. */ }
        }

        private void ShowActivity(string line)
        {
            ShowActivity(line, Skin.InkSoft);
        }

        private void ShowActivity(string line, Color ink)
        {
            _activity.ForeColor = ink;
            _activity.BackColor = ink == Skin.Green ? Skin.Positive : ink == Skin.Red ? Skin.Negative : Skin.Bg;
            _activity.Text = DateTime.Now.ToString("HH:mm:ss") + "  " + line;
            _tips.SetToolTip(_activity, line);
        }

        private void Log(string line)
        {
            ControllerLog.Append(line);
            if (InvokeRequired) PostUi(delegate { ShowActivity(line); });
            else if (!IsDisposed) ShowActivity(line);
        }

        private void OpenLog()
        {
            try
            {
                if (!File.Exists(Config.ControllerLogPath)) { ShowActivity("尚无控制器日志：" + Config.ControllerLogPath); return; }
                using (Process p = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "notepad.exe"),
                    "\"" + Config.ControllerLogPath + "\"") { UseShellExecute = true })) { }
            }
            catch (Exception ex) { ShowActivity("无法打开日志：" + ex.Message + "。文件位置：" + Config.ControllerLogPath); }
        }

        private void ScanSessions()
        {
            if (_scanning) return;
            _scanning = true;
            ThreadPool.QueueUserWorkItem(delegate
            {
                string notice;
                List<FrontdeskSession> live;
                try { live = FrontdeskControl.ReadSessions(out notice); }
                catch (Exception ex) { live = new List<FrontdeskSession>(); notice = "读取会话失败：" + ex.Message; }
                PostUi(delegate
                {
                    _scanning = false; _live = live; _scanNotice = notice;
                    CheckReceipts(); ReconcileChoices();
                });
            });
        }

        private FrontdeskSession LiveSession(string key)
        {
            foreach (FrontdeskSession s in _live) if (s.StatusKey == key) return s;
            return null;
        }

        private bool MatchesSessionSearch(FrontdeskSession session)
        {
            if ((_sessionStateFilter.SelectedIndex == 1 && session.Busy) || (_sessionStateFilter.SelectedIndex == 2 && !session.Busy)) return false;
            string query = _sessionSearch.Text.Trim();
            return query.Length == 0 || SessionTitle(session).IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0
                || session.ProjectName.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0
                || (session.Cwd ?? "").IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0
                || session.Pid.ToString(CultureInfo.InvariantCulture).IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0
                || (session.SessionId ?? "").IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        [DllImport("user32.dll", EntryPoint = "SendMessageW")]
        private static extern IntPtr SendListMessage(IntPtr handle, int message, IntPtr wParam, IntPtr lParam);

        private void RestoreMatrixScroll(ListViewItem previous, int previousIndex)
        {
            int count = _sessions.Items.Count;
            if (!_sessions.IsHandleCreated || count == 0) return;
            int anchor = previous != null && previous.ListView == _sessions ? previous.Index : Math.Min(previousIndex, count - 1);
            int first = SendListMessage(_sessions.Handle, 0x1027, IntPtr.Zero, IntPtr.Zero).ToInt32(); // LVM_GETTOPINDEX
            // After filtering a scrolled list, the native origin may temporarily be past
            // the final row. WinForms' TopItem setter dereferences a missing top item here.
            if (first < 0 || first >= count || (anchor == 0 && first != 0))
            {
                SendListMessage(_sessions.Handle, 0x0115, new IntPtr(6), IntPtr.Zero); // WM_VSCROLL, SB_TOP
                first = SendListMessage(_sessions.Handle, 0x1027, IntPtr.Zero, IntPtr.Zero).ToInt32();
            }
            if (anchor != first)
            {
                int height = _sessions.GetItemRect(anchor).Height;
                SendListMessage(_sessions.Handle, 0x1014, IntPtr.Zero, new IntPtr((anchor - first) * height)); // LVM_SCROLL (pixels)
            }
        }

        private void ReconcileChoices()
        {
            ListViewItem top = _sessions.IsHandleCreated && _sessions.Items.Count > 0 ? _sessions.TopItem : null;
            int oldTop = top == null ? 0 : top.Index;
            // ListView.BeginUpdate batches inserts by appending them when it flushes.
            // A filtered matrix needs insertion at an exact position, not end-of-list batching.
            _reconciling = true;
            try
            {
                // Status files are read in ordinal key order. Merge the existing sorted rows
                // in place; a heartbeat never needs to rebuild or sort the list.
                int position = 0;
                foreach (FrontdeskSession fresh in _live)
                {
                    if (!MatchesSessionSearch(fresh)) continue;
                    ListViewItem row = position < _sessions.Items.Count ? _sessions.Items[position] : null;
                    while (row != null && StringComparer.Ordinal.Compare(row.Name, fresh.StatusKey) < 0)
                    {
                        _sessions.Items.RemoveAt(position);
                        row = position < _sessions.Items.Count ? _sessions.Items[position] : null;
                    }
                    if (row == null || row.Name != fresh.StatusKey)
                    {
                        row = new ListViewItem { Name = fresh.StatusKey };
                        _sessions.Items.Insert(position, row);
                    }
                    FrontdeskSession prior = row.Tag as FrontdeskSession;
                    row.Tag = fresh;
                    if (prior == null || prior.SessionName != fresh.SessionName || prior.Cwd != fresh.Cwd || prior.Busy != fresh.Busy || prior.Enabled != fresh.Enabled || prior.FrontendModel != fresh.FrontendModel)
                    {
                        // Also expose the visible facts as the native list item's accessible name.
                        row.Text = SessionTitle(fresh) + "，" + fresh.ProjectName + "，" + (fresh.Busy ? "忙碌" : "空闲") + "，" + fresh.ModeText + "，模型 " + (fresh.FrontendModel ?? "未知");
                        _sessions.Invalidate(row.Bounds);
                    }
                    string identity = SessionIdentity(fresh); if (row.ToolTipText != identity) row.ToolTipText = identity;
                    bool select = fresh.StatusKey == _selectedKey;
                    if (row.Selected != select) row.Selected = select;
                    ++position;
                }
                while (_sessions.Items.Count > position) _sessions.Items.RemoveAt(_sessions.Items.Count - 1);
                RestoreMatrixScroll(top, oldTop);
            }
            finally { _reconciling = false; }
            _sessionListStatus.Text = _live.Count == 0 ? "无可用会话" : "显示 " + _sessions.Items.Count.ToString(CultureInfo.InvariantCulture) + " / " + _live.Count.ToString(CultureInfo.InvariantCulture);
            _tips.SetToolTip(_sessionListStatus, _scanNotice ?? _sessionListStatus.Text);
            RenderMode();
        }


        private void CheckReceipts()
        {
            foreach (KeyValuePair<string, Receipt> item in _receipts)
            {
                Receipt r = item.Value;
                if (!r.Waiting || r.Id == null) continue;
                FrontdeskSession s = LiveSession(item.Key);
                if (s != null && r.Id == s.LastCommandId)
                {
                    bool ok = s.LastCommandOk && SessionFresh(s) && !s.Busy && r.Desired == s.Enabled
                        && (!r.Models || (string.Equals(r.Frontend, FamilySelection(s.FrontendSelection), StringComparison.Ordinal)
                            && string.Equals(r.Backend, FamilySelection(s.BackendModel), StringComparison.Ordinal)));
                    r.Text = ok ? (r.Models ? "已完成：模型选择已回读（" + s.UpdatedText + "）。"
                        : "已完成：会话回读为" + s.ModeText + "（" + s.UpdatedText + "）。")
                        : (s.LastCommandOk ? (s.Busy ? "回执已到，但会话正忙；未确认本次操作完成，请核对 /front status。"
                            : "回执与当前模式或模型选择不一致，请按实际状态核对。")
                            : "会话拒绝：" + (s.LastCommandMessage ?? "未提供原因，请在该会话查看 /front status。"));
                    r.Ink = ok ? Skin.Green : Skin.Red;
                    ModelDraft draft;
                    if (ok && r.Models && _modelDrafts.TryGetValue(item.Key, out draft))
                    {
                        if (draft.Frontend == r.Frontend) draft.FrontendDirty = false;
                        if (draft.Backend == r.Backend) draft.BackendDirty = false;
                    }
                }
                else if (r.Age.Elapsed.TotalSeconds >= 10)
                {
                    r.Text = "回执未知：10 秒内未收到匹配回执。请核对该会话的 /front status；不会自动重发。";
                    r.Ink = Skin.Red;
                }
                else continue;
                r.Waiting = false;
                r.Age.Stop();
            }
        }

        private static bool SessionFresh(FrontdeskSession session)
        {
            if (session == null) return false;
            double age = (DateTime.UtcNow - session.UpdatedAtUtc).TotalSeconds;
            return age >= -2 && age <= 10;
        }

        private void RejectSessionRequest(FrontdeskSession session, string text)
        {
            Receipt pending;
            if (_receipts.TryGetValue(session.StatusKey, out pending) && pending.Waiting) return;
            _receipts[session.StatusKey] = new Receipt { Text = text, Ink = Skin.Red };
            RenderMode();
        }


        // Disabling a focused native button moves keyboard focus. Defer that visual change until Leave;
        // RequestMode still checks busy/current state at activation and again from disk before publication.
        private static void SetModeAvailable(Button b, bool allowed) { b.Enabled = allowed || b.Focused; }

        private void RequestMode(bool desired)
        {
            FrontdeskSession s = SelectedSession();
            if (s == null) { RenderMode(); return; }
            if (!SessionFresh(s) || s.Busy)
            {
                RejectSessionRequest(s, !SessionFresh(s) ? "未提交：会话心跳过期，请等待新心跳。"
                    : "未提交：会话正忙，请等待空闲；不会中断当前工作。");
                return;
            }
            if (s.Enabled == desired) { RenderMode(); return; }
            Receipt r;
            if (_receipts.TryGetValue(s.StatusKey, out r) && r.Waiting) return;
            r = new Receipt { Desired = desired, Models = false, Waiting = true, Text = "正在向所选会话提交请求…" };
            _receipts[s.StatusKey] = r; RenderMode();
            ThreadPool.QueueUserWorkItem(delegate
            {
                string id = null, error = null;
                bool sent;
                try { sent = FrontdeskControl.Send(s, desired, null, null, out id, out error); }
                catch (Exception ex) { sent = false; error = "无法提交：" + ex.Message; }
                if (sent) r.Age.Start();  // 从写入端返回起计时。
                PostUi(delegate
                {
                    r.Id = id; r.Waiting = sent;
                    r.Text = sent ? "已发送，等待所选会话回执…" : error;
                    r.Ink = sent ? Skin.InkSoft : Skin.Red;
                    CheckReceipts(); RenderMode(); ScanSessions();
                });
            });
        }

        private void OnFormClosing(object sender, FormClosingEventArgs e)
        {
            if (!_operation || e.CloseReason == CloseReason.WindowsShutDown) return;
            e.Cancel = true;
            MessageBox.Show(this, "正在停止、启动或切换桥，现在关窗会把这一步中途掐断，"
                + "链路可能停在没有桥的状态。\r\n\r\n请等底部显示操作结果后再关；详情可从「查看日志」打开。",
                "omp 桥接", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }

        private void LoadHistorySetting()
        {
            _historyUpdating = true;
            try
            {
                _historySetting = FeatureSettings.ReadHistoryCompatibility();
                _historyConfigError = null;
            }
            catch (Exception ex) { _historyConfigError = "读取功能设置失败: " + ex.Message; }
            finally
            {
                _history.Checked = _historySetting;
                _historyUpdating = false;
            }
        }

        private void History_Changed(object sender, EventArgs e)
        {
            if (_historyUpdating || _busy || (_last != null && _last.Which != null && _last.Which.IsAxo)) return;
            try
            {
                FeatureSettings.SaveHistoryCompatibility(_history.Checked);
                _historySetting = _history.Checked;
                _historySaved = true;
                Log("旧对话兼容设置已保存: " + (_historySetting ? "开启" : "关闭") + ", 仅重新探测, 不重启桥。");
                Refresh_Click(null, null);
            }
            catch (Exception ex)
            {
                _historyUpdating = true;
                _history.Checked = _historySetting;
                _historyUpdating = false;
                _historyStatus.Text = "保存失败, 开关已恢复。";
                _historyStatus.ForeColor = Skin.Red;
                MessageBox.Show(this, "保存旧对话兼容设置失败: " + ex.Message,
                    "omp 桥接", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        private void Refresh_Click(object sender, EventArgs e)
        {
            if (_busy) return;
            LoadHistorySetting();
            SetBusy(true);
            MarkProbing();
            _historyStatus.Text = (_historySaved ? "设置已保存, " : "") + "正在核对当前桥的实际状态...";
            _historyStatus.ForeColor = Skin.InkSoft;
            Thread th = new Thread(delegate()
            {
                Snapshot s = _observe();
                PostUi(delegate { Render(s); SetBusy(false); });
            });
            th.IsBackground = true;
            th.Start();
        }

        private void RenderHistory(Snapshot s)
        {
            _historyStatus.ForeColor = Skin.InkSoft;
            bool axo = s.Which != null && s.Which.IsAxo;
            _historyUpdating = true;
            _history.Checked = !axo && _historySetting;
            _historyUpdating = false;
            _history.Text = axo ? "旧对话兼容（由 axo 渠道管理）" : "旧对话兼容";
            _historyNote.Text = axo
                ? "历史兼容由实际命中的 axo 渠道处理；入口桥不提前清洗对话。"
                : "移除不兼容的历史推理，保留正文与工具配对。影响经过桥的所有模型；新版桥仅对后续请求生效，不自动重启。";
            if (axo)
            {
                _historyStatus.Text = s.AxoConfigurationError != null
                    ? "axo 配置检查失败，请修复后重新探测：" + s.AxoConfigurationError
                    : "桥全局开关不适用于 axo；请在 axo 各渠道配置历史兼容。AxonHub 与 Octopus 的开关设置保持不变。";
                _historyStatus.ForeColor = s.AxoConfigurationError != null ? Skin.Red : Skin.InkSoft;
                return;
            }
            string setting = "设置为" + (_historySetting ? "开启" : "关闭") + ". ";
            if (_historyConfigError != null)
            {
                _historyStatus.Text = _historyConfigError;
                _historyStatus.ForeColor = Skin.Red;
            }
            else if (s.State != PortState.OurBridge)
                _historyStatus.Text = (_historySaved ? "设置已保存. " : "") + setting
                    + "没有认得出的桥应答, 无法确认生效;不会自动启动或重启桥。";
            else if (s.HistoryFilterVersion < 1)
                _historyStatus.Text = (_historySaved ? "设置已保存, " : setting)
                    + "当前桥未加载此功能,需手动重启当前桥。";
            else if (s.HistoryCompatibilityError != null || !s.HistoryCompatibility.HasValue)
            {
                _historyStatus.Text = setting + (s.HistoryCompatibilityError != null
                        ? s.HistoryCompatibilityError : "当前桥功能状态异常。")
                    + " 请检查共享设置文件后重新探测。";
                _historyStatus.ForeColor = Skin.Red;
            }
            else
            {
                string actual = s.HistoryCompatibility.Value ? "当前已开启" : "当前已关闭";
                if (s.HistoryCompatibility.Value == _historySetting)
                {
                    _historyStatus.Text = actual + ". 对后续请求生效, 本轮思考档位不变。";
                    _historyStatus.ForeColor = Skin.Green;
                }
                else
                {
                    _historyStatus.Text = (_historySaved ? "设置已保存, " : "") + setting + actual
                        + ". 状态不一致, 请重新探测并核对桥脚本目录。";
                    _historyStatus.ForeColor = Skin.Red;
                }
            }
        }


        // 点按钮时先在后台重新探测，不卡界面，再回到界面线程决定下一步。
        private void ProbeThen(Action<Snapshot> next)
        {
            SetBusy(true);
            MarkProbing();
            Thread th = new Thread(delegate()
            {
                Snapshot s = _observe();
                try
                {
                    BeginInvoke((MethodInvoker)delegate
                    {
                        Render(s);
                        SetBusy(false);
                        next(s);
                    });
                }
                catch (InvalidOperationException) { /* 窗口已关 */ }
            });
            th.IsBackground = true;
            th.Start();
        }

        // A shortcut requests the same human-reviewed operation as the route card.
        // No command-line option authorizes stopping or starting a listener.
        internal void ReviewRoute(Target target)
        {
            if (target == null || _busy || _operation || !Enabled) return;
            _navigation[1].Checked = true;
            foreach (TargetCard card in _gatewayCards)
                if (card.Tag == target) { card.Checked = true; break; }
            if (_previewTarget == target) StartSwitchRequest(target, true);
        }

        private bool _routeReviewPosted;
        protected override void WndProc(ref Message m)
        {
            if (Program.ReviewMessage != 0 && m.Msg == Program.ReviewMessage && m.LParam == IntPtr.Zero)
            {
                Target t = m.WParam == (IntPtr)1 ? Config.ById("axo") : m.WParam == (IntPtr)2 ? Config.ById("axonhub") : null;
                if (t == null) { m.Result = IntPtr.Zero; return; }
                if (_routeReviewPosted || _busy || _operation || !Enabled || !Program.WindowAcceptsInput(Handle) || IsDisposed || Disposing)
                { m.Result = (IntPtr)2; return; }
                _routeReviewPosted = true;
                BeginInvoke((MethodInvoker)delegate {
                    _routeReviewPosted = false;
                    if (!IsDisposed && Program.WindowAcceptsInput(Handle)) ReviewRoute(t);
                });
                m.Result = (IntPtr)1;
                return;
            }
            base.WndProc(ref m);
        }

        private void Switch_Click(object sender, EventArgs e)
        {
            Target t = (Target)((Button)sender).Tag;
            StartSwitchRequest(t, false);
        }

        private void StartSwitchRequest(Target t, bool requireConfirm)
        {
            if (_busy || t == null) return;
            ProbeThen(delegate(Snapshot now)
            {
                if (_previewTarget != t)
                {
                    ShowActivity("目标选择已变化；未切换。请核对新的目标。");
                    return;
                }
                if (now.State != PortState.Free)
                {
                    string refuse = now.StopRefusal();
                    if (refuse != null)
                    {
                        ShowActivity("切换失败：" + refuse, Skin.Red);
                        MessageBox.Show(this, refuse + "\r\n\r\n没有停止任何进程。请先按日志和实际 PID 排查。",
                            "无法安全切换", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                        return;
                    }
                }
                if (now.State == PortState.OurBridge && now.Which == t && now.ScriptTarget == t)
                {
                    ShowActivity("未切换：" + t.Label + " 已是当前上游。如需重启，请使用重启操作。");
                    return;
                }
                if (requireConfirm) ConfirmSwitch(t, now, false);
                else ExecuteSwitch(t, now, false);
            });
        }

        private void Restart_Click(object sender, EventArgs e)
        {
            if (_busy) return;
            ProbeThen(delegate(Snapshot now)
            {
                string refuse = now.RestartRefusal();
                if (refuse != null)
                {
                    MessageBox.Show(this, refuse + "\r\n\r\n没有停止任何进程。请重新探测。",
                        "无法安全重启", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }
                ConfirmSwitch(now.ScriptTarget, now, true);
            });
        }

        private void ConfirmSwitch(Target t, Snapshot now, bool restarting)
        {
            // 在途数只是快照；停桥可能中断转发，所以由人拍板，默认取消。
            StringBuilder ask = new StringBuilder();
            ask.Append(now.StopWarning()).Append("\r\n\r\n");
            if (restarting)
                ask.Append("重新启动当前桥 ").Append(t.Label).Append("。\r\n")
                    .Append("上游保持 ").Append(t.Upstream).Append(", 不会切换到另一座桥。\r\n\r\n");
            else
                ask.Append("要把桥切成 ").Append(t.Label).Append("（上游 ")
                    .Append(t.Upstream).Append("）。\r\n\r\n");
            if (now.State == PortState.OurBridge)
            {
                ask.Append("这会先停掉现在的 ");
                ask.Append(now.Which != null ? now.Which.Label : "桥");
                ask.Append("（pid ").Append(now.ListenerPid.ToString(CultureInfo.InvariantCulture))
                   .Append("）。\r\n\r\n");
            }
            ask.Append(t.IsAxo
                ? "确认后先编译目标脚本，并只读检查目标配置与 Key；不通过就什么都不停。\r\n桥全局历史开关在 axo 下禁用，历史兼容由实际渠道管理，桥不提前清洗或改写身份。\r\n\r\n"
                : "确认后先编译检查目标脚本与共用模块，不通过就什么都不停。\r\n\r\n");
            if (t.IsAxoCopy)
                ask.Append("临时副本只使用 D:/APP/axo-copy/runtime 下的独立数据库与配置，不同步原版，也不自动回切。\r\n"
                    + "停止现有桥前还会确认 18893 已监听、/health 报 healthy 且构建属于 axo；副本未就绪就什么都不停。\r\n"
                    + "本控制器不启动或停止原版/副本网关。\r\n\r\n");
            if (t.IsAxoServerDev)
                ask.Append("固定使用 https://gateway.example.invalid 的公网模型入口（TLS 校验证书，不跟随重定向）；普通服务 Key 由本机当前 Windows 用户 DPAPI 加密保存，并仅经匿名 stdin 交给桥，不进命令行或日志。不会连接 18894 管理隧道，不会在确认前向服务器发送模型请求。\r\nAXO 服务器开发版只使用服务器自己的路由与渠道配置，不更改本机模型配置、桥默认值或身份处理。\r\n\r\n");
            ask.Append("继续吗？");

            string operation = restarting ? "重启" : "切换";
            if (MessageBox.Show(this, ask.ToString(), restarting ? "确认重新启动当前桥" : "确认切换桥接",
                    MessageBoxButtons.OKCancel, MessageBoxIcon.Warning,
                    MessageBoxDefaultButton.Button2) != DialogResult.OK)
            {
                ShowActivity("已取消" + operation + "，未停止或启动任何进程。");
                return;
            }
            ExecuteSwitch(t, now, restarting);
        }

        private void ExecuteSwitch(Target t, Snapshot now, bool restarting)
        {
            string operation = restarting ? "重启" : "切换";
            _operation = true;
            SetBusy(true);
            _routeMeta.Text = "正在" + operation + "…\r\n保留 " + _probeTime + " 快照";
            ShowActivity(restarting ? ("正在重启：" + t.Label + "…") : ("正在切换到 " + t.Label + "…"));
            Thread th = new Thread(delegate()
            {
                Outcome result;
                try
                {
                    // 停止前重新核对；状态变了就取消，不按旧快照的 PID 停。
                    Snapshot current = _observe();
                    string changed = Changed(now, current, restarting);
                    if (changed != null)
                    {
                        Log(changed);
                        result = Outcome.Fail(changed);
                    }
                    else result = _switch(t, current, Log);
                }
                catch (Exception ex)
                {
                    Log(operation + "中途出错：" + ex.Message);
                    result = Outcome.Fail(operation + "中途出错：" + ex.Message);
                }
                ControllerLog.Append(result.LogLine("GUI " + operation + " " + t.Id));
                Snapshot after = _observe();
                try
                {
                    BeginInvoke((MethodInvoker)delegate
                    {
                        _operation = false;
                        Render(after);
                        SetBusy(false);
                        if (result.Ok)
                        {
                            ShowActivity(operation + "成功：" + t.Label, Skin.Green);
                        }
                        else
                        {
                            ShowActivity(operation + "失败：" + result.Result + "。可查看日志。", Skin.Red);
                            string errorBody = !string.IsNullOrEmpty(result.Detail) ? result.Detail : result.Result;
                            MessageBox.Show(this, errorBody, "omp 桥接", MessageBoxButtons.OK, MessageBoxIcon.Error);
                        }
                    });
                }
                catch (InvalidOperationException) { _operation = false; }
            });
            th.IsBackground = true;
            th.Start();
        }

        // 确认框前后两次快照对不上就取消，返回给人看的原因；一致返回 null。
        private static string Changed(Snapshot before, Snapshot current, bool restarting)
        {
            if (restarting)
            {
                string refuse = current.RestartRefusal();
                if (refuse != null) return "已取消重启，没有停止任何进程：" + refuse;
            }
            if (current.State != before.State || current.ListenerPid != before.ListenerPid
                    || current.Pid != before.Pid || current.ScriptTarget != before.ScriptTarget
                    || !string.Equals(current.CommandLine, before.CommandLine, StringComparison.Ordinal))
                return "当前桥状态已变化，已取消" + (restarting ? "重启" : "切换")
                     + "，没有停止任何进程。请重新探测后再试。";
            return null;
        }
    }

    // 往真控制台写 UTF-16。本机控制台代码页是 936，按 UTF-8 写字节中文会乱码；
    // 只在 OpenConsoleOut 确认句柄真是控制台时使用，重定向时照旧写 UTF-8。
    internal sealed class ConsoleWriter : TextWriter
    {
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool WriteConsoleW(IntPtr handle, string text, int length,
            out int written, IntPtr reserved);

        private readonly IntPtr _handle;

        public ConsoleWriter(IntPtr handle) { _handle = handle; }

        public override Encoding Encoding { get { return Encoding.Unicode; } }

        public override void Write(char value) { Write(value.ToString()); }

        public override void Write(char[] buffer, int index, int count)
        {
            Write(new string(buffer, index, count));
        }

        public override void Write(string value)
        {
            if (string.IsNullOrEmpty(value)) return;
            int written;
            WriteConsoleW(_handle, value, value.Length, out written, IntPtr.Zero);
        }

        public override void WriteLine(string value) { Write(value + NewLine); }
    }

    internal static class Program
    {
        [DllImport("user32.dll")]
        private static extern bool SetProcessDPIAware();

        // winexe 没有自己的控制台。--status 要能被 shell 看见，
        // 就得先蹭上父进程那个。
        [DllImport("kernel32.dll")]
        private static extern bool AttachConsole(int pid);
        private const int ATTACH_PARENT_PROCESS = -1;

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr GetStdHandle(int which);
        private const int STD_OUTPUT_HANDLE = -11;

        [DllImport("kernel32.dll")]
        private static extern bool GetConsoleMode(IntPtr handle, out int mode);

        private delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr param);
        [DllImport("user32.dll")]
        private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr param);
        [DllImport("user32.dll")]
        private static extern int GetWindowThreadProcessId(IntPtr hwnd, out int pid);
        [DllImport("user32.dll")]
        private static extern bool IsWindowVisible(IntPtr hwnd);
        [DllImport("user32.dll")]
        private static extern IntPtr GetWindow(IntPtr hwnd, int cmd);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetWindowTextW(IntPtr hwnd, StringBuilder text, int max);
        [DllImport("user32.dll")]
        private static extern bool IsIconic(IntPtr hwnd);
        [DllImport("user32.dll")]
        private static extern bool ShowWindow(IntPtr hwnd, int cmd);
        [DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(IntPtr hwnd);
        private const int GW_OWNER = 4;
        private const int SW_RESTORE = 9;

        // 同一会话只开一个窗口：两个窗口能同时点切换，各停各的。
        private const string GuiMutexName = @"Local\omp-bridge-selector-gui";

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern uint RegisterWindowMessage(string name);
        internal static readonly int ReviewMessage = (int)RegisterWindowMessage("OMP.Bridge.LocalRouteReview.v1");
        [DllImport("user32.dll", EntryPoint = "IsWindowEnabled")]
        internal static extern bool WindowAcceptsInput(IntPtr hwnd);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr SendMessageTimeout(IntPtr hwnd, int msg, IntPtr wp, IntPtr lp, uint flags, uint timeout, out IntPtr result);
        internal static Target ReviewTarget(string[] args)
        {
            if (args.Length != 2 || !String.Equals(args[0], "--confirm-route", StringComparison.OrdinalIgnoreCase)) return null;
            Target t = Config.ById(args[1]);
            return t != null && (t.Id == "axo" || t.Id == "axonhub") ? t : null;
        }

        [STAThread]
        private static int Main(string[] args)
        {
            try
            {
                Target review = ReviewTarget(args);
                if (args.Length > 0 && review == null)
                {
                    string a0 = args[0].ToLowerInvariant();
                    if (a0 == "--status") return CmdStatus();
                    if (a0 == "--ensure")
                    {
                        if (args.Length < 2)
                        {
                            ControllerLog.Append(Outcome.Fail("缺少桥名").LogLine("--ensure") + " | ensure 退出码=2");
                            return CmdEnsureUsage();
                        }
                        return CmdEnsure(args[1]);
                    }
                    return CmdEnsureUsage();
                }

                bool fresh;
                using (Mutex mutex = new Mutex(true, GuiMutexName, out fresh))
                {
                    if (!fresh)
                    {
                        // A busy or older controller never queues an unattended switch.
                        ActivateExisting(review);
                        return 0;
                    }
                    try { SetProcessDPIAware(); } catch { }
                    Dpi.Init();
                    Application.EnableVisualStyles();
                    Application.SetCompatibleTextRenderingDefault(false);
                    Application.ThreadException += delegate(object s, ThreadExceptionEventArgs e)
                    {
                        ReportCrash(e.Exception);
                    };
                    AppDomain.CurrentDomain.UnhandledException += delegate(object s, UnhandledExceptionEventArgs e)
                    {
                        ReportCrash(e.ExceptionObject as Exception);
                    };
                    Application.Run(new MainForm(Bridge.Probe, review));
                    return 0;
                }
            }
            catch (Exception ex)
            {
                ReportCrash(ex);
                return 1;
            }
        }

        // 按进程认窗口，不只按标题：找另一个同名进程拥有的、可见的、标题是本窗口的
        // 顶层窗口。只认进程不够：输入法会在本进程里建可见的无主顶层窗口
        // （UAC_InputIndicatorOverlayWnd），按 Z 序排在最小化的主窗口前面。
        // 只有最小化时才 SW_RESTORE，否则最大化的窗口会被还原成普通大小。
        private static void ActivateExisting(Target review)
        {
            int self;
            string name;
            using (Process me = Process.GetCurrentProcess())
            {
                self = me.Id;
                name = me.ProcessName;
            }
            Process[] peers = Process.GetProcessesByName(name);
            try
            {
                foreach (Process p in peers)
                {
                    if (p.Id == self) continue;
                    IntPtr hwnd = FindTopWindow(p.Id);
                    if (hwnd == IntPtr.Zero) continue;
                    if (IsIconic(hwnd)) ShowWindow(hwnd, SW_RESTORE);
                    SetForegroundWindow(hwnd);
                    if (review != null && WindowAcceptsInput(hwnd))
                    {
                        IntPtr accepted = IntPtr.Zero;
                        if (ReviewMessage == 0 || SendMessageTimeout(hwnd, ReviewMessage, (IntPtr)(review.Id == "axo" ? 1 : 2), IntPtr.Zero, 2, 500, out accepted) == IntPtr.Zero || accepted == IntPtr.Zero)
                            MessageBox.Show("已有窗口未接收目标：" + review.Label + "。请在该窗口核对目标，或关闭控制器窗口后重新打开快捷方式。关闭控制器不会停止桥。", "未提交切换", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    }
                    return;
                }
            }
            finally
            {
                foreach (Process p in peers) p.Dispose();
            }
        }

        private static IntPtr FindTopWindow(int pid)
        {
            IntPtr found = IntPtr.Zero;
            StringBuilder title = new StringBuilder(64);
            EnumWindowsProc callback = delegate(IntPtr hwnd, IntPtr param)
            {
                int owner;
                GetWindowThreadProcessId(hwnd, out owner);
                if (owner != pid || !IsWindowVisible(hwnd) || GetWindow(hwnd, GW_OWNER) != IntPtr.Zero)
                    return true;
                title.Length = 0;
                GetWindowTextW(hwnd, title, title.Capacity);
                if (title.ToString() != MainForm.WindowTitle) return true;
                found = hwnd;
                return false;
            };
            EnumWindows(callback, IntPtr.Zero);
            GC.KeepAlive(callback);
            return found;
        }

        // winexe 子系统的进程启动时没有控制台，.NET 把 Console.Out 初始化成空实现，
        // 所以命令行模式必须自己把它绑回去，否则每一行都掉进空里、退出码却是对的，
        // 看起来像成功。
        //
        // 顺序要紧：**先看有没有现成的 stdout，有就绝不 AttachConsole**。
        // stdout 被重定向到文件或管道时它本来就是个有效句柄，AttachConsole 会把它
        // 换成新蹭到的控制台屏幕缓冲区，于是写入成功但全写进了父控制台，
        // 重定向的那个文件是空的。实测句柄从 12 变成 692 就是这个。
        //
        // 句柄是真控制台时用 WriteConsoleW 写 Unicode；是文件或管道时写 UTF-8。
        private static void OpenConsoleOut()
        {
            IntPtr h = IntPtr.Zero;
            try { h = GetStdHandle(STD_OUTPUT_HANDLE); } catch { }
            bool haveStdout = h != IntPtr.Zero && h.ToInt64() != -1;
            if (!haveStdout)
            {
                // 双击或从 GUI 起的没有 stdout，蹭父进程的控制台好让 cmd 里能看见。
                try { AttachConsole(ATTACH_PARENT_PROCESS); } catch { }
                try { h = GetStdHandle(STD_OUTPUT_HANDLE); } catch { }
            }
            try
            {
                int mode;
                if (h != IntPtr.Zero && h.ToInt64() != -1 && GetConsoleMode(h, out mode))
                {
                    Console.SetOut(new ConsoleWriter(h));
                    return;
                }
                Stream os = Console.OpenStandardOutput();
                if (os == Stream.Null) return;
                StreamWriter w = new StreamWriter(os, new UTF8Encoding(false));
                w.AutoFlush = true;
                Console.SetOut(w);
            }
            catch { }
        }

        private static int CmdStatus()
        {
            OpenConsoleOut();
            Snapshot s = Bridge.Probe();
            string state;
            if (s.State == PortState.Free) state = "空着（TCP 表里没有监听者）";
            else if (s.State == PortState.OurBridge) state = "本工程的桥（监听者是认得出的桥脚本，/health 答了 JSON）";
            else state = "被认不出的进程占用：" + s.Occupant();
            Console.WriteLine("omp 桥接状态");
            Console.WriteLine("  端点      " + s.Endpoint);
            Console.WriteLine("  端口状态  " + state);
            Console.WriteLine("  监听 pid  " + (s.ListenerPid >= 0
                ? (s.ListenerPid.ToString(CultureInfo.InvariantCulture)
                   + (s.ListenerImage != null ? ("（" + s.ListenerImage + "）") : ""))
                : (s.TableFailed ? "读不出 TCP 表" : "无")));
            Console.WriteLine("  应答      " + (s.Answered ? "是" : "否"));
            Console.WriteLine("  upstream  " + (s.Token != null ? s.Token : "（无）"));
            Console.WriteLine("  版本      " + (s.Which != null ? s.Which.Label : "认不出"));
            Console.WriteLine("  在途请求  " + s.ActiveRequestsText);
            Console.WriteLine("  pid       " + (s.Pid > 0
                ? s.Pid.ToString(CultureInfo.InvariantCulture) : "找不到"));
            Console.WriteLine("  候选进程  " + s.Candidates.ToString(CultureInfo.InvariantCulture)
                + " 个命令行认得出的桥脚本");
            if (s.CommandLine != null) Console.WriteLine("  命令行    " + s.CommandLine);
            if (s.Which != null && s.Which.IsAxo)
            {
                Console.WriteLine("  omp_key                     " + (s.OmpKey ?? "（无）"));
                Console.WriteLine("  client_profile              " + (s.ClientProfile ?? "（无）"));
                Console.WriteLine("  history_managed_by          " + (s.HistoryManagedBy ?? "（无）"));
                Console.WriteLine("  axo_configuration_error     " + (s.AxoConfigurationError ?? "（无）"));
            }
            Console.WriteLine("  history_filter_version       " + (s.HistoryFilterVersion >= 1
                ? s.HistoryFilterVersion.ToString(CultureInfo.InvariantCulture) : "（无）"));
            Console.WriteLine("  history_compatibility        " + (s.HistoryCompatibility.HasValue
                ? (s.HistoryCompatibility.Value ? "true" : "false") : "（无）"));
            Console.WriteLine("  history_compatibility_error  " + (s.HistoryCompatibilityErrorRaw != null
                ? s.HistoryCompatibilityErrorRaw
                : (s.HistoryCompatibilityError != null ? s.HistoryCompatibilityError : "（无）")));
            if (s.Error != null) Console.WriteLine("  探测错误  " + s.Error);
            Console.WriteLine("  脚本目录  " + (s.Which != null ? s.Which.PayloadDir : Config.PayloadDir));
            Console.WriteLine("  解释器    " + Config.PythonW);
            // 退出码 0 只表示 /health 答了 JSON 对象，不代表端口状态、版本或 PID 一致。
            return s.Answered ? 0 : 1;
        }

        private static int CmdEnsureUsage()
        {
            OpenConsoleOut();
            Console.WriteLine("用法：");
            Console.WriteLine("  OmpBridge.exe                  开窗，只探测不动作");
            Console.WriteLine("  OmpBridge.exe --status         只读打印当前状态");
            Console.WriteLine("  OmpBridge.exe --confirm-route axo|axonhub  打开指定目标的切换确认；取消不动桥");
            Console.WriteLine("  OmpBridge.exe --ensure axonhub 端口空着时才起这一版，永不杀已在跑的桥");
            Console.WriteLine("  OmpBridge.exe --ensure octopus 同上");
            Console.WriteLine("  OmpBridge.exe --ensure axo     同上（axo 二开）");
            Console.WriteLine("  OmpBridge.exe --ensure axo-copy 同上（axo 临时副本）");
            Console.WriteLine("  OmpBridge.exe --ensure axo-server-dev 同上（固定公网 AXO 服务器开发版；普通服务 Key 不在参数中）");
            return 2;
        }

        // 给开机自启用，见 Bridge.Ensure。自启时没有控制台，每次结果都记进
        // logs\controller.log，那是它唯一的痕迹。
        private static int CmdEnsure(string id)
        {
            OpenConsoleOut();
            string source = "--ensure " + id;
            Target t = Config.ById(id);
            if (t == null)
            {
                Console.WriteLine("不认识的桥：" + id + "（可用 axonhub、octopus、axo、axo-copy、axo-server-dev）");
                ControllerLog.Append(Outcome.Fail("不认识的桥").LogLine(source) + " | ensure 退出码=2");
                return 2;
            }

            Action<string> log = delegate(string line) { Console.WriteLine(line); };
            Outcome o;
            try { o = Bridge.Ensure(t, Config.Port, log); }
            catch (Exception ex)
            {
                ControllerLog.Append(Outcome.Fail("中途出错：" + ex.Message).LogLine(source) + " | ensure 退出码=1");
                throw;
            }
            int rc = o.Ok ? 0 : 1;
            ControllerLog.Append(o.LogLine(source) + " | ensure 退出码=" + rc.ToString(CultureInfo.InvariantCulture));
            return rc;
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
                MessageBox.Show("omp 桥接出错了：\r\n\r\n" + text
                    + (path != null ? ("\r\n\r\n已写入 " + path) : ""),
                    "omp 桥接", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            catch { }
        }
    }
}
