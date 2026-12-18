using System;
using System.Collections.Generic;
using RichHudFramework.UI;
using RichHudFramework.UI.Client;
using Sandbox.Game;
using Sandbox.ModAPI;
using ToolCore.Definitions;
using ToolCore.Session;
using VRage.Input;
using VRage.Utils;
using VRageMath;

namespace ToolCore.Admin
{
    internal enum AdminTab { Rates, Events, Materials, Status }

    /// <summary>
    /// The window: header (title, what is running, the server's clock, CLOSE), the tab bar, one page at a time, and the footer
    /// (the server's last answer, REVERT, DEFAULTS, APPLY). 1100 x 680 units on Rich HUD's high-DPI root (1 unit = 1 px at 1080p).
    /// Built once; tabs show and hide pages; nothing is static.
    /// </summary>
    internal sealed class AdminView : HudElementBase
    {
        internal const float W = 1100f, H = 680f, M = 28f;
        internal const float BodyX = M, BodyY = 124f, BodyW = W - M * 2f, BodyH = 488f;
        private const float FootY = 634f;

        internal readonly AdminPanel Panel;
        internal readonly AdminStyle Style = new AdminStyle();

        private readonly TexturedBox _back, _head, _headStrip, _headRule, _tabRule, _footRule, _pillDot;
        private readonly TexturedBox[] _brackets = new TexturedBox[8];
        private readonly BorderBox _frame;
        private readonly Label _title, _clock, _pill, _reply;
        private readonly AdminButton _close, _revert, _defaults, _apply;
        private readonly AdminButton[] _tabs = new AdminButton[4];
        private readonly AdminPage[] _pages;
        private AdminTab _tab = AdminTab.Rates;
        private bool _open, _hidHud, _typingBefore, _refillPending;
        private int _seenVersion = -1, _slowIn, _statusIn;

        public bool IsOpen { get { return _open; } }

        public AdminView(AdminPanel panel) : base(HudMain.HighDpiRoot)
        {
            Panel = panel;
            ParentAlignment = ParentAlignments.Center;
            Size = new Vector2(W, H);
            Visible = false;

            _back = Style.Box(this, Style.Window, -2);
            _frame = Style.Border(this, Style.LineHi, 1f, 3);
            _head = Style.Box(this, Style.Header, -1);
            _headStrip = Style.Box(this, Style.Accent, 3);
            for (int i = 0; i < _brackets.Length; i++)
                _brackets[i] = Style.Box(this, Style.Accent, 4);
            _headRule = Style.Box(this, Style.Line, 0);
            _tabRule = Style.Box(this, Style.Line, 0);
            _footRule = Style.Box(this, Style.Line, 0);

            _title = Style.Label(this, "", Style.F(Style.Text, AdminStyle.SizeTitle));
            var title = new RichText();
            title.Add("TOOLCORE ", Style.F(Style.Text, AdminStyle.SizeTitle, TextAlignment.Left, true));
            title.Add(" ADMIN", Style.F(Style.Accent, AdminStyle.SizeTitle, TextAlignment.Left, true));
            _title.Text = title;
            _pillDot = Style.Box(this, Style.Good, 2);
            _pill = Style.Label(this, "", Style.F(Style.Muted, AdminStyle.SizeSmall));
            _clock = Style.Label(this, "", Style.F(Style.Muted, AdminStyle.SizeSmall, TextAlignment.Right));
            _close = new AdminButton(this, Style, "CLOSE", Close);

            string[] names = { "RATES", "EVENTS", "MATERIALS", "STATUS" };
            for (int i = 0; i < _tabs.Length; i++)
            {
                var tab = (AdminTab)i;
                _tabs[i] = new AdminButton(this, Style, names[i], () => SelectTab(tab), KeyKind.Tab);
                _tabs[i].TextSize = AdminStyle.SizeTab;
            }

            _reply = Style.Label(this, "", Style.F(Style.Muted, AdminStyle.SizeSmall));
            _revert = new AdminButton(this, Style, "REVERT", () => { if (Panel.Waiting) return; Panel.Revert(); Refill(true); });
            // The page's own fields show the defaults, even one marked invalid; the other pages keep what was typed
            _defaults = new AdminButton(this, Style, "PAGE DEFAULTS", () => { if (Panel.Waiting) return; _pages[(int)_tab].Defaults(); _pages[(int)_tab].Fill(); Panel.Version++; });
            _apply = new AdminButton(this, Style, "APPLY", ApplyClicked, KeyKind.Primary);

            _pages = new AdminPage[]
            {
                new RatesPage(this),
                new EventsPage(this),
                new MaterialsPage(this),
                new StatusPage(this),
            };
            PlaceParts();
        }

        private void PlaceParts()
        {
            Style.Place(_back, 0f, 0f, W, H);
            Style.Place(_frame, 0f, 0f, W, H);
            Style.Place(_head, 0f, 0f, W, 60f);
            Style.Place(_headStrip, 0f, 0f, W, 2f);
            PlaceBrackets();
            Style.Place(_headRule, 0f, 60f, W, 1f);
            Style.Place(_title, M, 14f, 360f, 32f);
            _close.Place(W - M - 100f, 14f, 100f, 32f);
            Style.Place(_clock, W - M - 100f - 16f - 240f, 14f, 240f, 32f);
            Style.Place(_pillDot, 270f, 26f, 8f, 8f);
            Style.Place(_pill, 286f, 14f, 380f, 32f);

            for (int i = 0; i < _tabs.Length; i++)
                _tabs[i].Place(M + i * 146f, 68f, 140f, 40f);
            Style.Place(_tabRule, 0f, 108f, W, 1f);

            Style.Place(_footRule, 0f, FootY - 10f, W, 1f);
            Style.Place(_reply, M, FootY, 600f, 36f);
            _apply.Place(W - M - 150f, FootY, 150f, 36f);
            _revert.Place(W - M - 150f - 36f - 130f, FootY, 130f, 36f);
            _defaults.Place(W - M - 150f - 36f - 130f - 12f - 150f, FootY, 150f, 36f);

            foreach (var page in _pages)
                page.Layout();
        }

        /// <summary>ToolCore's mark: an amber L at each corner of the window, two boxes each, over the frame.</summary>
        private void PlaceBrackets()
        {
            const float len = 22f, t = 3f;
            float[] xs = { 0f, W - len, 0f, W - len };
            float[] ys = { 0f, 0f, H - t, H - t };
            for (int c = 0; c < 4; c++)
            {
                // Arm along the edge, then the arm down or up the side
                Style.Place(_brackets[c * 2], xs[c], ys[c], len, t);
                var sideX = c % 2 == 0 ? 0f : W - t;
                var sideY = c < 2 ? 0f : H - len;
                Style.Place(_brackets[c * 2 + 1], sideX, sideY, t, len);
            }
        }

        public void Open()
        {
            _open = true;
            Visible = true;
            BlockKeys(true);
            HideGameHud();
            SelectTab(_tab);
            _seenVersion = -1;
        }

        public void Close()
        {
            _open = false;
            Visible = false;
            BlockKeys(false);
            GiveBackGameHud();
        }

        /// <summary>Saves what the fields show: text typed since their last change event is read first.</summary>
        private void ApplyClicked()
        {
            foreach (var page in _pages)
                page.Sync();
            if (_pages[0].BadCount + _pages[1].BadCount + _pages[2].BadCount > 0)
            {
                ShowFooter();
                return;
            }
            Panel.Apply();
        }

        private void SelectTab(AdminTab tab)
        {
            _pages[(int)_tab].Sync(); // the page's last keys reach the draft before it is hidden
            _tab = tab;
            for (int i = 0; i < _tabs.Length; i++)
                _tabs[i].Kind = i == (int)tab ? KeyKind.TabOn : KeyKind.Tab;
            for (int i = 0; i < _pages.Length; i++)
                _pages[i].Visible = i == (int)tab;
            // (Visible = true above fills the page, unless a field is marked invalid)
            _defaults.Visible = _pages[(int)tab].HasDefaults;
            _statusIn = 0;
            ShowFooter();
        }

        /// <summary>
        /// The draft changed under the pages (revert, a save, a new server copy): every page shows it again. A page with a
        /// field marked invalid keeps what the admin typed, unless force (REVERT drops every edit).
        /// </summary>
        internal void Refill(bool force = false)
        {
            _refillPending = false;
            foreach (var page in _pages)
            {
                if (force || page.BadCount == 0)
                    page.Fill();
                else if (page.Visible)
                    page.ShowParts();
            }
            ShowFooter();
        }

        public void Tick()
        {
            bool typing = Typing();
            if (!typing && !_typingBefore && MyAPIGateway.Input != null && MyAPIGateway.Input.IsNewKeyPressed(MyKeys.Escape))
            {
                Close();
                return;
            }
            _typingBefore = typing;

            if (_seenVersion != Panel.Version)
            {
                _seenVersion = Panel.Version;
                if (!typing)
                    Refill();
                else
                {
                    // Not while the admin types; the fields are filled again once they stop
                    _refillPending = true;
                    ShowFooter();
                }
            }
            if (_refillPending && !typing)
            {
                _refillPending = false;
                Refill();
            }

            var page = _pages[(int)_tab];
            page.Tick();

            if (--_slowIn <= 0)
            {
                _slowIn = 30;
                ShowHeader();
                page.Slow();
            }

            // The status page asks the server every 2 s while it is shown
            if (_tab == AdminTab.Status && --_statusIn <= 0)
            {
                _statusIn = 120;
                Panel.Request(AdminKind.Status);
            }
        }

        private bool Typing()
        {
            return _pages[(int)_tab].Typing;
        }

        private void ShowHeader()
        {
            var now = Panel.ServerNow;
            Style.Set(_clock, "SERVER TIME  " + Style.Day((int)now.DayOfWeek).ToUpperInvariant() + " " + now.Hour.ToString("00") + ":" + now.Minute.ToString("00") + " UTC", Style.F(Style.Muted, AdminStyle.SizeSmall, TextAlignment.Right));

            var running = new List<string>();
            if (Panel.Server != null)
            {
                for (int i = 0; i < Panel.Server.Events.Length; i++)
                {
                    DateTime ends;
                    if (RateSchedule.IsActive(Panel.Server.Events[i], now, out ends))
                        running.Add(Panel.Server.Events[i].Name);
                }
            }
            if (running.Count == 0)
            {
                _pillDot.Color = Style.Good;
                Style.Set(_pill, "Base rates in effect", Style.F(Style.Muted, AdminStyle.SizeSmall));
            }
            else
            {
                _pillDot.Color = Style.Pending;
                var text = running.Count == 1 ? "EVENT RUNNING:  " + running[0] : running.Count + " EVENTS RUNNING:  " + running[0] + " +" + (running.Count - 1);
                Style.Set(_pill, text, Style.F(Style.Pending, AdminStyle.SizeSmall, TextAlignment.Left, true));
            }
        }

        internal void ShowFooter()
        {
            int changes = Panel.Changes();
            int bad = _pages[0].BadCount + _pages[1].BadCount + _pages[2].BadCount;
            string text;
            Color colour;
            if (Panel.Server == null)
            {
                text = "Loading the server's settings...";
                colour = Style.Muted;
            }
            else if (Panel.Waiting)
            {
                text = "Waiting for the server...";
                colour = Style.Muted;
            }
            else if (bad > 0)
            {
                text = bad == 1 ? "One field is not valid. Fix the field marked red." : bad + " fields are not valid. Fix the fields marked red.";
                colour = Style.Bad;
            }
            else if (changes > 0 && !Panel.ReplyOk && !string.IsNullOrEmpty(Panel.Reply))
            {
                text = "Not saved: " + Panel.Reply;
                colour = Style.Bad;
            }
            else if (changes > 0)
            {
                text = changes == 1 ? "1 unsaved change. Press APPLY to save." : changes + " unsaved changes. Press APPLY to save.";
                colour = Style.Pending;
            }
            else if (!string.IsNullOrEmpty(Panel.Reply))
            {
                text = Panel.ReplyOk ? Panel.Reply : "Not saved: " + Panel.Reply;
                colour = Panel.ReplyOk ? Style.Good : Style.Bad;
            }
            else
            {
                text = "No unsaved changes.";
                colour = Style.Muted;
            }
            Style.Set(_reply, text, Style.F(colour, AdminStyle.SizeSmall));
            _apply.Text = changes > 0 ? "APPLY " + changes : "APPLY";
            _apply.Enabled = changes > 0 && bad == 0 && !Panel.Waiting && Panel.Server != null;
            // Also with only an invalid field: REVERT is the way out of it
            _revert.Enabled = (changes > 0 || bad > 0) && !Panel.Waiting && Panel.Server != null;
            _defaults.Enabled = Panel.Draft != null && !Panel.Waiting;
        }

        /// <summary>
        /// The game's HUD is drawn over the middle of the screen and would cover the panel, so it is hidden while the panel is open.
        /// ShowHud with player 0 runs on this client only and is not saved to the player's settings. Only hidden when it was showing.
        /// </summary>
        private void HideGameHud()
        {
            if (_hidHud || MyAPIGateway.Session?.Config == null || MyAPIGateway.Session.Config.MinimalHud)
                return;
            try
            {
                MyVisualScriptLogicProvider.ShowHud(false, 0L);
                _hidHud = true;
            }
            catch (Exception e)
            {
                MyLog.Default.WriteLineAndConsole("[ToolCore] could not hide the HUD: " + e.Message);
            }
        }

        /// <summary>Shows the HUD again if the panel hid it, back to the player's own setting.</summary>
        internal void GiveBackGameHud()
        {
            if (!_hidHud)
                return;
            _hidHud = false;
            try
            {
                bool shown = MyAPIGateway.Session?.Config == null || MyAPIGateway.Session.Config.HudState != 0;
                MyVisualScriptLogicProvider.ShowHud(shown, 0L);
            }
            catch (Exception e)
            {
                MyLog.Default.WriteLineAndConsole("[ToolCore] could not show the HUD again: " + e.Message);
            }
        }

        /// <summary>While open, the game's keys are blocked and the cursor is shown, so typing doesn't fly the ship.</summary>
        private void BlockKeys(bool on)
        {
            try
            {
                HudMain.EnableCursor = on;
                // Only while registered: the bind manager made without Rich HUD half-builds and breaks Rich HUD's next draw
                if (RichHudFramework.Client.RichHudClient.Registered)
                    BindManager.BlacklistMode = on ? SeBlacklistModes.Full : SeBlacklistModes.None;
            }
            catch (Exception e)
            {
                MyLog.Default.WriteLineAndConsole("[ToolCore] could not change the key blacklist: " + e.Message);
            }
        }
    }

    /// <summary>One page of the panel. It builds its parts on the window and places them inside the body area.</summary>
    internal abstract class AdminPage
    {
        protected readonly AdminView View;
        protected readonly AdminStyle Style;
        protected readonly AdminPanel Panel;
        private readonly List<object> _parts = new List<object>();
        private bool _visible = true;

        protected AdminPage(AdminView view)
        {
            View = view;
            Style = view.Style;
            Panel = view.Panel;
        }

        /// <summary>Registers a part, so the page shows and hides it.</summary>
        protected T Part<T>(T part) where T : class
        {
            _parts.Add(part);
            return part;
        }

        public virtual bool Visible
        {
            get { return _visible; }
            set
            {
                _visible = value;
                foreach (var part in _parts)
                {
                    var e = part as HudElementBase;
                    if (e != null) { e.Visible = value; continue; }
                    var b = part as AdminButton;
                    if (b != null) { b.Visible = value; continue; }
                    var n = part as NumberBox;
                    if (n != null) n.Visible = value;
                }
                // A page with a field marked invalid keeps what the admin typed: only which parts show is set again
                if (value)
                {
                    if (BadCount == 0)
                        Fill();
                    else
                        ShowParts();
                }
            }
        }

        /// <summary>x and y inside the body area.</summary>
        protected void Place(HudElementBase e, float x, float y, float w, float h)
        {
            Style.Place(e, AdminView.BodyX + x, AdminView.BodyY + y, w, h);
        }

        protected void Place(AdminButton b, float x, float y, float w, float h)
        {
            b.Place(AdminView.BodyX + x, AdminView.BodyY + y, w, h);
        }

        protected void Place(NumberBox n, float x, float y, float w, float h)
        {
            n.Place(AdminView.BodyX + x, AdminView.BodyY + y, w, h);
        }

        /// <summary>A card: a raised surface with a thin rim and a short amber tick on its top edge, at the left.</summary>
        protected void Card(float x, float y, float w, float h)
        {
            Place(Part(Style.Box(View, Style.Card, -1)), x, y, w, h);
            Place(Part(Style.Border(View, Style.Line, 1f, 0)), x, y, w, h);
            Place(Part(Style.Box(View, Style.Accent, 1)), x, y, Math.Min(36f, w), 2f);
        }

        protected Label Text(string text, float x, float y, float w, float h, GlyphFormat f)
        {
            var label = Part(Style.Label(View, text, f));
            Place(label, x, y, w, h);
            return label;
        }

        public abstract void Layout();

        /// <summary>Shows the draft's values.</summary>
        public abstract void Fill();

        /// <summary>Sets which parts show for the draft, without touching what is in the fields.</summary>
        public virtual void ShowParts() { }

        /// <summary>Every simulation tick while shown.</summary>
        public virtual void Tick() { }

        /// <summary>Reads text the fields have not reported yet.</summary>
        public virtual void Sync() { }

        /// <summary>Twice a second while shown.</summary>
        public virtual void Slow() { }

        public virtual bool Typing { get { return false; } }
        public virtual int BadCount { get { return 0; } }
        public virtual bool HasDefaults { get { return false; } }
        public virtual void Defaults() { }
    }
}
