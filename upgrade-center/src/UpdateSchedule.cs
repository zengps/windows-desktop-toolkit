using System;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using System.Xml.Linq;

namespace UpgradeCenter
{
    // Windows 计划任务是唯一的设置来源。0 表示每天 08:00，其余为连续间隔小时数。
    internal sealed class UpdateSchedule
    {
        internal const int MaxHours = 12;
        private const string TaskName = "UpgradeCenter-DailyUpdate";
        private const int TaskUpdate = 4, InteractiveToken = 3;
        private static readonly XNamespace Ns = "http://schemas.microsoft.com/windows/2004/02/mit/task";

        internal readonly int Hours;
        internal readonly bool Enabled;
        internal readonly DateTime NextRun;

        private UpdateSchedule(object registered, XElement trigger)
        {
            dynamic task = registered;
            Hours = ReadHours(trigger);
            Enabled = (bool)task.Enabled && ((bool?)trigger.Element(Ns + "Enabled") ?? true);
            NextRun = Enabled ? (DateTime)task.NextRunTime : DateTime.MinValue;
        }

        private static int ReadHours(XElement trigger)
        {
            XElement repeat = trigger.Element(Ns + "Repetition");
            if (trigger.Element(Ns + "EndBoundary") == null &&
                ((TimeSpan?)trigger.Element(Ns + "RandomDelay") ?? TimeSpan.Zero) == TimeSpan.Zero)
            {
                if (trigger.Name == Ns + "CalendarTrigger" && repeat == null &&
                    (int?)trigger.Elements(Ns + "ScheduleByDay").Elements(Ns + "DaysInterval").SingleOrDefault() == 1 &&
                    ((DateTime)trigger.Element(Ns + "StartBoundary")).TimeOfDay == TimeSpan.FromHours(8))
                    return 0;
                if (trigger.Name == Ns + "TimeTrigger" && repeat != null && repeat.Element(Ns + "Duration") == null)
                {
                    TimeSpan span = (TimeSpan)repeat.Element(Ns + "Interval");
                    if (span.Hours >= 1 && span.Hours <= MaxHours && span == TimeSpan.FromHours(span.Hours))
                        return span.Hours;
                }
            }
            throw new InvalidOperationException("当前计划使用了自定义触发器，不能直接替换。");
        }

        private static XElement CreateTrigger(int hours, DateTime now)
        {
            DateTime first = hours == 0 ? now.Date.AddHours(8) : now.AddHours(hours);
            if (first <= now) first = first.AddDays(1);
            XElement start = new XElement(Ns + "StartBoundary", first.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture));
            if (hours == 0)
                return new XElement(Ns + "CalendarTrigger", start,
                    new XElement(Ns + "ScheduleByDay", new XElement(Ns + "DaysInterval", 1)));

            // 单次起点 + 无限重复。不能每天重新起算，否则每 5 小时会在跨天时缩短一次。
            return new XElement(Ns + "TimeTrigger",
                new XElement(Ns + "Repetition", new XElement(Ns + "Interval", TimeSpan.FromHours(hours))), start);
        }

        internal static UpdateSchedule Read() { return Access(null); }

        internal static UpdateSchedule Change(int hours)
        {
            if (hours < 0 || hours > MaxHours) throw new ArgumentOutOfRangeException("hours");
            return Access(hours);
        }

        private static UpdateSchedule Access(int? requested)
        {
            dynamic service = null, folder = null, task = null;
            try
            {
                service = Activator.CreateInstance(Type.GetTypeFromProgID("Schedule.Service", true));
                service.Connect();
                folder = service.GetFolder(@"\");
                task = folder.GetTask(TaskName);
                XElement document = XElement.Parse((string)task.Xml);
                XElement action = document.Element(Ns + "Actions").Elements().Single();
                XElement owner = document.Element(Ns + "Principals").Elements(Ns + "Principal").Single();
                XElement trigger = document.Element(Ns + "Triggers").Elements().Single();
                if (action.Name != Ns + "Exec" || (string)action.Element(Ns + "Arguments") != "--daily" ||
                    !String.Equals((string)action.Element(Ns + "Command"), Config.Root + @"\bin\UpgradeCenter.exe", StringComparison.OrdinalIgnoreCase) ||
                    !String.Equals((string)action.Element(Ns + "WorkingDirectory"), Config.Root, StringComparison.OrdinalIgnoreCase) ||
                    (string)owner.Element(Ns + "LogonType") != "InteractiveToken" || (string)owner.Element(Ns + "RunLevel") == "HighestAvailable")
                    throw new InvalidOperationException("计划任务的程序或运行身份与升级中心不符。");

                UpdateSchedule current = new UpdateSchedule((object)task, trigger);
                if (!requested.HasValue || requested.Value == current.Hours) return current;
                if (!current.Enabled) throw new InvalidOperationException("Windows 已禁用自动更新计划。");

                trigger.ReplaceWith(CreateTrigger(requested.Value, DateTime.Now));
                XElement description = document.Elements(Ns + "RegistrationInfo").Elements(Ns + "Description").SingleOrDefault();
                if (description != null && description.Value == "Daily unattended update checks for Upgrade Center at 08:00 local time; missed runs are skipped.")
                    description.Value = "Unattended update checks for Upgrade Center; missed runs are skipped.";

                // 仅更新已存在的任务，保留原用户、权限、动作及错过/重叠处理策略。
                object saved = folder.RegisterTask(TaskName, document.ToString(SaveOptions.DisableFormatting),
                    TaskUpdate, (string)owner.Element(Ns + "UserId"), null, InteractiveToken, null);
                try
                {
                    XElement actual = XElement.Parse((string)((dynamic)saved).Xml);
                    UpdateSchedule result = new UpdateSchedule(saved, actual.Element(Ns + "Triggers").Elements().Single());
                    if (result.Hours != requested.Value || !result.Enabled)
                        throw new InvalidOperationException("Windows 未保存所选的更新频率。");
                    return result;
                }
                finally { Marshal.ReleaseComObject(saved); }
            }
            finally
            {
                if (task != null) Marshal.ReleaseComObject((object)task);
                if (folder != null) Marshal.ReleaseComObject((object)folder);
                if (service != null) Marshal.ReleaseComObject((object)service);
            }
        }
    }
}
