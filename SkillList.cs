using ChaosGate;

namespace PartyHud;

/// <summary>Moves the client's shortcut HUD (bottom right) up so a third party plate does not cover it.</summary>
internal sealed class SkillList : IDisposable
{
    // Shortcut HUD 0x1406DC060, canvas 512x448. Row y values sit in a private .rdata table; the L1 glyph,
    // "Set N" and "x 2" text use code immediates. Screen move = source move * shortcut_scale.
    private const string GlyphSig = "48 B8 ?? ?? ?? ?? 00 00 80 41 48 89 85 ?? ?? ?? ?? C7 85 ?? ?? ?? ?? 00 00 00 C1 41 83 FC 04";
    private const string SetTextSig = "4C 89 64 24 28 C7 44 24 38 80 80 80 00 C7 44 24 20 ?? ?? ?? ?? 66 0F 6E 1D";
    private const string PageTextSig = "48 C7 44 24 30 03 00 00 00 C7 44 24 20 ?? ?? ?? ?? 66 0F 6E 1D";
    private const string TableSig = "48 C7 45 48 04 00 00 00 0F 28 05 ?? ?? ?? ?? 0F 11 45 50 66 0F 6F 05 ?? ?? ?? ?? F3 0F 7F 45 60";
    private const string ScaleSig = "F3 0F 10 80 ?? ?? ?? ?? 0F 2E 05 ?? ?? ?? ?? 48 8B 75 E8 48 8B 5D F0 75 02 7B ?? F3 44 0F 5C C0";
    private static readonly float[] TableXY = { 320, 386, 300, 366, 280, 386, 300, 406 };

    private readonly PluginContext _ctx;
    private readonly PatchWatchdog _watch;
    private readonly List<CodePatch> _patches = new();
    private (nint Addr, float Y)[]? _sites;
    private int _scaleOffset;
    private float _applied = float.NaN;
    private double _nextTry;
    private bool _failed;

    public string Status { get; private set; } = "skill list in its usual place";
    public bool Warn => _failed;

    public SkillList(PluginContext ctx, PatchWatchdog watch)
    {
        _ctx = ctx;
        _watch = watch;
    }

    /// <summary>lift is the on-screen move in canvas units (the party plates are 170 apart); 0 restores.
    /// h == 0 (no fresh HUD context) keeps whatever is applied.</summary>
    public void Update(float lift, nint h)
    {
        if (!float.IsFinite(lift) || lift <= 0f)
        {
            if (_patches.Count > 0)
                _ctx.Log.Info("skill list restored");
            Restore();
            _failed = false;
            Status = "skill list in its usual place";
            return;
        }
        lift = MathF.Min(lift, 80f);
        if (h == 0 || _failed || !Locate())
            return;
        if (!_ctx.Memory.Read<float>(h + _scaleOffset, out var scale) || !(scale >= 0.25f && scale <= 2f))
            return;
        var source = MathF.Min(lift / scale, 300f);
        if (_patches.Count == _sites!.Length && MathF.Abs(source - _applied) < 0.01f && _patches.TrueForAll(static p => p.Active))
            return;
        if (_ctx.Game.Time < _nextTry)
            return;
        _nextTry = _ctx.Game.Time + 0.5;
        Restore();
        foreach (var (addr, y) in _sites)
        {
            var p = _ctx.Memory.PatchCode(addr, BitConverter.GetBytes(y), BitConverter.GetBytes(y - source));
            if (p == null)
            {
                Restore();
                _failed = true;
                Status = $"could not move the skill list (0x{addr:X})";
                _ctx.Log.Info(Status);
                return;
            }
            _patches.Add(p);
            _watch.Track(p);
        }
        _applied = source;
        Status = $"skill list moved up {lift:0}";
        _ctx.Log.Info($"skill list moved up {lift:0} (scale {scale:0.##})");
    }

    private bool Locate()
    {
        if (_sites != null)
            return true;
        var mem = _ctx.Memory;
        if (!mem.Available)
            return false;
        var glyph = mem.Resolve("partyhud-shortcut-glyph", GlyphSig);
        var set = mem.Resolve("partyhud-shortcut-set", SetTextSig);
        var page = mem.Resolve("partyhud-shortcut-page", PageTextSig);
        var loads = mem.Resolve("partyhud-shortcut-table", TableSig);
        var scale = mem.Resolve("partyhud-shortcut-scale", ScaleSig);
        if (glyph == 0 || set == 0 || page == 0 || loads == 0 || scale == 0
            || !mem.Read<int>(loads + 11, out var dispA) || !mem.Read<int>(loads + 23, out var dispB)
            || !mem.Read<int>(scale + 4, out _scaleOffset) || _scaleOffset <= 0 || _scaleOffset >= 0x10000 || (_scaleOffset & 3) != 0)
        {
            Fail("skill list signatures not found on this client build");
            return false;
        }
        var table = loads + 15 + dispA;
        if (loads + 27 + dispB != table + 16)
        {
            Fail("skill list table not where expected");
            return false;
        }
        var sites = new List<(nint, float)> { (glyph + 2, 314f), (set + 17, 306f), (page + 13, 322f) };
        for (var i = 0; i < 4; i++)
            sites.Add((table + i * 8 + 4, TableXY[i * 2 + 1]));
        for (var i = 0; i < TableXY.Length; i++)
            if (!mem.Read<float>(table + i * 4, out var v) || v != TableXY[i])
            {
                Fail("skill list already changed by another tool or a new client build");
                return false;
            }
        foreach (var (addr, y) in sites)
            if (!mem.Read<float>(addr, out var v) || v != y)
            {
                Fail("skill list already changed by another tool or a new client build");
                return false;
            }
        _sites = sites.ToArray();
        return true;
    }

    private void Fail(string why)
    {
        _failed = true;
        Status = why;
        _ctx.Log.Info(why);
    }

    private void Restore()
    {
        foreach (var p in _patches)
            p.Dispose();
        _patches.Clear();
        _applied = float.NaN;
    }

    public void Dispose() => Restore();
}
