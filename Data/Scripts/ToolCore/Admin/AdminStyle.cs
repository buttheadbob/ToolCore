using System;
using System.Globalization;
using RichHudFramework.UI;
using RichHudFramework.UI.Rendering;
using VRageMath;

namespace ToolCore.Admin
{
    /// <summary>
    /// The admin panel's look, ToolCore's own: warm graphite surfaces, weld-arc amber for anything live, chosen or focused and for the
    /// frame's corner brackets, blue for unsaved changes and events, green and red for good and bad. Plain boxes only, no textures.
    /// One instance per panel; nothing is static.
    /// </summary>
    internal sealed class AdminStyle
    {
        // Text
        public readonly Color Text = new Color(241, 238, 232);
        public readonly Color TextSoft = new Color(215, 211, 203);
        public readonly Color Muted = new Color(156, 151, 142);
        public readonly Color Faint = new Color(126, 122, 115);
        public readonly Color OnPrimary = new Color(28, 19, 4);

        // Surfaces, darkest to lightest
        public readonly Color Backdrop = new Color(0, 0, 0, 120);
        public readonly Color Window = new Color(22, 21, 20, 248);
        public readonly Color Header = new Color(14, 14, 13, 255);
        public readonly Color Card = new Color(31, 30, 29, 255);
        public readonly Color Field = new Color(10, 10, 9, 255);
        public readonly Color Key = new Color(47, 46, 44, 255);
        public readonly Color KeyHover = new Color(63, 61, 58, 255);
        public readonly Color KeyDown = new Color(35, 34, 33, 255);
        public readonly Color Line = new Color(60, 58, 54, 255);
        public readonly Color LineHi = new Color(92, 88, 82, 255);
        public readonly Color RowHover = new Color(255, 255, 255, 12);
        public readonly Color RowOn = new Color(255, 178, 36, 24);

        // Accents
        public readonly Color Accent = new Color(255, 178, 36);
        public readonly Color AccentSoft = new Color(255, 178, 36, 60);
        public readonly Color Pending = new Color(102, 182, 255);
        public readonly Color PendingSoft = new Color(102, 182, 255, 50);
        public readonly Color Good = new Color(124, 214, 122);
        public readonly Color Bad = new Color(255, 98, 88);
        public readonly Color Clear = new Color(0, 0, 0, 0);

        // Text sizes (Rich HUD size 1 is the game font at 12 units)
        public const float SizeTitle = 1.5f, SizeTab = 0.95f, SizeHead = 1.05f, SizeBody = 0.92f, SizeSmall = 0.8f, SizeButton = 0.86f;
        public const float SizeCaption = 0.7f, SizeValue = 1.35f, SizeField = 0.98f;

        public GlyphFormat F(Color c, float size = SizeBody, TextAlignment align = TextAlignment.Left, bool bold = false)
        {
            var f = new GlyphFormat(c, align, size);
            return bold ? f.WithStyle(FontStyles.Bold) : f;
        }

        /// <summary>Puts an element at x right and y down from its parent's top-left corner, at a fixed size.</summary>
        public void Place(HudElementBase e, float x, float y, float w, float h)
        {
            e.ParentAlignment = ParentAlignments.InnerTopLeft;
            e.Offset = new Vector2(x, -y);
            e.Size = new Vector2(w, h);
        }

        public TexturedBox Box(HudParentBase parent, Color c, sbyte z = 0)
        {
            return new TexturedBox(parent) { Color = c, ZOffset = z };
        }

        public BorderBox Border(HudParentBase parent, Color c, float thickness = 1f, sbyte z = 0)
        {
            return new BorderBox(parent) { Color = c, Thickness = thickness, ZOffset = z };
        }

        public Label Label(HudParentBase parent, string text, GlyphFormat f)
        {
            return new Label(parent) { Text = new RichText(text ?? "", f), AutoResize = false, VertCenterText = true };
        }

        public void Set(Label label, string text, GlyphFormat f)
        {
            label.Text = new RichText(text ?? "", f);
        }

        public string Num(float v)
        {
            return v.ToString("0.##", CultureInfo.InvariantCulture);
        }

        public string Mult(float v)
        {
            return "x" + Num(v);
        }

        /// <summary>Reads a typed number. More than 2 decimals is invalid: the panel shows 2, and a value must not
        /// silently differ from what was typed.</summary>
        public bool TryNum(string s, out float v)
        {
            var t = (s ?? "").Trim().TrimStart('x', 'X');
            int dot = t.IndexOf('.');
            if (dot >= 0 && t.Length - dot - 1 > 2)
            {
                v = 0f;
                return false;
            }
            // Digits and a point only (pasted text skips the field's character filter): no exponent, sign or thousands
            const NumberStyles plain = NumberStyles.AllowDecimalPoint | NumberStyles.AllowLeadingWhite | NumberStyles.AllowTrailingWhite;
            if (!float.TryParse(t, plain, CultureInfo.InvariantCulture, out v) || float.IsNaN(v) || float.IsInfinity(v))
                return false;
            return true;
        }

        /// <summary>The value as shown (Num) and as typing it gives: a step lands on the same float as the typed number.</summary>
        public float Snap(float v)
        {
            float r;
            return float.TryParse(Num(v), NumberStyles.Float, CultureInfo.InvariantCulture, out r) ? r : v;
        }

        public string Clock(int minuteOfDay)
        {
            minuteOfDay = Math.Max(0, Math.Min(1439, minuteOfDay));
            return (minuteOfDay / 60).ToString("00") + ":" + (minuteOfDay % 60).ToString("00");
        }

        public bool TryClock(string s, out int minuteOfDay)
        {
            minuteOfDay = 0;
            var parts = (s ?? "").Trim().Split(':');
            int h, m = 0;
            if (parts.Length < 1 || parts.Length > 2 || !int.TryParse(parts[0], out h))
                return false;
            if (parts.Length == 2 && !int.TryParse(parts[1], out m))
                return false;
            if (h < 0 || h > 23 || m < 0 || m > 59)
                return false;
            minuteOfDay = h * 60 + m;
            return true;
        }

        /// <summary>A span of time, short: "45m", "2h 10m", "3d 4h".</summary>
        public string Span(TimeSpan t)
        {
            if (t.TotalMinutes < 1)
                return "<1m";
            if (t.TotalHours < 1)
                return ((int)t.TotalMinutes) + "m";
            if (t.TotalDays < 1)
                return ((int)t.TotalHours) + "h " + t.Minutes + "m";
            return ((int)t.TotalDays) + "d " + t.Hours + "h";
        }

        public string Duration(int minutes)
        {
            if (minutes % 60 == 0)
                return (minutes / 60) + " h";
            if (minutes < 60)
                return minutes + " min";
            return (minutes / 60) + " h " + (minutes % 60) + " min";
        }

        public string Day(int weekday)
        {
            switch (weekday)
            {
                case 0: return "Sun";
                case 1: return "Mon";
                case 2: return "Tue";
                case 3: return "Wed";
                case 4: return "Thu";
                case 5: return "Fri";
                default: return "Sat";
            }
        }
    }
}
