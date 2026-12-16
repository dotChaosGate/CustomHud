using System.Numerics;
using ChaosGate;

namespace PartyHud;

/// <summary>Palette and drawing primitives shared by the party rows, the target plate and the prompt strips.</summary>
internal static class Hud
{
    internal static Vector4 Rgb(int hex) => new(((hex >> 16) & 0xFF) / 255f, ((hex >> 8) & 0xFF) / 255f, (hex & 0xFF) / 255f, 1f);

    internal static Vector4 A(Vector4 c, float a) => Theme.WithAlpha(c, a);

    // Sampled from G.U. Last Recode battle and town screenshots.
    private static readonly Vector4 BaseFill = Rgb(0x0E0A0C), BaseEdge = Rgb(0xA0A0A0), BaseStrip = Rgb(0x221E20), BaseUi = Rgb(0xFFB020);
    internal static readonly Vector4 SelfEdge = Rgb(0xF0F0F0), Ink = Rgb(0x000000), Slot = Rgb(0x000000);
    // Set once per frame from Interface Link.
    internal static bool Themed;
    internal static Vector4 LinkAccent = Vector4.One;
    // The ChaosGate theme's background, as picked; null when linked to a named colour.
    internal static Vector4? LinkBackground;
    internal static PlateFill Plates;
    internal static int TextColour, TextEdge;
    internal static Vector4 Fill => !Themed ? BaseFill : Bg ?? Theme.Mix(LinkAccent, BaseFill, 0.10f) with { W = 1f };
    internal static Vector4 Edge => !Themed ? BaseEdge : Bg != null ? _toneEdge : Theme.Mix(LinkAccent, BaseEdge, 0.55f) with { W = 1f };
    internal static Vector4 StripFill => !Themed ? BaseStrip
        : Theme.Mix(LinkAccent, Bg ?? BaseStrip, 0.16f) with { W = 1f };
    private static readonly Vector4 DarkInk = Rgb(0x16161A), DarkGold = Rgb(0x8A5C00), DarkGrey = Rgb(0x5A5A5A), DarkDanger = Rgb(0xA01810);
    // Auto text turns dark above this luma; HD Text uses the same.
    internal const float LightLuma = 0.55f;
    internal static bool DarkText => TextColour == 2 || TextColour == 0 && Luma(Fill) > LightLuma;
    private static float Luma(Vector4 c) => 0.2126f * c.X + 0.7152f * c.Y + 0.0722f * c.Z;

    // WCAG 2: white text on an Auto plate gets the 7:1 of small text; the edge the 3:1 of interface parts.
    internal const float FillContrast = 7f, EdgeContrast = 3f;
    private static bool _toned;
    private static Vector4? _toneKeyBg, _toneBg;
    private static PlateFill _toneKeyPlates;
    private static int _toneKeyText;
    private static Vector4 _toneKeyAccent, _toneEdge;

    // Inputs change at most once a frame; the tone is worked out again only then.
    private static Vector4? Bg
    {
        get
        {
            if (!_toned || _toneKeyBg != LinkBackground || _toneKeyPlates != Plates || _toneKeyText != TextColour || _toneKeyAccent != LinkAccent)
            {
                _toned = true;
                (_toneKeyBg, _toneKeyPlates, _toneKeyText, _toneKeyAccent) = (LinkBackground, Plates, TextColour, LinkAccent);
                _toneBg = Plates == PlateFill.Dark || LinkBackground is not { } bg ? null : Plates == PlateFill.Auto ? AutoFill(bg, TextColour) : bg;
                _toneEdge = _toneBg is { } fill && fill != LinkBackground ? EdgeOn(LinkAccent, fill) : LinkAccent;
            }
            return _toneBg;
        }
    }

    private static float Lin(float c) => c <= 0.04045f ? c / 12.92f : MathF.Pow((c + 0.055f) / 1.055f, 2.4f);

    internal static float Luminance(Vector4 c) => 0.2126f * Lin(Math.Clamp(c.X, 0f, 1f)) + 0.7152f * Lin(Math.Clamp(c.Y, 0f, 1f)) + 0.0722f * Lin(Math.Clamp(c.Z, 0f, 1f));

    internal static float Contrast(Vector4 a, Vector4 b)
    {
        var la = Luminance(a);
        var lb = Luminance(b);
        return (MathF.Max(la, lb) + 0.05f) / (MathF.Min(la, lb) + 0.05f);
    }

    /// <summary>The theme background, scaled toward black (same hue) until white text reaches FillContrast. Unchanged where
    /// the text turns dark.</summary>
    internal static Vector4 AutoFill(Vector4 bg, int textColour)
    {
        bg.W = 1f;
        var white = textColour == 1 || textColour == 0 && Luma(bg) <= LightLuma;
        if (!white || Contrast(White, bg) >= FillContrast)
            return bg;
        float lo = 0f, hi = 1f;
        for (var i = 0; i < 20; i++)
        {
            var mid = (lo + hi) / 2f;
            if (Contrast(White, (bg * mid) with { W = 1f }) >= FillContrast)
                lo = mid;
            else
                hi = mid;
        }
        return (bg * lo) with { W = 1f };
    }

    /// <summary>The accent, mixed toward white until it reaches EdgeContrast on a darkened fill and on the strip colour over it
    /// (cursor bars and pill outlines sit on StripFill).</summary>
    internal static Vector4 EdgeOn(Vector4 accent, Vector4 fill)
    {
        var strip = Theme.Mix(accent, fill, 0.16f) with { W = 1f };
        bool Ok(Vector4 c) => Contrast(c, fill) >= EdgeContrast && Contrast(c, strip) >= EdgeContrast;
        if (Ok(accent))
            return accent;
        float lo = 0f, hi = 1f;
        for (var i = 0; i < 20; i++)
        {
            var mid = (lo + hi) / 2f;
            if (Ok(Theme.Mix(Vector4.One, accent, mid)))
                hi = mid;
            else
                lo = mid;
        }
        return Theme.Mix(Vector4.One, accent, hi) with { W = 1f };
    }
    internal static Vector4 UiAccent => !Themed ? BaseUi : Bg != null ? _toneEdge : LinkAccent;
    internal static readonly Vector4 White = Rgb(0xF4F4F4), Grey = Rgb(0x8A8A8A), Gold = Rgb(0xF6C63A), Danger = Rgb(0xE8302A);
    internal static readonly Vector4 Trail = Rgb(0xD82999), TimerFill = Rgb(0x3CC85A);

    // Readout lines, top to bottom: HP gold, SP teal, and the lost part in red that brightens downward.
    internal static readonly Vector4[] HpBands = { Rgb(0xF8DC90), Rgb(0xF6C63A), Rgb(0xA85A08) };
    internal static readonly Vector4[] SpBands = { Rgb(0x7EE0E3), Rgb(0x18AFA5), Rgb(0x0E7A72) };
    internal static readonly Vector4[] LostBands = { Rgb(0x6E0000), Rgb(0xB00000), Rgb(0xF04444) };

    private static readonly TextSizeCache Widths = new(Font.Display);

    /// <summary>Call once at the start of each frame, before any Measure.</summary>
    internal static void NewFrame() => Widths.NewFrame();

    internal static float Measure(string text, float size)
    {
        // The UI size setting scales pushed fonts but not Draw.Text with an explicit size; line height is the font size in use.
        var m = Widths.Get(text, size);
        return m.Y > 0f ? m.X * size / m.Y : m.X;
    }

    /// <summary>Size that fits text into maxW, never below 60%.</summary>
    internal static float FitSize(string text, float size, float maxW)
    {
        var w = Measure(text, size);
        return w > maxW && w > 0 ? MathF.Max(size * maxW / w, size * 0.6f) : size;
    }

    /// <summary>White HUD text with a one-pixel drop shadow. cy = vertical centre of the capitals; align -1 left, 0 centre, 1 right of x.
    /// bold draws a second pass one pixel right, for G.U.'s heavy readout digits (the overlay fonts have no bold face).</summary>
    internal static float Text(float x, float cy, string text, float size, Vector4 col, float a, int align = -1, bool bold = false)
    {
        var b = bold ? MathF.Max(1f, MathF.Round(size / 20f)) : 0f;
        var w = Measure(text, size) + b;
        var left = align < 0 ? x : align == 0 ? x - w / 2f : x - w;
        var pos = new Vector2(MathF.Round(left), MathF.Round(cy - size * 0.62f));
        var d = MathF.Max(1f, MathF.Round(size / 16f));
        var dark = DarkText;
        if (dark)
            col = col == White ? DarkInk : col == Gold ? DarkGold : col == Grey ? DarkGrey : col == Danger ? DarkDanger : col;
        var edge = dark ? A(White, a * 0.7f) : A(Ink, a * 0.75f);
        if (TextEdge == 0)
            Draw.Text(pos + new Vector2(d + b, d), edge, text, Font.Display, size);
        else if (TextEdge == 1)
            for (var oy = -1; oy <= 1; oy++)
                for (var ox = -1; ox <= 1; ox++)
                    if (ox != 0 || oy != 0)
                        Draw.Text(pos + new Vector2(ox * d + (ox > 0 ? b : 0f), oy * d), edge, text, Font.Display, size);
        if (b > 0f)
            Draw.Text(pos + new Vector2(b, 0f), A(col, a), text, Font.Display, size);
        Draw.Text(pos, A(col, a), text, Font.Display, size);
        return w;
    }

    /// <summary>Thin readout line in a black frame: filled bands, then the recent loss in magenta, then the lost bands.</summary>
    internal static void Line(float x0, float x1, float y, float h, float frac, float trail, Vector4[] fill, float a)
    {
        frac = Math.Clamp(frac, 0f, 1f);
        trail = Math.Clamp(trail, frac, 1f);
        x0 = MathF.Round(x0);
        x1 = MathF.Round(x1);
        y = MathF.Round(y);
        h = MathF.Max(3f, MathF.Round(h));
        Draw.RectFilled(new Vector2(x0 - 1f, y - 1f), new Vector2(x1 + 1f, y + h + 1f), A(Slot, a * 0.85f));
        var f = MathF.Round(x0 + (x1 - x0) * frac);
        var t = MathF.Round(x0 + (x1 - x0) * trail);
        var y1 = y + MathF.Round(h / 3f);
        var y2 = y + MathF.Round(h * 2f / 3f);
        void Seg(float l, float r, Vector4[] b)
        {
            if (r <= l)
                return;
            Draw.RectFilled(new Vector2(l, y), new Vector2(r, y1), A(b[0], a));
            Draw.RectFilled(new Vector2(l, y1), new Vector2(r, y2), A(b[1], a));
            Draw.RectFilled(new Vector2(l, y2), new Vector2(r, y + h), A(b[2], a));
        }
        Seg(x0, f, fill);
        if (t > f)
            Draw.RectFilled(new Vector2(f, y), new Vector2(t, y + h), A(Trail, a));
        Seg(t, x1, LostBands);
    }

    /// <summary>Dark strip with a 45 degree point on one end, as G.U.'s object labels and menu headers. Left/right are the strip's box.</summary>
    internal static void Strip(float left, float top, float right, float h, bool pointLeft, float a)
    {
        var tip = h / 2f;
        Span<Vector2> p = stackalloc Vector2[5];
        if (pointLeft)
        {
            p[0] = new(left, top + tip);
            p[1] = new(left + tip, top);
            p[2] = new(right, top);
            p[3] = new(right, top + h);
            p[4] = new(left + tip, top + h);
        }
        else
        {
            p[0] = new(left, top);
            p[1] = new(right - tip, top);
            p[2] = new(right, top + tip);
            p[3] = new(right - tip, top + h);
            p[4] = new(left, top + h);
        }
        Draw.Polygon(p, A(StripFill, a));
        Draw.Polyline(p, A(Ink, a * 0.85f), 1f, closed: true);
    }

    /// <summary>Line under a name strip, 1.5 px at Size 1.0, gold as under the party name tabs. bottom = its lower edge.</summary>
    internal static void Underline(float x0, float x1, float bottom, float s, float a, Vector4? col = null)
    {
        if (x1 > x0)
            Draw.RectFilled(new Vector2(x0, bottom - 1.5f * s), new Vector2(x1, bottom), A(col ?? Gold, a));
    }

    /// <summary>Menu cursor as a pointed pill in the strip colour with an accent outline; tip = width of each point.</summary>
    internal static void PillCursor(float x0, float x1, float y0, float y1, float tip, float a)
    {
        x0 = MathF.Round(x0);
        x1 = MathF.Round(x1);
        y0 = MathF.Round(y0);
        y1 = MathF.Round(y1);
        var mid = (y0 + y1) / 2f;
        Span<Vector2> p = stackalloc Vector2[] { new(x0 + tip, y0), new(x1 - tip, y0), new(x1, mid), new(x1 - tip, y1), new(x0 + tip, y1), new(x0, mid) };
        Draw.Polygon(p, A(StripFill, a));
        Draw.Polyline(p, A(UiAccent, a * 0.85f), 1f, closed: true);
    }

    /// <summary>Menu cursor on a plate: the row in the strip colour with an accent bar on its left.</summary>
    internal static void RowCursor(float x0, float x1, float y0, float y1, float s, float a)
    {
        Draw.RectFilled(new Vector2(x0, y0), new Vector2(x1, y1), A(StripFill, a));
        Draw.RectFilled(new Vector2(x0, y0), new Vector2(x0 + MathF.Max(2f, MathF.Round(3f * s)), y1), A(UiAccent, a));
    }

    /// <summary>Eye-strip portrait as a parallelogram, both ends leaning right by slant. Built from one-pixel image columns
    /// at the ends, since images are axis-aligned.</summary>
    internal static void Portrait(GameTexture? tex, Vector2 min, Vector2 max, float slant, Vector2 uv0, Vector2 uv1, Vector4 tint, float a)
    {
        var x0 = MathF.Round(min.X);
        var y0 = MathF.Round(min.Y);
        var x1 = MathF.Round(max.X);
        var y1 = MathF.Round(max.Y);
        var sl = MathF.Min(MathF.Max(1f, MathF.Round(slant)), (x1 - x0) / 3f);
        Span<Vector2> p = stackalloc Vector2[] { new(x0 + sl, y0), new(x1, y0), new(x1 - sl, y1), new(x0, y1) };
        Draw.Polygon(p, A(Slot, a));
        if (tex != null)
        {
            float U(float x) => uv0.X + (uv1.X - uv0.X) * (x - x0) / (x1 - x0);
            float V(float y) => uv0.Y + (uv1.Y - uv0.Y) * (y - y0) / (y1 - y0);
            var n = (int)sl;
            for (var i = 0; i < n; i++)
            {
                // Left end: column i starts lower; right end: column ends higher.
                var cx = x0 + i;
                var top = MathF.Round(y1 - (y1 - y0) * (i + 0.5f) / sl);
                Draw.Image(tex, new Vector2(cx, top), new Vector2(cx + 1, y1), new Vector2(U(cx), V(top)), new Vector2(U(cx + 1), uv1.Y), tint);
                var rx = x1 - sl + i;
                var bottom = MathF.Round(y1 - (y1 - y0) * (i + 0.5f) / sl);
                Draw.Image(tex, new Vector2(rx, y0), new Vector2(rx + 1, bottom), new Vector2(U(rx), uv0.Y), new Vector2(U(rx + 1), V(bottom)), tint);
            }
            Draw.Image(tex, new Vector2(x0 + sl, y0), new Vector2(x1 - sl, y1), new Vector2(U(x0 + sl), uv0.Y), new Vector2(U(x1 - sl), uv1.Y), tint);
        }
        Draw.Polyline(p, A(Ink, a), 1f, closed: true);
    }

    /// <summary>Round confirm button: light ring, dark face, accent centre. c = centre.</summary>
    internal static void Glyph(Vector2 c, float r, float s, float a, Vector4 accent)
    {
        Draw.RectFilled(c - new Vector2(r), c + new Vector2(r), A(White, a), r);
        var ri = r - 1.5f * s;
        Draw.RectFilled(c - new Vector2(ri), c + new Vector2(ri), A(Fill, a), ri);
        var rd = 3f * s;
        Draw.RectFilled(c - new Vector2(rd), c + new Vector2(rd), A(accent, a), rd);
    }

    internal const float VerbSize = 18f, GlyphR = 8f;

    internal static float VerbWidth(string verb, float s) => (2f * GlyphR + 4f) * s + Measure(verb, VerbSize * s);

    /// <summary>Glyph and verb (": Talk"), right edge at x, centred on cy.</summary>
    internal static void Verb(float right, float cy, string verb, float s, float a, Vector4 accent)
    {
        var tw = Text(right, cy, verb, VerbSize * s, White, a, 1);
        var r = GlyphR * s;
        Glyph(new Vector2(MathF.Round(right - tw - 4f * s - r), MathF.Round(cy)), r, s, a, accent);
    }

    internal static float Pulse(double now) => 0.5f + 0.5f * MathF.Sin((float)now * 6f);
}
