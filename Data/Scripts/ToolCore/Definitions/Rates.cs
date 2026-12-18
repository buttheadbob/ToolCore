using ProtoBuf;
using System;
using System.Collections.Generic;
using System.Xml.Serialization;
using static ToolCore.Comp.ToolComp;

namespace ToolCore.Definitions
{
    /// <summary>
    /// Rate multipliers set by the server's admins, one set per tool kind. 1 is the tool's own value from its definition.
    /// Amount scales the work done per pass (voxel cut, weld or grind), Yield the ore a drill gets per cut, and Interval
    /// the ticks between passes (2 = half as often).
    /// </summary>
    [ProtoContract]
    public class RateValues
    {
        [XmlAttribute][ProtoMember(1)] public float DrillAmount = 1f;
        [XmlAttribute][ProtoMember(2)] public float DrillYield = 1f;
        [XmlAttribute][ProtoMember(3)] public float DrillInterval = 1f;
        [XmlAttribute][ProtoMember(4)] public float WeldAmount = 1f;
        [XmlAttribute][ProtoMember(5)] public float WeldInterval = 1f;
        [XmlAttribute][ProtoMember(6)] public float GrindAmount = 1f;
        [XmlAttribute][ProtoMember(7)] public float GrindInterval = 1f;

        /// <summary>The number of values, for code that walks them by index.</summary>
        internal const int Count = 7;

        internal const int DrillAmountIndex = 0, DrillYieldIndex = 1, DrillIntervalIndex = 2, WeldAmountIndex = 3, WeldIntervalIndex = 4, GrindAmountIndex = 5, GrindIntervalIndex = 6;

        internal float Get(int index)
        {
            switch (index)
            {
                case DrillAmountIndex: return DrillAmount;
                case DrillYieldIndex: return DrillYield;
                case DrillIntervalIndex: return DrillInterval;
                case WeldAmountIndex: return WeldAmount;
                case WeldIntervalIndex: return WeldInterval;
                case GrindAmountIndex: return GrindAmount;
                case GrindIntervalIndex: return GrindInterval;
                default: return 1f;
            }
        }

        internal void Set(int index, float value)
        {
            switch (index)
            {
                case DrillAmountIndex: DrillAmount = value; break;
                case DrillYieldIndex: DrillYield = value; break;
                case DrillIntervalIndex: DrillInterval = value; break;
                case WeldAmountIndex: WeldAmount = value; break;
                case WeldIntervalIndex: WeldInterval = value; break;
                case GrindAmountIndex: GrindAmount = value; break;
                case GrindIntervalIndex: GrindInterval = value; break;
            }
        }

        /// <summary>Lowest value an admin may set.</summary>
        internal static float Min(int index)
        {
            if (index == DrillYieldIndex)
                return 0f;
            return IsInterval(index) ? 0.25f : 0.05f;
        }

        /// <summary>Highest value an admin may set.</summary>
        internal static float Max(int index)
        {
            return IsInterval(index) ? 10f : 20f;
        }

        internal static bool IsInterval(int index)
        {
            return index == DrillIntervalIndex || index == WeldIntervalIndex || index == GrindIntervalIndex;
        }

        internal RateValues Copy()
        {
            return (RateValues)MemberwiseClone();
        }

        internal bool SameAs(RateValues other)
        {
            if (other == null)
                return false;
            for (int i = 0; i < Count; i++)
            {
                if (Get(i) != other.Get(i))
                    return false;
            }
            return true;
        }

        /// <summary>Puts every value inside its bounds; a value that is not a number becomes 1.</summary>
        internal void Clamp()
        {
            for (int i = 0; i < Count; i++)
            {
                var v = Get(i);
                if (float.IsNaN(v) || float.IsInfinity(v))
                    v = 1f;
                Set(i, Math.Max(Min(i), Math.Min(Max(i), v)));
            }
        }
    }

    public enum EventRepeat : byte
    {
        Once = 0,
        Daily = 1,
        Weekly = 2,
    }

    /// <summary>
    /// A scheduled event: while it runs, its multipliers apply on top of the base rates. Times are the server's clock, UTC.
    /// Once: starts on Date (yyyy-MM-dd) at StartMinute. Daily: every day at StartMinute. Weekly: every Weekday at StartMinute.
    /// </summary>
    [ProtoContract]
    public class RateEvent
    {
        [XmlAttribute][ProtoMember(1)] public string Name = "Event";
        [XmlAttribute][ProtoMember(2)] public bool Enabled = true;
        [XmlAttribute][ProtoMember(3)] public EventRepeat Repeat = EventRepeat.Weekly;
        [XmlAttribute][ProtoMember(4)] public int Weekday = 6;
        [XmlAttribute][ProtoMember(5)] public string Date = "";
        [XmlAttribute][ProtoMember(6)] public int StartMinute = 18 * 60;
        [XmlAttribute][ProtoMember(7)] public int DurationMinutes = 120;
        [ProtoMember(8)] public RateValues Rates = new RateValues();

        internal RateEvent Copy()
        {
            var copy = (RateEvent)MemberwiseClone();
            copy.Rates = Rates != null ? Rates.Copy() : new RateValues();
            return copy;
        }
    }

    /// <summary>
    /// Admin view of the server's work, sent while the admin panel's status page is open.
    /// </summary>
    [ProtoContract]
    public class AdminStatus
    {
        /// <summary>Tools loaded on the server, and tools working now, by kind: drill, weld, grind.</summary>
        [ProtoMember(1)] public int[] Loaded;
        [ProtoMember(2)] public int[] Working;
        [ProtoMember(3)] public int DrillJobsRunning;
        [ProtoMember(4)] public int DrillJobsWaiting;
        [ProtoMember(5)] public string[] ActiveEvents;
        /// <summary>When each running event ends, in UTC ticks.</summary>
        [ProtoMember(6)] public long[] ActiveEnds;
        [ProtoMember(7)] public RateValues Effective;
    }

    /// <summary>
    /// Event times and the rates in effect. Stateless: every value comes in as an argument.
    /// </summary>
    internal static class RateSchedule
    {
        internal const int MaxEvents = 32;
        internal const int MaxNameLength = 40;
        internal const int MinutesPerDay = 24 * 60;

        internal static int MaxDuration(EventRepeat repeat)
        {
            switch (repeat)
            {
                case EventRepeat.Daily: return MinutesPerDay;
                case EventRepeat.Weekly: return 7 * MinutesPerDay;
                default: return 31 * MinutesPerDay;
            }
        }

        /// <summary>Reads yyyy-MM-dd.</summary>
        internal static bool TryParseDate(string text, out DateTime date)
        {
            date = default(DateTime);
            if (string.IsNullOrEmpty(text))
                return false;
            var parts = text.Trim().Split('-');
            int y, m, d;
            if (parts.Length != 3 || !int.TryParse(parts[0], out y) || !int.TryParse(parts[1], out m) || !int.TryParse(parts[2], out d))
                return false;
            if (y < 2000 || y > 9000 || m < 1 || m > 12 || d < 1 || d > DateTime.DaysInMonth(y, m))
                return false;
            date = new DateTime(y, m, d, 0, 0, 0, DateTimeKind.Utc);
            return true;
        }

        internal static string FormatDate(DateTime date)
        {
            return date.Year.ToString("0000") + "-" + date.Month.ToString("00") + "-" + date.Day.ToString("00");
        }

        /// <summary>The latest start of the event at or before now. False for a once-event with no valid date, or one that starts later.</summary>
        internal static bool LastStart(RateEvent e, DateTime now, out DateTime start)
        {
            var time = TimeSpan.FromMinutes(Math.Max(0, Math.Min(MinutesPerDay - 1, e.StartMinute)));
            switch (e.Repeat)
            {
                case EventRepeat.Daily:
                    start = now.Date + time;
                    if (start > now)
                        start = start.AddDays(-1);
                    return true;
                case EventRepeat.Weekly:
                    var back = ((int)now.DayOfWeek - e.Weekday + 7) % 7;
                    start = now.Date.AddDays(-back) + time;
                    if (start > now)
                        start = start.AddDays(-7);
                    return true;
                default:
                    DateTime date;
                    if (!TryParseDate(e.Date, out date))
                    {
                        start = default(DateTime);
                        return false;
                    }
                    start = date + time;
                    return start <= now;
            }
        }

        /// <summary>The next start after now. False when the event will not start again.</summary>
        internal static bool NextStart(RateEvent e, DateTime now, out DateTime next)
        {
            DateTime last;
            var hasLast = LastStart(e, now, out last);
            switch (e.Repeat)
            {
                case EventRepeat.Daily:
                    next = last.AddDays(1);
                    return true;
                case EventRepeat.Weekly:
                    next = last.AddDays(7);
                    return true;
                default:
                    DateTime date;
                    next = default(DateTime);
                    if (hasLast || !TryParseDate(e.Date, out date))
                        return false;
                    next = date + TimeSpan.FromMinutes(Math.Max(0, Math.Min(MinutesPerDay - 1, e.StartMinute)));
                    return true;
            }
        }

        /// <summary>True while the event runs; ends is when it stops.</summary>
        internal static bool IsActive(RateEvent e, DateTime now, out DateTime ends)
        {
            ends = default(DateTime);
            if (e == null || !e.Enabled)
                return false;
            DateTime start;
            if (!LastStart(e, now, out start))
                return false;
            var minutes = Math.Max(1, Math.Min(MaxDuration(e.Repeat), e.DurationMinutes));
            ends = start.AddMinutes(minutes);
            return now < ends;
        }

        /// <summary>Base rates times the rates of every event running now. Fills active with the running events.</summary>
        internal static RateValues Combine(RateValues baseRates, RateEvent[] events, DateTime now, List<RateEvent> active)
        {
            var result = baseRates != null ? baseRates.Copy() : new RateValues();
            active?.Clear();
            // Multiplied in double and held to the bounds once at the end, so the order of overlapping events does not
            // matter (32 events at the largest rate stay far below double's range)
            var product = new double[RateValues.Count];
            for (int j = 0; j < RateValues.Count; j++)
                product[j] = result.Get(j);
            if (events != null)
            {
                for (int i = 0; i < events.Length; i++)
                {
                    var e = events[i];
                    DateTime ends;
                    if (e?.Rates == null || !IsActive(e, now, out ends))
                        continue;
                    active?.Add(e);
                    for (int j = 0; j < RateValues.Count; j++)
                        product[j] *= e.Rates.Get(j);
                }
            }
            for (int j = 0; j < RateValues.Count; j++)
            {
                var v = product[j];
                if (double.IsNaN(v))
                    v = 1d;
                result.Set(j, (float)Math.Max(RateValues.Min(j), Math.Min(RateValues.Max(j), v)));
            }
            return result;
        }

        /// <summary>Clears what the event's repeat does not use: the weekday unless weekly, the date unless once.</summary>
        internal static void ClearUnused(RateEvent e)
        {
            if (e.Repeat != EventRepeat.Weekly)
                e.Weekday = 0;
            if (e.Repeat != EventRepeat.Once)
                e.Date = "";
        }

        /// <summary>
        /// Checks and tidies an event from an admin. Returns an error for the admin, or null.
        /// </summary>
        internal static string Check(RateEvent e, int index)
        {
            if (e == null)
                return "Event " + (index + 1) + " is empty.";
            var name = XmlSafe(Utils.Logs.Clean(e.Name ?? "")).Trim();
            if (name.Length == 0)
                name = "Event " + (index + 1);
            name = CutName(name, MaxNameLength);
            e.Name = name;
            if (e.Repeat != EventRepeat.Once && e.Repeat != EventRepeat.Daily && e.Repeat != EventRepeat.Weekly)
                return name + ": unknown repeat.";
            ClearUnused(e);
            if (e.Repeat == EventRepeat.Weekly && (e.Weekday < 0 || e.Weekday > 6))
                return name + ": weekday must be 0 (Sunday) to 6 (Saturday).";
            if (e.StartMinute < 0 || e.StartMinute >= MinutesPerDay)
                return name + ": start time must be 00:00 to 23:59.";
            if (e.DurationMinutes < 1 || e.DurationMinutes > MaxDuration(e.Repeat))
                return name + ": duration must be 1 minute to " + (MaxDuration(e.Repeat) / 60) + " hours.";
            DateTime date = default(DateTime);
            if (e.Repeat == EventRepeat.Once && !TryParseDate(e.Date, out date))
                return name + ": date must be YYYY-MM-DD.";
            if (e.Repeat == EventRepeat.Once)
                e.Date = FormatDate(date); // stored in one form: no leading zeros, spaces or extra length
            if (e.Rates == null)
                e.Rates = new RateValues();
            e.Rates.Clamp();
            return null;
        }

        /// <summary>The interval a tool works at: its own, times the admin rate, held to 1-600 ticks
        /// (a definition's own longer interval stays as it is).</summary>
        internal static int Interval(int baseInterval, float multiplier)
        {
            var ticks = Math.Round((double)baseInterval * multiplier); // in double: no overflow before the bound
            return (int)Math.Max(1d, Math.Min(Math.Max(600, baseInterval), ticks));
        }

        /// <summary>At most max characters, never splitting a surrogate pair (an emoji), end trimmed.</summary>
        internal static string CutName(string name, int max)
        {
            if (name.Length <= max)
                return name;
            var cut = max;
            if (char.IsHighSurrogate(name[cut - 1]))
                cut--;
            return name.Substring(0, cut).TrimEnd();
        }

        /// <summary>Drops characters an XML file cannot hold (the config is XML): unpaired surrogates, U+FFFE and U+FFFF.</summary>
        internal static string XmlSafe(string s)
        {
            if (string.IsNullOrEmpty(s))
                return s ?? "";
            var sb = new System.Text.StringBuilder(s.Length);
            for (int i = 0; i < s.Length; i++)
            {
                var c = s[i];
                if (char.IsHighSurrogate(c))
                {
                    if (i + 1 < s.Length && char.IsLowSurrogate(s[i + 1]))
                    {
                        sb.Append(c).Append(s[i + 1]);
                        i++;
                    }
                    continue;
                }
                if (char.IsLowSurrogate(c) || c == (char)0xFFFE || c == (char)0xFFFF)
                    continue;
                sb.Append(c);
            }
            return sb.ToString();
        }

        internal static int AmountIndex(ToolMode mode)
        {
            switch (mode)
            {
                case ToolMode.Drill: return RateValues.DrillAmountIndex;
                case ToolMode.Weld: return RateValues.WeldAmountIndex;
                default: return RateValues.GrindAmountIndex;
            }
        }

        internal static int IntervalIndex(ToolMode mode)
        {
            switch (mode)
            {
                case ToolMode.Drill: return RateValues.DrillIntervalIndex;
                case ToolMode.Weld: return RateValues.WeldIntervalIndex;
                default: return RateValues.GrindIntervalIndex;
            }
        }
    }

    /// <summary>
    /// The rates in effect on this machine. The server works them out from its settings and the clock; a client gets them
    /// from the server's settings. Version changes whenever a value does, so tools pick up a new work interval.
    /// </summary>
    internal class RateState
    {
        internal RateValues Effective = new RateValues();
        internal int Version;
        internal readonly List<RateEvent> Active = new List<RateEvent>();

        /// <summary>Sets the rates in effect. True when they changed.</summary>
        internal bool Set(RateValues values)
        {
            var next = values != null ? values.Copy() : new RateValues();
            next.Clamp();
            if (next.SameAs(Effective))
                return false;
            Effective = next;
            Version++;
            return true;
        }

        internal float Amount(ToolMode mode)
        {
            return Effective.Get(RateSchedule.AmountIndex(mode));
        }

        internal int Interval(int baseInterval, ToolMode mode)
        {
            return RateSchedule.Interval(baseInterval, Effective.Get(RateSchedule.IntervalIndex(mode)));
        }

        internal void Clean()
        {
            Effective = new RateValues();
            Active.Clear();
            Version++;
        }
    }
}
