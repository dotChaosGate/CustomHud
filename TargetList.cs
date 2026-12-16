using System.Text;
using ChaosGate;

namespace PartyHud;

/// <summary>The game's ally-target list (skill "Select target."), read from H for the plugin's own plate. The game keeps its input:
/// its input handler moves the cursor and never reads what the draw function produces.</summary>
public sealed class TargetListSource
{
    // Draw function 0x140698A00 (rcx H, rdx draw ctx, r8 renderer): void; its only H write is the shared cursor easing at H+0x48E8, which input handlers reset. A nop follows both root calls.
    internal const string DrawSig = "?? 41 57 41 56 41 55 41 54 56 57 53 48 81 EC 18 02 00 00 48 8D AC 24 80 00 00 00 44 0F 29 8D 80 01 00 00 44 0F 29 85 70 01 00 00 0F 29 BD 60 01 00 00 0F 29 B5 50 01 00 00 48 C7 85 48 01 00 00 FE FF FF FF 49 89 D4 49 89 CE 49 8B 80 ?? ?? ?? ??";
    // Its state test at entry + GateAt: H+0x34F8, H+0x3500, state u8 H+0x36B8 (2 = none), cursor u64 H+0x36B0,
    // list len H+0x8E8 and ptr H+0x8E0; entries are 0x28 bytes (lea rax,[rax+rax*4] then *8), kind i32 at +0x18.
    internal const string GateSig = "41 8B 86 ?? ?? ?? ?? 83 F8 FF 74 ?? 89 C2 83 EA 03 B9 01 00 00 00 0F 43 CA 8D 51 FE 83 FA 04 72 ?? 85 C9 75 ?? 41 8B 86 ?? ?? ?? ?? 83 F8 FF 75 ?? EB ?? 41 80 BE ?? ?? ?? ?? 02 74 ?? 49 8B 86 ?? ?? ?? ?? 49 3B 86 ?? ?? ?? ?? 73 ?? 49 8B 8E ?? ?? ?? ?? 48 8D 04 80 8B 44 C1 18";
    internal const int GateAt = 0xC2, GateStateAt = 54, GateCursorAt = 64, GateCountAt = 71, GateListAt = 80;
    // Frame alpha (0x140698BAD) and text alpha (0x140698F1C), 0..0x80.
    internal const string AlphaSig = "41 8B 86 ?? ?? ?? ?? 89 85 BC 00 00 00 0F 28 05";
    internal const string TextAlphaSig = "41 8B 86 ?? ?? ?? ?? 85 C0 B9 00 00 00 00 0F 4E C1 88 85 27 01 00 00";
    // Field root 0x1403789E8: the shortcut HUD takes the frame instead while H+0x1668 is set and bit 0 of H+0x51EE is clear.
    internal const string ShortcutSig = "48 83 BF ?? ?? ?? ?? FF 74 ?? F6 87 ?? ?? ?? ?? 01 75 ?? 48 8D 55 D0";
    // Field root chain before the list: H+0x34F8 (6 or 7 branches away) at 0x140378742, H+0x51C8 == 0xFF at 0x14037877D,
    // H+0x180 == 0 at 0x1403787C5.
    internal const string PickSig = "8B 87 ?? ?? ?? ?? 83 F8 FF 74 ?? 83 E0 FE 83 F8 06 75 ?? 48 8D 55 D0 48 89 F9 49 89 F0 E8";
    internal const string QueueSig = "0F B6 87 ?? ?? ?? ?? 80 BF ?? ?? ?? ?? FF 0F 95 C1 3C FF 0F 94 C2 84 D1 74 ?? 83 BF ?? ?? ?? ?? 00 74 ?? 48 8D 55 D0";
    internal const string BusySig = "48 83 BF ?? ?? ?? ?? 00 0F 84 ?? ?? ?? ?? 48 8D 55 D0 48 89 F9 49 89 F0 E8";
    internal const int H_Pick = 0x34F8, H_Queue = 0x51C8, H_Busy = 0x180;
    // Row name (0x140698F5D): ptr at entry +0x08, length at +0x10. Literal offsets, so a change fails the scan.
    internal const string NameSig = "48 8B 56 08 4C 8B 46 10 48 8B 85 ?? ?? ?? ?? 48 89 44 24 20 48 8D 4D ?? 4D 89 F9 E8";

    internal const int H_State = 0x36B8, H_Cursor = 0x36B0, H_List = 0x8E0, H_Count = 0x8E8;
    internal const int H_Alpha = 0x4FE4, H_TextAlpha = 0x4FE8, H_Shortcut = 0x1668, H_ShortcutFlag = 0x51EE;
    internal const byte StateNone = 2;
    private const int EntrySize = 0x28, E_Name = 0x08, E_NameLen = 0x10, MaxRows = 8, MaxName = 64;

    private readonly PluginContext? _ctx;
    private readonly ReadFn _read;
    private readonly byte[] _entries = new byte[MaxRows * EntrySize];
    private readonly byte[] _name = new byte[MaxName];
    private readonly TextCache _names = new(Encoding.UTF8);
    private bool _anchored, _failed;
    private double _nextTry;

    public readonly string[] Rows = new string[MaxRows];
    public int Count { get; private set; }
    /// <summary>Highlighted row, or -1.</summary>
    public int Cursor { get; private set; }
    public float Alpha { get; private set; }
    public float TextAlpha { get; private set; }
    public bool Visible { get; private set; }
    /// <summary>Read cleanly this frame, so the game's list may be hidden.</summary>
    public bool Ok { get; private set; }
    public string Status { get; private set; } = "";
    public bool Warn { get; private set; }

    /// <summary>ctx may be null for offline tests, which call Read directly.</summary>
    public TargetListSource(PluginContext? ctx, ReadFn read)
    {
        _ctx = ctx;
        _read = read;
    }

    public void Update(ReadOnlySpan<byte> hud)
    {
        if (!Anchor())
        {
            Visible = Ok = false;
            Count = 0;
            Cursor = -1;
            return;
        }
        Read(hud);
    }

    /// <summary>Decides from the H snapshot and the list memory alone.</summary>
    public void Read(ReadOnlySpan<byte> hud)
    {
        Visible = Ok = false;
        Count = 0;
        Cursor = -1;
        if (hud.Length < Gates.Size)
            return;
        Ok = true;
        var alpha = Math.Clamp((int)Gates.U32(hud, H_Alpha), 0, 0x80);
        if (!Gates.ListShown(hud) || alpha == 0)
            return;
        var n = (long)Gates.U64(hud, H_Count);
        var list = (nint)Gates.U64(hud, H_List);
        // An empty list would leave the hidden game frame with nothing in its place.
        if (n is <= 0 or > MaxRows || list == 0 || _read(list, _entries.AsSpan(0, (int)n * EntrySize)) != n * EntrySize)
        {
            Ok = false;
            return;
        }
        for (var i = 0; i < n; i++)
        {
            var e = _entries.AsSpan(i * EntrySize, EntrySize);
            var ptr = (nint)BitConverter.ToInt64(e[E_Name..]);
            var len = BitConverter.ToInt64(e[E_NameLen..]);
            if (ptr == 0 || len is <= 0 or > MaxName || _read(ptr, _name.AsSpan(0, (int)len)) != len || !Printable(_name.AsSpan(0, (int)len)))
            {
                Ok = false;
                return;
            }
            Rows[i] = _names.Get(ptr, _name.AsSpan(0, (int)len));
        }
        Count = (int)n;
        var cursor = (long)Gates.U64(hud, H_Cursor);
        Cursor = cursor >= 0 && cursor < n ? (int)cursor : -1;
        Alpha = alpha / 128f;
        TextAlpha = Math.Clamp((int)Gates.U32(hud, H_TextAlpha), 0, 0x80) / 128f;
        Visible = true;
    }

    // UTF-8 names; control bytes mean the read went wrong.
    private static bool Printable(ReadOnlySpan<byte> b)
    {
        foreach (var c in b)
            if (c < 0x20 || c == 0x7F)
                return false;
        return true;
    }

    // The row layout has no displacement to compare, so its code must still match before any name is read.
    private bool Anchor()
    {
        if (_anchored || _failed || _ctx == null || _ctx.Game.Time < _nextTry)
            return _anchored;
        _nextTry = _ctx.Game.Time + 5.0;
        var mem = _ctx.Memory;
        if (!mem.Available)
            return false;
        if (mem.Resolve("partyhud-targetlist-names", NameSig) == 0)
        {
            _failed = true;
            Status = "target list rows not found on this client build; the game's list stays";
            Warn = true;
            _ctx.Log.Info(Status);
            return false;
        }
        _anchored = true;
        return true;
    }

    /// <summary>The ret site is the draw function whose state test this plugin reads.</summary>
    internal static bool IsDraw(GameMemory mem, nint addr) => mem.Resolve("partyhud-layout-targetlist", GateSig) == addr + GateAt;
}
