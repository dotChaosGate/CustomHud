using System.Buffers.Binary;
using System.Text;
using ChaosGate;

namespace PartyHud;

public enum TargetKind : byte { Enemy, Player, Object }

/// <summary>What the game's own target window shows this frame.</summary>
public struct TargetView
{
    public TargetKind Kind;
    public string Name;
    public int Hp, MaxHp, Sp, MaxSp;
    public bool HasSp, Investigate, ShowElement, ShowTol, TolStrike;
    public int Element, TolIndex;
    public ulong Conditions;
    // 0..1, the game's fade.
    public float Alpha, TolAlpha;
}

/// <summary>Reads the field target window data (H+0x27A0) and the town player card (H+0xC78 list).</summary>
public sealed class TargetSource
{
    private const int H_Info = Gates.Info, InfoLen = 0x42, H_Alpha = Gates.Alpha;
    private const int T_Cap = 0x00, T_Ptr = 0x08, T_Len = 0x10, T_Cond = 0x18, T_Hp = 0x2C, T_MaxHp = 0x30, T_HasSp = 0x34, T_Sp = 0x36, T_MaxSp = 0x38;
    private const int T_ElemOn = 0x3A, T_Elem = 0x3B, T_Tol = 0x3C, T_TolIdx = 0x3D, T_Investigate = 0x40, T_Anim = 0x41;

    // Town card: H+0x51F6 Option tag + 16-byte player id; list {cap, ptr, len} at H+0xC78, 0xA8-byte entries.
    // The profile view matches the menu's own id at H+0x37D0 instead.
    internal const int H_CardTag = 0x51F6, H_List = 0xC78;
    private const int H_ProfileId = 0x37D0;
    private const int Stride = 0xA8, MaxPlayers = 128;
    private const int P_Ptr = 0x08, P_Len = 0x10, P_IdLo = 0x18, P_IdHi = 0x20, P_Hp = 0x28, P_MaxHp = 0x2A, P_Sp = 0x2C, P_MaxSp = 0x2E, P_Cond = 0x30, P_Eligible = 0x54;

    private const int MaxName = 64;
    private const double Hold = 0.2;

    private enum Read { None, Shown, Retry, Bad }

    private readonly ReadFn _read;
    private readonly byte[] _check = new byte[0x18], _name = new byte[MaxName];
    private readonly byte[] _vec2 = new byte[0x18], _entries = new byte[MaxPlayers * Stride], _entryName = new byte[0x10];
    private readonly TextCache _names = new(Encoding.UTF8);
    private bool _held, _cardHeld;
    private double _lastShown = double.NegativeInfinity, _cardLastShown = double.NegativeInfinity;

    public TargetView View;
    /// <summary>The field target window is to be drawn this frame.</summary>
    public bool Visible { get; private set; }
    /// <summary>The data read cleanly this frame, with or without a target; a held frame counts only while drawn.</summary>
    public bool Ok { get; private set; }
    /// <summary>player_interaction returns true (menu or profile view with a matching player), so it ends the town prompt chain.</summary>
    public bool PlayerMenu { get; private set; }
    /// <summary>player_interaction draws its "(button) : Interact" prompt this frame.</summary>
    public bool Interact { get; private set; }

    /// <summary>The town player card, valid while CardVisible.</summary>
    public TargetView Card;
    /// <summary>player_interaction draws its card this frame: in the prompt state, or with its menu.</summary>
    public bool CardVisible { get; private set; }
    /// <summary>The card is drawn with its menu (state 0); the profile view is the game's own and never counts.</summary>
    public bool CardMenu { get; private set; }
    /// <summary>Bit 0 of the matched entry's eligible flag, one input of the menu rows.</summary>
    public bool CardEligible { get; private set; }

    public TargetSource(ReadFn read) => _read = read;

    /// <summary>hud = snapshot of H bytes 0..Gates.Size, empty when it could not be read.</summary>
    public void Update(nint h, ReadOnlySpan<byte> hud, double now)
    {
        Visible = false;
        Ok = false;
        PlayerMenu = false;
        Interact = false;
        CardVisible = CardMenu = CardEligible = false;
        if (h == 0 || hud.Length < Gates.Size)
        {
            _held = _cardHeld = false;
            return;
        }
        // The card scan runs every frame: the Interact prompt does not depend on which plate is drawn.
        var scan = ScanCard(hud, out var at);
        var windowOk = Settle(ReadWindow(h, hud), now, ref _held, ref _lastShown, out var visible);
        Visible = visible;
        var card = scan;
        if (scan == Read.Shown)
        {
            CardEligible = (_entries[at + P_Eligible] & 1) != 0;
            // Menu state: town root order (prompt chain free); the menu draws its card without the H+0x5207 test.
            var shown = PlayerMenu ? Gates.ChainFree(hud, false) : Gates.CardShown(hud);
            card = shown ? ReadCard(h, hud, at, PlayerMenu) : Read.None;
        }
        var cardOk = Settle(card, now, ref _cardHeld, ref _cardLastShown, out visible);
        CardVisible = visible;
        CardMenu = visible && PlayerMenu;
        Ok = windowOk && cardOk && scan is not (Read.Retry or Read.Bad);
    }

    // Shown draws; Retry (the game rebuilt a name mid-read) keeps the last frame briefly. Returns whether the read counts as clean.
    private static bool Settle(Read r, double now, ref bool held, ref double lastShown, out bool visible)
    {
        visible = false;
        switch (r)
        {
            case Read.Shown:
                visible = held = true;
                lastShown = now;
                return true;
            case Read.Retry:
                visible = held && now - lastShown < Hold;
                return visible;
            case Read.None:
                held = false;
                return true;
            default:
                held = false;
                return false;
        }
    }

    private Read ReadWindow(nint h, ReadOnlySpan<byte> hud)
    {
        var ti = hud.Slice(H_Info, InfoLen);
        var alpha = Gates.U32(hud, H_Alpha);
        if (alpha > 0x80)
            return Read.Bad;
        if (!Gates.WindowShown(hud))
            return Read.None;
        return ReadInfo(h, hud, (int)alpha, ref View);
    }

    // H+0x27A0 with its name; v changes only on Shown.
    private Read ReadInfo(nint h, ReadOnlySpan<byte> hud, int alpha, ref TargetView view)
    {
        var ti = hud.Slice(H_Info, InfoLen);
        var v = view;
        if (!ParseInfo(ti, alpha, ref v))
            return Read.Bad;
        var len = (int)I64(ti, T_Len);
        var ptr = (nint)I64(ti, T_Ptr);
        if (len > 0 && _read(ptr, _name.AsSpan(0, len)) != len)
            return Read.Retry;
        // The name String is rebuilt and the old buffer freed every frame.
        if (_read(h + H_Info, _check) != _check.Length || !_check.AsSpan().SequenceEqual(ti[..0x18]))
            return Read.Retry;
        v.Name = len > 0 ? _names.Get(0, _name.AsSpan(0, len)) : "";
        view = v;
        return Read.Shown;
    }

    /// <summary>Decodes a TargetInfo; false when the values are not plausible.</summary>
    internal static bool ParseInfo(ReadOnlySpan<byte> ti, int alpha, ref TargetView v)
    {
        if (ti.Length < InfoLen)
            return false;
        long cap = I64(ti, T_Cap), len = I64(ti, T_Len), ptr = I64(ti, T_Ptr);
        if (len is < 0 or > MaxName || cap < len || (len > 0 && ptr == 0))
            return false;
        var hp = BinaryPrimitives.ReadInt32LittleEndian(ti[T_Hp..]);
        var max = BinaryPrimitives.ReadInt32LittleEndian(ti[T_MaxHp..]);
        if (max is < 0 or > 99_999_999)
            return false;
        var hasSp = ti[T_HasSp] != 0;
        int sp = BinaryPrimitives.ReadInt16LittleEndian(ti[T_Sp..]), maxSp = BinaryPrimitives.ReadInt16LittleEndian(ti[T_MaxSp..]);
        if (hasSp && maxSp < 0)
            return false;
        v.Investigate = ti[T_Investigate] != 0;
        v.Kind = v.Investigate ? TargetKind.Object : hasSp ? TargetKind.Player : TargetKind.Enemy;
        v.MaxHp = max;
        v.Hp = Math.Clamp(hp, 0, max);
        v.HasSp = hasSp;
        v.MaxSp = hasSp ? maxSp : 0;
        v.Sp = hasSp ? Math.Clamp(sp, 0, maxSp) : 0;
        v.Conditions = BinaryPrimitives.ReadUInt64LittleEndian(ti[T_Cond..]);
        // Same test as the game: flag bit 0 and element < 6.
        v.ShowElement = (ti[T_ElemOn] & 1) != 0 && ti[T_Elem] < 6;
        v.Element = ti[T_Elem];
        // Tolerance 2 = none; index 8 prints a stray one-letter string in the game and is left out.
        v.ShowTol = ti[T_Tol] != 2 && ti[T_TolIdx] < 8;
        v.TolStrike = (ti[T_Tol] & 1) != 0;
        v.TolIndex = ti[T_TolIdx];
        v.Alpha = alpha / 128f;
        v.TolAlpha = Math.Min(TolFade(ti[T_Anim]), alpha) / 128f;
        return true;
    }

    /// <summary>Tolerance label alpha (0..0x80) from the 5-bit animation counter.</summary>
    internal static int TolFade(byte anim)
    {
        var t = anim & 0x1F;
        return t < 4 ? t * 32 : t < 24 ? 0x80 : (t ^ 0x1F) * 16;
    }

    // player_interaction 0x1406EF0D0: early exits, then the list match. Shown = an eligible matching entry at byte offset at,
    // in the menu (state 0) or prompt (state 2) state; PlayerMenu tells the menu state.
    private Read ScanCard(ReadOnlySpan<byte> hud, out int at)
    {
        at = -1;
        if (!Gates.InteractionReady(hud))
            return Read.None;
        var state = Gates.U8(hud, Gates.MenuState);
        if (state > Gates.MenuClosed)
            return Read.Bad;
        var profile = state == Gates.ProfileView;
        if (!profile && Gates.U8(hud, H_CardTag) != 1)
            return Read.None;
        var list = (nint)I64(hud, H_List + 8);
        var n = I64(hud, H_List + 16);
        if (n is < 0 or > MaxPlayers || (n > 0 && list == 0))
            return Read.Bad;
        if (n == 0)
            return Read.None;
        var bytes = (int)n * Stride;
        if (_read(list, _entries.AsSpan(0, bytes)) != bytes)
            return Read.Retry;
        var entries = _entries.AsSpan(0, bytes);
        if (profile)
        {
            // 0x1406EF131: the game draws its profile view (0x1406D02F0) and returns true.
            if (FindEntry(entries, hud.Slice(H_ProfileId, 16)) >= 0)
            {
                PlayerMenu = true;
                return Read.None;
            }
            // Otherwise state 1 falls into the menu path for H+0x51F7, which is not mirrored.
            return Gates.U8(hud, H_CardTag) == 1 && FindEntry(entries, hud.Slice(H_CardTag + 1, 16)) >= 0 ? Read.Bad : Read.None;
        }
        at = FindEntry(entries, hud.Slice(H_CardTag + 1, 16));
        if (at < 0)
            return Read.None;
        PlayerMenu = state == Gates.MenuOpen;
        Interact = !PlayerMenu && Gates.InteractShown(hud);
        return Read.Shown;
    }

    // Menu state with H+0x5207 set and a player in H+0x27A0: the game clones the HUD target over the card (0x1406EF40E).
    private Read ReadCard(nint h, ReadOnlySpan<byte> hud, int at, bool menu)
    {
        if (menu && Gates.U8(hud, Gates.HudUp) != 0 && I64(hud, H_Info) != -1 && BinaryPrimitives.ReadUInt16LittleEndian(hud[(H_Info + T_HasSp)..]) != 0)
        {
            var r = ReadInfo(h, hud, 0x80, ref Card);
            if (r == Read.Shown)
            {
                Card.Investigate = Card.ShowElement = Card.ShowTol = false;
                Card.Alpha = 1f;
            }
            return r;
        }
        var list = (nint)I64(hud, H_List + 8);
        var e = _entries.AsSpan(at, Stride);
        var namePtr = (nint)I64(e, P_Ptr);
        var len = I64(e, P_Len);
        if (len is < 0 or > MaxName || (len > 0 && namePtr == 0))
            return Read.Bad;
        var v = Card;
        if (!ParseCard(e, ref v))
            return Read.Bad;
        if (len > 0 && _read(namePtr, _name.AsSpan(0, (int)len)) != len)
            return Read.Retry;
        if (_read(h + H_List, _vec2) != _vec2.Length || !_vec2.AsSpan().SequenceEqual(hud.Slice(H_List, 0x18))
            || _read(list + at + P_Ptr, _entryName) != _entryName.Length || !_entryName.AsSpan().SequenceEqual(e.Slice(P_Ptr, 0x10)))
            return Read.Retry;
        v.Name = len > 0 ? _names.Get(0, _name.AsSpan(0, (int)len)) : "";
        Card = v;
        return Read.Shown;
    }

    /// <summary>Byte offset of the entry with this player id and its eligible flag set, or -1.</summary>
    internal static int FindEntry(ReadOnlySpan<byte> entries, ReadOnlySpan<byte> id)
    {
        for (var at = 0; at + Stride <= entries.Length; at += Stride)
            if (entries.Slice(at + P_IdLo, 16).SequenceEqual(id) && entries[at + P_Eligible] != 0)
                return at;
        return -1;
    }

    internal static bool ParseCard(ReadOnlySpan<byte> e, ref TargetView v)
    {
        if (e.Length < Stride)
            return false;
        int hp = BinaryPrimitives.ReadInt16LittleEndian(e[P_Hp..]), max = BinaryPrimitives.ReadInt16LittleEndian(e[P_MaxHp..]);
        int sp = BinaryPrimitives.ReadInt16LittleEndian(e[P_Sp..]), maxSp = BinaryPrimitives.ReadInt16LittleEndian(e[P_MaxSp..]);
        if (max < 0 || maxSp < 0)
            return false;
        v.Kind = TargetKind.Player;
        v.MaxHp = max;
        v.Hp = Math.Clamp(hp, 0, max);
        v.HasSp = true;
        v.MaxSp = maxSp;
        v.Sp = Math.Clamp(sp, 0, maxSp);
        v.Conditions = BinaryPrimitives.ReadUInt64LittleEndian(e[P_Cond..]);
        v.Investigate = v.ShowElement = v.ShowTol = v.TolStrike = false;
        v.Element = v.TolIndex = 0;
        v.Alpha = 1f;
        v.TolAlpha = 0f;
        return true;
    }

    private static long I64(ReadOnlySpan<byte> b, int at) => BinaryPrimitives.ReadInt64LittleEndian(b[at..]);
}
