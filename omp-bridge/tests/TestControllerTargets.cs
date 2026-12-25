// Offline controller contracts. Compile with the build.cmd sources and references
// using /target:exe /main:OmpBridge.ControllerTargetTests.
// Uses Windows argv parsing only; no TCP listeners, gateways, WMI or bridge actions.
using System;
using System.Reflection;

namespace OmpBridge
{
    internal static class ControllerTargetTests
    {
        private static int _checks;

        private static void Assert(bool condition, string message)
        {
            if (!condition) throw new InvalidOperationException(message);
            _checks++;
        }

        private static void Match(string command, string expected)
        {
            string script;
            Target target = Bridge.MatchScript(command, out script);
            Assert(expected == null ? target == null : target != null && target.Id == expected,
                "Command target mismatch: " + command);
        }

        private static Snapshot Health(Target script, string body)
        {
            Snapshot snapshot = new Snapshot();
            snapshot.Port = 18995;
            snapshot.ListenerPid = snapshot.Pid = 42;
            snapshot.ListenerCount = snapshot.Candidates = 1;
            snapshot.ScriptTarget = script;
            snapshot.ScriptPathMatches = true;
            snapshot.CommandLine = "pythonw.exe -u " + script.ScriptArguments(snapshot.Port);
            snapshot.Connected = snapshot.Answered = true;
            typeof(Bridge).GetMethod("ReadHealth", BindingFlags.NonPublic | BindingFlags.Static)
                .Invoke(null, new object[] { snapshot, body });
            typeof(Bridge).GetMethod("Classify", BindingFlags.NonPublic | BindingFlags.Static)
                .Invoke(null, new object[] { snapshot });
            return snapshot;
        }

        private static int Main()
        {
            try
            {
                Assert(Config.Targets.Length == 5, "Expected five targets.");
                Assert(Config.ById("sub2api") == null, "The retired target must not be selectable.");
                Match("pythonw.exe -u \"D:\\path with spaces\\omp-bridge-sub2.py\" 18995", null);
                string[] ids = { "axonhub", "octopus", "axo" };
                string[] scripts = { "omp-bridge.py", "omp-bridge-octopus.py", "omp-bridge-axo.py" };
                string[] upstreams = { "127.0.0.1:8090", "127.0.0.1:18890", "127.0.0.1:18892" };
                for (int i = 0; i < ids.Length; i++)
                {
                    Target target = Config.ById(ids[i]);
                    Assert(target != null && Config.Targets[i] == target
                        && target.ScriptName == scripts[i] && target.Upstream == upstreams[i]
                        && target.HealthToken == ids[i], "Existing target changed: " + ids[i]);
                    Assert(target.ScriptArguments(18995) == "\"" + target.ScriptPath + "\" 18995",
                        "Existing argv defaults changed: " + ids[i]);
                    Match("pythonw.exe -u " + target.ScriptArguments(18995), ids[i]);
                    Match("pythonw.exe \"" + target.ScriptPath + "\"", ids[i]);
                }
                Target real = Config.ById("axo");
                Target copy = Config.ById("AXO-COPY");
                Match("pythonw.exe -u " + real.ScriptArguments(18995) + " --target sub2api", null);
                Snapshot retired = Health(real, "{\"ok\":\"bridge\",\"upstream\":\"sub2api\"}");
                Assert(retired.Which == null && retired.State == PortState.UnknownOccupant
                    && retired.StopRefusal() != null && !retired.CanRestart,
                    "Retired health identity must not authorize a stop or restart of an axo listener.");
                Assert(copy != null && Config.Targets[3] == copy && copy.Label == "axo 临时副本" && copy.HealthToken == "axo-copy"
                    && copy.ScriptPath == real.ScriptPath && copy.IsAxo && copy.IsAxoCopy,
                    "Copy must reuse the axo payload with a distinct identity.");
                Assert(copy.ScriptArguments(18995) == "\"" + copy.ScriptPath + "\" 18995 " + Config.AxoCopyUpstream
                    + " --target axo-copy --db \"" + Config.AxoCopyDb + "\" --config \"" + Config.AxoCopyConfig + "\"",
                    "Copy must pass explicit upstream, target, DB and config.");
                Assert(Config.ByHealthToken("axo") == real && Config.ByHealthToken("axo-copy") == copy,
                    "Real/copy health identities must be distinct.");
                Match("pythonw.exe -u " + copy.ScriptArguments(18995), "axo-copy");
                string reordered = "python.exe \"" + copy.ScriptPath + "\" --target=axo-copy --config=\""
                    + Config.AxoCopyConfig + "\" --db=\"" + Config.AxoCopyDb + "\" 18995 " + Config.AxoCopyUpstream;
                Match(reordered, "axo-copy");
                Match("python.exe \"D:\\path with spaces\\axo-copy\\omp-bridge-axo.py\" 18995", "axo");
                Match("python.exe \"" + copy.ScriptPath + "\" 18995 " + Config.AxoCopyUpstream, null);
                Match("python.exe \"" + copy.ScriptPath + "\" 18995 --target axo-copy", null);
                Match("python.exe -u " + copy.ScriptArguments(18995) + " --check", null);
                Match("python.exe -u \"" + real.ScriptPath + "\" --check", null);
                Match("python.exe -m py_compile \"" + real.ScriptPath + "\"", null);
                Match("python.exe -mpy_compile \"" + real.ScriptPath + "\"", null);
                Match("python.exe -c \"pass\" \"" + real.ScriptPath + "\"", null);
                Match("python.exe helper.py \"" + real.ScriptPath + "\"", null);
                Match("python.exe \"" + copy.ScriptPath + ".bak\" 18995", null);
                Match("python.exe -u " + copy.ScriptArguments(18995).Replace(Config.AxoCopyDb, @"D:\wrong\axo.db"), null);
                Match("python.exe -u " + copy.ScriptArguments(18995).Replace(Config.AxoCopyConfig, @"D:\wrong\axo.json"), null);
                Match("python.exe -u " + copy.ScriptArguments(18995).Replace("--target axo-copy", "--target axo"), null);
                Target server = Config.ById("axo-server-dev");
                Assert(server != null && Config.Targets[4] == server && server.HealthToken == "axo-server-dev"
                    && server.Label == "AXO 服务器开发版" && server.IsAxoServerDev
                    && server.Upstream == Config.AxoServerDevUpstream
                    && server.Endpoint == Config.AxoServerDevEndpoint,
                    "Server target must be visible with the pinned public endpoint.");
                Assert(server.ScriptArguments(18995).Contains("--target axo-server-dev --https --server-key-stdin"),
                    "Server target argv must use explicit HTTPS/stdin-key options.");
                Match("python.exe " + server.ScriptArguments(18995), "axo-server-dev");
                Match("python.exe " + server.ScriptArguments(18995).Replace(Config.AxoServerDevUpstream, "example.invalid:443"), null);
                Match("python.exe " + server.ScriptArguments(18995).Replace("--https", ""), null);
                Match("python.exe " + server.ScriptArguments(18995).Replace("--server-key-stdin", "--db \"D:\\wrong\\axo.db\""), null);

                const string originalHealth = "{\"ok\":\"bridge\",\"upstream\":\"axo\",\"omp_key\":\"ok\",\"client_profile\":\"omp\",\"history_managed_by\":\"channel\",\"history_compatibility\":false}";
                string copyHealth = originalHealth.Replace("\"upstream\":\"axo\"", "\"upstream\":\"axo-copy\",\"upstream_endpoint\":\"127.0.0.1:18893\"");
                Snapshot healthyReal = Health(real, originalHealth);
                Assert(healthyReal.State == PortState.OurBridge && healthyReal.Which == real
                    && healthyReal.CanRestart, "Legacy real health must still support status/restart.");
                Snapshot healthyCopy = Health(copy, copyHealth);
                Assert(healthyCopy.State == PortState.OurBridge && healthyCopy.Which == copy
                    && healthyCopy.CanRestart && healthyCopy.StopRefusal() == null,
                    "Copy health/argv must agree for status/restart.");
                string legacyWarning = healthyCopy.StopWarning();
                Assert(!healthyReal.ActiveRequests.HasValue && healthyReal.ActiveRequestsText == "未知"
                    && legacyWarning.Contains("未知") && legacyWarning.Contains("不会迁移在途请求")
                    && legacyWarning.Contains("可能中断"), "Missing count must not imply an idle bridge.");
                string prefix = copyHealth.Substring(0, copyHealth.Length - 1) + ",\"active_requests\":";
                Snapshot busy = Health(copy, prefix + "2}");
                string warning = busy.StopWarning();
                Assert(busy.ActiveRequests == 2 && busy.ActiveRequestsText == "2" && busy.CanRestart
                    && warning.StartsWith("建议先取消，等待", StringComparison.Ordinal)
                    && warning.Contains("不会迁移") && warning.Contains("可能中断"),
                    "Busy bridge needs a wait-first warning, not an automatic stop or veto.");
                Snapshot idle = Health(copy, prefix + "0}");
                string idleWarning = idle.StopWarning();
                Assert(idle.ActiveRequests == 0 && idle.ActiveRequestsText == "0" && idle.CanRestart
                    && idleWarning.Contains("即使为 0") && idleWarning.Contains("仍可能有新请求")
                    && idleWarning.Contains("不会迁移在途请求") && idleWarning.Contains("可能中断"),
                    "A measured zero is a snapshot, not a guarantee that stopping is safe.");
                foreach (string invalid in new string[] { "-1", "\"0\"", "null", "true", "1.5" })
                {
                    Snapshot unknown = Health(copy, prefix + invalid + "}");
                    Assert(unknown.ActiveRequestsText == "未知" && unknown.CanRestart,
                        "Invalid optional telemetry must not change identity or imply zero: " + invalid);
                }
                Assert(Health(real, copyHealth).State == PortState.UnknownOccupant
                    && Health(copy, originalHealth).State == PortState.UnknownOccupant,
                    "Mismatched real/copy health must not permit stopping a listener.");
                Assert(Health(Config.ById("axonhub"), copyHealth).State == PortState.UnknownOccupant,
                    "A non-axo script cannot claim to be the copy.");
                Assert(Health(copy, copyHealth.Replace("127.0.0.1:18893", "127.0.0.1:18892")).StopRefusal() != null,
                    "Copy health pointing at the real upstream must be refused.");
                Assert(Health(copy, originalHealth.Replace("\"upstream\":\"axo\"", "\"upstream\":\"axo-copy\"")).StopRefusal() != null,
                    "Copy health without its endpoint must be refused.");
                Assert(!Health(copy, copyHealth.Replace("\"omp_key\":\"ok\"", "\"omp_key\":\"invalid\"")).CanRestart,
                    "Invalid copy key must prevent restart.");
                foreach (string id in new[] { "axonhub", "octopus" })
                {
                    Target target = Config.ById(id);
                    Snapshot legacy = Health(target, "{\"ok\":\"bridge\",\"upstream\":\"" + id + "\"}");
                    Assert(legacy.State == PortState.OurBridge && legacy.Which == target
                        && legacy.CanRestart && legacy.ActiveRequestsText == "未知",
                        "Original status/restart contract changed: " + id);
                }
                Console.WriteLine("Passed " + _checks + " offline controller target checks.");
                return 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine(ex);
                return 1;
            }
        }
    }
}
