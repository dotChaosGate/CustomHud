using ChaosGate;

namespace PartyHud;

/// <summary>One void draw function switched off with a ret at its entry.</summary>
internal sealed class RetSite : IDisposable
{
    private static readonly byte[] Push = { 0x55 };
    private static readonly byte[] Ret = { 0xC3 };

    private readonly PluginContext _ctx;
    private readonly PatchWatchdog _watch;
    private readonly string _id, _sig, _name;
    private readonly Func<GameMemory, nint, bool>? _verify;
    private CodePatch? _patch;
    private double _nextTry;
    private bool _failed;

    public string Status { get; private set; } = "";
    public bool Warn { get; private set; }
    public bool Hidden => _patch is { Active: true };

    public RetSite(PluginContext ctx, PatchWatchdog watch, string id, string sig, string name, Func<GameMemory, nint, bool>? verify)
    {
        _ctx = ctx;
        _watch = watch;
        _id = id;
        _sig = sig;
        _name = name;
        _verify = verify;
    }

    public void Update(bool hide)
    {
        if (!hide)
        {
            if (_patch != null)
            {
                _patch.Dispose();
                _patch = null;
                _ctx.Log.Info($"{_name} restored");
            }
            _failed = false;
            Status = "";
            Warn = false;
            return;
        }
        if (_patch is { Active: false })
        {
            // Undone by the watchdog; wait for the next clean stretch.
            _patch = null;
            _nextTry = Math.Max(_nextTry, _ctx.Game.Time + 1.0);
        }
        if (_patch != null || _failed || _ctx.Game.Time < _nextTry)
            return;
        _nextTry = _ctx.Game.Time + 5.0;
        var mem = _ctx.Memory;
        if (!mem.Available)
        {
            Status = "memory services unavailable";
            Warn = true;
            return;
        }
        var addr = mem.Resolve(_id, _sig);
        if (addr == 0 || _verify != null && !_verify(mem, addr))
        {
            Fail($"{_name} not found on this client build");
            return;
        }
        if (!mem.Read<byte>(addr, out var first))
            return;
        if (first == Ret[0])
        {
            Fail($"{_name} already switched off by another tool", addr);
            return;
        }
        _patch = mem.PatchCode(addr, Push, Ret);
        if (_patch == null)
        {
            Fail($"could not switch the {_name} off (byte 0x{first:X2})");
            return;
        }
        _watch.Track(_patch);
        Status = "";
        Warn = false;
        _ctx.Log.Info($"{_name} hidden (0x{addr:X})");
    }

    private void Fail(string why, nint addr = 0)
    {
        _failed = true;
        Warn = true;
        Status = why;
        _ctx.Log.Info(addr != 0 ? $"{why} (0x{addr:X})" : why);
    }

    public void Dispose()
    {
        _patch?.Dispose();
        _patch = null;
    }
}
