using System;
using RichHudFramework.UI;
using VRageMath;

namespace ToolCore.Admin
{
    internal enum KeyKind { Normal, Primary, Danger, Tab, TabOn, Segment, SegmentOn, Ghost, GhostOn }

    /// <summary>
    /// A key of the panel. Normal: a flat graphite key. Primary: lit amber (APPLY). Danger: its text turns red under the cursor (DELETE).
    /// Tab and TabOn: the tab bar, TabOn with an amber bar under it. Segment and SegmentOn: one part of a choice row. Ghost and GhostOn:
    /// a list row. Hover and press are handled here, so the look never gets stuck.
    /// </summary>
    internal sealed class AdminButton
    {
        public readonly Button Box;
        private readonly TexturedBox _face, _bar;
        private readonly BorderBox _rim;
        private readonly Label _label;
        private readonly AdminStyle _style;
        private KeyKind _kind;
        private string _text = "";
        private float _size = AdminStyle.SizeButton;
        private TextAlignment _align = TextAlignment.Center;
        private Color? _tint;
        private bool _hover, _down, _enabled = true;

        public AdminButton(HudParentBase parent, AdminStyle style, string text, Action click, KeyKind kind = KeyKind.Normal)
        {
            _style = style;
            _kind = kind;
            _text = text ?? "";
            Box = new Button(parent) { HighlightEnabled = false, Color = style.Clear, ZOffset = 1 };
            _face = style.Box(Box, style.Key, 0);
            _rim = style.Border(Box, style.Clear, 1f, 1);
            _bar = style.Box(Box, style.Accent, 2);
            _label = style.Label(Box, "", style.F(style.Text));
            _label.ZOffset = 2;
            Box.MouseInput.LeftClicked += (s, e) => { _down = true; Paint(); if (_enabled) click(); };
            Box.MouseInput.LeftReleased += (s, e) => { _down = false; Paint(); };
            Box.MouseInput.CursorEntered += (s, e) => { _hover = true; Paint(); };
            Box.MouseInput.CursorExited += (s, e) => { _hover = false; _down = false; Paint(); };
            Paint();
        }

        public KeyKind Kind
        {
            get { return _kind; }
            set { if (_kind != value) { _kind = value; Paint(); } }
        }

        public string Text
        {
            set { if (_text != value) { _text = value ?? ""; Paint(); } }
        }

        public float TextSize
        {
            set { _size = value; Paint(); }
        }

        public TextAlignment Align
        {
            set { _align = value; Paint(); }
        }

        /// <summary>Another colour in place of amber (blue for event keys). Null: the normal look.</summary>
        public Color? Tint
        {
            set { if (_tint != value) { _tint = value; Paint(); } }
        }

        public bool Visible
        {
            get { return Box.Visible; }
            set
            {
                Box.Visible = value;
                if (!value)
                    _hover = _down = false;
            }
        }

        public bool Enabled
        {
            set { if (_enabled != value) { _enabled = value; Paint(); } }
        }

        public void Place(float x, float y, float w, float h)
        {
            _style.Place(Box, x, y, w, h);
            _style.Place(_face, 0f, 0f, w, h);
            _style.Place(_rim, 0f, 0f, w, h);
            _style.Place(_bar, 0f, h - 3f, w, 3f);
            var pad = _align == TextAlignment.Left ? 12f : 4f;
            _style.Place(_label, pad, 0f, w - pad * 2f, h);
        }

        private void Paint()
        {
            bool hot = _hover && _enabled, down = _down && _enabled;
            var accent = _tint ?? _style.Accent;
            Color face = _style.Key, rim = _style.Clear, text = _style.TextSoft;
            bool bar = false;
            switch (_kind)
            {
                case KeyKind.Primary:
                    face = down ? Color.Lerp(accent, Color.Black, 0.18f) : hot ? Color.Lerp(accent, Color.White, 0.22f) : accent;
                    text = _style.OnPrimary;
                    break;
                case KeyKind.Tab:
                    face = hot ? _style.Card : _style.Clear;
                    text = hot ? _style.Text : _style.Muted;
                    break;
                case KeyKind.TabOn:
                    face = _style.Card;
                    text = accent;
                    bar = true;
                    break;
                case KeyKind.Segment:
                    face = down ? _style.KeyDown : hot ? _style.KeyHover : _style.Field;
                    rim = _style.Line;
                    text = hot ? _style.Text : _style.Muted;
                    break;
                case KeyKind.SegmentOn:
                    face = new Color(accent.R, accent.G, accent.B, 40);
                    rim = accent;
                    text = accent;
                    break;
                case KeyKind.Ghost:
                    face = hot ? _style.RowHover : _style.Clear;
                    text = hot ? _style.Text : _style.TextSoft;
                    break;
                case KeyKind.GhostOn:
                    face = _style.RowOn;
                    rim = new Color(accent.R, accent.G, accent.B, 120);
                    text = _style.Text;
                    break;
                default:
                    face = down ? _style.KeyDown : hot ? _style.KeyHover : _style.Key;
                    rim = hot ? _style.LineHi : _style.Line;
                    text = _kind == KeyKind.Danger && hot ? _style.Bad : _tint.HasValue ? accent : hot ? _style.Text : _style.TextSoft;
                    break;
            }
            if (!_enabled)
            {
                text = _style.Faint;
                if (_kind == KeyKind.Primary || _kind == KeyKind.Normal || _kind == KeyKind.Danger)
                    face = _style.KeyDown;
                rim = _style.Clear;
            }
            _face.Color = face;
            _rim.Color = rim;
            _bar.Color = accent;
            _bar.Visible = bar;
            _style.Set(_label, _text, _style.F(text, _size, _align, _kind == KeyKind.Primary || _kind == KeyKind.TabOn || _kind == KeyKind.SegmentOn));
        }
    }

    /// <summary>
    /// A number field with - and + keys either side. Shows three states: normal, being typed in (amber rim), and not a number (red rim).
    /// A blue mark on its left shows a value that differs from the server's. Rich HUD raises TextChanged for text set from code too,
    /// so the last known text is kept and only a different text is reported.
    /// </summary>
    internal sealed class NumberBox
    {
        public readonly TextField Field;
        private readonly TexturedBox _well, _mark;
        private readonly BorderBox _rim;
        private readonly AdminButton _minus, _plus;
        private readonly AdminStyle _style;
        private readonly Action<string> _typed;
        private readonly Action<int> _step;
        private string _last = "";
        private bool _bad, _focus, _visible = true, _changed;

        public NumberBox(HudParentBase parent, AdminStyle style, Action<string> typed, Action<int> step)
        {
            _style = style;
            _typed = typed;
            _step = step;
            _well = style.Box(parent, style.Field, 1);
            _rim = style.Border(parent, style.Line, 1f, 2);
            _mark = style.Box(parent, style.Pending, 2);
            _mark.Visible = false;
            Field = new TextField(parent)
            {
                Format = style.F(style.Text, AdminStyle.SizeField, TextAlignment.Center),
                Color = style.Clear,
                FocusColor = style.Clear,
                BorderColor = style.Clear,
                HighlightEnabled = false,
                AutoResize = false,
                VertCenterText = true,
                TextPadding = new Vector2(6f, 0f),
                UseFocusFormatting = false,
                CharFilterFunc = IsNumberChar,
                ZOffset = 3,
            };
            // Empty, as _last: a new Rich HUD field holds placeholder text, which a read before the first Show would take as typed
            Field.Text = new RichText("", style.F(style.Text, AdminStyle.SizeField, TextAlignment.Center));
            Field.TextBoard.TextChanged += OnChanged;
            _minus = new AdminButton(parent, style, "-", () => Step(-1));
            _plus = new AdminButton(parent, style, "+", () => Step(1));
            _minus.TextSize = AdminStyle.SizeHead;
            _plus.TextSize = AdminStyle.SizeHead;
        }

        /// <summary>What may be typed: 0 numbers, 1 times and dates (adds ':' and '-'), 2 any text (names).</summary>
        public int Accept;

        private bool IsNumberChar(char c)
        {
            if (Accept == 2)
                return !char.IsControl(c);
            return (c >= '0' && c <= '9') || c == '.' || (Accept == 1 && (c == ':' || c == '-'));
        }

        /// <summary>Text alignment of the value.</summary>
        public TextAlignment Align = TextAlignment.Center;

        private void Step(int dir)
        {
            if (_step != null)
                _step(dir);
        }

        /// <summary>The next point of the step grid up or down from v (a typed value off the grid goes to the grid point next to it)</summary>
        internal static float NextStep(float v, int dir, float step)
        {
            var n = dir > 0 ? Math.Floor(v / step + 1e-4f) + 1 : Math.Ceiling(v / step - 1e-4f) - 1;
            return (float)(n * step);
        }

        public bool Typing { get { return Field.InputOpen; } }

        public bool Visible
        {
            get { return _visible; }
            set
            {
                _visible = value;
                Field.Visible = value;
                _well.Visible = value;
                _rim.Visible = value;
                _minus.Visible = value && _step != null;
                _plus.Visible = value && _step != null;
                _mark.Visible = value && _changed;
            }
        }

        public bool Bad
        {
            set { if (_bad != value) { _bad = value; Paint(); } }
        }

        /// <summary>Marks the value as changed and not saved yet.</summary>
        public bool Changed
        {
            set { _changed = value; _mark.Visible = value && _visible; }
        }

        public void Tick()
        {
            bool focus = Field.InputOpen;
            // Read while typing and on the frame typing ends: the text's change event fires at most twice a second
            // (Rich HUD), so a key pressed soon after another would otherwise not reach the draft
            if (focus || _focus)
                OnChanged();
            if (focus == _focus)
                return;
            _focus = focus;
            Paint();
        }

        /// <summary>Reports text that has not been reported yet (before a save or when the page is left).</summary>
        public void Sync()
        {
            if (_visible)
                OnChanged();
        }

        private void Paint()
        {
            _rim.Color = _bad ? _style.Bad : _focus ? _style.Accent : _style.Line;
        }

        /// <summary>Places the whole row: - key, field, + key; without steps the field takes the width.</summary>
        public void Place(float x, float y, float w, float h)
        {
            float k = _step != null ? h : 0f;
            float fx = x + (k > 0f ? k + 4f : 0f), fw = w - (k > 0f ? (k + 4f) * 2f : 0f);
            if (_step != null)
            {
                _minus.Place(x, y, k, h);
                _plus.Place(x + w - k, y, k, h);
            }
            _style.Place(Field, fx, y, fw, h);
            _style.Place(_well, fx, y, fw, h);
            _style.Place(_rim, fx, y, fw, h);
            _style.Place(_mark, x - 7f, y + 5f, 3f, h - 10f);
        }

        /// <summary>Shows a value from code (not an edit).</summary>
        public void Show(string s)
        {
            _last = s ?? "";
            if (Field.TextBoard.ToString() != _last)
                Field.Text = new RichText(_last, _style.F(_style.Text, AdminStyle.SizeField, Align));
            Bad = false;
        }

        private void OnChanged()
        {
            string now = Field.TextBoard.ToString();
            if (now == _last)
                return;
            _last = now;
            _typed(now);
        }
    }
}
