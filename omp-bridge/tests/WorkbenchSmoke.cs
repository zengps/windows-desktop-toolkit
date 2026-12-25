using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using System.Web.Script.Serialization;

namespace OmpBridge
{
    internal static class WorkbenchSmoke
    {
        [DllImport("user32.dll")] private static extern bool SetProcessDPIAware();
        [DllImport("user32.dll")] private static extern IntPtr SendMessage(IntPtr handle, int message, IntPtr key, IntPtr data);
        [DllImport("user32.dll")] private static extern bool PostMessage(IntPtr handle, int message, IntPtr key, IntPtr data);
        [DllImport("user32.dll")] private static extern bool PrintWindow(IntPtr hwnd, IntPtr hdc, uint flags);
        [DllImport("user32.dll")] private static extern IntPtr GetLastActivePopup(IntPtr owner);
        [DllImport("user32.dll")] private static extern IntPtr GetDlgItem(IntPtr hwnd, int id);
        [DllImport("user32.dll", CharSet=CharSet.Unicode)] private static extern int GetWindowText(IntPtr hwnd,StringBuilder text,int max);
        private static volatile Snapshot Fixture;
        private static Func<Target, Snapshot, Action<string>, Outcome> SwitchMock;
        private static int ProbeCount, SwitchCount;
        private static MainForm Form;
        private static string RunDir, Output;
        private static float Scale = 1;
        private static string RunLabel;
        private static readonly JavaScriptSerializer Json = new JavaScriptSerializer();
        private static readonly Dictionary<string, Dictionary<string, object>> States = new Dictionary<string, Dictionary<string, object>>();
        private static System.Windows.Forms.Timer Heartbeat;
        private static Exception Failure;
        private static int Checks;
        private const string LongTitle = "发布前检查：核对桌面控制器的窗口布局、键盘操作及失败后的恢复流程";

        [STAThread]
        private static int Main(string[] args)
        {
            try
            {
                Console.OutputEncoding = new UTF8Encoding(false);
                SetProcessDPIAware();
                Application.EnableVisualStyles(); Application.SetCompatibleTextRenderingDefault(false);
                RunLabel = args.Length > 0 ? args[0] : "actual";
                Output = Path.GetFullPath(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, ".."));
                RunDir = Path.Combine(Output, "run-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(RunDir);
                Environment.SetEnvironmentVariable("OMP_FRONTDESK_RUN_DIR", RunDir);
                Dpi.Init();
                if (RunLabel != "actual") typeof(Dpi).GetField("_scale", BindingFlags.Static | BindingFlags.NonPublic).SetValue(null, float.Parse(RunLabel, CultureInfo.InvariantCulture));
                Scale = (float)typeof(Dpi).GetField("_scale", BindingFlags.Static | BindingFlags.NonPublic).GetValue(null);
                typeof(Config).GetField("_payloadDir", BindingFlags.Static | BindingFlags.NonPublic).SetValue(null,RunDir);
                Fixture = RunningBridge();
                Form = new MainForm(
                    delegate { Interlocked.Increment(ref ProbeCount); Thread.Sleep(80); return Fixture; },
                    null,
                    delegate(Target target, Snapshot current, Action<string> log)
                    {
                        Interlocked.Increment(ref SwitchCount);
                        if (SwitchMock != null) return SwitchMock(target, current, log);
                        return Outcome.Fail("unexpected switch call in smoke test");
                    });
                Form.Text = "omp 桥接 · 隔离验收样例";
                Form.Shown += delegate { Form.BeginInvoke((MethodInvoker)RunChecks); };
                Application.Run(Form);
                if (Failure != null) throw new InvalidOperationException("Workbench scenario failed", Failure);
                Console.WriteLine("PASS: " + Checks + " workbench UI checks; mode=" + RunLabel + "; layout scale=" + Scale.ToString(CultureInfo.InvariantCulture));
                return 0;
            }
            catch (Exception ex) { Console.Error.WriteLine("FAIL: " + ex); return 1; }
            finally
            {
                if (Heartbeat != null) Heartbeat.Dispose();
                if (Form != null) Form.Dispose();
                if (RunDir != null) Directory.Delete(RunDir, true);
            }
        }
        private static T Find<T>(string name) where T : Control
        {
            Control[] rows = Form.Controls.Find(name, true);
            Check(rows.Length == 1 && rows[0] is T, "native control " + name);
            return (T)rows[0];
        }
        private static void Check(bool ok, string description)
        { if (!ok) throw new InvalidOperationException(description); Checks++; Console.WriteLine("PASS: " + description); }
        private static void Pump(int ms)
        { Stopwatch clock = Stopwatch.StartNew(); while (clock.ElapsedMilliseconds < ms) { Application.DoEvents(); Thread.Sleep(10); } }
        private static void Until(Func<bool> condition, string description, int ms = 5000)
        {
            Stopwatch clock = Stopwatch.StartNew();
            while (clock.ElapsedMilliseconds < ms) { Application.DoEvents(); if (condition()) { Checks++; Console.WriteLine("PASS: " + description); return; } Thread.Sleep(10); }
            throw new InvalidOperationException("Timeout: " + description);
        }
        private static string PathFor(string id)
        { return Path.Combine(RunDir, Process.GetCurrentProcess().Id + "-" + id + ".json"); }
        private static string RequestFor(string id) { return PathFor(id).Replace(".json", ".request.json"); }
        private static Dictionary<string, object> NewState(string id, string title, bool models)
        {
            var row = new Dictionary<string, object> {
                {"version",1},{"pid",Process.GetCurrentProcess().Id},{"sessionId",id},{"sessionName",title},
                {"cwd",@"E:\Demo\中文工程"},{"enabled",false},{"busy",false},{"frontendModel","any/any"},
                {"frontendSelection","kk/kk"},{"backendModel","any/any"},{"workingModel","any/any"},
                {"backendId",null},{"lastCommand",null}
            };
            if (models) row["models"] = new object[] {
                new Dictionary<string,object> {{"selector","kk/kk"},{"name","kk"}},
                new Dictionary<string,object> {{"selector","any/any"},{"name","any"}},
                new Dictionary<string,object> {{"selector","glm/glm"},{"name","glm"}},
                new Dictionary<string,object> {{"selector","ds/ds"},{"name","ds"}},
                new Dictionary<string,object> {{"selector","opus/opus"},{"name","opus"}},
                new Dictionary<string,object> {{"selector","gpt/gpt"},{"name","gpt"}},
                new Dictionary<string,object> {{"selector","worker/ds"},{"name","ds"}},
                new Dictionary<string,object> {{"selector","@default"},{"name","default"}},
                new Dictionary<string,object> {{"selector","mm/mm"},{"name","mm"}},
                new Dictionary<string,object> {{"selector","any/any:xhigh"},{"name","any · 已选档位"}}
            };
            return row;
        }
        private static void Flush()
        {
            foreach (var entry in States)
            {
                entry.Value["updatedAt"] = DateTime.UtcNow.ToString("o",CultureInfo.InvariantCulture);
                string file = PathFor(entry.Key), temp = file + ".tmp";
                File.WriteAllText(temp, Json.Serialize(entry.Value), new UTF8Encoding(false));
                if (File.Exists(file)) File.Replace(temp,file,null); else File.Move(temp,file);
            }
        }
        private static Dictionary<string, object> Request(string id)
        { return (Dictionary<string,object>)Json.DeserializeObject(File.ReadAllText(RequestFor(id),Encoding.UTF8)); }
        private static void Reply(string id, Dictionary<string, object> request, bool ok)
        {
            States[id]["lastCommand"] = new Dictionary<string,object> { {"id", request["id"]},{"ok",ok},{"message", ok ? "已应用" : "隔离测试拒绝"} };
            if (ok)
            {
                States[id]["enabled"] = request["enabled"];
                if (request.ContainsKey("frontendModel")) States[id]["frontendSelection"] = request["frontendModel"];
                if (request.ContainsKey("backendModel")) States[id]["backendModel"] = request["backendModel"];
            }
            File.Delete(RequestFor(id)); Flush();
        }
        private static void Save(string name)
        {
            if (Form.WindowState==FormWindowState.Minimized) { Form.WindowState=FormWindowState.Normal; Pump(100); }
            Form.Activate(); Form.BringToFront(); Form.Refresh(); Pump(120);
            Rectangle client=Form.RectangleToScreen(Form.ClientRectangle);
            using (var bitmap = new Bitmap(client.Width, client.Height))
            {
                // Capture the real HWND client, not the desktop: unrelated always-on-top
                // windows must never enter user-facing screenshots.
                using(var graphics=Graphics.FromImage(bitmap))
                {
                    IntPtr dc=graphics.GetHdc(); bool painted;
                    try { painted=PrintWindow(Form.Handle,dc,3); } finally { graphics.ReleaseHdc(dc); }
                    if(!painted) throw new InvalidOperationException("Could not capture the running controller window.");
                }
                bitmap.Save(Path.Combine(Output,name+"-"+RunLabel+".png"),ImageFormat.Png);
                if(name.StartsWith("workbench-")) CheckMatrixPaint(bitmap);
            }
        }
        private static void CheckMatrixPaint(Bitmap bitmap)
        {
            var list=(ListView)Form.Controls.Find("FrontdeskSessionSelector",true)[0];
            Rectangle area=Form.RectangleToClient(list.RectangleToScreen(list.ClientRectangle));
            int visible=0;
            foreach(ListViewItem item in list.Items)
            {
                Rectangle row=item.Bounds; row.Offset(area.Location);
                if(row.Top<area.Top || row.Bottom>area.Bottom) continue;
                visible++;
                int dark=0, bright=0;
                for(int y=row.Top+2;y<row.Bottom-2 && (dark<16 || bright<16);++y)
                    for(int x=row.Left+3;x<Math.Min(row.Left+list.Columns[0].Width-4,area.Right);++x)
                    {
                        Color pixel=bitmap.GetPixel(x,y);
                        if(pixel.R<145 && pixel.G<145 && pixel.B<145) dark++;
                        if(pixel.R>190 && pixel.G>190 && pixel.B>190) bright++;
                    }
                Check(dark>=16 && bright>=16,"native captured matrix row has visible text: "+item.Index);
            }
            Check(visible>0,"captured matrix contains fully visible session rows (top="+(list.TopItem==null?-1:list.TopItem.Index)+", first="+list.Items[0].Bounds+", last="+list.Items[list.Items.Count-1].Bounds+")");
        }
        private static FrontdeskSession SessionAt(ListViewItem item)
        { return (FrontdeskSession)item.Tag; }
        private static void SelectId(ListView list,string id)
        {
            foreach(ListViewItem item in list.Items) if (SessionAt(item).SessionId==id)
            { item.Selected=true; item.Focused=true; item.EnsureVisible(); return; }
            throw new InvalidOperationException("Missing session " + id);
        }
        private static Snapshot RunningBridge(Target target = null, int pid = 42420)
        {
            Target t = target ?? Config.ById("axonhub");
            return new Snapshot { Port=Config.Port, State=PortState.OurBridge, Answered=true, Connected=true,
                Which=t, ScriptTarget=t, Token=t.HealthToken, Pid=pid, ListenerPid=pid, ListenerImage="pythonw.exe",
                Candidates=1, ListenerCount=1, ScriptPathMatches=true, CommandLine="<隔离样例> pythonw " + t.ScriptName,
                HistoryFilterVersion=t.IsAxo ? 0 : 1, HistoryCompatibility=false };
        }
        private static void CheckButtons(Control root)
        {
            foreach(Control c in root.Controls)
            {
                Button b=c as Button;
                if(b!=null && b.Visible)
                {
                    if(b.MinimumSize.Height>0) Check(b.Height>=Dpi.S(44)-1,b.Name+" keeps a usable action target");
                    Size text=TextRenderer.MeasureText(b.Text,b.Font,new Size(Math.Max(1,b.ClientSize.Width-8),int.MaxValue),TextFormatFlags.WordBreak);
                    Check(text.Height<=b.ClientSize.Height-4,b.Name+" full readable caption");
                }
                CheckButtons(c);
            }
        }
        private static void Reach(Control c, Control tabs)
        {
            Form.WindowState=FormWindowState.Normal; Pump(80);
            for(Control p=c.Parent;p!=null && p!=tabs;p=p.Parent)
            {
                var scroller=p as ScrollableControl;
                if(scroller!=null && scroller.AutoScroll) scroller.ScrollControlIntoView(c);
            }
            Pump(50);
            Rectangle full=c.RectangleToScreen(c.ClientRectangle), visible=full;
            for(Control p=c.Parent;p!=null;p=p.Parent)
                visible=Rectangle.Intersect(visible,p.RectangleToScreen(p.ClientRectangle));
            Check(c.Visible && visible.Width>=full.Width-2 && visible.Height>=full.Height-2,
                c.Name+" reachable at minimum size: control="+full+", visible="+visible+", state="+Form.WindowState+", ancestors="+Ancestors(c));
        }
        private static string Ancestors(Control c)
        {
            var text=new StringBuilder();
            for(Control p=c.Parent;p!=null;p=p.Parent) {
                var scroll=p as ScrollableControl;
                text.Append(p.Name).Append(' ').Append(p.ClientRectangle).Append(' ').Append(p.DisplayRectangle);
                if(scroll!=null) text.Append(" scroll=").Append(scroll.AutoScrollPosition);
                text.Append(';');
            }
            return text.ToString();
        }
        private static void CancelConfirmation(Button command, string expectedTitle)
        {
            CancelConfirmation(command.PerformClick, command.Name, expectedTitle);
        }
        private static void CancelConfirmation(Action invoke, string actionName, string expectedTitle)
        {
            bool closed=false, defaultCancel=false; string title=null;
            using(var closer=new System.Windows.Forms.Timer {Interval=40})
            {
                closer.Tick+=delegate {
                    IntPtr popup=GetLastActivePopup(Form.Handle);
                    if(popup==IntPtr.Zero || popup==Form.Handle || GetDlgItem(popup,2)==IntPtr.Zero) return;
                    var caption=new StringBuilder(128); GetWindowText(popup,caption,caption.Capacity); title=caption.ToString();
                    defaultCancel=(SendMessage(popup,0x400,IntPtr.Zero,IntPtr.Zero).ToInt64() & 0xffff)==2;
                    closer.Stop(); SendMessage(GetDlgItem(popup,2),0xF5,IntPtr.Zero,IntPtr.Zero); closed=true; // BM_CLICK, IDCANCEL only.
                };
                closer.Start(); invoke();
                Until(delegate{return closed;},"cancelled native confirmation for "+actionName);
            }
            Check(title==expectedTitle && defaultCancel,"destructive confirmation names action and defaults to Cancel: "+title);
        }
        private static void DismissErrorPopup(Action invoke, string actionName, string expectedTitle)
        {
            bool closed=false; string title=null;
            using(var closer=new System.Windows.Forms.Timer {Interval=40})
            {
                closer.Tick+=delegate {
                    IntPtr popup=GetLastActivePopup(Form.Handle);
                    if(popup==IntPtr.Zero || popup==Form.Handle) return;
                    IntPtr btn=GetDlgItem(popup,1);
                    if(btn==IntPtr.Zero) btn=GetDlgItem(popup,2);
                    if(btn==IntPtr.Zero) return;
                    var caption=new StringBuilder(128); GetWindowText(popup,caption,caption.Capacity); title=caption.ToString();
                    closer.Stop(); SendMessage(btn,0xF5,IntPtr.Zero,IntPtr.Zero); closed=true;
                };
                closer.Start(); invoke();
                Until(delegate{return closed;},"dismissed error popup for "+actionName);
            }
            Check(title==expectedTitle,"error popup shown with expected title: "+title);
        }
        private static void Navigate(int index)
        {
            Find<RadioButton>("NavigateWorkspace"+index).Checked=true; Pump(80);
        }

        private static void CheckMethodBadge(Control pages)
        {
            var badge=Find<DesignMethodBadge>("DesignMethodBadge");
            Check(badge.Visible && badge.Text.Contains("阿里云 Playbook") && badge.AccessibilityObject.Name.Contains("Vibe Designing Playbook"),"current design reference visibly and accessibly identified");
            Rectangle place=Form.RectangleToClient(badge.RectangleToScreen(badge.ClientRectangle));
            Check(place.Top>=0 && place.Bottom<=Dpi.S(80) && Form.ClientSize.Width-place.Right<=Dpi.S(24),"method marker stays in the upper-right header");
            Check(TextRenderer.MeasureText(badge.Text,badge.Font).Width<badge.Width-Dpi.S(24),"method label fits inside the pill");
            Reach(badge,pages);
        }
        private static void ClickAt(Control c,int x,int y)
        {
            IntPtr point=(IntPtr)((y<<16)|(x&0xffff));
            // ListView may run a native drag-detection loop on button-down. Queue the
            // matching release first-class in the input queue, as a real click does.
            PostMessage(c.Handle,0x201,(IntPtr)1,point); PostMessage(c.Handle,0x202,IntPtr.Zero,point);
        }
        private static void GatewayWorkflow(Control tabs)
        {
            CheckMethodBadge(tabs);
            var refresh=Find<Button>("RefreshGateway"); var route=Find<Label>("GatewayState");
            var clock=Find<Label>("RouteSampleTime"); var restart=Find<Button>("RestartCurrentBridge");
            Until(delegate{return refresh.Enabled && route.Text.Contains("AxonHub");},"sampled route visible on session page");
            Navigate(2);
            var active=Find<Label>("GatewayObservedActive"); var issue=Find<Label>("GatewayDetail");
            var details=Find<TextBox>("GatewayTechnicalDetails"); var toggle=Find<CheckBox>("GatewayTechnicalToggle");
            Check(active.Text.Contains("未知") && !details.Visible,"missing count stays unknown; technical command is initially folded");
            toggle.Checked=true; Check(details.Visible && details.ReadOnly && details.Text.Contains("<隔离样例>"),"technical detail expands read-only");
            Pump(100);
            Check(details.GetPositionFromCharIndex(details.TextLength-1).Y + details.Font.Height <= details.ClientSize.Height,
                "last command line fits without a second scrollbar");
            var failed=RunningBridge(); failed.Error="隔离样例：读取失败"; failed.ActiveRequests=0; Fixture=failed; refresh.PerformClick();
            Until(delegate{return refresh.Enabled && issue.Text.Contains(failed.Error) && details.Visible;},"expanded details and probe failure both remain visible");
            Check(active.Text.StartsWith("0"),"observed zero is distinct from absent telemetry");
            toggle.Checked=false; Fixture=RunningBridge(); refresh.PerformClick(); Until(delegate{return refresh.Enabled && !issue.Text.Contains(failed.Error);},"observed error clears on fresh recovery");
            CheckButtons(Form); Save("gateway-status"); int observed=ProbeCount;
            Navigate(1);
            var gallery=Find<Panel>("GatewayTargets"); var submit=Find<Button>("SwitchSelectedTarget");
            var cards=new RadioButton[Config.Targets.Length];
            for(int i=0;i<cards.Length;i++) cards[i]=Find<RadioButton>("GatewayCard_"+Config.Targets[i].Id);
            Target dev = Config.ById("axo"), stock = Config.ById("axonhub");
            var devCard = cards[Array.IndexOf(Config.Targets, dev)];
            var stockCard = cards[Array.IndexOf(Config.Targets, stock)];
            var name=Find<Label>("GatewayTargetName"); var endpoint=Find<Label>("GatewayTargetEndpoint");
            var planned=Find<Label>("GatewayRoutePreview"); var observedRoute=Find<Label>("GatewayRouteDestination");
            var risk=Find<Label>("GatewaySwitchReason");
            Check(planned.Text=="尚未选择" && observedRoute.Text=="AxonHub","preview starts empty, distinct from observed route");
            Check(Array.TrueForAll(cards,delegate(RadioButton card){return !card.Checked;}) && !submit.Enabled && restart.Enabled,"no implicit choice; restart stays independent");
            foreach(RadioButton card in cards)
            {
                Target target=(Target)card.Tag; card.PerformClick(); Pump(30);
                Check(card.Checked && card.Image!=null && card.Font.Size>=13 && card.Width>=Dpi.S(200) && card.Height>=Dpi.S(96),"large whole-card target with its panel icon: "+target.Id);
                Check(name.Text.Contains(target.Label) && endpoint.Text.Contains(target.Endpoint),"preview "+target.Id+" before committing");
                Check(planned.Text==target.Label && observedRoute.Text=="AxonHub","selection changes the proposed destination only");
                Check(!submit.Enabled || submit.Tag==target,"action bound to visible preview");
                Check(target==Fixture.Which ? !submit.Enabled : submit.Enabled,"current route cannot be re-applied: "+target.Id);
            }
            cards[0].PerformClick(); cards[0].Focus();
            int nextRow=Array.FindIndex(cards,delegate(RadioButton card){return card.Top>cards[0].Top;});
            var down=Message.Create(cards[0].Handle,0x100,(IntPtr)Keys.Down,IntPtr.Zero);
            cards[0].PreProcessMessage(ref down); Pump(60);
            Check(nextRow>0 && cards[nextRow].Checked && !cards[0].Checked,"Down selects the next visual row of cards");
            stockCard.PerformClick();
            Check(stockCard.Checked && !submit.Enabled,"selecting the current AxonHub route disables switching");
            ClickAt(devCard,devCard.Width-Dpi.S(16),devCard.Height-Dpi.S(14)); Pump(50);
            Check(devCard.Checked && submit.Tag==dev && submit.Enabled,"clicking the card's blank corner selects a non-current target without committing");
            Check(ProbeCount==observed && SwitchCount==0 && !File.Exists(RequestFor("s12")),"browsing routes never starts a probe, switch or session action");
            Check(risk.Text.Contains("未知"),"an absent in-flight count is not presented as zero in change preview");
            Fixture=RunningBridge(); Fixture.ActiveRequests=3; refresh.PerformClick();
            Until(delegate{return refresh.Enabled && risk.Text.Contains("3 个在途请求");},"in-flight risk and safe next step stay next to switch action");
            CheckButtons(Form); Save("gateway-targets");
            var activity=Find<Label>("ActivityStatus");
            Check(submit.Text == "切换" && submit.Enabled && submit.Tag == dev, "direct switch to axo remains available after refresh without ellipsis confirmation prompt");
            // 1. Direct switch succeeds without any confirmation or success popup; status bar & controller.log record success.
            SwitchMock = delegate(Target target, Snapshot current, Action<string> log)
            {
                log("隔离样例：切换到 " + target.Label);
                Fixture = RunningBridge(target, 4101);
                return new Outcome { Ok = true, Result = "已启动", Pid = 4101 };
            };
            int switchesBefore = SwitchCount;
            submit.PerformClick();
            Until(delegate { return refresh.Enabled && SwitchCount == switchesBefore + 1 && route.Text.Contains(dev.Label) && activity.Text.Contains("切换成功：" + dev.Label); },
                "clicking switch executes immediately without confirmation or success popup and records success in status bar");
            Check(activity.ForeColor == Skin.Green && GetLastActivePopup(Form.Handle) == Form.Handle, "switch success highlights status bar in green with no popup");
            Check(File.Exists(Config.ControllerLogPath) && File.ReadAllText(Config.ControllerLogPath).Contains("GUI 切换 " + dev.Id + " | 成功"),
                "direct switch writes success record to controller.log");
            // 2. Direct switch failure still reports error popup and highlights status bar in red (even when Detail is null).
            Check(!submit.Enabled && submit.Tag == dev, "newly current axo cannot be switched to again");
            stockCard.PerformClick(); Pump(30);
            Check(stockCard.Checked && submit.Enabled && submit.Tag == stock, "switch back to AxonHub targets a different route");
            SwitchMock = delegate(Target target, Snapshot current, Action<string> log)
            {
                if (target != stock || current.Which != dev) return Outcome.Fail("unexpected route for failed switch");
                return Outcome.Fail("隔离样例：旧桥未停干净");
            };
            DismissErrorPopup(submit.PerformClick, "direct switch failure", "omp 桥接");
            Until(delegate { return refresh.Enabled && activity.Text.Contains("切换失败：隔离样例：旧桥未停干净"); },
                "switch failure updates status bar and shows error popup");
            Check(SwitchCount == switchesBefore + 2 && activity.ForeColor == Skin.Red && route.Text.Contains(dev.Label), "failed switch keeps previous route and marks status bar red");
            SwitchMock = null;
            // Restore AxonHub fixture for restart confirmation & remaining checks.
            Fixture = RunningBridge(); refresh.PerformClick();
            Until(delegate { return refresh.Enabled && route.Text.Contains("AxonHub") && restart.Enabled; }, "restored AxonHub fixture after direct switch tests");
            devCard.PerformClick(); Pump(30);
            CancelConfirmation(restart,"确认重新启动当前桥");
            Check(route.Text.Contains("AxonHub") && submit.Tag==dev && submit.Enabled && restart.Enabled && activity.Text.Contains("已取消重启") && SwitchCount==switchesBefore+2,"cancellation leaves sampled route unchanged and reports no action");
            Fixture = new Snapshot { Port=Config.Port,State=PortState.UnknownOccupant,ListenerPid=3200,ListenerCount=1,ListenerImage="fixture.exe" };
            refresh.PerformClick(); Check(!submit.Enabled && !restart.Enabled && route.Text.Contains("AxonHub") && clock.Text.Contains("重新探测"),"probing labels old sample and gates destructive actions");
            Until(delegate{return refresh.Enabled && !submit.Enabled && !restart.Enabled && !route.Text.Contains("AxonHub");},"unknown occupant cannot be stopped");
            Fixture=new Snapshot {Port=Config.Port, State=PortState.Free}; refresh.PerformClick();
            Until(delegate{return refresh.Enabled && submit.Enabled && !restart.Enabled && route.Text.Contains("空闲");},"free port permits an explicit target but not restart");
            Fixture=RunningBridge(); refresh.PerformClick(); Until(delegate{return refresh.Enabled && restart.Enabled && submit.Enabled && submit.Tag==dev;},"safe route readback recovered with axo selected");
            Snapshot changed=RunningBridge(dev, 4101);
            Fixture=changed; submit.PerformClick();
            Until(delegate{return refresh.Enabled && !submit.Enabled && route.Text.Contains(dev.Label) && activity.Text.Contains("已是当前上游") && SwitchCount==switchesBefore+2;},"stale preview never restarts a newly-current target");
            Fixture=RunningBridge(); refresh.PerformClick(); Until(delegate{return refresh.Enabled && submit.Enabled && submit.Tag==dev;},"explicit switch available after next sample");
            Check(Program.ReviewTarget(new[] {"--confirm-route", "axo"}) == dev && Program.ReviewTarget(new[] {"--confirm-route", "axonhub"}) == stock,
                  "desktop arguments resolve only the requested local endpoints");
            Check(Program.ReviewTarget(new[] {"--confirm-route", "axo-copy"}) == null && Program.ReviewTarget(new[] {"--confirm-route", "axo", "extra"}) == null, "unexpected shortcut targets/arguments are refused");
            CancelConfirmation(delegate { Form.ReviewRoute(dev); }, "development shortcut", "确认切换桥接");
            Check(submit.Tag == dev && route.Text.Contains("AxonHub") && activity.Text.Contains("已取消切换"), "development shortcut cancellation leaves current bridge alone");
            Check(SendMessage(Form.Handle, Program.ReviewMessage, (IntPtr)2, IntPtr.Zero) == (IntPtr)1, "existing window receives stock review");
            Until(delegate{return submit.Tag == stock && refresh.Enabled && activity.Text.Contains("已是当前上游");}, "stock shortcut observes same route without restarting");
            Fixture=changed;
            CancelConfirmation(delegate { Check(SendMessage(Form.Handle, Program.ReviewMessage, (IntPtr)2, IntPtr.Zero)==(IntPtr)1,"existing window receives requested route"); }, "stock shortcut", "确认切换桥接");
            Check((Target)submit.Tag==stock && activity.Text.Contains("已取消切换"),"existing window confirmation does not switch on cancel");
            Form.Enabled=false;
            try { Check(SendMessage(Form.Handle, Program.ReviewMessage, (IntPtr)1, IntPtr.Zero)==(IntPtr)2, "modal owner refuses a second route without queuing it"); }
            finally { Form.Enabled=true; }
            Check(SwitchCount==switchesBefore+2,"cancelled and same-route reviews never execute a switch");
            Fixture=RunningBridge(); devCard.PerformClick(); refresh.PerformClick(); Until(delegate{return refresh.Enabled && submit.Enabled && submit.Tag==dev;},"review fixture restored");
            Size original=Form.Size;
            Form.WindowState=FormWindowState.Normal; Form.Size=Form.MinimumSize; Pump(160);
            Check(cards[0].Top==cards[1].Top && cards[2].Top>cards[0].Top,"narrow gallery reflows to two columns");
            gallery.ScrollControlIntoView(cards[cards.Length-1]); Pump(80); Reach(cards[cards.Length-1],tabs);
            cards[cards.Length-1].PerformClick(); Check(submit.Tag==Config.Targets[cards.Length-1],"last card reachable at minimum size");
            gallery.ScrollControlIntoView(devCard); devCard.PerformClick();
            Check(submit.Enabled && submit.Tag==dev,"non-current axo remains selectable at minimum size");
            Reach(restart,tabs); Reach(submit,tabs); CheckButtons(Form); Save("targets-minimum");
            Navigate(2); Reach(Find<Button>("DesktopStartupToggle"),tabs); CheckButtons(Form); CheckMethodBadge(tabs); Save("status-minimum");
            Navigate(0); Reach(Find<Button>("SaveFrontdeskModels"),tabs); CheckButtons(Form);
            Form.Size=original; Pump(160);
        }
        private static void RunChecks()
        {
            try
            {
                var list=Find<ListView>("FrontdeskSessionSelector");
                var search=Find<TextBox>("SessionSearch");
                var tabs=Find<Panel>("WorkbenchPages");
                var front=Find<Button>("FrontdeskFront");
                var normal=Find<Button>("FrontdeskNormal");
                var apply=Find<Button>("SaveFrontdeskModels");
                var frontModel=Find<Panel>("FrontendModelSelector");
                var backend=Find<Panel>("BackendModelSelector");
                var receipt=Find<Label>("FrontdeskStatus");
                Until(delegate{return !apply.Enabled && list.Items.Count==0;},"empty state");
                Check(!apply.Visible && !front.Visible,"empty selection does not expose an unusable form");
                for(int i=0;i<40;i++) States.Add("s"+i.ToString("D2"),NewState("s"+i.ToString("D2"),i==12?LongTitle:"对话 "+i+"：独立项目维护与需求讨论",true));
                Flush(); Heartbeat=new System.Windows.Forms.Timer {Interval=3000}; Heartbeat.Tick+=delegate{Flush();}; Heartbeat.Start();
                Until(delegate{return list.Items.Count==40;},"session roster");
                Check(list.SelectedItems.Count==0,"do not guess target conversation");
                Check(list.Items[0].Bounds.Height>=Dpi.S(82) && list.Font.Size>=14,"large session title and spaced rectangular hit area");
                Check(list.OwnerDraw && list.HeaderStyle==ColumnHeaderStyle.None && list.Columns.Count==1,"no visible column header or narrow cell targets");
                Rectangle first=list.Items[0].Bounds;
                ClickAt(list,first.Right-Dpi.S(20),first.Top+first.Height/2); Pump(60);
                Check(list.SelectedItems.Count==1 && list.SelectedItems[0]==list.Items[0],"far edge of the session card selects the whole session");
                search.Text="发布前检查";
                Until(delegate{return list.Items.Count==1;},"search Chinese title");
                SelectId(list,"s12");
                string[] families = { "any", "opus", "ds", "glm", "gpt", "kk", "mm" };
                Until(delegate{return front.Enabled && frontModel.Visible && backend.Visible;},"both model rows available");
                Pump(100);
                foreach(string family in families) {
                    var a=Find<RadioButton>("FrontendModelSelector_"+family);
                    var b=Find<RadioButton>("BackendModelSelector_"+family);
                    Check(a.Visible && b.Visible && a.Left==b.Left && a.Width==b.Width && a.Width>=TextRenderer.MeasureText(family,a.Font).Width,
                        "readable aligned model choice in both rows: "+family);
                }
                Check(Find<Label>("SelectedSessionTitle").Text.Contains(LongTitle),"full selected title shown");
                var any=Find<RadioButton>("FrontendModelSelector_any"); var glm=Find<RadioButton>("BackendModelSelector_glm");
                var mm=Find<RadioButton>("BackendModelSelector_mm");
                ClickAt(any,any.Width/2,any.Height/2); Pump(80);
                glm.PerformClick();
                Check(any.Checked && glm.Checked && !File.Exists(RequestFor("s12")),"clicks edit separate model drafts, never submit");
                var all=Find<RadioButton>("SessionStateFilter_全部");
                var idle=Find<RadioButton>("SessionStateFilter_空闲");
                var busy=Find<RadioButton>("SessionStateFilter_忙碌");
                all.Focus(); var end=Message.Create(all.Handle,0x100,(IntPtr)Keys.End,IntPtr.Zero);
                all.PreProcessMessage(ref end); Check(busy.Checked,"keyboard selects busy tab");
                Until(delegate{return list.Items.Count==0 && !apply.Visible;},"busy filter and text search intersect; hidden target cannot submit");
                Find<Button>("RecoverSessionSelection").PerformClick();
                Check(all.Checked && search.TextLength==0 && list.SelectedItems.Count==1 && SessionAt(list.SelectedItems[0]).SessionId=="s12" && glm.Checked,"reset both filters restores exact target and draft");
                glm.Focus(); Pump(1300);
                Check(any.Checked && glm.Checked && glm.Focused,"draft selections and keyboard focus survive polling");
                search.Text="no-such-conversation";
                Until(delegate{return list.Items.Count==0;},"no search match");
                Check(!front.Enabled && !apply.Enabled,"hidden target cannot be operated");
                Check(search.Focused && !File.Exists(RequestFor("s12")),"lost model target returns focus to search, never to a command");
                Check(!apply.Visible,"filter-hidden target has no actionable form");
                search.Clear();
                Until(delegate{return list.Items.Count==40;},"clear search");
                Check(SessionAt(list.Items[0]).SessionId=="s00" && SessionAt(list.Items[12]).SessionId=="s12" && SessionAt(list.Items[39]).SessionId=="s39", "restored rows retain their real order around the filtered selection");
                Check(SessionAt(list.SelectedItems[0]).SessionId=="s12" && any.Checked && glm.Checked,"clearing search restores the same target and drafts");
                SelectId(list,"s30");
                any.PerformClick(); glm.PerformClick();
                // Polling must not pull the list back to the selection's row.
                list.TopItem=list.Items[25]; int top=list.TopItem.Index;
                Form.WindowState=FormWindowState.Normal; Form.Activate(); Form.BringToFront(); search.Focus();
                Control focusBefore=Form.ActiveControl; Pump(1400);
                Check(focusBefore==search && list.TopItem.Index==top && Form.ActiveControl==focusBefore,
                    "polling preserves scroll and logical focus (expected="+top+", actual="+list.TopItem.Index+
                    ", before="+(focusBefore==null?"null":focusBefore.Name)+", after="+(Form.ActiveControl==null?"null":Form.ActiveControl.Name)+
                    ", window="+Form.WindowState+", focused="+search.Focused+")");
                list.Focus();
                SendMessage(list.Handle,0x100,new IntPtr((int)Keys.Down),IntPtr.Zero);
                SendMessage(list.Handle,0x101,new IntPtr((int)Keys.Down),IntPtr.Zero); Pump(150);
                Check(SessionAt(list.SelectedItems[0]).SessionId=="s31","keyboard selects next conversation");
                Navigate(0); SelectId(list,"s12"); any.PerformClick(); glm.PerformClick();
                front.PerformClick();
                Until(delegate{return File.Exists(RequestFor("s12"));},"mode request");
                var mode=Request("s12");
                Check(!mode.ContainsKey("frontendModel") && !mode.ContainsKey("backendModel"),"mode does not submit model drafts");
                Reply("s12",mode,true);
                Until(delegate{return receipt.Text.Contains("已完成") && normal.Enabled;},"mode receipt");
                mm.PerformClick();
                apply.PerformClick();
                Until(delegate{return File.Exists(RequestFor("s12"));},"model request");
                var model=Request("s12");
                Check((string)model["frontendModel"]=="any/any" && (string)model["backendModel"]=="mm/mm","front any and backend mm routed to target");
                Check((bool)model["enabled"],"apply keeps front mode");
                Reply("s12",model,false);
                Until(delegate{return receipt.Text.Contains("拒绝");},"failure feedback");
                Check(any.Checked && mm.Checked,"failure preserves draft");
                apply.PerformClick(); Until(delegate{return File.Exists(RequestFor("s12"));},"retry model request");
                model=Request("s12"); Reply("s12",model,true);
                Until(delegate{return receipt.Text.Contains("已完成");},"model readback success");
                var remembered=States["s12"]; States.Remove("s12"); File.Delete(PathFor("s12"));
                Until(delegate{return !apply.Visible && receipt.Text.Contains("历史记录");},"offline target hides operations but preserves its historical receipt");
                Check(Find<Label>("SelectedSessionTitle").Text.Contains(LongTitle),"offline target identity remains explicit");
                States["s12"]=remembered; Flush();
                Until(delegate{return apply.Visible && apply.Enabled && SessionAt(list.SelectedItems[0]).SessionId=="s12";},"fresh heartbeat restores the same target without auto-selecting another");
                States["s12"]["busy"]=true; Flush(); search.Focus();
                Until(delegate{return !apply.Enabled && !normal.Enabled;},"busy controls");
                idle.PerformClick(); Until(delegate{return list.Items.Count==39 && !apply.Visible;},"busy heartbeat drops selected target from idle filter without retargeting");
                Check(list.SelectedItems.Count==0,"idle filter does not silently choose an available session");
                States["s12"]["busy"]=false; Flush();
                Until(delegate{return apply.Enabled && list.SelectedItems.Count==1 && SessionAt(list.SelectedItems[0]).SessionId=="s12";},"idle recovery restores same filtered target");
                all.PerformClick();
                object[] catalog=(object[])States["s12"]["models"];
                States["s12"]["models"]=new object[]{catalog[1],catalog[2]}; Flush();
                Until(delegate{return !mm.Visible && !apply.Enabled && any.Checked && !glm.Checked;},"missing backend choice cannot silently fall back");
                States["s12"]["models"]=new object[]{catalog[6]}; Flush();
                Until(delegate{return !backend.Visible && !apply.Enabled && Find<Label>("ModelSelectionHint").Text.Contains("没有可选模型");},
                    "unsupported catalog explains why the model editor is unavailable");
                States["s12"]["models"]=catalog; Flush();
                Until(delegate{return mm.Visible && mm.Checked && apply.Enabled;},"catalog recovery restores the same model");
                States["s12"].Remove("models"); Flush();
                Until(delegate{return !apply.Enabled;},"old extension");
                string guidance=Find<Label>("ModelSelectionHint").Text;
                Check(guidance.Contains("启动") || guidance.Contains("恢复"),"old extension shows next steps next to the disabled selectors");
                States["s12"]=NewState("s12",LongTitle,true); Flush();
                Until(delegate{return apply.Enabled;},"new extension recovery");
                search.Text="发布前检查"; Until(delegate{return list.Items.Count==1;},"selected search");
                SelectId(list,"s12");
                // Representative matrix with artificial session titles, statuses and projects only.
                var keep=new HashSet<string> { "s02", "s06", "s09", "s12", "s16", "s24", "s28", "s31" };
                foreach(string id in new List<string>(States.Keys)) if(!keep.Contains(id)) { States.Remove(id); File.Delete(PathFor(id)); }
                States["s02"]["sessionName"]="整理版本发布清单"; States["s02"]["busy"]=true; States["s02"]["cwd"]=@"E:\示例\发布维护";
                States["s06"]["sessionName"]="核对备份与回退文件"; States["s06"]["cwd"]=@"E:\示例\部署巡检";
                States["s09"]["sessionName"]="汇总本地日志"; States["s09"]["busy"]=true; States["s09"]["cwd"]=@"E:\示例\故障排查";
                States["s16"]["sessionName"]="检查接口等待时间"; States["s16"]["enabled"]=true; States["s16"]["frontendModel"]="glm/glm"; States["s16"]["cwd"]=@"E:\示例\性能检查";
                States["s24"]["sessionName"]="补全离线回归用例"; States["s24"]["frontendModel"]="ds/ds"; States["s24"]["cwd"]=@"E:\示例\离线测试";
                States["s28"]["sessionName"]="更新内部使用说明"; States["s28"]["frontendModel"]="gpt/gpt"; States["s28"]["cwd"]=@"E:\示例\文档维护";
                States["s31"]["sessionName"]="规划下一版验收场景"; States["s31"]["frontendModel"]="opus/opus"; States["s31"]["cwd"]=@"E:\示例\工作台";
                States["s12"]["frontendSelection"]="any/any"; States["s12"]["backendModel"]="glm/glm";
                Flush(); search.Clear(); Until(delegate{return list.Items.Count==keep.Count;},"selection stable after roster shrinks");
                Pump(160);
                var toNext=Message.Create(any.Handle,0x100,(IntPtr)Keys.Right,IntPtr.Zero);
                any.PreProcessMessage(ref toNext);
                Check(Find<RadioButton>("FrontendModelSelector_opus").Checked && glm.Checked && !File.Exists(RequestFor("s12")),
                    "arrow key edits only the front row draft");
                Save("model-draft");
                any.PerformClick(); search.Focus();
                var targetTitle=Find<Label>("SelectedSessionTitle");
                Rectangle matrix=Form.RectangleToClient(list.RectangleToScreen(list.ClientRectangle));
                Rectangle chosen=Form.RectangleToClient(targetTitle.RectangleToScreen(targetTitle.ClientRectangle));
                Check(chosen.Top>=matrix.Bottom && matrix.Width>Form.ClientSize.Width*0.70,"wide session cards above the selected-object controls");
                Save("workbench-default"); CheckButtons(Form); GatewayWorkflow(tabs);
                Form.WindowState=FormWindowState.Normal; Form.Size=Form.MinimumSize; Pump(250);
                Rectangle listBounds=Form.RectangleToClient(list.RectangleToScreen(list.ClientRectangle));
                Check(listBounds.Width>=Dpi.S(540) && listBounds.Height>=Dpi.S(140),
                    "minimum window still offers usable conversation list: "+listBounds+", window="+Form.WindowState+", size="+Form.Size);
                Reach(any,tabs); Reach(mm,tabs); Reach(apply,tabs);
                Check(!frontModel.HorizontalScroll.Visible && !backend.HorizontalScroll.Visible &&
                    any.RectangleToScreen(any.ClientRectangle).Left==Find<RadioButton>("BackendModelSelector_any").RectangleToScreen(any.ClientRectangle).Left,
                    "narrow window retains aligned front and back choices without horizontal scrolling");
                Save("workbench-minimum");
                Form.WindowState=FormWindowState.Minimized; Pump(100);
                Form.WindowState=FormWindowState.Normal; Pump(250);
                Check(list.Items.Count==keep.Count && SessionAt(list.SelectedItems[0]).SessionId=="s12" && apply.Enabled,
                    "minimize and restore preserve selection and usable actions");
                Form.WindowState=FormWindowState.Maximized; Pump(250); Save("workbench-maximized");
                Form.Close();
            }
            catch(Exception ex) { Failure=ex; Save("failure"); Form.Close(); }
        }
    }
}
