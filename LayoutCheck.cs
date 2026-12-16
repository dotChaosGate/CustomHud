using ChaosGate;

namespace PartyHud;

/// <summary>Compares the H offsets the plugin uses with displacements inside code it already matches. Until every check
/// passes, nothing that reads or patches the game runs.</summary>
internal sealed class LayoutCheck
{
    internal const string Changed = "This game version changed the HUD layout. Custom HUD is off until it is updated.";

    // (signature id, pattern, disp32 offset in the match, H offset the code uses), spread over H regions that move independently.
    internal static readonly (string Id, string Pattern, int At, int Want)[] Checks =
    {
        ("partyhud-marker-camera", MarkerSigs.CameraSig, 10, MarkerSource.H_Widescreen),
        ("partyhud-cardcall", TargetPatches.CardSig, 2, Gates.HudUp),
        ("partyhud-shoplabels", PromptSource.ShopTableSig, 3, PromptSource.H_ShopType),
        ("partyhud-cardmenu-input", CardMenuSource.InputStateSig, 3, CardMenuSource.H_MenuId),
        ("partyhud-cardmenu-input", CardMenuSource.InputStateSig, 37, Gates.MenuState),
        ("partyhud-warpdispatch", WarpMenuSource.DispatchSig, WarpMenuSource.ModeDispAt, WarpMenuSource.H_Mode),
        ("partyhud-warpdispatch", WarpMenuSource.DispatchSig, WarpMenuSource.ListDispAt, WarpMenuSource.H_List),
        ("partyhud-marker-gruntylabel", MarkerSigs.GruntyLabelSig, 49, MarkerSource.H_NpcLabel),
        ("partyhud-layout-list", ListSig, 36, TargetSource.H_List + 8),
        ("partyhud-layout-list", ListSig, 24, TargetSource.H_List + 0x10),
        ("partyhud-layout-free", FreeSig, 21, Gates.FreeA),
        ("partyhud-layout-free", FreeSig, 33, Gates.FreeC),
        ("partyhud-layout-free", FreeSig, 43, Gates.Popup),
        ("partyhud-layout-free", FreeSig, 57, Gates.FreeB),
        ("partyhud-layout-idents", IdentSig, 3, HudSource.H_IdentCap),
        ("partyhud-layout-idents", IdentSig, 13, HudSource.H_Idents),
        ("partyhud-layout-idents", IdentSig, 20, HudSource.H_IdentCount),
        ("partyhud-layout-identflag", IdentFlagSig, 3, HudSource.IdentStride),
        ("partyhud-layout-targetlist", TargetListSource.GateSig, TargetListSource.GateStateAt, TargetListSource.H_State),
        ("partyhud-layout-targetlist", TargetListSource.GateSig, TargetListSource.GateCursorAt, TargetListSource.H_Cursor),
        ("partyhud-layout-targetlist", TargetListSource.GateSig, TargetListSource.GateCountAt, TargetListSource.H_Count),
        ("partyhud-layout-targetlist", TargetListSource.GateSig, TargetListSource.GateListAt, TargetListSource.H_List),
        ("partyhud-layout-listalpha", TargetListSource.AlphaSig, 3, TargetListSource.H_Alpha),
        ("partyhud-layout-listtextalpha", TargetListSource.TextAlphaSig, 3, TargetListSource.H_TextAlpha),
        ("partyhud-layout-shortcut", TargetListSource.ShortcutSig, 3, TargetListSource.H_Shortcut),
        ("partyhud-layout-shortcut", TargetListSource.ShortcutSig, 12, TargetListSource.H_ShortcutFlag),
        ("partyhud-layout-listpick", TargetListSource.PickSig, 2, TargetListSource.H_Pick),
        ("partyhud-layout-listqueue", TargetListSource.QueueSig, 3, TargetListSource.H_Queue),
        ("partyhud-layout-listbusy", TargetListSource.BusySig, 3, TargetListSource.H_Busy),
    };

    // player_interaction 0x1406EF122: menu state, profile id, then the H+0xC78 player list.
    internal const string ListSig = "44 0F B6 AB ?? ?? ?? ?? 4C 8D B3 ?? ?? ?? ?? 41 F6 C5 01 74 ?? 48 8B 8B ?? ?? ?? ?? 48 85 C9 74 ?? 48 8B 83 ?? ?? ?? ?? 48 69 C9 A8 00 00 00";
    // Field root 0x140377D93: the identity list test before the "Disconnected" label (cap, ptr, len).
    internal const string IdentSig = "48 83 BF ?? ?? ?? ?? FF 74 ?? 48 8B 87 ?? ?? ?? ?? 4C 3B B7 ?? ?? ?? ?? 0F 93 C1 48 85 C0 0F 94 C2 08 CA 74 ?? 45 31 ?? EB";
    // 0x140377DC0: record stride, then the connected bool at +0x54 (a literal here, so a move fails the scan).
    internal const string IdentFlagSig = "49 69 CE A8 00 00 00 44 0F B6 ?? 08 54 41 80 ?? 01";
    // player_interaction 0x1406EF2AC: the idle tests Gates.InteractionFree mirrors.
    internal const string FreeSig = "80 BB ?? ?? ?? ?? 02 75 ?? 83 BB ?? ?? ?? ?? FF 75 ?? 48 8B 8B ?? ?? ?? ?? 83 F9 02 75 ?? 48 83 BB ?? ?? ?? ?? FE 75 ?? 48 83 BB ?? ?? ?? ?? FE 0F 85 ?? ?? ?? ?? 48 8B 8B ?? ?? ?? ?? 83 F9 02";

    private readonly PluginContext _ctx;
    private int _next;
    private double _retry;

    public bool Ok { get; private set; }
    public bool Failed { get; private set; }
    public string Status { get; private set; } = "";
    public bool Warn => Status.Length > 0;

    public LayoutCheck(PluginContext ctx) => _ctx = ctx;

    /// <summary>One signature per call, so start-up has no long scan.</summary>
    public void Poll()
    {
        if (Ok || Failed || _ctx.Game.Time < _retry)
            return;
        var mem = _ctx.Memory;
        if (!mem.Available)
        {
            _retry = _ctx.Game.Time + 5.0;
            Status = "Memory access is unavailable. ChaosGate needs an update.";
            return;
        }
        Status = "";
        var (id, pattern, at, want) = Checks[_next];
        var hit = mem.Resolve(id, pattern);
        if (hit == 0)
        {
            Fail($"{id} not found");
            return;
        }
        if (!mem.Read<int>(hit + at, out var got))
        {
            Fail($"{id} not readable at 0x{hit + at:X}");
            return;
        }
        if (got != want)
        {
            Fail($"{id} +{at} reads 0x{got:X}, expected 0x{want:X}");
            return;
        }
        if (++_next < Checks.Length)
            return;
        Ok = true;
        _ctx.Log.Info($"HUD layout check passed ({Checks.Length} offsets)");
    }

    private void Fail(string why)
    {
        Failed = true;
        Status = Changed;
        _ctx.Log.Info($"Custom HUD is off: HUD layout check failed, {why}");
    }
}
