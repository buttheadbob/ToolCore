using System;
using System.Collections.Generic;
using RichHudFramework.UI;
using ToolCore.Definitions;
using VRageMath;

namespace ToolCore.Admin
{
    /// <summary>
    /// EVENTS: the list of scheduled events on the left (state dot, name, schedule, what it is doing now), the chosen event's editor on
    /// the right. Times are the server's clock, UTC. Edits go to the draft; APPLY sends them.
    /// </summary>
    internal sealed class EventsPage : AdminPage
    {
        private const int RowsShown = 7;
        private const float ListW = 400f, EdX = 420f, EdW = AdminView.BodyW - 420f, Pad = 20f;

        private sealed class ListRow
        {
            public AdminButton Key;
            public TexturedBox Dot, Mark;
            public Label Name, When, State;
        }

        private sealed class MultBox
        {
            public int Index;
            public NumberBox Box;
            public Label Caption;
            public bool Bad;
        }

        private readonly ListRow[] _list = new ListRow[RowsShown];
        private readonly Label _listHead, _listCount, _listHint, _pageText, _empty;
        private readonly AdminButton _newEvent, _prev, _next;

        // Editor
        private readonly List<object> _editor = new List<object>();
        private readonly Label _enabledCap, _nameCap, _repeatCap, _dayCap, _startCap, _durCap, _hCap, _mCap, _multCap, _summary, _applyHint;
        private readonly Label[] _colHeads = new Label[3];
        private readonly NumberBox _name, _date, _start, _hours, _minutes;
        private readonly AdminButton _on, _off, _startNow, _delete;
        private readonly AdminButton[] _repeat = new AdminButton[3];
        private readonly AdminButton[] _days = new AdminButton[7];
        private readonly List<MultBox> _mults = new List<MultBox>();
        private bool _badName, _badDate, _badStart, _badHours, _badMinutes;

        private int _sel = -1, _first;
        /// <summary>The event the editor fields were filled from.</summary>
        private RateEvent _editing;

        public EventsPage(AdminView view) : base(view)
        {
            Card(0f, 0f, ListW, AdminView.BodyH);
            Card(EdX, 0f, EdW, AdminView.BodyH);
            _listHead = Text("EVENTS", 20f, 14f, 200f, 28f, Style.F(Style.Text, AdminStyle.SizeHead, TextAlignment.Left, true));
            _listCount = Text("", ListW - 140f, 14f, 120f, 28f, Style.F(Style.Muted, AdminStyle.SizeSmall, TextAlignment.Right));
            _listHint = Text("Server time, UTC. Events multiply the base rates while they run.", 20f, 40f, ListW - 40f, 18f, Style.F(Style.Faint, AdminStyle.SizeCaption));
            for (int i = 0; i < RowsShown; i++)
            {
                int slot = i;
                var row = new ListRow();
                row.Key = Part(new AdminButton(View, Style, "", () => Select(_first + slot), KeyKind.Ghost));
                row.Mark = Part(Style.Box(View, Style.Pending, 3));
                row.Dot = Part(Style.Box(View, Style.Faint, 3));
                row.Name = Text("", 0f, 0f, 0f, 0f, Style.F(Style.Text, AdminStyle.SizeBody));
                row.When = Text("", 0f, 0f, 0f, 0f, Style.F(Style.Muted, AdminStyle.SizeCaption));
                row.State = Text("", 0f, 0f, 0f, 0f, Style.F(Style.Muted, AdminStyle.SizeCaption, TextAlignment.Right));
                row.Name.ZOffset = 3;
                row.When.ZOffset = 3;
                row.State.ZOffset = 3;
                _list[i] = row;
            }
            _prev = Part(new AdminButton(View, Style, "<", () => Scroll(-1)));
            _next = Part(new AdminButton(View, Style, ">", () => Scroll(1)));
            _pageText = Text("", 0f, 0f, 0f, 0f, Style.F(Style.Muted, AdminStyle.SizeSmall, TextAlignment.Center));
            _newEvent = Part(new AdminButton(View, Style, "+  NEW EVENT", NewEvent));
            _newEvent.Tint = Style.Pending;

            _empty = Text("", 0f, 0f, 0f, 0f, Style.F(Style.Muted, AdminStyle.SizeBody, TextAlignment.Center));
            _empty.BuilderMode = TextBuilderModes.Wrapped;

            _nameCap = Ed(Caption("NAME"));
            _name = Ed(Part(new NumberBox(View, Style, OnName, null) { Accept = 2, Align = TextAlignment.Left }));
            _name.Field.Format = Style.F(Style.Text, AdminStyle.SizeField, TextAlignment.Left);
            _on = Ed(Part(new AdminButton(View, Style, "ON", () => SetEnabled(true), KeyKind.Segment)));
            _off = Ed(Part(new AdminButton(View, Style, "OFF", () => SetEnabled(false), KeyKind.Segment)));
            _enabledCap = Ed(Caption("ENABLED"));
            _startNow = Ed(Part(new AdminButton(View, Style, "RUN ONCE NOW", StartNow)));
            _startNow.Tint = Style.Pending;

            _repeatCap = Ed(Caption("REPEAT"));
            string[] repeats = { "ONCE", "DAILY", "WEEKLY" };
            for (int i = 0; i < 3; i++)
            {
                var r = (EventRepeat)i;
                _repeat[i] = Ed(Part(new AdminButton(View, Style, repeats[i], () => SetRepeat(r), KeyKind.Segment)));
            }
            _dayCap = Ed(Caption("DAY"));
            for (int i = 0; i < 7; i++)
            {
                int d = i;
                _days[i] = Ed(Part(new AdminButton(View, Style, Style.Day(i).Substring(0, 2).ToUpperInvariant(), () => SetDay(d), KeyKind.Segment)));
                _days[i].TextSize = AdminStyle.SizeSmall;
            }
            _date = Ed(Part(new NumberBox(View, Style, OnDate, null) { Accept = 1 }));

            _startCap = Ed(Caption("START (UTC)"));
            _start = Ed(Part(new NumberBox(View, Style, OnStart, null) { Accept = 1 }));
            _durCap = Ed(Caption("DURATION"));
            _hours = Ed(Part(new NumberBox(View, Style, OnHours, dir => StepDuration(dir * 60))));
            _hCap = Ed(Text("h", 0f, 0f, 0f, 0f, Style.F(Style.Muted, AdminStyle.SizeSmall)));
            _minutes = Ed(Part(new NumberBox(View, Style, OnMinutes, dir => StepDuration(dir * 15))));
            _mCap = Ed(Text("min", 0f, 0f, 0f, 0f, Style.F(Style.Muted, AdminStyle.SizeSmall)));

            _summary = Ed(Text("", 0f, 0f, 0f, 0f, Style.F(Style.TextSoft, AdminStyle.SizeSmall)));
            _summary.BuilderMode = TextBuilderModes.Wrapped;
            _summary.VertCenterText = false;

            _multCap = Ed(Caption("WHILE IT RUNS, MULTIPLY BY"));
            string[] heads = { "DRILL", "WELD", "GRIND" };
            for (int i = 0; i < 3; i++)
                _colHeads[i] = Ed(Text(heads[i], 0f, 0f, 0f, 0f, Style.F(Style.Muted, AdminStyle.SizeSmall, TextAlignment.Left, true)));
            int[] order = { RateValues.DrillAmountIndex, RateValues.DrillYieldIndex, RateValues.DrillIntervalIndex, RateValues.WeldAmountIndex, RateValues.WeldIntervalIndex, RateValues.GrindAmountIndex, RateValues.GrindIntervalIndex };
            foreach (var index in order)
            {
                var m = new MultBox { Index = index };
                m.Caption = Ed(Text(MultName(index), 0f, 0f, 0f, 0f, Style.F(Style.Muted, AdminStyle.SizeSmall)));
                var mm = m;
                m.Box = Ed(Part(new NumberBox(View, Style, text => OnMult(mm, text), dir => StepMult(mm, dir))));
                _mults.Add(m);
            }

            _applyHint = Ed(Text("Changes go live when you press APPLY.", 0f, 0f, 0f, 0f, Style.F(Style.Faint, AdminStyle.SizeCaption)));
            _delete = Ed(Part(new AdminButton(View, Style, "DELETE EVENT", Delete, KeyKind.Danger)));
        }

        private T Ed<T>(T part) where T : class
        {
            _editor.Add(part);
            return part;
        }

        private Label Caption(string text)
        {
            return Text(text, 0f, 0f, 0f, 0f, Style.F(Style.Muted, AdminStyle.SizeCaption, TextAlignment.Left, true));
        }

        private static string MultName(int index)
        {
            switch (index)
            {
                case RateValues.DrillYieldIndex: return "yield";
                case RateValues.DrillIntervalIndex:
                case RateValues.WeldIntervalIndex:
                case RateValues.GrindIntervalIndex: return "interval";
                default: return "work";
            }
        }

        public override void Layout()
        {
            for (int i = 0; i < RowsShown; i++)
            {
                var row = _list[i];
                float y = 66f + i * 50f;
                Place(row.Key, 10f, y, ListW - 20f, 46f);
                Place(row.Mark, 12f, y + 8f, 3f, 30f);
                Place(row.Dot, 24f, y + 19f, 8f, 8f);
                Place(row.Name, 42f, y + 4f, ListW - 200f, 22f);
                Place(row.When, 42f, y + 25f, ListW - 200f, 16f);
                Place(row.State, ListW - 170f, y + 4f, 150f, 22f);
            }
            Place(_prev, 20f, 434f, 36f, 34f);
            Place(_pageText, 60f, 434f, 80f, 34f);
            Place(_next, 144f, 434f, 36f, 34f);
            Place(_newEvent, ListW - 20f - 180f, 434f, 180f, 34f);

            float x = EdX + Pad, w = EdW - Pad * 2f;
            Place(_empty, EdX + 40f, 180f, EdW - 80f, 80f);

            Place(_nameCap, x, 14f, 200f, 16f);
            Place(_name, x, 32f, 290f, 34f);
            Place(_enabledCap, x + 306f, 14f, 120f, 16f);
            Place(_on, x + 306f, 32f, 60f, 34f);
            Place(_off, x + 368f, 32f, 60f, 34f);
            Place(_startNow, x + w - 140f, 32f, 140f, 34f);

            Place(_repeatCap, x, 80f, 200f, 16f);
            for (int i = 0; i < 3; i++)
                Place(_repeat[i], x + i * 88f, 98f, 86f, 34f);
            Place(_dayCap, x + 286f, 80f, 200f, 16f);
            for (int i = 0; i < 7; i++)
                Place(_days[i], x + 286f + i * 42f, 98f, 40f, 34f);
            Place(_date, x + 286f, 98f, 150f, 34f);

            Place(_startCap, x, 146f, 120f, 16f);
            Place(_start, x, 164f, 100f, 34f);
            Place(_durCap, x + 130f, 146f, 200f, 16f);
            Place(_hours, x + 130f, 164f, 130f, 34f);
            Place(_hCap, x + 264f, 164f, 24f, 34f);
            Place(_minutes, x + 296f, 164f, 130f, 34f);
            Place(_mCap, x + 430f, 164f, 40f, 34f);

            Place(_summary, x, 210f, w, 44f);

            Place(_multCap, x, 262f, 300f, 16f);
            float colW = (w - 24f) / 3f;
            for (int i = 0; i < 3; i++)
                Place(_colHeads[i], x + i * (colW + 12f), 282f, colW, 18f);
            int[] rowOf = { 0, 1, 2, 0, 1, 0, 1 };
            int[] colOf = { 0, 0, 0, 1, 1, 2, 2 };
            for (int i = 0; i < _mults.Count; i++)
            {
                float cx = x + colOf[i] * (colW + 12f), cy = 304f + rowOf[i] * 38f;
                Place(_mults[i].Caption, cx, cy, 60f, 34f);
                Place(_mults[i].Box, cx + 62f, cy, colW - 62f, 34f);
            }

            Place(_applyHint, x, 434f, 300f, 34f);
            Place(_delete, x + w - 140f, 434f, 140f, 34f);
        }

        private RateEvent Selected
        {
            get
            {
                var events = Panel.Draft?.Events;
                return events != null && _sel >= 0 && _sel < events.Length ? events[_sel] : null;
            }
        }

        public override bool Visible
        {
            set
            {
                base.Visible = value;
                if (value)
                    ShowEditor();
            }
        }

        private void ShowEditor()
        {
            bool show = Visible && Selected != null;
            foreach (var part in _editor)
            {
                var e = part as HudElementBase;
                if (e != null) { e.Visible = show; continue; }
                var b = part as AdminButton;
                if (b != null) { b.Visible = show; continue; }
                var n = part as NumberBox;
                if (n != null) n.Visible = show;
            }
            _empty.Visible = Visible && !show;
            if (!show)
            {
                bool none = (Panel.Draft?.Events?.Length ?? 0) == 0;
                Style.Set(_empty, none ? "No events yet.\nUse NEW EVENT to schedule a rate change." : "Pick an event on the left to edit it.", Style.F(Style.Muted, AdminStyle.SizeBody, TextAlignment.Center));
                return;
            }
            var e2 = Selected;
            bool weekly = e2.Repeat == EventRepeat.Weekly, once = e2.Repeat == EventRepeat.Once;
            _dayCap.Visible = weekly || once;
            Style.Set(_dayCap, once ? "DATE (YYYY-MM-DD)" : "DAY", Style.F(Style.Muted, AdminStyle.SizeCaption, TextAlignment.Left, true));
            for (int i = 0; i < 7; i++)
                _days[i].Visible = weekly;
            _date.Visible = once;
        }

        public override void ShowParts()
        {
            // The draft's events were replaced (another admin's copy, a save): the field marked invalid belongs to an
            // event that is no longer there, so the page shows the draft again
            if (Selected != _editing)
            {
                // Every copy from the server makes new event objects: the same event with the same values keeps the editor
                // (and any field marked invalid) as it is
                if (Selected == null || _editing == null || !AdminPanel.SameEvent(Selected, _editing))
                {
                    Fill();
                    return;
                }
                _editing = Selected;
            }
            ClampScroll();
            ShowList();
            ShowEditor();
            ShowMarks(); // hiding a box hides its change mark
        }

        public override void Fill()
        {
            var events = Panel.Draft?.Events;
            int count = events?.Length ?? 0;
            if (_sel >= count)
                _sel = count - 1;
            if (_sel < 0 && count > 0)
                _sel = 0;
            ClampScroll();
            ShowList();
            FillEditor();
            ShowEditor();
        }

        private void FillEditor()
        {
            var e = Selected;
            _editing = e;
            _badName = _badDate = _badStart = _badHours = _badMinutes = false;
            foreach (var m in _mults)
                m.Bad = false;
            if (e == null)
                return;
            _name.Show(e.Name);
            _name.Bad = false;
            _date.Show(string.IsNullOrEmpty(e.Date) ? RateSchedule.FormatDate(Panel.ServerNow.Date) : e.Date);
            _start.Show(Style.Clock(e.StartMinute));
            _hours.Show((e.DurationMinutes / 60).ToString());
            _minutes.Show((e.DurationMinutes % 60).ToString());
            foreach (var m in _mults)
                m.Box.Show(Style.Num(e.Rates.Get(m.Index)));
            ShowChoices();
            ShowSummary();
            ShowMarks();
        }

        private void ShowChoices()
        {
            var e = Selected;
            if (e == null)
                return;
            _on.Kind = e.Enabled ? KeyKind.SegmentOn : KeyKind.Segment;
            _off.Kind = e.Enabled ? KeyKind.Segment : KeyKind.SegmentOn;
            _on.Tint = Style.Good;
            for (int i = 0; i < 3; i++)
                _repeat[i].Kind = (int)e.Repeat == i ? KeyKind.SegmentOn : KeyKind.Segment;
            for (int i = 0; i < 7; i++)
                _days[i].Kind = e.Weekday == i ? KeyKind.SegmentOn : KeyKind.Segment;
        }

        private void ShowMarks()
        {
            var e = Selected;
            if (e == null)
                return;
            var s = Panel.ServerEventFor(e);
            foreach (var m in _mults)
                m.Box.Changed = s == null || e.Rates.Get(m.Index) != s.Rates.Get(m.Index);
            _name.Changed = s == null || e.Name != s.Name;
            _start.Changed = s == null || e.StartMinute != s.StartMinute;
            _date.Changed = s == null || (e.Date ?? "") != (s.Date ?? "");
            _hours.Changed = s == null || e.DurationMinutes != s.DurationMinutes;
            _minutes.Changed = false;
        }

        private void ShowSummary()
        {
            var e = Selected;
            if (e == null)
                return;
            var now = Panel.ServerNow;
            string when;
            var start = Style.Clock(e.StartMinute);
            var end = Style.Clock((e.StartMinute + e.DurationMinutes) % RateSchedule.MinutesPerDay);
            switch (e.Repeat)
            {
                case EventRepeat.Daily: when = "Every day " + start + " to " + end + " UTC (" + Style.Duration(e.DurationMinutes) + ")."; break;
                case EventRepeat.Weekly: when = "Every " + LongDay(e.Weekday) + " " + start + " UTC, for " + Style.Duration(e.DurationMinutes) + "."; break;
                default: when = "Once, " + (e.Date ?? "") + " " + start + " UTC, for " + Style.Duration(e.DurationMinutes) + "."; break;
            }
            string state;
            Color colour = Style.Muted;
            DateTime ends, next;
            if (!e.Enabled)
                state = "Off: it will not run.";
            else if (RateSchedule.IsActive(e, now, out ends))
            {
                state = "Running now, ends in " + Style.Span(ends - now) + ".";
                colour = Style.Good;
            }
            else if (RateSchedule.NextStart(e, now, out next))
                state = "Next start in " + Style.Span(next - now) + ".";
            else
                state = "Already over; it will not run again.";
            var text = new RichText();
            text.Add(when + "\n", Style.F(Style.TextSoft, AdminStyle.SizeSmall));
            text.Add(state, Style.F(colour, AdminStyle.SizeSmall));
            _summary.Text = text;
        }

        private static string LongDay(int weekday)
        {
            switch (weekday)
            {
                case 0: return "Sunday";
                case 1: return "Monday";
                case 2: return "Tuesday";
                case 3: return "Wednesday";
                case 4: return "Thursday";
                case 5: return "Friday";
                default: return "Saturday";
            }
        }

        private void ShowList()
        {
            var events = Panel.Draft?.Events;
            int count = events?.Length ?? 0;
            Style.Set(_listCount, count + " of " + RateSchedule.MaxEvents, Style.F(Style.Muted, AdminStyle.SizeSmall, TextAlignment.Right));
            var now = Panel.ServerNow;
            for (int i = 0; i < RowsShown; i++)
            {
                var row = _list[i];
                int index = _first + i;
                bool has = Visible && index < count;
                row.Key.Visible = has;
                row.Dot.Visible = has;
                row.Name.Visible = has;
                row.When.Visible = has;
                row.State.Visible = has;
                row.Mark.Visible = false;
                if (!has)
                    continue;
                var e = events[index];
                row.Key.Kind = index == _sel ? KeyKind.GhostOn : KeyKind.Ghost;
                var s = Panel.ServerEventFor(e);
                row.Mark.Visible = s == null || !AdminPanel.SameEvent(e, s);
                Style.Set(row.Name, e.Name, Style.F(e.Enabled ? Style.Text : Style.Muted, AdminStyle.SizeBody));
                Style.Set(row.When, ScheduleLine(e), Style.F(Style.Faint, AdminStyle.SizeCaption));
                DateTime ends, next;
                if (!e.Enabled)
                {
                    row.Dot.Color = Style.Faint;
                    Style.Set(row.State, "OFF", Style.F(Style.Faint, AdminStyle.SizeCaption, TextAlignment.Right, true));
                }
                else if (RateSchedule.IsActive(e, now, out ends))
                {
                    row.Dot.Color = Style.Good;
                    Style.Set(row.State, "RUNNING   " + Style.Span(ends - now) + " left", Style.F(Style.Good, AdminStyle.SizeCaption, TextAlignment.Right, true));
                }
                else if (RateSchedule.NextStart(e, now, out next))
                {
                    row.Dot.Color = Style.Accent;
                    Style.Set(row.State, "in " + Style.Span(next - now), Style.F(Style.Muted, AdminStyle.SizeCaption, TextAlignment.Right));
                }
                else
                {
                    row.Dot.Color = Style.Faint;
                    Style.Set(row.State, "ENDED", Style.F(Style.Faint, AdminStyle.SizeCaption, TextAlignment.Right, true));
                }
            }
            int pages = Math.Max(1, (count + RowsShown - 1) / RowsShown);
            bool paged = Visible && count > RowsShown;
            _prev.Visible = paged;
            _next.Visible = paged;
            _pageText.Visible = paged;
            Style.Set(_pageText, (_first / RowsShown + 1) + " / " + pages, Style.F(Style.Muted, AdminStyle.SizeSmall, TextAlignment.Center));
            _newEvent.Enabled = Panel.Draft != null && count < RateSchedule.MaxEvents;
        }

        private string ScheduleLine(RateEvent e)
        {
            var start = Style.Clock(e.StartMinute);
            switch (e.Repeat)
            {
                case EventRepeat.Daily: return "Daily " + start + "  -  " + Style.Duration(e.DurationMinutes);
                case EventRepeat.Weekly: return Style.Day(e.Weekday) + " " + start + "  -  " + Style.Duration(e.DurationMinutes);
                default: return (e.Date ?? "") + " " + start + "  -  " + Style.Duration(e.DurationMinutes);
            }
        }

        private void ClampScroll()
        {
            int count = Panel.Draft?.Events?.Length ?? 0;
            int maxFirst = Math.Max(0, ((count - 1) / RowsShown) * RowsShown);
            if (_sel >= 0)
                _first = (_sel / RowsShown) * RowsShown;
            _first = Math.Max(0, Math.Min(maxFirst, _first));
        }

        private void Scroll(int dir)
        {
            int count = Panel.Draft?.Events?.Length ?? 0;
            int maxFirst = Math.Max(0, ((count - 1) / RowsShown) * RowsShown);
            _first = Math.Max(0, Math.Min(maxFirst, _first + dir * RowsShown));
            ShowList();
        }

        private void Select(int index)
        {
            // An invalid field would be lost when the editor shows another event: it stays until fixed
            if (index != _sel && BadCount > 0)
                return;
            _sel = index;
            FillEditor();
            ShowEditor();
            ShowList();
        }

        private void Changed(bool list = true)
        {
            if (list)
                ShowList();
            ShowSummary();
            ShowMarks();
            View.ShowFooter();
        }

        private void NewEvent()
        {
            var draft = Panel.Draft;
            if (draft == null || draft.Events.Length >= RateSchedule.MaxEvents || BadCount > 0)
                return;
            var now = Panel.ServerNow;
            var e = new RateEvent
            {
                Name = "New event " + (draft.Events.Length + 1),
                Enabled = true,
                Repeat = EventRepeat.Weekly,
                Weekday = (int)now.DayOfWeek,
                StartMinute = Math.Min(23, now.Hour + 1) * 60,
                DurationMinutes = 120,
                Date = RateSchedule.FormatDate(now.Date),
                Rates = new RateValues(),
            };
            var events = new RateEvent[draft.Events.Length + 1];
            Array.Copy(draft.Events, events, draft.Events.Length);
            events[events.Length - 1] = e;
            draft.Events = events;
            _sel = events.Length - 1;
            ClampScroll();
            Select(_sel);
            View.ShowFooter();
        }

        private void Delete()
        {
            var draft = Panel.Draft;
            if (draft == null || Selected == null)
                return;
            var events = new RateEvent[draft.Events.Length - 1];
            for (int i = 0, j = 0; i < draft.Events.Length; i++)
            {
                if (i != _sel)
                    events[j++] = draft.Events[i];
            }
            draft.Events = events;
            if (_sel >= events.Length)
                _sel = events.Length - 1;
            ClampScroll();
            Select(_sel);
            View.ShowFooter();
        }

        private void StartNow()
        {
            var e = Selected;
            if (e == null || BadCount > 0)
                return;
            var now = Panel.ServerNow;
            var draft = Panel.Draft;
            if (e.Repeat != EventRepeat.Once)
            {
                // A repeating event keeps its schedule: a one-time copy runs now
                if (draft == null || draft.Events.Length >= RateSchedule.MaxEvents || BadCount > 0)
                    return;
                var copy = e.Copy();
                // The base name is shortened so " (now)" always fits, and trimmed as the server trims it
                // (a name the server changes would look like another admin's edit)
                const string suffix = " (now)";
                var baseName = RateSchedule.CutName((e.Name ?? "Event").Trim(), RateSchedule.MaxNameLength - suffix.Length);
                copy.Name = baseName + suffix;
                copy.DurationMinutes = Math.Min(copy.DurationMinutes, RateSchedule.MaxDuration(EventRepeat.Once));
                var events = new RateEvent[draft.Events.Length + 1];
                Array.Copy(draft.Events, events, draft.Events.Length);
                events[events.Length - 1] = copy;
                draft.Events = events;
                _sel = events.Length - 1;
                ClampScroll();
                e = copy;
            }
            e.Enabled = true;
            e.Repeat = EventRepeat.Once;
            e.Date = RateSchedule.FormatDate(now.Date);
            e.StartMinute = now.Hour * 60 + now.Minute;
            FillEditor();
            ShowEditor();
            Changed();
        }

        private void SetEnabled(bool on)
        {
            var e = Selected;
            if (e == null)
                return;
            e.Enabled = on;
            ShowChoices();
            Changed();
        }

        private void SetRepeat(EventRepeat repeat)
        {
            var e = Selected;
            if (e == null)
                return;
            e.Repeat = repeat;
            if (repeat == EventRepeat.Once && string.IsNullOrEmpty(e.Date))
                e.Date = RateSchedule.FormatDate(Panel.ServerNow.Date);
            e.DurationMinutes = Math.Min(e.DurationMinutes, RateSchedule.MaxDuration(repeat));
            // The fields show the event's own values again, so no field is invalid any more
            _badHours = _badMinutes = _badDate = false;
            _hours.Show((e.DurationMinutes / 60).ToString());
            _minutes.Show((e.DurationMinutes % 60).ToString());
            _date.Show(e.Date);
            ShowChoices();
            ShowEditor();
            Changed();
        }

        private void SetDay(int day)
        {
            var e = Selected;
            if (e == null)
                return;
            e.Weekday = day;
            ShowChoices();
            Changed();
        }

        private void OnName(string text)
        {
            var e = Selected;
            if (e == null)
                return;
            // Cleaned as the server cleans it, so a saved name matches what the panel holds
            var name = RateSchedule.XmlSafe(ToolCore.Utils.Logs.Clean(text ?? "")).Trim();
            _badName = name.Length == 0 || name.Length > RateSchedule.MaxNameLength;
            _name.Bad = _badName;
            if (!_badName)
                e.Name = name;
            Changed();
        }

        private void OnDate(string text)
        {
            var e = Selected;
            if (e == null)
                return;
            DateTime date;
            _badDate = !RateSchedule.TryParseDate(text, out date);
            _date.Bad = _badDate;
            if (!_badDate)
                e.Date = RateSchedule.FormatDate(date);
            Changed();
        }

        private void OnStart(string text)
        {
            var e = Selected;
            if (e == null)
                return;
            int minute;
            _badStart = !Style.TryClock(text, out minute);
            _start.Bad = _badStart;
            if (!_badStart)
                e.StartMinute = minute;
            Changed();
        }

        private void OnHours(string text)
        {
            SetDurationFromFields();
        }

        private void OnMinutes(string text)
        {
            SetDurationFromFields();
        }

        private void SetDurationFromFields()
        {
            var e = Selected;
            if (e == null)
                return;
            int h, m;
            bool okH = int.TryParse(_hours.Field.TextBoard.ToString().Trim(), out h) && h >= 0;
            bool okM = int.TryParse(_minutes.Field.TextBoard.ToString().Trim(), out m) && m >= 0 && m < 60;
            // Hours past the longest duration are refused before multiplying, so the total cannot overflow
            if (okH && h > RateSchedule.MaxDuration(e.Repeat) / 60)
                okH = false;
            int total = okH && okM ? h * 60 + m : -1;
            bool okTotal = total >= 1 && total <= RateSchedule.MaxDuration(e.Repeat);
            _badHours = !okH || (okH && okM && !okTotal);
            _badMinutes = !okM;
            _hours.Bad = _badHours;
            _minutes.Bad = _badMinutes;
            if (okTotal)
                e.DurationMinutes = total;
            Changed();
        }

        private void StepDuration(int minutes)
        {
            var e = Selected;
            if (e == null)
                return;
            // Steps of 15 minutes down to 15; a shorter duration (from the file) is left alone by minus
            var total = minutes < 0 && e.DurationMinutes <= 15 ? e.DurationMinutes : Math.Max(15, Math.Min(RateSchedule.MaxDuration(e.Repeat), e.DurationMinutes + minutes));
            e.DurationMinutes = total;
            _hours.Show((total / 60).ToString());
            _minutes.Show((total % 60).ToString());
            _badHours = _badMinutes = false;
            Changed();
        }

        private void OnMult(MultBox m, string text)
        {
            var e = Selected;
            if (e == null)
                return;
            float v;
            bool ok = Style.TryNum(text, out v) && v >= RateValues.Min(m.Index) && v <= RateValues.Max(m.Index);
            m.Bad = !ok;
            m.Box.Bad = !ok;
            if (ok)
                e.Rates.Set(m.Index, v);
            Changed();
        }

        private void StepMult(MultBox m, int dir)
        {
            var e = Selected;
            if (e == null)
                return;
            var v = e.Rates.Get(m.Index);
            var step = v < 2f || (v == 2f && dir < 0) ? 0.05f : v < 5f || (v == 5f && dir < 0) ? 0.25f : 1f;
            v = NumberBox.NextStep(v, dir, step);
            v = Style.Snap(Math.Max(RateValues.Min(m.Index), Math.Min(RateValues.Max(m.Index), v)));
            e.Rates.Set(m.Index, v);
            m.Bad = false;
            m.Box.Show(Style.Num(v));
            Changed();
        }

        public override void Tick()
        {
            _name.Tick();
            _date.Tick();
            _start.Tick();
            _hours.Tick();
            _minutes.Tick();
            foreach (var m in _mults)
                m.Box.Tick();
        }

        public override void Sync()
        {
            _name.Sync();
            _date.Sync();
            _start.Sync();
            _hours.Sync();
            _minutes.Sync();
            foreach (var m in _mults)
                m.Box.Sync();
        }

        public override void Slow()
        {
            ShowList();
            ShowSummary();
        }

        public override bool Typing
        {
            get
            {
                if (_name.Typing || _date.Typing || _start.Typing || _hours.Typing || _minutes.Typing)
                    return true;
                foreach (var m in _mults)
                    if (m.Box.Typing)
                        return true;
                return false;
            }
        }

        public override int BadCount
        {
            get
            {
                int n = (_badName ? 1 : 0) + (_badDate ? 1 : 0) + (_badStart ? 1 : 0) + (_badHours ? 1 : 0) + (_badMinutes ? 1 : 0);
                foreach (var m in _mults)
                    if (m.Bad)
                        n++;
                return n;
            }
        }
    }
}
