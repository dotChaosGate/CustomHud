using System.Numerics;
using ChaosGate;

namespace PartyHud;

/// <summary>The field target plate: name band in the target type's colour, HP (and SP) readouts, element icon,
/// tolerance flash and condition icons; and the shop, NPC and Chaos Gate plates stacked under it.</summary>
internal sealed class TargetPlate
{
    // Pixels at Size 1.0. Same octagon, band and readout rows as the Plate card.
    internal const float PlateW = 300f, PlateH = 72f, Cut = 13f;
    internal const float StackGap = 6f, StripH = 24f, StripGap = 2f;
    internal const float Icon = 22f, IconGap = 2f, IconStep = Icon + 3f;
    internal const int IconsPerLine = 10;
    internal static float NameScale = 1f;
    internal const float Pad = 18f, BandH = 30f, NameY = 15f, NameSize = 20f, RowY = 45f, SplitGap = 12f, TolSize = 15f, TolGap = 10f;

    // Element icons: TEX_xicon00 cells of 18x20 from (56, 336), 4 per row, cell = element. Tolerance strike: (0, 384), 72x16, 58 wide for index 0 and 1.
    internal const float ElemU = 56f, ElemV = 336f, ElemW = 18f, ElemH = 20f, ElemScale = 1.1f, ElemGap = 6f, StrikeV = 384f, StrikeH = 16f;
    internal static readonly string[] TolLabels = { "Physical Tol.", "Magic Tol.", "Earth Tol.", "Water Tol.", "Fire Tol.", "Wood Tol.", "Thunder Tol.", "Darkness Tol." };

    // The game's target cursor palette: enemy, player, interactable; tolerance text.
    private static readonly Vector4 EnemyCol = Hud.Rgb(0xFF2420), PlayerCol = Hud.Rgb(0x60A0FF), ObjectCol = Hud.Rgb(0xFFB020), TolCol = Hud.Rgb(0xFFA020);
    // Stand-ins when the icon sheet is not loaded, after the element icon colours.
    private static readonly Vector4[] ElemCols = { Hud.Rgb(0xC09060), Hud.Rgb(0x60D0F0), Hud.Rgb(0xF09020), Hud.Rgb(0x90D0A0), Hud.Rgb(0xF0E040), Hud.Rgb(0xA02090) };

    private readonly NumberText _hpText = new(), _spText = new();

    public static Vector4 Accent(TargetKind k) => k switch { TargetKind.Player => PlayerCol, TargetKind.Object => ObjectCol, _ => EnemyCol };

    /// <summary>Rows of condition icons for these bits, in the game's pair order.</summary>
    public static int IconRows(ulong cond)
    {
        if (cond == 0)
            return 0;
        var n = 0;
        foreach (var (down, up) in Plugin.IconPairs)
            if ((cond >> down & 1) != 0 || (cond >> up & 1) != 0)
                n++;
        return (n + IconsPerLine - 1) / IconsPerLine;
    }

    // Prompt and menu plates: the target plate's shape, shorter, with smaller corner cuts.
    internal const float SmallCut = 13f, PromptNameY = 15f, PromptBand = 30f, PromptPad = 18f, PromptVerbY = 44f, PromptH = 58f, PromptNameOnlyH = 38f;
    internal const float MenuTop = 12f, MenuBottom = 8f, MenuRowH = 26f;

    /// <summary>Height of a prompt in pixels at Size 1.0.</summary>
    public static float PromptHeight(in PromptView v) => v.Verb.Length == 0 ? PromptNameOnlyH : PromptH;

    /// <summary>o = top-left of the plate.</summary>
    public void Draw(in TargetView v, Vector2 o, float s, float opacity, GameTexture? atlas)
    {
        var a = opacity * v.Alpha;
        if (a <= 0.003f)
            return;
        Vector2 P(float x, float y) => o + new Vector2(x * s, y * s);
        var accent = Accent(v.Kind);
        Panel(o, s, a, PlateW, PlateH, Cut, BandH, accent);
        if (v.Conditions != 0 && atlas != null)
            DrawIcons(v.Conditions, o, s, a, atlas, Cut);

        var right = PlateW - Pad - CardPlate.TextIn;
        if (v.ShowElement && !v.HasSp && !v.Investigate)
        {
            var es = new Vector2(ElemW, ElemH) * ElemScale * s;
            DrawElement(v.Element, new Vector2(MathF.Round(P(right, 0).X - es.X), MathF.Round(P(0, NameY).Y - es.Y / 2f)), s, a, atlas);
            right -= ElemW * ElemScale + ElemGap;
        }
        var left = Pad + CardPlate.TextIn;
        var name = v.Name.Length > 0 ? v.Name : "?";
        var tol = v.ShowTol && !v.Investigate;
        // While the flash shows, a long name yields room for the flash at its smallest.
        var room = (right - left) * s - (tol ? TolGap * s + Hud.Measure(TolLabels[v.TolIndex], TolSize * s) * 0.6f : 0f);
        var size = Hud.FitSize(name, NameSize * NameScale * s, MathF.Max(1f, room));
        var nw = Hud.Text(P(left, 0).X, P(0, NameY).Y, name, size, Hud.White, a);
        if (tol)
            DrawTol(v, P(right, 0).X, P(0, NameY).Y, s, opacity * v.TolAlpha, atlas, P(right, 0).X - P(left, 0).X - nw - TolGap * s);

        if (v.Investigate)
        {
            Hud.Verb(P(right, 0).X, P(0, RowY).Y, PromptSource.Investigate, s, a, accent);
            return;
        }
        if (v.HasSp)
        {
            var mid = PlateW / 2f;
            CardPlate.Row(o, s, a, Pad, mid - SplitGap / 2f, RowY, "HP", HpText(v), Frac(v.Hp, v.MaxHp), Hud.HpBands);
            CardPlate.Row(o, s, a, mid + SplitGap / 2f, PlateW - Pad, RowY, "SP", _spText.Get(v.Sp, v.MaxSp), Frac(v.Sp, v.MaxSp), Hud.SpBands);
            return;
        }
        CardPlate.Row(o, s, a, Pad, PlateW - Pad, RowY, "HP", HpText(v), Frac(v.Hp, v.MaxHp), Hud.HpBands);
    }

    private string HpText(in TargetView v) => v.MaxHp >= NumberText.MaskFrom ? _hpText.GetMasked(v.Hp, v.MaxHp) : _hpText.Get(v.Hp, v.MaxHp);

    private static float Frac(int value, int max) => Math.Clamp((float)value / Math.Max(max, 1), 0f, 1f);

    /// <summary>A shop, NPC or Chaos Gate prompt as a small plate: the name in a band with a gold line, the button line under it.</summary>
    public static void DrawPrompt(in PromptView v, Vector2 o, float s, float opacity, bool right)
    {
        var a = opacity * v.Alpha;
        if (a <= 0.003f)
            return;
        Panel(o, s, a, PlateW, PromptHeight(v), SmallCut, PromptBand);
        var label = v.Label.Length > 0 ? v.Label : "?";
        var size = Hud.FitSize(label, 20f * s, (PlateW - 2f * PromptPad - 8f) * s);
        Hud.Text(o.X + (PromptPad + 4f) * s, o.Y + PromptNameY * s, label, size, Hud.White, a);
        if (v.Verb.Length > 0)
            Hud.Verb(o.X + (PlateW - PromptPad - 4f) * s, o.Y + PromptVerbY * s, v.Verb, s, a, Hud.UiAccent);
    }

    public static float MenuHeight(int rows) => rows <= 0 ? 0f : MenuTop + rows * MenuRowH + MenuBottom;

    /// <summary>The Chaos Gate menu; the cursor follows the card style so both menus match.</summary>
    public static void DrawMenu(WarpMenuSource m, Vector2 o, float s, float opacity, bool right, CardStyle style)
    {
        var a = opacity * m.Alpha;
        if (a <= 0.003f || m.Count == 0)
            return;
        MenuRows(m.Rows, m.Enabled, m.Count, m.Cursor, o, s, a, a, style);
    }

    /// <summary>The ally-target list ("Select target."): the game's rows and cursor, in the same look as the Chaos Gate menu.</summary>
    public static void DrawList(TargetListSource l, Vector2 o, float s, float opacity, CardStyle style)
    {
        var a = opacity * l.Alpha;
        if (a <= 0.003f || l.Count == 0)
            return;
        MenuRows(l.Rows, null, l.Count, l.Cursor, o, s, a, opacity * l.TextAlpha, style);
    }

    private static void MenuRows(string[] rows, bool[]? enabled, int count, int cursor, Vector2 o, float s, float a, float textA, CardStyle style)
    {
        Panel(o, s, a, PlateW, MenuHeight(count), SmallCut, 0f);
        var size = 18f * s;
        var x0 = o.X + (SmallCut + 6f) * s;
        var x1 = o.X + (PlateW - SmallCut - 6f) * s;
        var y = o.Y + MenuTop * s;
        var h = MenuRowH * s;
        for (var i = 0; i < count; i++)
        {
            if (i == cursor)
            {
                if (style == CardStyle.Tab)
                    Hud.PillCursor(o.X + SmallCut * s, o.X + (PlateW - SmallCut) * s, y + 1f * s, y + 1f * s + CardPlate.TabPillH * s, CardPlate.TabPillTip * s, a);
                else
                    Hud.RowCursor(x0, x1, y + 2f * s, y + h - 2f * s, s, a);
            }
            var on = enabled == null || enabled[i];
            var col = on ? Hud.White : Hud.Grey;
            var ta = on ? (i == cursor ? textA : textA * 0.8f) : textA * 0.7f;
            Hud.Text(x0 + 10f * s, y + h / 2f, rows[i], Hud.FitSize(rows[i], size, x1 - x0 - 16f * s), col, ta);
            y += h;
        }
    }

    /// <summary>A button strip on its own: glyph and verb, o = top-left of the plate column.</summary>
    public static void DrawVerb(string verb, Vector2 o, float s, float a, bool right)
    {
        if (a <= 0.003f)
            return;
        var width = PlateW * s;
        var h = StripH * s;
        var tip = h / 2f;
        var pad = 10f * s;
        var vw = MathF.Min(width, Hud.VerbWidth(verb, s) + tip + pad * 2f);
        var x0 = right ? o.X + width - vw : o.X;
        Hud.Strip(x0, o.Y, x0 + vw, h, right, a);
        Hud.Verb(right ? x0 + vw - pad : x0 + vw - tip - pad * 0.6f, o.Y + h / 2f, verb, s, a, Hud.UiAccent);
    }

    /// <summary>Party plate look on an octagon: fill and one grey edge. band > 0 adds a name band in the strip colour with
    /// a line under it, gold unless line is given.</summary>
    internal static void Panel(Vector2 o, float s, float a, float w, float h, float cut, float band, Vector4? line = null)
    {
        Span<Vector2> p = stackalloc Vector2[8];
        Oct(p, o, s, 0f, w, h, cut);
        ChaosGate.Draw.Polygon(p, Hud.A(Hud.Fill, a));
        if (band > 0f)
        {
            var y = MathF.Round(o.Y + MathF.Min(band, h) * s);
            Span<Vector2> q = stackalloc Vector2[10];
            var n = ClipAbove(p, y, q);
            if (n >= 3)
                ChaosGate.Draw.Polygon(q[..n], Hud.A(Hud.StripFill, a * 0.92f));
            var inset = MathF.Max(0f, (y - o.Y) / s - (h - cut)) + 2f;
            Hud.Underline(MathF.Round(o.X + inset * s), MathF.Round(o.X + (w - inset) * s), y, s, a, line);
        }
        ChaosGate.Draw.Polyline(p, Hud.A(Hud.Edge, a), MathF.Max(1f, s * 0.75f), closed: true);
    }

    // Part of a convex polygon above y; keeps the winding.
    private static int ClipAbove(ReadOnlySpan<Vector2> p, float y, Span<Vector2> dst)
    {
        var n = 0;
        for (var i = 0; i < p.Length; i++)
        {
            var a = p[i];
            var b = p[(i + 1) % p.Length];
            var ina = a.Y <= y;
            if (ina)
                dst[n++] = a;
            if (ina != (b.Y <= y))
                dst[n++] = new Vector2(a.X + (b.X - a.X) * (y - a.Y) / (b.Y - a.Y), y);
        }
        return n;
    }

    // Octagon inset by d on every side, o = top-left.
    private static void Oct(Span<Vector2> p, Vector2 o, float s, float d, float w, float h, float cut)
    {
        Vector2 Q(float x, float y) => o + new Vector2(x * s, y * s);
        var c = cut - d * 0.414f;
        p[0] = Q(d, d + c);
        p[1] = Q(d + c, d);
        p[2] = Q(w - d - c, d);
        p[3] = Q(w - d, d + c);
        p[4] = Q(w - d, h - d - c);
        p[5] = Q(w - d - c, h - d);
        p[6] = Q(d + c, h - d);
        p[7] = Q(d, h - d - c);
    }

    // Right-aligned at right, centred on cy; shrinks toward maxW.
    private static void DrawTol(in TargetView v, float right, float cy, float s, float a, GameTexture? atlas, float maxW)
    {
        if (a <= 0.003f)
            return;
        var text = TolLabels[v.TolIndex];
        var size = Hud.FitSize(text, TolSize * s, MathF.Max(1f, maxW));
        var x = right - Hud.Measure(text, size);
        var w = Hud.Text(x, cy, text, size, TolCol, a);
        if (!v.TolStrike)
            return;
        var min = new Vector2(x - 2f * s, cy - size * 0.55f);
        var max = new Vector2(x + w + 2f * s, cy + size * 0.55f);
        if (atlas != null)
        {
            var sw = v.TolIndex <= 1 ? 58f : 72f;
            ChaosGate.Draw.Image(atlas, min, max, new Vector2(0, StrikeV / atlas.Height), new Vector2(sw / atlas.Width, (StrikeV + StrikeH) / atlas.Height),
                new Vector4(1f, 1f, 1f, a));
            return;
        }
        var red = Hud.A(EnemyCol, a);
        ChaosGate.Draw.Line(min, max, red, 2f * s);
        ChaosGate.Draw.Line(new Vector2(min.X, max.Y), new Vector2(max.X, min.Y), red, 2f * s);
    }

    private static void DrawElement(int e, Vector2 at, float s, float a, GameTexture? atlas)
    {
        var size = new Vector2(ElemW, ElemH) * ElemScale * s;
        if (atlas != null)
        {
            var u0 = new Vector2((ElemU + e % 4 * ElemW) / atlas.Width, (ElemV + e / 4 * ElemH) / atlas.Height);
            var u1 = u0 + new Vector2(ElemW / atlas.Width, ElemH / atlas.Height);
            ChaosGate.Draw.Image(atlas, at, at + size, u0, u1, new Vector4(1f, 1f, 1f, a));
            return;
        }
        ChaosGate.Draw.Diamond(at + size / 2f, size.X * 0.45f, Hud.A(ElemCols[e], a));
    }

    // Left to right above the plate from x0, wrapping upward; the game draws no timer bars here.
    internal static void DrawIcons(ulong cond, Vector2 o, float s, float a, GameTexture atlas, float x0)
    {
        var size = Icon * s;
        var n = 0;
        foreach (var (down, up) in Plugin.IconPairs)
        {
            var bit = (cond >> down & 1) != 0 ? down : (cond >> up & 1) != 0 ? up : -1;
            if (bit < 0)
                continue;
            var col = n % IconsPerLine;
            var row = n / IconsPerLine;
            n++;
            var p = o + new Vector2((x0 + col * (Icon + IconGap)) * s, -(row + 1) * IconStep * s);
            var u0 = new Vector2(bit % 4 * 32f / atlas.Width, bit / 4 * 32f / atlas.Height);
            var u1 = u0 + new Vector2(32f / atlas.Width, 32f / atlas.Height);
            ChaosGate.Draw.Image(atlas, p, p + new Vector2(size, size), u0, u1, new Vector4(1f, 1f, 1f, a));
        }
    }
}

/// <summary>"cur/max" or single-number strings, built again only when a value changes.</summary>
internal sealed class NumberText
{
    // Target window 0x14078E340: max HP >= 10000 prints each value's last 4 digits through the table at 0x14362A610.
    public const int MaskFrom = 10000;
    private const string MaskDigits = "01*#4>67%:";

    private int _a = int.MinValue, _b = int.MinValue;
    private bool _single, _masked;
    private string _text = "";

    public string Get(int a, int b)
    {
        if (a != _a || b != _b || _single || _masked)
        {
            _a = a;
            _b = b;
            _single = _masked = false;
            _text = string.Concat(a.ToString(), "/", b.ToString());
        }
        return _text;
    }

    public string Get(int a)
    {
        if (a != _a || !_single)
        {
            _a = a;
            _single = true;
            _masked = false;
            _text = a.ToString();
        }
        return _text;
    }

    public string GetMasked(int a, int b)
    {
        if (a != _a || b != _b || !_masked)
        {
            _a = a;
            _b = b;
            _single = false;
            _masked = true;
            _text = string.Concat(Mask(a), "/", Mask(b));
        }
        return _text;
    }

    internal static string Mask(int value)
    {
        Span<char> c = stackalloc char[4];
        var v = Math.Abs(value) % 10000;
        for (var i = 3; i >= 0; i--, v /= 10)
            c[i] = MaskDigits[v % 10];
        return new string(c);
    }
}
