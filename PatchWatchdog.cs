using ChaosGate;

namespace PartyHud;

/// <summary>Puts every game window back when Draw stops running (overlay disabled or stalled) while patches stay applied.</summary>
internal sealed class PatchWatchdog : IDisposable
{
    private const long StallMs = 1000;

    private readonly PluginContext _ctx;
    private readonly object _lock = new();
    private readonly List<CodePatch> _patches = new();
    private readonly Timer _timer;
    private long _lastDraw = Environment.TickCount64;

    public PatchWatchdog(PluginContext ctx)
    {
        _ctx = ctx;
        _timer = new Timer(Tick, null, 250, 250);
    }

    /// <summary>Render thread, once per Draw.</summary>
    public void Beat() => Volatile.Write(ref _lastDraw, Environment.TickCount64);

    public void Track(CodePatch p)
    {
        lock (_lock)
        {
            _patches.RemoveAll(static x => !x.Active);
            _patches.Add(p);
        }
    }

    // CodePatch.Dispose serialises on its own lock and restores with one compare-exchange, so any thread may call it.
    private void Tick(object? state)
    {
        if (Environment.TickCount64 - Volatile.Read(ref _lastDraw) < StallMs)
            return;
        CodePatch[] list;
        lock (_lock)
        {
            if (_patches.Count == 0)
                return;
            list = _patches.ToArray();
            _patches.Clear();
        }
        var restored = 0;
        foreach (var p in list)
        {
            if (!p.Active)
                continue;
            p.Dispose();
            restored++;
        }
        if (restored > 0)
            _ctx.Log.Info($"drawing stopped; {restored} game window change(s) undone");
    }

    public void Dispose()
    {
        using var done = new ManualResetEvent(false);
        if (_timer.Dispose(done))
            done.WaitOne(1000);
    }
}
