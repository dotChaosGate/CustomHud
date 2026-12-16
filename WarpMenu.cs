using System.Buffers.Binary;
using System.Text;
using ChaosGate;

namespace PartyHud;

/// <summary>Main list of the town Chaos Gate warp menu (0x1406851F0).</summary>
public sealed class WarpMenuSource
{
    // Mode switch on H+disp32@3: table = match + 31 + disp32@27; mode 0 starts at match + 40 and leaves through the
    // jcc at match + 48 when H+disp32@43 == -1.
    internal const string DispatchSig = "0F B6 81 ?? ?? 00 00 48 83 F8 05 48 89 8D ?? ?? ?? ?? 0F 87 ?? ?? ?? ?? 48 8D 0D ?? ?? ?? ?? 48 63 14 81 48 01 CA FF E2 48 83 BF ?? ?? 00 00 FF 0F 84 ?? ?? ?? ??";
    internal const int ModeDispAt = 3, ListDispAt = 43;
    // Row labels: i32 offsets from their own table at match + 7 + disp32@3, u64 lengths at match + 14 + disp32@10.
    private const string LabelSig = "4C 8D 3D ?? ?? ?? ?? 4C 8D 25 ?? ?? ?? ?? F3 0F 10 35 ?? ?? ?? ?? 4C 8D 2D ?? ?? ?? ??";
    internal const int H_Mode = 0x5382, H_List = 0x2670;
    private const int H_Items = 0x2678, H_ItemCount = 0x2680, H_Cursor = 0x4A00, H_Alpha = 0x5160;
    private const int LabelCount = 5, MaxRows = 8;

    private readonly PluginContext _ctx;
    private readonly GameMemory _mem;
    private readonly byte[] _items = new byte[MaxRows * 8];
    private string[]? _labels;
    private bool _failed;
    private double _nextTry;

    public readonly string[] Rows = new string[MaxRows];
    public readonly bool[] Enabled = new bool[MaxRows];
    public int Count { get; private set; }
    public int Cursor { get; private set; }
    public float Alpha { get; private set; }
    public bool Visible { get; private set; }
    /// <summary>Read cleanly this frame, so the game's list may be hidden.</summary>
    public bool Ok { get; private set; }

    public WarpMenuSource(PluginContext ctx)
    {
        _ctx = ctx;
        _mem = ctx.Memory;
    }

    public void Update(ReadOnlySpan<byte> hud)
    {
        Visible = Ok = false;
        Count = 0;
        if (hud.Length < Gates.Size)
            return;
        LoadLabels();
        if (_labels == null)
            return;
        Ok = true;
        var alpha = Math.Clamp((int)Gates.U32(hud, H_Alpha), 0, 0x80);
        if (!Gates.PopupFree(hud) || Gates.U8(hud, H_Mode) != 0 || (long)Gates.U64(hud, H_List) == -1 || alpha == 0)
            return;
        var n = (long)Gates.U64(hud, H_ItemCount);
        var ptr = (nint)Gates.U64(hud, H_Items);
        if (n is <= 0 or > MaxRows || ptr == 0 || _mem.ReadBytes(ptr, _items.AsSpan(0, (int)n * 8)) != n * 8)
        {
            Ok = false;
            return;
        }
        for (var i = 0; i < n; i++)
        {
            var label = _items[i * 8 + 6];
            if (label >= LabelCount)
            {
                Ok = false;
                return;
            }
            Rows[i] = _labels[label];
            Enabled[i] = RowEnabled(hud, label);
        }
        Count = (int)n;
        Cursor = (int)Gates.U32(hud, H_Cursor);
        Alpha = alpha / 128f;
        Visible = true;
    }

    // Same tests the game makes before drawing a row white (0x14068573A).
    private static bool RowEnabled(ReadOnlySpan<byte> h, int label) => label switch
    {
        0 or 1 => Gates.U64(h, 0x49E8) != 0 && Gates.U8(h, 0x5210) != 0,
        2 => (long)Gates.U64(h, 0x2698) != -1 && Gates.U64(h, 0x26A8) != 0,
        3 => (long)Gates.U64(h, 0x2698) != -1 && Gates.U64(h, 0x26C0) != 0,
        _ => Gates.U64(h, 0xA58) != 0,
    };

    private void LoadLabels()
    {
        if (_labels != null || _failed || _ctx.Game.Time < _nextTry)
            return;
        _nextTry = _ctx.Game.Time + 5.0;
        var match = _mem.Resolve("partyhud-warplabels", LabelSig);
        if (match == 0 || !_mem.Read<int>(match + 3, out var offDisp) || !_mem.Read<int>(match + 10, out var lenDisp))
        {
            Fail("Chaos Gate menu labels not found on this client build; the game's menu stays");
            return;
        }
        var offs = match + 7 + offDisp;
        var lens = match + 14 + lenDisp;
        var labels = new string[LabelCount];
        for (var i = 0; i < LabelCount; i++)
        {
            if (!_mem.Read<int>(offs + i * 4, out var rel) || !_mem.Read<long>(lens + i * 8, out var len))
                return;
            var buf = new byte[len is > 0 and <= 32 ? len : 0];
            if (buf.Length == 0 || _mem.ReadBytes(offs + rel, buf) != buf.Length || !PromptSource.IsText(buf))
            {
                Fail("Chaos Gate menu labels not readable; the game's menu stays");
                return;
            }
            labels[i] = Encoding.UTF8.GetString(buf);
        }
        _labels = labels;
        _ctx.Log.Info($"Chaos Gate menu: {string.Join(", ", labels)}");
    }

    private void Fail(string log)
    {
        _failed = true;
        _ctx.Log.Info(log);
    }

    /// <summary>Mode 0's table entry, retargeted to the function's exit; 0 when the code differs.</summary>
    internal static nint FindHide(GameMemory mem, out int original, out int replacement)
    {
        original = replacement = 0;
        var match = mem.Resolve("partyhud-warpdispatch", DispatchSig);
        if (match == 0 || !mem.Read<int>(match + ModeDispAt, out var mode) || mode != H_Mode || !mem.Read<int>(match + ListDispAt, out var list) || list != H_List)
            return 0;
        Span<byte> b = stackalloc byte[4];
        if (mem.ReadBytes(match + 27, b) != 4)
            return 0;
        var table = match + 31 + BinaryPrimitives.ReadInt32LittleEndian(b);
        if (mem.ReadBytes(match + 50, b) != 4)
            return 0;
        var exit = match + 54 + BinaryPrimitives.ReadInt32LittleEndian(b);
        if (!mem.Read<int>(table, out original) || table + original != match + 40)
            return 0;
        var rel = (long)exit - table;
        if (rel is < int.MinValue or > int.MaxValue)
            return 0;
        replacement = (int)rel;
        return table;
    }
}
