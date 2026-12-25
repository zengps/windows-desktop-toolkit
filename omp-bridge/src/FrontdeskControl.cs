using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace OmpBridge
{
    // omp-frontdesk 通过每个会话的状态文件与 .request.json 通信。
    // 这里只读新鲜且仍存活的会话；控制器不会触碰扩展进程或会话窗口。
    internal sealed class FrontdeskModelOption
    {
        public string Selector;
        public string Name;
        public override string ToString() { return Name; }
    }

    internal sealed class FrontdeskSession
    {
        public string StatusKey;
        public string StatusPath;
        public int Pid;
        public string SessionId;
        public string SessionName;
        public string Cwd;
        public bool Enabled;
        public bool Busy;
        public DateTime UpdatedAtUtc;
        public string FrontendModel;
        public string FrontendSelection;
        public string BackendModel;
        public string WorkingModel;
        public string BackendId;
        public bool ModelsReported;
        public List<FrontdeskModelOption> Models;
        public string LastCommandId;
        public bool LastCommandOk;
        public string LastCommandMessage;

        public string ProjectName
        {
            get
            {
                if (string.IsNullOrWhiteSpace(Cwd)) return "项目未知";
                string cwd = Cwd.TrimEnd('\\', '/');
                return cwd.Length == 0 ? Cwd : cwd.Substring(Math.Max(cwd.LastIndexOf('\\'), cwd.LastIndexOf('/')) + 1);
            }
        }

        public string ModeText { get { return Enabled ? "沟通前台" : "正常模式"; } }

        public string UpdatedText
        {
            get { return UpdatedAtUtc.ToLocalTime().ToString("HH:mm:ss", CultureInfo.InvariantCulture); }
        }

        public override string ToString()
        {
            string identity = string.IsNullOrEmpty(SessionName) ? ProjectName : SessionName + " · " + ProjectName;
            string shortId = SessionId == null ? "" : SessionId.Substring(0, Math.Min(8, SessionId.Length));
            return identity + "  pid " + Pid.ToString(CultureInfo.InvariantCulture) + "  [" + shortId + "]";
        }
    }

    internal static class FrontdeskControl
    {
        public const string Root = @"D:\APP\omp-frontdesk";
        private const int MaximumStatusBytes = 2 * 1024 * 1024;
        private static readonly Regex StatusFileName = new Regex(
            @"^([1-9][0-9]*)-([A-Za-z0-9_-]{1,128})\.json$", RegexOptions.CultureInvariant);
        private static readonly string[] UpdatedAtFormats = new string[]
        {
            "yyyy-MM-dd'T'HH:mm:ss'Z'",
            "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'",
            "yyyy-MM-dd'T'HH:mm:sszzz",
            "yyyy-MM-dd'T'HH:mm:ss.FFFFFFFzzz"
        };

        public static string RunDirectory
        {
            get
            {
                string overridePath = Environment.GetEnvironmentVariable("OMP_FRONTDESK_RUN_DIR");
                return string.IsNullOrEmpty(overridePath) ? Path.Combine(Root, "run") : overridePath;
            }
        }

        [ThreadStatic] private static JavaScriptSerializer _json;
        private static JavaScriptSerializer Json
        {
            get { return _json ?? (_json = new JavaScriptSerializer { MaxJsonLength = MaximumStatusBytes, RecursionLimit = 16 }); }
        }

        private enum StatusReadResult
        {
            Valid,
            ParseError,
            Expired,
            Missing,
            ReadError
        }

        internal static List<FrontdeskSession> ReadSessions(out string notice)
        {
            List<FrontdeskSession> result = new List<FrontdeskSession>();
            notice = null;
            string[] paths;
            try
            {
                paths = Directory.GetFiles(RunDirectory, "*.json");
            }
            catch
            {
                notice = "无法读取前台控制运行目录；请检查运行目录及其权限。";
                return result;
            }

            int parseErrors = 0;
            int readErrors = 0;
            int expired = 0;
            int offline = 0;
            DateTime now = DateTime.UtcNow;
            foreach (string path in paths)
            {
                string fileName = Path.GetFileName(path);
                if (fileName.EndsWith(".request.json", StringComparison.OrdinalIgnoreCase)) continue;

                FrontdeskSession session;
                StatusReadResult readResult = TryReadStatus(path, now, out session);
                if (readResult == StatusReadResult.ParseError) { parseErrors++; continue; }
                if (readResult == StatusReadResult.Expired) { expired++; continue; }
                if (readResult == StatusReadResult.Missing) { offline++; continue; }
                if (readResult == StatusReadResult.ReadError) { readErrors++; continue; }
                if (!IsAlive(session.Pid)) { offline++; continue; }
                result.Add(session);
            }

            result.Sort(delegate(FrontdeskSession a, FrontdeskSession b)
            {
                return StringComparer.Ordinal.Compare(a.StatusKey, b.StatusKey);
            });

            if (parseErrors != 0 || readErrors != 0 || expired != 0 || offline != 0)
            {
                List<string> reasons = new List<string>();
                if (parseErrors != 0) reasons.Add("无法解析 " + parseErrors.ToString(CultureInfo.InvariantCulture));
                if (readErrors != 0) reasons.Add("读取失败 " + readErrors.ToString(CultureInfo.InvariantCulture));
                if (expired != 0) reasons.Add("过期或时间无效 " + expired.ToString(CultureInfo.InvariantCulture));
                if (offline != 0) reasons.Add("进程已退出 " + offline.ToString(CultureInfo.InvariantCulture));
                notice = "部分会话不可用（" + string.Join("；", reasons.ToArray()) + "）；请刷新状态或检查运行目录。";
            }
            return result;
        }

        private static bool TryParseStatusFileName(string fileName, out int pid, out string sessionId)
        {
            pid = 0;
            sessionId = null;
            Match match = StatusFileName.Match(fileName);
            if (!match.Success || !int.TryParse(match.Groups[1].Value, NumberStyles.None,
                CultureInfo.InvariantCulture, out pid) || pid <= 0)
                return false;
            sessionId = match.Groups[2].Value;
            return true;
        }

        private static bool IsAlive(int pid)
        {
            try
            {
                using (Process process = Process.GetProcessById(pid))
                    return !process.HasExited;
            }
            catch { return false; }
        }

        private static StatusReadResult TryReadStatus(string path, DateTime nowUtc, out FrontdeskSession session)
        {
            session = null;
            int filePid;
            string fileSessionId;
            string fileName = Path.GetFileName(path);
            if (!TryParseStatusFileName(fileName, out filePid, out fileSessionId)) return StatusReadResult.ParseError;

            byte[] bytes;
            try
            {
                using (FileStream stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                    FileShare.Read | FileShare.Delete))
                {
                    long size = stream.Length;
                    if (size == 0 || size > MaximumStatusBytes) return StatusReadResult.ParseError;
                    bytes = new byte[(int)size];
                    int length = 0;
                    while (length < bytes.Length)
                    {
                        int read = stream.Read(bytes, length, bytes.Length - length);
                        if (read == 0) return StatusReadResult.ReadError;
                        length += read;
                    }
                }
            }
            catch (FileNotFoundException) { return StatusReadResult.Missing; }
            catch (DirectoryNotFoundException) { return StatusReadResult.ReadError; }
            catch (IOException) { return StatusReadResult.ReadError; }
            catch (UnauthorizedAccessException) { return StatusReadResult.ReadError; }

            try
            {
                string text = new UTF8Encoding(false, true).GetString(bytes);
                if (text.Length != 0 && text[0] == '\uFEFF') text = text.Substring(1);
                Dictionary<string, object> values = Json.DeserializeObject(text) as Dictionary<string, object>;
                if (values == null) return StatusReadResult.ParseError;

                List<FrontdeskModelOption> models;
                bool modelsReported;
                if (!TryReadModels(values, out models, out modelsReported)) return StatusReadResult.ParseError;
                string frontendSelection = null;
                object frontendSelectionValue;
                if (values.TryGetValue("frontendSelection", out frontendSelectionValue) && frontendSelectionValue != null)
                {
                    frontendSelection = frontendSelectionValue as string;
                    if (frontendSelection == null) return StatusReadResult.ParseError;
                }
                int version;
                int pid;
                string sessionId;
                string updatedAt;
                string cwd;
                string frontendModel;
                string backendModel;
                string workingModel;
                string backendId;
                bool enabled;
                bool busy;
                if (!TryInt(values, "version", out version) || version != 1
                    || !TryInt(values, "pid", out pid) || pid <= 0
                    || !TryString(values, "sessionId", out sessionId)
                    || !TryString(values, "updatedAt", out updatedAt)
                    || !TryString(values, "cwd", out cwd)
                    || !TryString(values, "frontendModel", out frontendModel)
                    || !TryNullableString(values, "backendModel", out backendModel)
                    || !TryNullableStringIfPresent(values, "workingModel", out workingModel)
                    || !TryNullableString(values, "backendId", out backendId)
                    || !TryBool(values, "enabled", out enabled)
                    || !TryBool(values, "busy", out busy))
                    return StatusReadResult.ParseError;

                DateTimeOffset parsed;
                if (!DateTimeOffset.TryParseExact(updatedAt, UpdatedAtFormats, CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal, out parsed))
                    return StatusReadResult.Expired;
                double ageSeconds = (nowUtc - parsed.UtcDateTime).TotalSeconds;
                if (ageSeconds > 10.0 || ageSeconds < -2.0) return StatusReadResult.Expired;

                string expectedKey = pid.ToString(CultureInfo.InvariantCulture) + "-" + sessionId;
                if (filePid != pid || !string.Equals(fileSessionId, sessionId, StringComparison.Ordinal)
                    || !string.Equals(Path.GetFileNameWithoutExtension(path), expectedKey, StringComparison.Ordinal))
                    return StatusReadResult.ParseError;

                string sessionName = null;
                object sessionNameValue;
                if (values.TryGetValue("sessionName", out sessionNameValue) && sessionNameValue != null)
                {
                    sessionName = sessionNameValue as string;
                    if (sessionName == null) return StatusReadResult.ParseError;
                }

                session = new FrontdeskSession();
                session.StatusKey = expectedKey;
                session.StatusPath = path;
                session.Pid = pid;
                session.SessionId = sessionId;
                session.SessionName = sessionName;
                session.Cwd = cwd;
                session.Enabled = enabled;
                session.Busy = busy;
                session.UpdatedAtUtc = parsed.UtcDateTime;
                session.FrontendModel = frontendModel;
                session.BackendModel = backendModel;
                session.WorkingModel = workingModel;
                session.BackendId = backendId;
                session.ModelsReported = modelsReported;
                ReadLastCommand(values, session);
                session.FrontendSelection = frontendSelection;
                session.Models = models;
                return StatusReadResult.Valid;

            }
            catch
            {
                return StatusReadResult.ParseError;
            }
        }

        private static bool IsValidSessionId(string sessionId)
        {
            if (string.IsNullOrEmpty(sessionId) || sessionId.Length > 128) return false;
            for (int i = 0; i < sessionId.Length; i++)
            {
                char c = sessionId[i];
                if (!((c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z')
                    || (c >= '0' && c <= '9') || c == '_' || c == '-')) return false;
            }
            return true;
        }

        private static void ReadLastCommand(Dictionary<string, object> values, FrontdeskSession session)
        {
            object raw;
            if (!values.TryGetValue("lastCommand", out raw) || raw == null) return;
            Dictionary<string, object> command = raw as Dictionary<string, object>;
            if (command == null) return;

            string id;
            string message;
            bool ok;
            Guid parsedId;
            if (!TryString(command, "id", out id) || !Guid.TryParseExact(id, "D", out parsedId)
                || !TryBool(command, "ok", out ok) || !TryString(command, "message", out message))
                return;
            session.LastCommandId = id;
            session.LastCommandOk = ok;
            session.LastCommandMessage = message;
        }

        private static bool TryInt(Dictionary<string, object> values, string key, out int value)
        {
            object raw;
            value = 0;
            if (!values.TryGetValue(key, out raw) || !(raw is int)) return false;
            value = (int)raw;
            return true;
        }

        private static bool TryString(Dictionary<string, object> values, string key, out string value)
        {
            value = null;
            object raw;
            if (!values.TryGetValue(key, out raw) || !(raw is string)) return false;
            value = (string)raw;
            return true;
        }

        private static bool TryNullableString(Dictionary<string, object> values, string key, out string value)
        {
            value = null;
            object raw;
            if (!values.TryGetValue(key, out raw)) return false;
            if (raw == null) return true;
            value = raw as string;
            return value != null;
        }

        private static bool TryBool(Dictionary<string, object> values, string key, out bool value)
        {
            value = false;
            object raw;
            if (!values.TryGetValue(key, out raw) || !(raw is bool)) return false;
            value = (bool)raw;
            return true;
        }

        private static bool TryNullableStringIfPresent(Dictionary<string, object> values, string key, out string value)
        {
            if (!values.ContainsKey(key)) { value = null; return true; }
            return TryNullableString(values, key, out value);
        }

        private static bool TryReadModels(Dictionary<string, object> values, out List<FrontdeskModelOption> result, out bool reported)
        {
            result = new List<FrontdeskModelOption>();
            reported = false;
            object raw;
            if (!values.TryGetValue("models", out raw) || raw == null) return true;
            reported = true;
            object[] rows = raw as object[];
            if (rows == null) return false;
            foreach (object item in rows)
            {
                Dictionary<string, object> row = item as Dictionary<string, object>;
                string selector;
                string name;
                if (row == null || !TryString(row, "selector", out selector) || !TryString(row, "name", out name)
                    || selector.Length == 0 || selector.Length > 256 || name.Length == 0 || name.Length > 256) continue;
                result.Add(new FrontdeskModelOption { Selector = selector, Name = name });
            }
            return true;
        }


        private static bool IsKnownModel(FrontdeskSession session, string selector)
        {
            if (string.IsNullOrEmpty(selector)) return true;
            if (session == null || !session.ModelsReported || session.Models == null) return false;
            foreach (FrontdeskModelOption option in session.Models)
                if (string.Equals(option.Selector, selector, StringComparison.Ordinal)) return true;
            return false;
        }



        public static bool Send(FrontdeskSession selected, bool enabled, string frontendModel, string backendModel, out string requestId, out string error)
        {
            requestId = null;
            error = null;
            if (selected == null)
            {
                error = "没有选中的 OMP 会话。";
                return false;
            }

            string expectedKey = selected.Pid.ToString(CultureInfo.InvariantCulture) + "-" + selected.SessionId;
            if (selected.Pid <= 0 || !IsValidSessionId(selected.SessionId)
                || !string.Equals(selected.StatusKey, expectedKey, StringComparison.Ordinal))
            {
                error = "所选会话标识无效或已离线，请重新探测。";
                return false;
            }

            string statusPath;
            string finalPath;
            try
            {
                statusPath = Path.Combine(RunDirectory, expectedKey + ".json");
                finalPath = Path.Combine(RunDirectory, expectedKey + ".request.json");
            }
            catch
            {
                error = "无法访问前台控制运行目录；请检查运行目录配置。";
                return false;
            }

            FrontdeskSession current;
            StatusReadResult readResult = TryReadStatus(statusPath, DateTime.UtcNow, out current);
            if (readResult == StatusReadResult.ReadError)
            {
                error = "读取所选会话状态失败；请检查运行目录权限后重试。";
                return false;
            }
            if (readResult != StatusReadResult.Valid || current.Pid != selected.Pid
                || !string.Equals(current.SessionId, selected.SessionId, StringComparison.Ordinal)
                || !string.Equals(current.StatusKey, selected.StatusKey, StringComparison.Ordinal)
                || !IsAlive(current.Pid))
            {
                error = "所选会话已离线或状态超过 10 秒，请重新探测。";
                return false;
            }
            if ((frontendModel != null || backendModel != null) && !current.ModelsReported)
            {
                error = "该会话未报告可用模型列表；请在 OMP 主窗口重新加载前台扩展后再应用模型。";
                return false;
            }
            if (!IsKnownModel(current, frontendModel) || !IsKnownModel(current, backendModel))
            {
                error = "所选模型不在会话报告的可用列表中，请刷新后重试。";
                return false;
            }
            if (current.Busy)
            {
                error = "该会话正在工作，已拒绝切换；不会终止工作。";
                return false;
            }
            if (current.Enabled != selected.Enabled)
            {
                error = "会话模式已变化，请重新探测后再操作。";
                return false;
            }

            string temporary = Path.Combine(RunDirectory, expectedKey + ".request."
                + Guid.NewGuid().ToString("N") + ".tmp");
            string id = Guid.NewGuid().ToString("D");
            bool ownsTemporary = false;
            try
            {
                if (File.Exists(finalPath))
                {
                    error = "该会话已有未处理请求，请等待回执后再操作。";
                    return false;
                }

                Dictionary<string, object> request = new Dictionary<string, object>();
                request["version"] = 1;
                request["id"] = id;
                request["sessionId"] = current.SessionId;
                request["enabled"] = enabled;
                if (!string.IsNullOrEmpty(frontendModel)) request["frontendModel"] = frontendModel;
                if (!string.IsNullOrEmpty(backendModel)) request["backendModel"] = backendModel;
                string json = Json.Serialize(request);
                using (FileStream stream = new FileStream(temporary, FileMode.CreateNew,
                    FileAccess.Write, FileShare.None))
                {
                    ownsTemporary = true;
                    using (StreamWriter writer = new StreamWriter(stream, new UTF8Encoding(false)))
                    {
                        writer.Write(json);
                        writer.Flush();
                        stream.Flush(true);
                    }
                }

                // 原子移动且不覆盖已有请求；关闭临时文件后扩展才能看到完整 JSON。
                File.Move(temporary, finalPath);
                requestId = id;
                return true;
            }
            catch (IOException)
            {
                error = File.Exists(finalPath)
                    ? "该会话已有未处理请求，请等待回执后再操作。"
                    : "提交请求失败：运行目录暂时不可写，请稍后重试。";
                return false;
            }
            catch (UnauthorizedAccessException)
            {
                error = "提交请求失败：运行目录暂时不可写，请检查权限后重试。";
                return false;
            }
            catch (Exception)
            {
                error = "提交请求失败：运行目录或请求路径无效，请检查配置后重试。";
                return false;
            }
            finally
            {
                if (ownsTemporary)
                {
                    try { if (File.Exists(temporary)) File.Delete(temporary); }
                    catch { }
                }
            }
        }
    }
}
