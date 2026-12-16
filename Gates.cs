using System.Buffers.Binary;

namespace PartyHud;

/// <summary>The game's draw conditions for the target window, player card and town prompts, evaluated on one
/// snapshot of the HUD context H (bytes 0..Size).</summary>
internal static class Gates
{
    public const int Size = 0x52D0;
    public const int FreeA = 0x1D0, FreeB = 0x518;
    public const int Info = 0x27A0, Alpha = 0x50AC;
    // HUD-up byte, CardSig@2; player_interaction also tests it before cloning the target over the card.
    public const int HudUp = 0x5147;
    // Town player menu state u8, written by the menu input 0x1406CD920.
    public const int MenuState = 0x383C;
    public const byte MenuOpen = 0, ProfileView = 1, MenuClosed = 2;

    public static byte U8(ReadOnlySpan<byte> h, int o) => h[o];
    public static ushort U16(ReadOnlySpan<byte> h, int o) => BinaryPrimitives.ReadUInt16LittleEndian(h[o..]);
    public static uint U32(ReadOnlySpan<byte> h, int o) => BinaryPrimitives.ReadUInt32LittleEndian(h[o..]);
    public static ulong U64(ReadOnlySpan<byte> h, int o) => BinaryPrimitives.ReadUInt64LittleEndian(h[o..]);

    private const ulong None = ulong.MaxValue, NoneMinus2 = unchecked((ulong)-2);

    // 0x140242F50.
    public static bool HudVisible(ReadOnlySpan<byte> h) =>
        U8(h, HudUp) == 1 && U16(h, 0x5100) == 0 && U64(h, 0x180) == 0
        && (U16(h, 0x50FA) == 0 || (U8(h, 0x3608) == 2 && U32(h, 0x3450) != uint.MaxValue));

    // 0x1406CC540, also gate G of the shop and NPC prompts.
    public static bool InteractionFree(ReadOnlySpan<byte> h) =>
        U16(h, 0x50FA) == 0 && U8(h, 0x52C2) == 0xFF && U8(h, 0x41A0) == 0xFF && U64(h, 0x3360) == None
        && U64(h, 0x3320) == None && U8(h, 0x5108) == 0xFF && U8(h, 0x3608) == 2 && U32(h, 0x3450) == uint.MaxValue
        && U32(h, FreeA) == 2 && U64(h, 0x2D08) == NoneMinus2 && U32(h, FreeB) == 2 && U64(h, 0x1810) == None
        && U16(h, 0x5100) == 0 && U64(h, 0x180) == 0 && U32(h, 0x2CEC) == 0 && U64(h, 0x15C8) == 0;

    /// <summary>The field root calls the target window this frame (0x1402085D7 or 0x140208A9B) with a visible alpha.</summary>
    public static bool WindowShown(ReadOnlySpan<byte> h) =>
        U64(h, Info) != None && U32(h, Alpha) is > 0 and <= 0x80 && (WindowPath1(h) || WindowPath2(h));

    // 0x140208522..0x140208563, while the HUD check passes.
    public static bool WindowPath1(ReadOnlySpan<byte> h)
    {
        if (!HudVisible(h) || U64(h, Info) == None)
            return false;
        if (U8(h, 0x3608) != 2 || U32(h, 0x3450) != uint.MaxValue)
            return true;
        if (!InteractionFree(h))
            return false;
        return U16(h, Info + 0x34) == 0 || (U32(h, 0x50B0) == 0 && (U8(h, 0x5283) & 1) != 0);
    }

    // 0x1402089EA..0x140208A9B: skill-target selection while the HUD check fails. The handlers before it are not
    // mirrored, so this errs toward drawing.
    public static bool WindowPath2(ReadOnlySpan<byte> h) =>
        !HudVisible(h) && U64(h, Info) != None && U64(h, 0x180) == 0 && U16(h, 0x5100) == 0
        && (U16(h, 0x50FA) != 0 || U32(h, 0x3450) != uint.MaxValue) && U8(h, 0x3608) != 2
        && (U64(h, 0x1668) == None || (U8(h, 0x512E) & 1) != 0);

    /// <summary>The H tests both roots pass before the ally-target list call (field 0x140208705..0x1402089F7, town
    /// 0x1406B2B3F..0x1406B2EFA, same order). HudVisible is not one: the roots keep it only to skip the second target
    /// window call. The handlers 0x14066EF60 and 0x14065EC60 before them are not mirrored, so this errs toward drawing.</summary>
    public static bool ListShown(ReadOnlySpan<byte> h)
    {
        var pick = U32(h, TargetListSource.H_Pick);
        return (pick == uint.MaxValue || (pick & ~1u) != 6) && U8(h, TargetListSource.H_Queue) == 0xFF && U64(h, TargetListSource.H_Busy) == 0 && U16(h, 0x5100) == 0
            && (U16(h, 0x50FA) != 0 || pick != uint.MaxValue) && U8(h, TargetListSource.H_State) != TargetListSource.StateNone
            && (U64(h, TargetListSource.H_Shortcut) == None || (U8(h, TargetListSource.H_ShortcutFlag) & 1) != 0);
    }

    // player_interaction 0x1406CC600 first exits, before the menu state is read.
    public static bool InteractionReady(ReadOnlySpan<byte> h) => U32(h, 0x50B0) == 0 && (U8(h, 0x5283) & 1) != 0;

    // Past these, menu and prompt states scan the H+0xC78 list for the id at H+0x5137.
    public static bool CardEarly(ReadOnlySpan<byte> h) => InteractionReady(h) && U8(h, 0x5136) == 1;

    /// <summary>Town root before the prompt chain: H+0x28 != 1 and no Yes/No box H+0x150 (0x1406B24DD / 0x1406B2500),
    /// no dialogue (0x1406B2589), trade 0x1406C5D40 idle and player_interaction returning false (it returns true in its
    /// menu or profile view with a matching player).</summary>
    public static bool ChainFree(ReadOnlySpan<byte> h, bool playerMenu) =>
        U32(h, 0x28) != 1 && U8(h, 0x150) == 0 && U64(h, 0x3248) == NoneMinus2 && U64(h, 0x1AC0) == None && TradeIdle(h) && !playerMenu;

    // 0x1406C5DC3: idle when H+0x1BE0 is None or bit 0 of H+0x2279 is set.
    public static bool TradeIdle(ReadOnlySpan<byte> h) => U64(h, 0x1BE0) == None || (U8(h, 0x2279) & 1) != 0;

    /// <summary>player_interaction's prompt state, which draws "(button) : Interact", given a matching eligible entry.</summary>
    public static bool InteractShown(ReadOnlySpan<byte> h) =>
        CardEarly(h) && U8(h, MenuState) == MenuClosed && ChainFree(h, false) && InteractionFree(h);

    /// <summary>The prompt-state player card is drawn (card body call at 0x1406CCBC2), given a matching eligible entry.</summary>
    public static bool CardShown(ReadOnlySpan<byte> h) => InteractShown(h) && U8(h, HudUp) == 0;

    // Chaos Gate card: town root path to its call at 0x1406B2D0A, then the bool gate 0x14022B510.
    public static bool GateCard(ReadOnlySpan<byte> h)
    {
        if (!(U32(h, FreeB) == 2 || U64(h, 0x528) == None) || U64(h, 0x1810) != None || U8(h, 0x4108) != 0xFF || U8(h, 0x4080) != 0xFF)
            return false;
        var pick = U32(h, 0x3450);
        if (pick != uint.MaxValue && (pick & ~1u) == 6)
            return false;
        if (U8(h, 0x5108) != 0xFF || U64(h, 0x180) != 0)
            return false;
        return (int)U32(h, 0x50A0) > 0 && U16(h, 0x50FA) == 0 && U8(h, 0x52C2) == 0xFF && U8(h, 0x41A0) == 0xFF
               && U64(h, 0x3360) == None && U64(h, 0x3320) == None
               && (U16(h, 0x5100) == 0 || U8(h, 0x52C0) == 0);
    }
}

/// <summary>Hide after 0.2 s and 12 frames of clean reads, or 1 s while backing off from a gate that flaps; give the
/// game's window back 0.3 s of wall time after they stop. For the hide delay a stall with no frames counts as at most
/// one frame step.</summary>
internal sealed class HideGate
{
    internal const double Release = 0.3, Quick = 0.2, Slow = 1.0, FlapWindow = 10.0, Backoff = 30.0, MaxStep = 0.1;
    internal const int MinFrames = 12, FlapLimit = 3;

    private readonly double[] _releases = Enumerable.Repeat(double.NegativeInfinity, FlapLimit).ToArray();
    private double _clock, _lastCall = double.NegativeInfinity, _lastGoodWall = double.NegativeInfinity;
    private double _lastGood = double.NegativeInfinity, _goodSince = double.PositiveInfinity, _backoffUntil = double.NegativeInfinity;
    private int _frames, _next;
    private bool _hidden;

    public bool Update(bool good, double now)
    {
        _clock += Math.Clamp(now - _lastCall, 0, MaxStep);
        _lastCall = now;
        var t = _clock;
        if (good)
        {
            if (t - _lastGood > Release)
            {
                _goodSince = t;
                _frames = 0;
            }
            _lastGood = t;
            _lastGoodWall = now;
            _frames++;
        }
        var delay = now < _backoffUntil ? Slow : Quick;
        var hide = now - _lastGoodWall <= Release && t - _goodSince >= delay && _frames >= MinFrames;
        if (_hidden && !hide)
        {
            // The next clean frame starts a new wait.
            _lastGood = double.NegativeInfinity;
            // Ring of the last FlapLimit releases: a new one inside the window of the oldest is more than FlapLimit.
            var oldest = _releases[_next];
            _releases[_next] = now;
            _next = (_next + 1) % _releases.Length;
            if (now - oldest <= FlapWindow)
                _backoffUntil = now + Backoff;
        }
        _hidden = hide;
        return hide;
    }
}
