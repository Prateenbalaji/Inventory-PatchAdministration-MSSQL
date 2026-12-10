using System;
using System.Collections.Generic;
using System.Data;

namespace PatchAdministration
{
    internal class ScheduleInfo
    {
        public string Type = "PatchTuesday";      // PatchTuesday | NthWeekday | OneTime
        public int OffsetDays;                     // PatchTuesday
        public int WeekOfMonth = 2;                // NthWeekday 1-4, 5 = last
        public int WeekDay = 6;                    // NthWeekday 0 = Sunday
        public DateTime? OneTimeDate;              // OneTime
        public TimeSpan StartTime = new TimeSpan(22, 0, 0);
        public int DurationMin = 120;
        public bool Enabled = true;

        public static ScheduleInfo FromRow(DataRow r)
        {
            if (r == null || r["ScheduleType"] == DBNull.Value) return null;
            return new ScheduleInfo
            {
                Type = Convert.ToString(r["ScheduleType"]),
                OffsetDays = r["OffsetDays"] == DBNull.Value ? 0 : Convert.ToInt32(r["OffsetDays"]),
                WeekOfMonth = r["WeekOfMonth"] == DBNull.Value ? 2 : Convert.ToInt32(r["WeekOfMonth"]),
                WeekDay = r["WeekDay"] == DBNull.Value ? 6 : Convert.ToInt32(r["WeekDay"]),
                OneTimeDate = r["OneTimeDate"] == DBNull.Value ? (DateTime?)null : Convert.ToDateTime(r["OneTimeDate"]),
                StartTime = r["StartTime"] == DBNull.Value ? new TimeSpan(22, 0, 0) : (TimeSpan)r["StartTime"],
                DurationMin = r["DurationMin"] == DBNull.Value ? 120 : Convert.ToInt32(r["DurationMin"]),
                Enabled = r["IsEnabled"] == DBNull.Value || Convert.ToBoolean(r["IsEnabled"]),
            };
        }
    }

    internal static class ScheduleCalc
    {
        static readonly string[] Ord = { "", "1st", "2nd", "3rd", "4th", "Last" };

        /// <summary>n = 1..4, 5 = last occurrence in the month.</summary>
        public static DateTime NthWeekday(int year, int month, DayOfWeek dow, int n)
        {
            if (n >= 5)
            {
                var d = new DateTime(year, month, DateTime.DaysInMonth(year, month));
                while (d.DayOfWeek != dow) d = d.AddDays(-1);
                return d;
            }
            var first = new DateTime(year, month, 1);
            int diff = ((int)dow - (int)first.DayOfWeek + 7) % 7;
            return first.AddDays(diff + 7 * (Math.Max(n, 1) - 1));
        }

        /// <summary>Microsoft Patch Tuesday = 2nd Tuesday of the month.</summary>
        public static DateTime PatchTuesday(int year, int month) => NthWeekday(year, month, DayOfWeek.Tuesday, 2);

        static DateTime? Occurrence(ScheduleInfo s, int year, int month)
        {
            switch (s.Type)
            {
                case "PatchTuesday": return PatchTuesday(year, month).AddDays(s.OffsetDays) + s.StartTime;
                case "NthWeekday": return NthWeekday(year, month, (DayOfWeek)s.WeekDay, s.WeekOfMonth) + s.StartTime;
                default: return null;
            }
        }

        /// <summary>Next window starts whose window has not yet ended at <paramref name="from"/>.</summary>
        public static List<DateTime> Next(ScheduleInfo s, DateTime from, int count)
        {
            var list = new List<DateTime>();
            if (s == null) return list;
            if (s.Type == "OneTime")
            {
                if (s.OneTimeDate.HasValue)
                {
                    var dt = s.OneTimeDate.Value.Date + s.StartTime;
                    if (dt.AddMinutes(s.DurationMin) >= from) list.Add(dt);
                }
                return list;
            }
            // start one month back: a Patch-Tuesday offset can push last month's window into this month
            var m = new DateTime(from.Year, from.Month, 1).AddMonths(-1);
            for (int i = 0; i < 36 && list.Count < count; i++, m = m.AddMonths(1))
            {
                var o = Occurrence(s, m.Year, m.Month);
                if (o.HasValue && o.Value.AddMinutes(s.DurationMin) >= from && !list.Contains(o.Value)) list.Add(o.Value);
            }
            list.Sort();
            if (list.Count > count) list.RemoveRange(count, list.Count - count);
            return list;
        }

        public static DateTime? NextOne(ScheduleInfo s, DateTime from)
        {
            if (s == null || !s.Enabled) return null;
            var l = Next(s, from, 1);
            return l.Count > 0 ? l[0] : (DateTime?)null;
        }

        public static string Describe(ScheduleInfo s)
        {
            if (s == null) return "(no schedule)";
            string t = DateTime.Today.Add(s.StartTime).ToString("HH:mm");
            string dur = s.DurationMin % 60 == 0 ? $"{s.DurationMin / 60}h" : $"{s.DurationMin}m";
            string txt;
            switch (s.Type)
            {
                case "PatchTuesday":
                    txt = s.OffsetDays == 0 ? "Patch Tuesday" :
                          $"Patch Tuesday {(s.OffsetDays > 0 ? "+" : "")}{s.OffsetDays}d ({(DayOfWeek)(((int)DayOfWeek.Tuesday + s.OffsetDays % 7 + 7) % 7)})";
                    break;
                case "NthWeekday":
                    txt = $"{Ord[Math.Min(Math.Max(s.WeekOfMonth, 1), 5)]} {(DayOfWeek)s.WeekDay} monthly";
                    break;
                default:
                    txt = s.OneTimeDate.HasValue ? "One time " + s.OneTimeDate.Value.ToString("MM/dd/yyyy") : "One time";
                    break;
            }
            return $"{txt} @ {t} for {dur}{(s.Enabled ? "" : " [DISABLED]")}";
        }
    }
}
