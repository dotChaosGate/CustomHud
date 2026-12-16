using System.Buffers.Binary;
using System.Text;
using ChaosGate;

namespace PartyHud;

public struct PromptView
{
    public string Label;
    public string Verb;
    // 0..1; shop and NPC prompts do not fade in the game.
    public float Alpha;
}

/// <summary>Town interaction prompts: shop, NPC talk and Chaos Gate.</summary>
public sealed class PromptSource
{
    // Shop label table: match + 27 + disp32@23 = 4 x {ptr, len}; disp32@3 = H+0x5103 shop type.
    internal const string ShopTableSig = "0F B6 81 ?? ?? ?? ?? 0F B6 C0 3C 03 77 ?? 4D 89 C1 C1 E0 04 4C 8D 05 ?? ?? ?? ??";
    internal const int H_ShopType = 0x5103;
    private const int H_ShopShown = 0x5102, H_NpcLabel = 0x43A8, H_GateAlpha = 0x50A0, H_WarpMenu = 0x5100;
    private const int MaxLabel = 64;
    internal const string Talk = ": Talk", Investigate = ": Investigate", Interact = ": Interact", ChaosGate = "Chaos Gate";

    private readonly PluginContext _ctx;
    private readonly GameMemory _mem;
    private readonly byte[] _pair = new byte[16], _label = new byte[MaxLabel];
    private readonly TextCache _labels = new(Encoding.UTF8);
    private string[]? _shops;
    private bool _shopFailed;
    private double _nextTry;

    public readonly PromptView[] Items = new PromptView[3];
    public int Count { get; private set; }
    /// <summary>The shop and NPC prompt state read cleanly this frame.</summary>
    public bool TalkOk { get; private set; }
    /// <summary>The Chaos Gate prompt state read cleanly this frame.</summary>
    public bool GateOk { get; private set; }
    /// <summary>The shop names were read from the client; the shop and NPC card may be hidden.</summary>
    public bool ShopReady => _shops != null;

    public PromptSource(PluginContext ctx)
    {
        _ctx = ctx;
        _mem = ctx.Memory;
    }

    /// <summary>hud = snapshot of H bytes 0..Gates.Size, empty when it could not be read.</summary>
    public void Update(ReadOnlySpan<byte> hud, bool playerMenu)
    {
        Count = 0;
        TalkOk = GateOk = false;
        if (hud.Length < Gates.Size)
            return;
        LoadShops();
        TalkOk = GateOk = true;
        var chain = Gates.ChainFree(hud, playerMenu);
        if (chain && Gates.InteractionFree(hud))
        {
            if (_shops != null && Gates.U8(hud, H_ShopShown) == 1)
            {
                var type = Gates.U8(hud, H_ShopType);
                if (type <= 3)
                    Add(_shops[type], Talk, 1f);
            }
            var npc = Gates.U64(hud, H_NpcLabel);
            if (npc != 0)
            {
                if (ReadLabel((nint)npc, out var label))
                    Add(label, Talk, 1f);
                else
                    TalkOk = false;
            }
        }
        if (chain && Gates.GateCard(hud))
        {
            var alpha = Math.Clamp((int)Gates.U32(hud, H_GateAlpha), 0, 0x80);
            Add(ChaosGate, Gates.U16(hud, H_WarpMenu) == 0 ? Investigate : "", alpha / 128f);
        }
    }

    private void Add(string label, string verb, float alpha)
    {
        ref var p = ref Items[Count++];
        p.Label = label;
        p.Verb = verb;
        p.Alpha = alpha;
    }

    private bool ReadLabel(nint at, out string label)
    {
        label = "";
        if (_mem.ReadBytes(at, _pair) != _pair.Length)
            return false;
        var ptr = (nint)BinaryPrimitives.ReadInt64LittleEndian(_pair);
        var len = BinaryPrimitives.ReadInt64LittleEndian(_pair.AsSpan(8));
        if (len == 0)
            return true;
        if (len is < 0 or > MaxLabel || ptr == 0 || _mem.ReadBytes(ptr, _label.AsSpan(0, (int)len)) != len)
            return false;
        // NPC labels are static client strings, so the pointer is a stable cache key.
        label = _labels.Get(ptr, _label.AsSpan(0, (int)len));
        return true;
    }

    private void LoadShops()
    {
        if (_shops != null || _shopFailed || _ctx.Game.Time < _nextTry)
            return;
        _nextTry = _ctx.Game.Time + 5.0;
        var match = _mem.Resolve("partyhud-shoplabels", ShopTableSig);
        if (match == 0 || !_mem.Read<int>(match + 3, out var field) || field != H_ShopType || !_mem.Read<int>(match + 23, out var disp))
        {
            _shopFailed = true;
            _ctx.Log.Info("shop names not found on this client build; the game's shop and NPC prompts stay");
            return;
        }
        var table = match + 27 + disp;
        var names = new string[4];
        Span<byte> pair = stackalloc byte[16];
        for (var i = 0; i < 4; i++)
        {
            if (_mem.ReadBytes(table + i * 16, pair) != 16)
                return;
            var ptr = (nint)BinaryPrimitives.ReadInt64LittleEndian(pair);
            var len = BinaryPrimitives.ReadInt64LittleEndian(pair[8..]);
            var buf = new byte[len is > 0 and <= 32 ? len : 0];
            if (buf.Length == 0 || _mem.ReadBytes(ptr, buf) != buf.Length || !IsText(buf))
            {
                _shopFailed = true;
                _ctx.Log.Info("shop names not readable; the game's shop and NPC prompts stay");
                return;
            }
            names[i] = Encoding.UTF8.GetString(buf);
        }
        _shops = names;
        _ctx.Log.Info($"shop names: {string.Join(", ", names)}");
    }

    internal static bool IsText(ReadOnlySpan<byte> b)
    {
        foreach (var c in b)
            if (c is < 0x20 or > 0x7E)
                return false;
        return true;
    }
}
