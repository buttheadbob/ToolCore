using System;
using RichHudFramework.UI;
using ToolCore.Definitions;
using VRageMath;

namespace ToolCore.Admin
{
    /// <summary>
    /// STATUS: what the server's tools are doing, every 2 s while shown. Read only.
    /// </summary>
    internal sealed class StatusPage : AdminPage
    {
        private readonly Label[] _tileHead = new Label[4];
        private readonly Label[] _tileValue = new Label[4];
        private readonly Label[] _tileSub = new Label[4];
        private readonly Label _ratesHead, _rates, _rateValues, _eventsHead, _events, _wait;

        public StatusPage(AdminView view) : base(view)
        {
            string[] heads = { "DRILLS", "WELDERS", "GRINDERS", "DRILL QUEUE" };
            float tileW = (AdminView.BodyW - 60f) / 4f;
            for (int i = 0; i < 4; i++)
            {
                float x = i * (tileW + 20f);
                Card(x, 0f, tileW, 120f);
                _tileHead[i] = Text(heads[i], x + 20f, 14f, tileW - 40f, 18f, Style.F(Style.Muted, AdminStyle.SizeCaption, TextAlignment.Left, true));
                _tileValue[i] = Text("-", x + 20f, 38f, tileW - 40f, 40f, Style.F(Style.Text, AdminStyle.SizeValue, TextAlignment.Left, true));
                _tileSub[i] = Text("", x + 20f, 82f, tileW - 40f, 20f, Style.F(Style.Faint, AdminStyle.SizeCaption));
            }
            Card(0f, 140f, (AdminView.BodyW - 20f) / 2f, 348f);
            Card((AdminView.BodyW + 20f) / 2f, 140f, (AdminView.BodyW - 20f) / 2f, 348f);
            _ratesHead = Text("RATES IN EFFECT", 20f, 154f, 300f, 22f, Style.F(Style.Text, AdminStyle.SizeHead, TextAlignment.Left, true));
            _rates = Text("", 20f, 186f, (AdminView.BodyW - 20f) / 2f - 40f, 290f, Style.F(Style.TextSoft, AdminStyle.SizeBody));
            _rates.BuilderMode = TextBuilderModes.Lined;
            _rates.VertCenterText = false;
            _rateValues = Text("", 210f, 186f, 90f, 290f, Style.F(Style.Text, AdminStyle.SizeBody, TextAlignment.Right));
            _rateValues.BuilderMode = TextBuilderModes.Lined;
            _rateValues.VertCenterText = false;
            float ex = (AdminView.BodyW + 20f) / 2f;
            _eventsHead = Text("EVENTS RUNNING", ex + 20f, 154f, 300f, 22f, Style.F(Style.Text, AdminStyle.SizeHead, TextAlignment.Left, true));
            _events = Text("", ex + 20f, 186f, (AdminView.BodyW - 20f) / 2f - 40f, 290f, Style.F(Style.TextSoft, AdminStyle.SizeBody));
            _events.BuilderMode = TextBuilderModes.Wrapped;
            _events.VertCenterText = false;
            _wait = Text("", 0f, 0f, 0f, 0f, Style.F(Style.Muted, AdminStyle.SizeSmall));
        }

        public override void Layout()
        {
        }

        public override void Fill()
        {
            Show();
        }

        public override void Slow()
        {
            Show();
        }

        private void Show()
        {
            var s = Panel.Status;
            if (s == null || s.Loaded == null || s.Working == null || s.Loaded.Length < 3 || s.Working.Length < 3)
            {
                for (int i = 0; i < 4; i++)
                {
                    Style.Set(_tileValue[i], "-", Style.F(Style.Faint, AdminStyle.SizeValue, TextAlignment.Left, true));
                    Style.Set(_tileSub[i], "asking the server...", Style.F(Style.Faint, AdminStyle.SizeCaption));
                }
                Style.Set(_rates, "", Style.F(Style.TextSoft, AdminStyle.SizeBody));
                Style.Set(_rateValues, "", Style.F(Style.TextSoft, AdminStyle.SizeBody));
                Style.Set(_events, "", Style.F(Style.TextSoft, AdminStyle.SizeBody));
                return;
            }
            for (int i = 0; i < 3; i++)
            {
                Style.Set(_tileValue[i], s.Working[i] + " / " + s.Loaded[i], Style.F(s.Working[i] > 0 ? Style.Accent : Style.Text, AdminStyle.SizeValue, TextAlignment.Left, true));
                Style.Set(_tileSub[i], "working now / total on server", Style.F(Style.Faint, AdminStyle.SizeCaption));
            }
            Style.Set(_tileValue[3], s.DrillJobsRunning.ToString(), Style.F(Style.Text, AdminStyle.SizeValue, TextAlignment.Left, true));
            Style.Set(_tileSub[3], "running, " + s.DrillJobsWaiting + " waiting for a free area", Style.F(s.DrillJobsWaiting > 0 ? Style.Pending : Style.Faint, AdminStyle.SizeCaption));

            var r = s.Effective ?? new RateValues();
            var names = new RichText();
            var values = new RichText();
            Line(names, values, "Drill work per pass", r.DrillAmount);
            Line(names, values, "Drill ore yield", r.DrillYield);
            Line(names, values, "Drill interval", r.DrillInterval);
            names.Add("\n", Style.F(Style.Muted, AdminStyle.SizeBody));
            values.Add("\n", Style.F(Style.Muted, AdminStyle.SizeBody));
            Line(names, values, "Weld work per pass", r.WeldAmount);
            Line(names, values, "Weld interval", r.WeldInterval);
            names.Add("\n", Style.F(Style.Muted, AdminStyle.SizeBody));
            values.Add("\n", Style.F(Style.Muted, AdminStyle.SizeBody));
            Line(names, values, "Grind work per pass", r.GrindAmount);
            Line(names, values, "Grind interval", r.GrindInterval);
            _rates.Text = names;
            _rateValues.Text = values;

            var ev = new RichText();
            int n = s.ActiveEvents?.Length ?? 0;
            if (n == 0)
                ev.Add("None. The base rates apply.", Style.F(Style.Muted, AdminStyle.SizeBody));
            var now = Panel.ServerNow;
            for (int i = 0; i < n; i++)
            {
                var ends = s.ActiveEnds != null && i < s.ActiveEnds.Length ? new DateTime(s.ActiveEnds[i], DateTimeKind.Utc) : now;
                ev.Add(s.ActiveEvents[i], Style.F(Style.Pending, AdminStyle.SizeBody, TextAlignment.Left, true));
                ev.Add("   ends in " + Style.Span(ends - now) + "\n", Style.F(Style.Muted, AdminStyle.SizeSmall));
            }
            _events.Text = ev;
        }

        private void Line(RichText names, RichText values, string name, float v)
        {
            names.Add(name + "\n", Style.F(Style.Muted, AdminStyle.SizeBody));
            values.Add(Style.Mult(v) + "\n", Style.F(Math.Abs(v - 1f) > 0.0001f ? Style.Pending : Style.Text, AdminStyle.SizeBody, TextAlignment.Right, true));
        }
    }
}
