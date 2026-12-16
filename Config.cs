using System.Text.Json;
using System.Text.Json.Serialization;

namespace PartyHud;

/// <summary>Look of the town player card. Stored as a number.</summary>
public enum CardStyle { Tab, Plate }

/// <summary>Plate fill while linked to the ChaosGate theme. Stored as a number.</summary>
public enum PlateFill { Auto, Theme, Dark }

public sealed class Config
{
    public bool Enabled { get; set; } = true;
    public bool HideGamePanel { get; set; } = true;
    // On-screen canvas units; used with the horizontal layout, where a third plate reaches the game's skill list.
    public float SkillListLift { get; set; } = 26f;
    // Absent in old configs, which read as 1. Only ever raised.
    public const int Current = 6;
    public int Version { get; set; } = 1;
    // Bottom-left corner of the panel, percent of the screen; extra rows grow upward.
    public float X { get; set; } = 1.5f;
    public float Y { get; set; } = 90f;
    public float Scale { get; set; } = 1f;
    public float Opacity { get; set; } = 0.85f;
    public bool Horizontal { get; set; } = false;
    public bool SelfFirst { get; set; } = true;
    public bool ShowExp { get; set; } = true;
    public bool ShowPortraits { get; set; } = true;
    public bool ShowNames { get; set; } = true;
    // Vertical centre of the portrait strip, 0 top to 1 bottom of the 96x96 face.
    public float PortraitEyeLine { get; set; } = 0.45f;
    public float PortraitZoom { get; set; } = 1f;
    public float NameScale { get; set; } = 1f;
    public bool ShowNumbers { get; set; } = true;
    public bool ShowBuffs { get; set; } = true;
    public int IconsPerLine { get; set; } = 10;
    public bool HideWhileChatOpen { get; set; } = false;
    public bool DiagnosticWindow { get; set; } = false;

    // 0 auto (dark on light plates), 1 white, 2 dark.
    public int TextColour { get; set; }
    // 0 shadow, 1 outline, 2 none.
    public int TextEdge { get; set; }
    // Auto: the theme background, darkened where white text would not read on it. Dark keeps only the theme's accent.
    public PlateFill Plates { get; set; } = PlateFill.Auto;
    // Before version 6; read once by MigratePlates, never written.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? DarkPlates { get; set; }

    public bool TargetEnabled { get; set; } = true;
    public bool TargetHideGame { get; set; } = true;
    // Top-left corner of the target plate, percent of the screen; icons grow upward. Used once the plate is dragged.
    public const float TargetDefaultX = 77f, TargetDefaultY = 12f;
    public float TargetX { get; set; } = TargetDefaultX;
    public float TargetY { get; set; } = TargetDefaultY;
    // Off: top right, AreaMap's minimap margin (2.5% of the width) from the right, below Ping's default window.
    public bool TargetMoved { get; set; }
    public const float TargetMarginX = 2.5f, TargetMarginY = 3.5f;
    public float TargetScale { get; set; } = 1f;
    public float TargetOpacity { get; set; } = 0.9f;
    public CardStyle CardStyle { get; set; } = CardStyle.Tab;
    // Ally-target list: top-left corner in percent of the screen, used once dragged. Unmoved it follows the target plate.
    public bool ListMoved { get; set; }
    public float ListX { get; set; }
    public float ListY { get; set; }

    public bool MarkerEnabled { get; set; } = true;
    // Off: G.U. teal for every target.
    public bool MarkerByType { get; set; } = true;
    public float MarkerScale { get; set; } = 1f;
    public bool MarkerBob { get; set; } = true;
    public bool MarkerHideCursor { get; set; } = false;

    /// <summary>Before version 5, (77, 12), or (3, 14) before version 4, takes the default spot; other positions stay. Version 1
    /// is raised by the party migration. True when the config should be saved.</summary>
    public bool MigrateTarget()
    {
        if (Version >= Current)
            return false;
        var was = (TargetMoved, TargetX, TargetY);
        if (Version < 5)
        {
            var unmoved = TargetX == TargetDefaultX && TargetY == TargetDefaultY || Version < 4 && TargetX == 3f && TargetY == 14f;
            TargetMoved = !unmoved;
            if (unmoved)
            {
                TargetX = TargetDefaultX;
                TargetY = TargetDefaultY;
            }
        }
        if (Version < 2)
            return was != (TargetMoved, TargetX, TargetY);
        Version = Current;
        return true;
    }

    /// <summary>DarkPlates on becomes Dark, off becomes Auto. Any file that has the key, so a rollback's save is read again.
    /// True when the config should be saved.</summary>
    public bool MigratePlates()
    {
        if (DarkPlates is not { } dark)
            return false;
        Plates = dark ? PlateFill.Dark : PlateFill.Auto;
        DarkPlates = null;
        return true;
    }

    // An older build may save without TargetMoved; unmoved plates always hold (77, 12).
    public bool TargetDragged() => TargetMoved || TargetX != TargetDefaultX || TargetY != TargetDefaultY;

    // Same options as the framework's LoadConfig, so a file that fails here loaded as defaults there.
    private static readonly JsonSerializerOptions ReadOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    public static bool Readable(string path)
    {
        Load(path, out var readable);
        return readable;
    }

    /// <summary>One read and parse of the file; defaults when it is missing or unreadable, which onError hears about.</summary>
    public static Config Load(string path, out bool readable, Action<Exception>? onError = null)
    {
        readable = false;
        try
        {
            if (!File.Exists(path) || JsonSerializer.Deserialize<Config>(File.ReadAllText(path), ReadOptions) is not { } config)
                return new Config();
            readable = true;
            return config;
        }
        catch (Exception ex)
        {
            onError?.Invoke(ex);
            return new Config();
        }
    }

    // Same ranges as the settings sliders.
    public void Clamp()
    {
        static float F(float v, float min, float max, float fallback) => float.IsFinite(v) ? Math.Clamp(v, min, max) : fallback;
        SkillListLift = MathF.Round(F(SkillListLift, 0f, 80f, 26f));
        X = F(X, 0f, 100f, 1.5f);
        Y = F(Y, 0f, 100f, 90f);
        Scale = F(Scale, 0.6f, 4f, 1f);
        Opacity = F(Opacity, 0.2f, 1f, 0.85f);
        PortraitEyeLine = F(PortraitEyeLine, 0.2f, 0.8f, 0.45f);
        PortraitZoom = F(PortraitZoom, 0.6f, 2f, 1f);
        NameScale = F(NameScale, 1f, 1.3f, 1f);
        IconsPerLine = Math.Clamp(IconsPerLine, 3, 14);
        TargetX = F(TargetX, 0f, 100f, TargetDefaultX);
        TargetY = F(TargetY, 0f, 100f, TargetDefaultY);
        TargetScale = F(TargetScale, 0.6f, 4f, 1f);
        TargetOpacity = F(TargetOpacity, 0.2f, 1f, 0.9f);
        ListX = F(ListX, 0f, 100f, 0f);
        ListY = F(ListY, 0f, 100f, 0f);
        MarkerScale = F(MarkerScale, 0.6f, 2f, 1f);
        TextColour = Math.Clamp(TextColour, 0, 2);
        TextEdge = Math.Clamp(TextEdge, 0, 2);
        if (CardStyle is not (CardStyle.Tab or CardStyle.Plate))
            CardStyle = CardStyle.Tab;
        if (Plates is not (PlateFill.Auto or PlateFill.Theme or PlateFill.Dark))
            Plates = PlateFill.Auto;
    }
}
