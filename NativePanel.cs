using System.Text;
using ChaosGate;

namespace PartyHud;

/// <summary>Switches the client's own party/status panel off while the plugin runs, with the "Disconnected" label the
/// game draws for it at its own slot order.</summary>
internal sealed class NativePanel : IDisposable
{
    // Per-slot panel 0x140789710; its four call sites in the field and town roots ignore the result, so a ret at entry
    // skips only the drawing.
    internal const string PanelSig = "?? 41 57 41 56 41 55 41 54 56 57 53 48 81 EC ?? ?? 00 00 48 8D AC 24 80 00 00 00 44 0F 29 BD ?? ?? 00 00 44 0F 29 B5 ?? ?? 00 00 44 0F 29 AD ?? ?? 00 00 44 0F 29 A5 ?? ?? 00 00 44 0F 29 9D ?? ?? 00 00 44 0F 29 95 ?? ?? 00 00 44 0F 29 8D ?? ?? 00 00 44 0F 29 85 ?? ?? 00 00 0F 29 BD ?? ?? 00 00 66 0F 7F B5 ?? ?? 00 00 48 C7 85 ?? ?? 00 00 FE FF FF FF 44 0F 28 C3 4C 89 45 00 48 89 8D ?? ?? 00 00";
    // "Disconnected" label 0x14078DCA0, called by the field and town roots before the panel when identity +0x54 is 0.
    // Void, a nop follows both calls. mov r8d, 12 is the label length; its string is lea'd at LabelTextAt.
    internal const string LabelSig = "?? 41 57 41 56 41 55 41 54 56 57 53 48 81 EC E8 00 00 00 48 8D AC 24 80 00 00 00 0F 29 7D 50 0F 29 75 40 48 C7 45 38 FE FF FF FF 0F 28 F3 0F 28 FA 48 89 D7 48 89 CE 48 8D 99 ?? ?? ?? ?? C6 44 24 20 00 4C 8D 35 ?? ?? ?? ?? 48 8D 4D E0 41 B8 0C 00 00 00 4C 89 F2 49 89 D9 E8";
    internal const int LabelTextAt = 0x43;
    internal const string LabelText = "Disconnected";

    private readonly PluginContext _ctx;
    private readonly RetSite _panel, _label;

    public string Status { get; private set; } = "game panel shown";
    public bool Warn { get; private set; }

    public NativePanel(PluginContext ctx, PatchWatchdog watch)
    {
        _ctx = ctx;
        _panel = new RetSite(ctx, watch, "partyhud-memberpanel", PanelSig, "game party panel", null);
        _label = new RetSite(ctx, watch, "partyhud-disconnected", LabelSig, "game Disconnected label", IsLabel);
    }

    public void Update(bool hide)
    {
        _panel.Update(hide);
        // The label is only switched off while the plugin's plates replace the panel it belongs to.
        _label.Update(hide && _panel.Hidden);
        if (!hide)
        {
            Status = "game panel shown";
            Warn = false;
            return;
        }
        Warn = _panel.Warn || _label.Warn;
        Status = !_panel.Hidden ? _panel.Warn ? _panel.Status : "game panel shown"
            : _label.Warn ? $"game panel hidden; {_label.Status}" : "game panel hidden";
    }

    // The lea r14 in the match must point at the label text, so another function with the same prologue is never patched.
    private static bool IsLabel(GameMemory mem, nint addr)
    {
        var lea = addr + LabelTextAt;
        if (!mem.Read<int>(lea + 3, out var disp))
            return false;
        Span<byte> text = stackalloc byte[LabelText.Length];
        return mem.ReadBytes(lea + 7 + disp, text) == text.Length && Encoding.ASCII.GetString(text) == LabelText;
    }

    public void Dispose()
    {
        _label.Dispose();
        _panel.Dispose();
    }
}
