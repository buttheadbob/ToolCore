using System;
using System.Collections.Generic;
using RichHudFramework.UI;
using ToolCore.Definitions;

namespace ToolCore.Admin
{
    /// <summary>
    /// MATERIALS: how hard each voxel material category is to drill. Higher is slower. The categories come from the server's config.
    /// </summary>
    internal sealed class MaterialsPage : AdminPage
    {
        private const int Max = 16;

        private sealed class Row
        {
            public Label Name;
            public NumberBox Box;
            public bool Bad;
            public int Index;
        }

        private readonly List<Row> _rows = new List<Row>();
        private readonly Label _head, _hint, _none, _side, _more;
        private readonly TexturedBox _divider;

        public MaterialsPage(AdminView view) : base(view)
        {
            Card(0f, 0f, AdminView.BodyW, AdminView.BodyH);
            _head = Text("MATERIAL HARDNESS", 20f, 14f, 400f, 28f, Style.F(Style.Text, AdminStyle.SizeHead, TextAlignment.Left, true));
            _hint = Text("Higher = slower to drill. Hardness 2 drills at half speed, 0.5 at double speed. Rock and Ore are 1.", 20f, 42f, AdminView.BodyW - 40f, 18f, Style.F(Style.Faint, AdminStyle.SizeCaption));
            _none = Text("The server has no material categories.", 20f, 90f, 600f, 24f, Style.F(Style.Muted, AdminStyle.SizeBody));
            _divider = Part(Style.Box(View, Style.Line, 0));
            Place(_divider, 522f, 80f, 1f, 388f);
            _side = Text("", 542f, 80f, 482f, 160f, Style.F(Style.Muted, AdminStyle.SizeSmall));
            _side.BuilderMode = TextBuilderModes.Wrapped;
            _side.VertCenterText = false;
            // Categories past the page's room are not shown: said under the grid
            _more = Text("", 20f, 458f, AdminView.BodyW - 40f, 20f, Style.F(Style.Pending, AdminStyle.SizeCaption));
            for (int i = 0; i < Max; i++)
            {
                var row = new Row { Index = i };
                row.Name = Text("", 0f, 0f, 0f, 0f, Style.F(Style.TextSoft, AdminStyle.SizeBody));
                var r = row;
                row.Box = Part(new NumberBox(View, Style, text => Typed(r, text), dir => Step(r, dir)));
                _rows.Add(row);
            }
        }

        public override void Layout()
        {
            float colW = (AdminView.BodyW - 60f) / 2f;
            for (int i = 0; i < _rows.Count; i++)
            {
                int col = i / 8, line = i % 8;
                float x = 20f + col * (colW + 20f), y = 80f + line * 48f;
                Place(_rows[i].Name, x, y, 170f, 34f);
                Place(_rows[i].Box, x + 180f, y, 200f, 34f);
            }
        }

        public override void ShowParts()
        {
            var mats = Panel.Draft?.Materials;
            int count = Math.Min(Max, mats?.Length ?? 0);
            ShowMore(mats);
            _none.Visible = Visible && Panel.Draft != null && count == 0;
            bool oneColumn = count <= 8;
            _hint.Visible = Visible && !oneColumn;
            _divider.Visible = Visible && oneColumn && count > 0;
            _side.Visible = Visible && oneColumn && count > 0;
            for (int i = 0; i < _rows.Count; i++)
            {
                bool has = Visible && i < count;
                _rows[i].Name.Visible = has;
                _rows[i].Box.Visible = has;
                // The draft may have changed under the page: every field not marked invalid shows it
                if (has && !_rows[i].Bad)
                {
                    Style.Set(_rows[i].Name, mats[i].Category, Style.F(Style.TextSoft, AdminStyle.SizeBody));
                    _rows[i].Box.Show(Style.Num(mats[i].Hardness));
                }
            }
            ShowMarks(); // hiding a box hides its change mark
        }

        public override void Fill()
        {
            var mats = Panel.Draft?.Materials;
            int count = Math.Min(Max, mats?.Length ?? 0);
            ShowMore(mats);
            _none.Visible = Visible && Panel.Draft != null && count == 0;
            // Up to 8 categories fit one column: the help goes in the right half instead of the one-line hint
            bool oneColumn = count <= 8;
            _hint.Visible = Visible && !oneColumn;
            _divider.Visible = Visible && oneColumn && count > 0;
            _side.Visible = Visible && oneColumn && count > 0;
            Style.Set(_side, "Higher = slower to drill.\nHardness 2 drills at half speed, 0.5 at double speed.\nRock and Ore are 1.\nPAGE DEFAULTS restores the mod's values.", Style.F(Style.Muted, AdminStyle.SizeSmall));
            for (int i = 0; i < _rows.Count; i++)
            {
                var row = _rows[i];
                bool has = Visible && i < count;
                row.Name.Visible = has;
                row.Box.Visible = has;
                row.Bad = false;
                if (!has)
                    continue;
                Style.Set(row.Name, mats[i].Category, Style.F(Style.TextSoft, AdminStyle.SizeBody));
                row.Box.Show(Style.Num(mats[i].Hardness));
                row.Box.Bad = false;
            }
            ShowMarks();
        }

        private void ShowMore(ToolCoreSettings.MaterialData[] mats)
        {
            int hidden = (mats?.Length ?? 0) - Max;
            _more.Visible = Visible && hidden > 0;
            if (hidden > 0)
                Style.Set(_more, hidden + (hidden == 1 ? " more category is" : " more categories are") + " not shown here: edit " + (hidden == 1 ? "it" : "them") + " in " + Definitions.Settings.CONFIG_FILE + " and restart the server (an APPLY before the restart writes over the edit).", Style.F(Style.Pending, AdminStyle.SizeCaption));
        }

        private void ShowMarks()
        {
            var draft = Panel.Draft?.Materials;
            var server = Panel.Server?.Materials;
            for (int i = 0; i < _rows.Count; i++)
                _rows[i].Box.Changed = draft != null && server != null && i < draft.Length && i < server.Length && draft[i].Hardness != server[i].Hardness;
        }

        private void Typed(Row row, string text)
        {
            var mats = Panel.Draft?.Materials;
            if (mats == null || row.Index >= mats.Length)
                return;
            float v;
            bool ok = Style.TryNum(text, out v) && Definitions.Settings.IsValidHardness(v);
            row.Bad = !ok;
            row.Box.Bad = !ok;
            if (ok)
                mats[row.Index].Hardness = v;
            ShowMarks();
            View.ShowFooter();
        }

        private void Step(Row row, int dir)
        {
            var mats = Panel.Draft?.Materials;
            if (mats == null || row.Index >= mats.Length)
                return;
            var v = mats[row.Index].Hardness;
            v = NumberBox.NextStep(v, dir, 0.05f);
            v = Style.Snap(Math.Max(Definitions.Settings.MinHardness, Math.Min(Definitions.Settings.MaxHardness, v)));
            mats[row.Index].Hardness = v;
            row.Bad = false;
            row.Box.Show(Style.Num(v));
            ShowMarks();
            View.ShowFooter();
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
            var mats = Panel.Draft?.Materials;
            if (mats == null)
                return;
            var defaults = ToolCoreSettings.MaterialData.Default();
            for (int i = 0; i < Math.Min(Max, mats.Length); i++) // only the rows the page shows
            {
                for (int j = 0; j < defaults.Length; j++)
                {
                    if (defaults[j].Category == mats[i].Category)
                        mats[i].Hardness = defaults[j].Hardness;
                }
            }
            Fill();
        }
    }
}
