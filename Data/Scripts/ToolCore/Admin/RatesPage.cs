using System;
using System.Collections.Generic;
using RichHudFramework.UI;
using ToolCore.Definitions;
using VRageMath;

namespace ToolCore.Admin
{
    /// <summary>
    /// RATES: the base multipliers, one card per tool kind. Each row: what the value does, a field with - and +, and the value in effect
    /// now (blue when an event changes it).
    /// </summary>
    internal sealed class RatesPage : AdminPage
    {
        private sealed class Row
        {
            public int Index;
            public NumberBox Box;
            public Label Name, Caption, Now;
            public bool Bad;
        }

        private readonly List<Row> _rows = new List<Row>();
        private Label _help, _helpHead;

        public RatesPage(AdminView view) : base(view)
        {
            float cardW = (AdminView.BodyW - 40f) / 3f;
            BuildCard(0, "DRILL", cardW, new[] { RateValues.DrillAmountIndex, RateValues.DrillYieldIndex, RateValues.DrillIntervalIndex });
            BuildCard(1, "WELD", cardW, new[] { RateValues.WeldAmountIndex, RateValues.WeldIntervalIndex });
            BuildCard(2, "GRIND", cardW, new[] { RateValues.GrindAmountIndex, RateValues.GrindIntervalIndex });
            Card(0f, 336f, AdminView.BodyW, 152f);
            _helpHead = Text("HOW RATES WORK", 20f, 350f, 400f, 28f, Style.F(Style.Text, AdminStyle.SizeHead, TextAlignment.Left, true));
            _help = Text("", 0f, 0f, 0f, 0f, Style.F(Style.Muted, AdminStyle.SizeSmall));
            _help.BuilderMode = TextBuilderModes.Wrapped;
            _help.VertCenterText = false;
        }

        private readonly List<float[]> _cardRects = new List<float[]>();
        private readonly List<Label> _cardHeads = new List<Label>();

        private void BuildCard(int column, string title, float cardW, int[] indices)
        {
            float x = column * (cardW + 20f);
            _cardRects.Add(new[] { x, 0f, cardW, 316f });
            Card(x, 0f, cardW, 316f);
            _cardHeads.Add(Text(title, x + 20f, 14f, cardW - 40f, 28f, Style.F(Style.Text, AdminStyle.SizeHead, TextAlignment.Left, true)));
            foreach (var index in indices)
            {
                var row = new Row { Index = index };
                row.Name = Text(Name(index), 0f, 0f, 0f, 0f, Style.F(Style.TextSoft, AdminStyle.SizeBody));
                row.Caption = Text(Caption(index), 0f, 0f, 0f, 0f, Style.F(Style.Faint, AdminStyle.SizeCaption));
                row.Now = Text("", 0f, 0f, 0f, 0f, Style.F(Style.Muted, AdminStyle.SizeCaption, TextAlignment.Center));
                var r = row;
                row.Box = Part(new NumberBox(View, Style, text => Typed(r, text), dir => Step(r, dir)));
                _rows.Add(row);
            }
        }

        private static string Name(int index)
        {
            switch (index)
            {
                case RateValues.DrillYieldIndex: return "Ore yield";
                case RateValues.DrillIntervalIndex:
                case RateValues.WeldIntervalIndex:
                case RateValues.GrindIntervalIndex: return "Work interval";
                default: return "Work per pass";
            }
        }

        private static string Caption(int index)
        {
            switch (index)
            {
                case RateValues.DrillAmountIndex: return "material removed";
                case RateValues.DrillYieldIndex: return "ore per cut";
                case RateValues.WeldAmountIndex: return "integrity added";
                case RateValues.GrindAmountIndex: return "integrity removed";
                default: return "higher = slower";
            }
        }

        public override void Layout()
        {
            int card = -1, rowInCard = 0;
            for (int i = 0; i < _rows.Count; i++)
            {
                var row = _rows[i];
                int c = row.Index <= RateValues.DrillIntervalIndex ? 0 : row.Index <= RateValues.WeldIntervalIndex ? 1 : 2;
                if (c != card)
                {
                    card = c;
                    rowInCard = 0;
                }
                var rect = _cardRects[c];
                float x = rect[0], y = 62f + rowInCard * 88f, w = rect[2];
                Place(row.Name, x + 20f, y, w - 220f, 24f);
                Place(row.Caption, x + 20f, y + 24f, w - 220f, 18f);
                Place(row.Box, x + w - 20f - 176f, y + 2f, 176f, 34f);
                Place(row.Now, x + w - 20f - 176f, y + 40f, 176f, 18f);
                rowInCard++;
            }
            Place(_help, 20f, 384f, AdminView.BodyW - 40f, 92f);
        }

        public override void Fill()
        {
            var draft = Panel.Draft;
            foreach (var row in _rows)
            {
                row.Bad = false;
                row.Box.Bad = false;
                if (draft == null)
                {
                    row.Box.Show("");
                    continue;
                }
                row.Box.Show(Style.Num(draft.Rates.Get(row.Index)));
            }
            ShowMarks();
            Slow();
            var help = new RichText();
            help.Add("Each tool's own values are multiplied by these rates. x1 leaves a tool as its mod made it. Events multiply on top while they run.\n", Style.F(Style.Muted, AdminStyle.SizeSmall));
            help.Add("Interval x2 makes tools work half as often, x0.5 twice as often (1 to 600 ticks, or a tool's own interval if that is longer). Yield only changes the ore a drill gets.\n", Style.F(Style.Muted, AdminStyle.SizeSmall));
            help.Add("APPLY saves to ToolCore.cfg and takes effect for everyone at once.", Style.F(Style.Muted, AdminStyle.SizeSmall));
            _help.Text = help;
        }

        public override void ShowParts()
        {
            // The draft may have changed under the page: every field not marked invalid shows it
            var draft = Panel.Draft;
            if (draft != null)
            {
                foreach (var row in _rows)
                {
                    if (!row.Bad)
                        row.Box.Show(Style.Num(draft.Rates.Get(row.Index)));
                }
            }
            ShowMarks(); // hiding a box hides its change mark
        }

        private void ShowMarks()
        {
            var draft = Panel.Draft;
            var server = Panel.Server;
            foreach (var row in _rows)
                row.Box.Changed = draft != null && server != null && draft.Rates.Get(row.Index) != server.Rates.Get(row.Index);
        }

        public override void Slow()
        {
            // Only says something when the live value differs from what the field shows
            var now = Panel.Session.Rates.Effective;
            var server = Panel.Server;
            var draft = Panel.Draft;
            foreach (var row in _rows)
            {
                var live = now.Get(row.Index);
                var shown = draft != null ? draft.Rates.Get(row.Index) : live;
                bool byEvent = server != null && Math.Abs(live - server.Rates.Get(row.Index)) > 0.0001f;
                if (Math.Abs(live - shown) <= 0.0001f)
                    Style.Set(row.Now, "", Style.F(Style.Muted, AdminStyle.SizeCaption, TextAlignment.Center));
                else if (byEvent)
                    Style.Set(row.Now, "now " + Style.Mult(live) + " with event", Style.F(Style.Pending, AdminStyle.SizeCaption, TextAlignment.Center));
                else
                    Style.Set(row.Now, "server has " + Style.Mult(live), Style.F(Style.Muted, AdminStyle.SizeCaption, TextAlignment.Center));
            }
        }

        public override void Tick()
        {
            foreach (var row in _rows)
                row.Box.Tick();
        }

        public override void Sync()
        {
            foreach (var row in _rows)
                row.Box.Sync();
        }

        public override bool Typing
        {
            get
            {
                foreach (var row in _rows)
                    if (row.Box.Typing)
                        return true;
                return false;
            }
        }

        public override int BadCount
        {
            get
            {
                int n = 0;
                foreach (var row in _rows)
                    if (row.Bad)
                        n++;
                return n;
            }
        }

        public override bool HasDefaults { get { return true; } }

        public override void Defaults()
        {
            if (Panel.Draft == null)
                return;
            Panel.Draft.Rates = new RateValues();
            Fill();
        }

        private void Typed(Row row, string text)
        {
            float v;
            bool ok = Style.TryNum(text, out v) && v >= RateValues.Min(row.Index) && v <= RateValues.Max(row.Index);
            row.Bad = !ok;
            row.Box.Bad = !ok;
            if (ok && Panel.Draft != null)
                Panel.Draft.Rates.Set(row.Index, v);
            ShowMarks();
            Slow();
            View.ShowFooter();
        }

        private void Step(Row row, int dir)
        {
            if (Panel.Draft == null)
                return;
            var v = Panel.Draft.Rates.Get(row.Index);
            var step = v < 2f || (v == 2f && dir < 0) ? 0.05f : v < 5f || (v == 5f && dir < 0) ? 0.25f : 1f;
            v = NumberBox.NextStep(v, dir, step);
            v = Style.Snap(Math.Max(RateValues.Min(row.Index), Math.Min(RateValues.Max(row.Index), v)));
            Panel.Draft.Rates.Set(row.Index, v);
            row.Bad = false;
            row.Box.Show(Style.Num(v));
            ShowMarks();
            Slow();
            View.ShowFooter();
        }
    }
}
