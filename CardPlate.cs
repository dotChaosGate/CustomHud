using System.Numerics;
using ChaosGate;

namespace PartyHud;

/// <summary>The town player card in two styles, both in the party plate's colours: Tab (name tab over a chamfered panel,
/// pill cursor) and Plate (octagon with a name band, bar cursor). Prompt state: name, HP, SP, buffs and the Interact line;
/// menu state adds the four rows.</summary>
public sealed class CardPlate
{
    // Pixels at Size 1.0. Readout lines start under the label and end under the right-aligned value.
    public const float NumSize = 18f, LabelSize = 18f, NameSize = 20f, RowSize = 18f, NumGap = 10f, LineDy = 11f, LineH = 3f, TextIn = 4f;

    public const float TabW = 296f, TabK = 9f, TabH = 28f, TabGap = 3f, TabPanelTop = TabH + TabGap;
    public const float TabPromptH = 88f, TabMenuH = 180f, TabPad = 16f, TabHpY = 18f, TabSpY = 44f;
    public const float TabVerbY = 74f, TabRowsY = 64f, TabRowStep = 28f, TabRowX = 30f, TabPillH = 24f, TabPillIn = 8f, TabPillTip = 8f;
    public const float TabNameMax = 190f, TabIconX = 4f, TabIconLift = 3f;

    public const float PlateW = 300f, PlateCut = 13f, PlatePromptH = 116f, PlateMenuH = 208f, PlatePad = 18f, PlateBandH = 30f;
    public const float PlateNameY = 15f, PlateHpY = 45f, PlateSpY = 71f, PlateVerbY = 101f;
    public const float PlateRowsY = 92f, PlateRowStep = 26f;

    // Top-left of the game's card banner in the HUD canvas, before interaction_labels_scale H+0x51A0.
    public const float AnchorX = 35f, AnchorY = 96f, PromptY = 164f;

    private readonly NumberText _hpText = new(), _spText = new();

    /// <summary>Left overhang, width and tallest height of a style, in pixels at Size 1.0 from the card origin.</summary>
    public static (float Left, float Width, float Height) Footprint(CardStyle style) => style == CardStyle.Plate
        ? (0f, PlateW, PlateMenuH)
        : (0f, TabW, TabPanelTop + TabMenuH);

    /// <summary>Room above the card origin for its condition icons, pixels at Size 1.0.</summary>
    public static float IconRoom(CardStyle style, int iconRows) =>
        iconRows <= 0 ? 0f : iconRows * TargetPlate.IconStep + (style == CardStyle.Tab ? TabIconLift : 0f);

    /// <summary>Height of a style in one state, pixels at Size 1.0.</summary>
    public static float Height(CardStyle style, bool menu) => style == CardStyle.Plate
        ? (menu ? PlateMenuH : PlatePromptH)
        : TabPanelTop + (menu ? TabMenuH : TabPromptH);

    /// <summary>Width of the HP/SP readout lines, from the left padding to the right padding.</summary>
    public static float LineWidth(CardStyle style) => style == CardStyle.Plate ? PlateW - 2f * PlatePad : TabW - 2f * TabPad;

    /// <summary>Row top of row i in the menu state, pixels at Size 1.0 from the card origin.</summary>
    public static float RowTop(CardStyle style, int i) => style == CardStyle.Plate
        ? PlateRowsY + i * PlateRowStep
        : TabPanelTop + TabRowsY + i * TabRowStep;

    /// <summary>HUD canvas point to window pixels: the canvas is a 4:3 box of the picture's height, left-aligned in the
    /// picture; stretch fills the window.</summary>
    public static Vector2 CanvasToWindow(float cx, float cy, float w, float h, int mode)
    {
        MarkerMath.Viewport(w, h, mode, out var ox, out var oy, out var vw, out var vh);
        var kx = mode == 2 ? vw / MarkerMath.CanvasW : vh * 4f / 3f / MarkerMath.CanvasW;
        return new Vector2(ox + cx * kx, oy + cy * vh / MarkerMath.CanvasH);
    }

    /// <summary>Card origin: the game's banner position at its scale, moved so the card and its icon lines stay on screen.</summary>
    public static Vector2 Origin(CardStyle style, float hudScale, Vector2 display, int mode, float s, float iconRoom)
    {
        var p = CanvasToWindow(AnchorX * hudScale, AnchorY * hudScale, display.X, display.Y, mode);
        var (left, width, height) = Footprint(style);
        var x = Math.Clamp(p.X, left * s, MathF.Max(left * s, display.X - (width - left) * s));
        var y = Math.Clamp(p.Y, iconRoom, MathF.Max(iconRoom, display.Y - height * s));
        return new Vector2(MathF.Round(x), MathF.Round(y));
    }

    /// <summary>Top-left of an Interact strip on its own, over the game's "(button) : Interact" line (canvas y 168..176), kept on screen.</summary>
    public static Vector2 PromptOrigin(float hudScale, Vector2 display, int mode, float s)
    {
        var p = CanvasToWindow(AnchorX * hudScale, PromptY * hudScale, display.X, display.Y, mode);
        var x = Math.Clamp(p.X, 0f, MathF.Max(0f, display.X - TargetPlate.PlateW * s));
        var y = Math.Clamp(p.Y, 0f, MathF.Max(0f, display.Y - TargetPlate.StripH * s));
        return new Vector2(MathF.Round(x), MathF.Round(y));
    }

    /// <summary>rows null draws the prompt state; verb adds the Interact line there. menuAlpha fades the rows and cursor.</summary>
    public void Draw(CardStyle style, in TargetView v, Vector2 o, float s, float opacity, GameTexture? atlas, bool verb,
                     string[]? rows, bool[]? enabled, int cursor, float menuAlpha)
    {
        var a = opacity;
        if (a <= 0.003f)
            return;
        if (style == CardStyle.Plate)
            DrawPlate(v, o, s, a, atlas, verb, rows, enabled, cursor, menuAlpha);
        else
            DrawTab(v, o, s, a, atlas, verb, rows, enabled, cursor, menuAlpha);
    }

    private void DrawTab(in TargetView v, Vector2 o, float s, float a, GameTexture? atlas, bool verb, string[]? rows, bool[]? enabled, int cursor, float ma)
    {
        Vector2 P(float x, float y) => o + new Vector2(x * s, y * s);
        if (v.Conditions != 0 && atlas != null)
            TargetPlate.DrawIcons(v.Conditions, o - new Vector2(0f, TabIconLift * s), s, a, atlas, TabIconX);

        var name = v.Name.Length > 0 ? v.Name : "?";
        var size = Hud.FitSize(name, NameSize * s, TabNameMax * s);
        var tw = Hud.Measure(name, size);
        var tabW = MathF.Round(tw + (TabH / 2f + 34f) * s);
        var th = TabH * s;
        Hud.Strip(o.X, o.Y, o.X + tabW, th, true, a);
        Hud.Underline(o.X + th / 2f, o.X + tabW - 1f, o.Y + th - 0.5f * s, s, a);
        Hud.Text(P(TabH / 2f + 12f, 0).X, P(0, TabH / 2f).Y, name, size, Hud.White, a);

        var top = TabPanelTop;
        var h = rows != null ? TabMenuH : TabPromptH;
        TargetPlate.Panel(P(0, top), s, a, TabW, h, TabK, 0f);

        Stats(v, P(0, top), s, a, TabPad, TabW - TabPad, TabHpY, TabSpY);
        if (rows == null)
        {
            if (verb)
                Hud.Verb(P(TabW - TabPad - TextIn, 0).X, P(0, top + TabVerbY).Y, PromptSource.Interact, s, a, Hud.UiAccent);
            return;
        }
        var ra = a * ma;
        if (ra <= 0.003f)
            return;
        for (var i = 0; i < rows.Length; i++)
        {
            var y = RowTop(CardStyle.Tab, i);
            if (i == cursor)
                Pill(o, s, ra, y + 1f);
            var on = enabled == null || enabled[i];
            var row = rows[i];
            Hud.Text(P(TabRowX, 0).X, P(0, y + 13f).Y, row, Hud.FitSize(row, RowSize * s, (TabW - 60f) * s), on ? Hud.White : Hud.Grey, on ? ra : ra * 0.7f);
        }
    }

    private static void Pill(Vector2 o, float s, float a, float rowTop)
    {
        var y0 = MathF.Round(o.Y + rowTop * s);
        Hud.PillCursor(o.X + TabPillIn * s, o.X + (TabW - TabPillIn) * s, y0, y0 + MathF.Round(TabPillH * s), TabPillTip * s, a);
    }

    private void DrawPlate(in TargetView v, Vector2 o, float s, float a, GameTexture? atlas, bool verb, string[]? rows, bool[]? enabled, int cursor, float ma)
    {
        Vector2 P(float x, float y) => o + new Vector2(x * s, y * s);
        var h = rows != null ? PlateMenuH : PlatePromptH;
        TargetPlate.Panel(o, s, a, PlateW, h, PlateCut, PlateBandH);
        if (v.Conditions != 0 && atlas != null)
            TargetPlate.DrawIcons(v.Conditions, o, s, a, atlas, PlateCut);

        var name = v.Name.Length > 0 ? v.Name : "?";
        var size = Hud.FitSize(name, NameSize * s, (PlateW - 2f * PlatePad - 2f * TextIn) * s);
        Hud.Text(P(PlatePad + TextIn, 0).X, P(0, PlateNameY).Y, name, size, Hud.White, a);

        Stats(v, o, s, a, PlatePad, PlateW - PlatePad, PlateHpY, PlateSpY);
        if (rows == null)
        {
            if (verb)
                Hud.Verb(P(PlateW - PlatePad - TextIn, 0).X, P(0, PlateVerbY).Y, PromptSource.Interact, s, a, Hud.UiAccent);
            return;
        }
        var ra = a * ma;
        if (ra <= 0.003f)
            return;
        var x0 = P(PlateCut + 6f, 0).X;
        var x1 = P(PlateW - PlateCut - 6f, 0).X;
        for (var i = 0; i < rows.Length; i++)
        {
            var y = RowTop(CardStyle.Plate, i);
            if (i == cursor)
                Hud.RowCursor(x0, x1, P(0, y + 2f).Y, P(0, y + 24f).Y, s, ra);
            var on = enabled == null || enabled[i];
            var ta = on ? (i == cursor ? ra : ra * 0.8f) : ra * 0.7f;
            var row = rows[i];
            Hud.Text(P(PlateCut + 16f, 0).X, P(0, y + 13f).Y, row, Hud.FitSize(row, RowSize * s, (PlateW - 2f * PlateCut - 28f) * s), on ? Hud.White : Hud.Grey, ta);
        }
    }

    private void Stats(in TargetView v, Vector2 o, float s, float a, float left, float right, float hpY, float spY)
    {
        Row(o, s, a, left, right, hpY, "HP", _hpText.Get(v.Hp, v.MaxHp), Frac(v.Hp, v.MaxHp), Hud.HpBands);
        Row(o, s, a, left, right, spY, "SP", _spText.Get(v.Sp, v.MaxSp), Frac(v.Sp, v.MaxSp), Hud.SpBands);
    }

    /// <summary>Bold label at left, bold value right-aligned at right, readout line under both. left/right/cy in pixels at Size 1.0 from o.</summary>
    internal static void Row(Vector2 o, float s, float a, float left, float right, float cy, string label, string digits, float frac, Vector4[] bands)
    {
        var y = o.Y + cy * s;
        var x0 = o.X + left * s;
        var x1 = o.X + right * s;
        var lw = Hud.Text(x0 + TextIn * s, y, label, LabelSize * s, Hud.White, a, bold: true);
        var room = MathF.Max(1f, x1 - x0 - 2f * TextIn * s - lw - NumGap * s);
        Hud.Text(x1 - TextIn * s, y, digits, Hud.FitSize(digits, NumSize * s, room), Hud.White, a, 1, true);
        Hud.Line(x0, x1, y + LineDy * s, LineH * s, frac, 0f, bands, a);
    }

    private static float Frac(int value, int max) => Math.Clamp((float)value / Math.Max(max, 1), 0f, 1f);
}
