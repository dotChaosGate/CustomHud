using System.Numerics;
using ChaosGate;

namespace PartyHud;

public sealed class Plugin : IChaosPlugin
{
    private static readonly string[] TextColours = { "Auto", "White", "Dark" };
    private static readonly string[] TextEdges = { "Shadow", "Outline", "None" };
    private static readonly string[] CardStyles = { "Tab", "Plate" };
    private static readonly string[] PlateFills = { "Auto", "Theme", "Dark" };
    // One party row in G.U. proportions, in pixels at Size 1.0. The real plate is a 9.8:1 hexagon with 45 degree points.
    private const float RowW = 400f, RowH = 40f, Point = 20f, RowGap = 3f, TabH = 19f, TabW = 190f, TabSlant = 8f;
    private const float Icon = 22f, IconGap = 2f, IconBar = 3f, IconLine = Icon + IconBar + 3f;

    // The game's icon order: (debuff, buff) pairs share a slot and the debuff wins.
    internal static readonly (int Down, int Up)[] IconPairs =
    {
        (0, 0), (6, 6), (1, 1), (5, 5), (4, 4), (3, 3), (2, 0x16), (7, 0x17), (8, 0x18), (9, 0x19), (0xA, 0x1A), (0xB, 0x1B),
        (0xC, 0x1C), (0xD, 0x1D), (0xE, 0x1E), (0xF, 0x1F), (0x10, 0x20), (0x11, 0x21), (0x12, 0x22), (0x14, 0x14), (0x15, 0x15),
    };
    private const float PortX0 = 30f, PortX1 = 122f, PortY0 = 6f, PortY1 = 34f, PortSlant = 7f;
    private const float HpX0 = 128f, HpX1 = 246f, SpX0 = 256f, SpX1 = 372f;
    private const float TextY = 17f, TextSize = 20f, LineY = 29f, LineH = 3f;
    // The game's own label text (lea'd by its label function, see NativePanel).
    private const string OfflineText = NativePanel.LabelText;

    private PluginContext _ctx = null!;
    private Config _config = new();
    private HudSource _src = null!;
    private Portraits _portraits = null!;
    private NativePanel _panel = null!;
    private SkillList _skills = null!;
    private TargetSource _target = null!;
    private TargetPatches _targetPatches = null!;
    private readonly TargetPlate _plate = new();
    private readonly CardPlate _card = new();
    private CardMenuSource _cardMenu = null!;
    private PromptSource _prompts = null!;
    private WarpMenuSource _menu = null!;
    private TargetListSource _list = null!;
    private RetSite _listSite = null!;
    private StyleLink _link = null!;
    private PatchWatchdog _watch = null!;
    private MarkerSource _marker = null!;
    private MarkerSigs _markerSigs = null!;
    private LayoutCheck _layout = null!;
    private JitWarm? _warm;
    private readonly AspectSetting _aspect = new();
    private readonly HideGate _partyGate = new(), _targetGate = new(), _talkGate = new(), _gateGate = new(), _cursorGate = new(), _menuGate = new();
    private readonly HideGate _cardMenuGate = new(), _listGate = new();
    // From the H snapshot: interaction_labels_scale, the widescreen flag H+0x5379, card menu state closed.
    private const int H_LabelsScale = 0x51A0;
    private float _hudScale = 0.9f;
    private float _pingLine = PingFontSize;
    private byte _hudWide;
    private bool _cardMenuClosed;
    private int _closedFrames;
    private readonly byte[] _hud = new byte[Gates.Size];
    private bool _targetDragging;
    private Vector2 _targetLastOrigin = new(float.NaN);
    private bool _listDragging;
    private Vector2 _listLastOrigin = new(float.NaN);
    // Top and bottom of what the target spot drew this frame (plate, prompts, menu rows, card); NaN when nothing.
    private float _stackTop = float.NaN, _stackBottom = float.NaN;
    private readonly int[] _order = new int[3];
    private readonly Dictionary<ulong, Trails> _trails = new();
    private double _saveDue = -1;
    private double _lastFrame;
    private double _lastLive = double.NegativeInfinity;
    private bool _dragging;
    private Vector2 _lastOrigin = new(float.NaN);

    private sealed class Trails
    {
        public float Hp = -1f, Sp = -1f;
        public double HpHold, SpHold;
        public readonly NumberText HpText = new(), SpText = new();
    }

    public bool HasSettings => true;

    public void Initialize(PluginContext context)
    {
        _ctx = context;
        var path = Path.Combine(context.ConfigDirectory, "config.json");
        _config = Config.Load(path, out var readable, ex => context.Log.Error(ex, "config could not be read, using defaults"));
        // A missing or unreadable file loads as defaults (Version 1), which must not get the old-version migrations.
        var fresh = !readable;
        _config.Clamp();
        if (fresh)
            _config.Version = Config.Current;
        else if (_config.MigrateTarget() | _config.MigratePlates())
            QueueSave();
        _src = new HudSource(context);
        _portraits = new Portraits(context);
        _watch = new PatchWatchdog(context);
        _panel = new NativePanel(context, _watch);
        _skills = new SkillList(context, _watch);
        _target = new TargetSource(context.Memory.ReadBytes);
        _targetPatches = new TargetPatches(context, _watch);
        _prompts = new PromptSource(context);
        _menu = new WarpMenuSource(context);
        _list = new TargetListSource(context, context.Memory.ReadBytes);
        _listSite = new RetSite(context, _watch, "partyhud-targetlist", TargetListSource.DrawSig, "game target list", TargetListSource.IsDraw);
        _cardMenu = new CardMenuSource(context, context.Memory.ReadBytes);
        _link = new StyleLink(context);
        _marker = new MarkerSource(context.Memory.ReadBytes);
        _markerSigs = new MarkerSigs(context);
        _layout = new LayoutCheck(context);
        if (!_ctx.Game.ClientVersion.StartsWith(HudSource.BuildPinned))
            _ctx.Log.Info($"client {_ctx.Game.ClientVersion}, mapped on {HudSource.BuildPinned}; the HUD layout check decides whether it runs");
        _warm = JitWarm.Start(StyleLink.Warm);
    }

    public void Dispose()
    {
        _warm?.Stop();
        _watch.Dispose();
        _panel.Dispose();
        _skills.Dispose();
        _listSite.Dispose();
        _targetPatches.Dispose();
        _src.Dispose();
        _portraits.Dispose();
        if (_saveDue < 0)
            return;
        try { _ctx.SaveConfig(_config); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { _ctx.Log.Error(ex, "config save failed"); }
    }

    private void QueueSave() => _saveDue = _ctx.Game.Time + 0.5;

    public void Draw()
    {
        _watch.Beat();
        var now = _ctx.Game.Time;
        if (_saveDue >= 0 && now >= _saveDue)
        {
            _saveDue = -1;
            try { _ctx.SaveConfig(_config); }
            catch (Exception ex) { _ctx.Log.Error(ex, "config save failed"); }
        }
        _layout.Poll();
        if (!_layout.Ok)
        {
            ReleaseGame();
            return;
        }
        Hud.NewFrame();
        _link.Poll(now);
        Hud.Themed = _link.Linked;
        Hud.LinkAccent = _link.Accent;
        Hud.LinkBackground = _link.Background;
        Hud.Plates = _config.Plates;
        Hud.TextColour = _config.TextColour;
        Hud.TextEdge = _config.TextEdge;
        _pingLine = PingLine();
        var dt = (float)Math.Clamp(now - _lastFrame, 0, 0.1);
        var dragging = _dragging;
        _dragging = false;
        var targetDragging = _targetDragging;
        _targetDragging = false;
        var listDragging = _listDragging;
        _listDragging = false;
        _lastFrame = now;
        var anyOn = _config.Enabled || _config.TargetEnabled || _config.MarkerEnabled;
        if (anyOn)
        {
            _src.Poll();
            if (_config.TargetEnabled || _config.MarkerEnabled)
            {
                // One snapshot of H per frame feeds every gate.
                var hud = _src.Fresh && _ctx.Memory.ReadBytes(_src.H, _hud) == _hud.Length ? _hud.AsSpan() : Span<byte>.Empty;
                _target.Update(_src.H, hud, now);
                _cardMenuClosed = false;
                if (_config.TargetEnabled)
                {
                    _prompts.Update(hud, _target.PlayerMenu);
                    _menu.Update(hud);
                    _list.Update(hud);
                    _cardMenu.Update(_src.H, hud, _target.CardMenu, _target.CardEligible, now);
                    _aspect.Poll(now);
                    if (hud.Length >= Gates.Size)
                    {
                        var k = BitConverter.Int32BitsToSingle((int)Gates.U32(hud, H_LabelsScale));
                        if (float.IsFinite(k) && k is >= 0.25f and <= 4f)
                            _hudScale = k;
                        _hudWide = Gates.U8(hud, MarkerSource.H_Widescreen);
                        // The menu input handler writes 2 for a moment while the menu stays open.
                        _closedFrames = Gates.U8(hud, Gates.MenuState) == Gates.MenuClosed ? Math.Min(_closedFrames + 1, 2) : 0;
                        _cardMenuClosed = _closedFrames >= 2;
                    }
                    else
                        _closedFrames = 0;
                }
                if (_config.MarkerEnabled)
                {
                    _markerSigs.Poll(_marker);
                    _aspect.Poll(now);
                    _marker.Update(_src.H, hud, _target.Interact, _target.PlayerMenu, now);
                }
            }
        }
        else if (_src.H != 0)
            _src.Disarm();
        if (_src.Live)
            _lastLive = now;
        // A game window is hidden only while the matching plate reads clean data.
        _panel.Update(_partyGate.Update(_config.Enabled && _src.Live, now) && _config.HideGamePanel && !KeepPanelForBuffs());
        var live = _config.Enabled && now - _lastLive < 10.0;
        _skills.Update(live && _config.Horizontal ? _config.SkillListLift : 0f, _src.Live ? _src.H : 0);
        var hide = _config.TargetEnabled && _config.TargetHideGame;
        var target = _targetGate.Update(_config.TargetEnabled && _target.Ok, now);
        var talk = _talkGate.Update(_config.TargetEnabled && _prompts.TalkOk, now);
        var gate = _gateGate.Update(_config.TargetEnabled && _prompts.GateOk, now);
        var cursor = _cursorGate.Update(_config.MarkerEnabled && _config.MarkerHideCursor && _marker.Ok, now);
        var menu = _menuGate.Update(_config.TargetEnabled && _menu.Ok, now);
        // The card reader must be clean too: a menu the plugin cannot draw keeps the game's own.
        var cardMenu = _cardMenuGate.Update(_config.TargetEnabled && _cardMenu.Ok && _target.Ok, now);
        _targetPatches.Update(hide && target, hide && talk && _prompts.ShopReady, hide && gate, cursor, hide && menu, hide && cardMenu, _cardMenuClosed);
        // The game's target list goes only while the plugin's plate replaces its target window.
        var list = _listGate.Update(_config.TargetEnabled && _list.Ok, now);
        _listSite.Update(hide && target && _targetPatches.WindowHidden && list);
        if (!anyOn)
            return;
        if (_config.DiagnosticWindow)
            DrawDiagnostics();
        var menuOpen = _ctx.Game.OverlayMenuOpen;
        if (_config.MarkerEnabled)
            DrawMarker(now);
        if (_config.TargetEnabled)
        {
            _stackTop = _stackBottom = float.NaN;
            DrawCard();
            DrawTarget(menuOpen, targetDragging);
            DrawTargetList(menuOpen, listDragging);
        }
        if (!_config.Enabled)
            return;
        if (!_src.Live && !menuOpen)
            return;
        if (_config.HideWhileChatOpen && _ctx.Game.TextInputOpen)
            return;

        var origin = Origin();
        if (menuOpen)
            origin = DragHandle(origin, dragging);
        if (!_src.Live)
            return;

        // Window draw lists keep the panel under the ChaosGate menu; drawing outside a window would land in ImGui's Debug window.
        var margin = new Vector2(4f);
        var above = new Vector2(0, Buffs() * 3f * _config.Scale);
        Ui.SetNextWindowPos(origin - margin - above, Cond.Always);
        Ui.SetNextWindowSize(Size() + margin * 2f + above, Cond.Always);
        try
        {
            if (!BeginHost("###partyhud-panel"))
                return;
            var n = Order();
            var s = _config.Scale;
            var pos = origin;
            for (var k = 0; k < n; k++)
            {
                ref var m = ref _src.Members[_order[k]];
                DrawRow(m, pos + new Vector2(0, Tab() * s), s, now, dt);
                if (_config.Horizontal)
                    pos.X += (RowW + RowGap) * s;
                else
                    pos.Y += (RowH + RowGap + Tab() + Buffs()) * s;
            }
        }
        finally
        {
            Ui.End();
        }
    }

    // Nothing reads or patches the game until the layout check passes.
    private void ReleaseGame()
    {
        if (_src.H != 0)
            _src.Disarm();
        _panel.Update(false);
        _listSite.Update(false);
        _skills.Update(0f, 0);
        _targetPatches.Update(false, false, false, false, false, false, true);
    }

    // ImGui clips a window's draw list inside half its padding (theme 12x10), which would cut plate edges near the window edge.
    private static bool BeginHost(string id, WindowFlags extra = WindowFlags.None)
    {
        Ui.PushStyleVar(StyleVar.WindowPadding, Vector2.Zero);
        var open = Ui.Begin(id, WindowFlags.NoDecoration | WindowFlags.NoBackground | WindowFlags.NoInputs | WindowFlags.NoSavedSettings
                                | WindowFlags.NoFocusOnAppearing | WindowFlags.NoBringToFrontOnFocus | extra);
        Ui.PopStyleVar();
        return open;
    }

    // Without the disc image's icons the plates cannot show conditions, so the game's panel stays to show them.
    private bool KeepPanelForBuffs() => _config.Enabled && _config.ShowBuffs && _portraits.IconsMissing;

    private int Order()
    {
        var n = _src.Count;
        var k = 0;
        if (_config.SelfFirst)
            for (var i = 0; i < n; i++)
                if (_src.Members[i].Self)
                    _order[k++] = i;
        for (var i = 0; i < n; i++)
            if (!_config.SelfFirst || !_src.Members[i].Self)
                _order[k++] = i;
        return k;
    }

    private Vector2 Origin()
    {
        var d = Ui.DisplaySize;
        if (_config.Version < 2 && d.Y > 0)
        {
            // Version 1 configs stored the top edge of a two-row panel without name tabs.
            _config.Y = Math.Clamp(_config.Y + (RowH * 2 + RowGap) * _config.Scale / d.Y * 100f, 0f, 100f);
            _config.Version = Config.Current;
            QueueSave();
        }
        return PanelOrigin(_config.X, _config.Y, d, Size(), Buffs() * _config.Scale);
    }

    /// <summary>Top-left of the panel from its bottom-left corner in percent, kept on screen with room for one icon line above.</summary>
    internal static Vector2 PanelOrigin(float xPercent, float yPercent, Vector2 display, Vector2 size, float iconRoom)
    {
        var maxX = MathF.Max(0f, display.X - size.X);
        var maxY = MathF.Max(0f, display.Y - size.Y);
        var x = Math.Clamp(xPercent / 100f * display.X, 0f, maxX);
        var y = Math.Clamp(yPercent / 100f * display.Y - size.Y, MathF.Min(iconRoom, maxY), maxY);
        return new Vector2(x, y);
    }

    private float TabHeight => TabH * _config.NameScale;
    private float Tab() => _config.ShowNames ? TabHeight : 0f;

    private readonly string?[] _levelText = new string?[256];

    // "Lv N", built once per level.
    private string LevelText(int level) =>
        level < _levelText.Length ? _levelText[level] ??= "Lv " + level.ToString() : "Lv " + level.ToString();

    // Stacked rows leave one icon line between them; side by side the icons use the free space above.
    private float Buffs() => _config.ShowBuffs ? IconLine : 0f;

    private Vector2 Size()
    {
        var s = _config.Scale;
        var n = Math.Max(_src.Live ? _src.Count : 3, 1);
        if (_config.Horizontal)
            return new Vector2((RowW * n + RowGap * (n - 1)) * s, (RowH + Tab()) * s);
        return new Vector2(RowW * s, ((RowH + Tab()) * n + (RowGap + Buffs()) * (n - 1)) * s);
    }

    // ImGui moves a dragged window before Begin; Cond.Always would undo that, so it is skipped only mid-drag.
    private Vector2 DragHandle(Vector2 origin, bool dragging)
    {
        var size = Size();
        // A held button over a still window counts as dragging, so an origin change (reset, resize) still applies.
        if (!dragging || Vector2.DistanceSquared(origin, _lastOrigin) > 0.25f)
            Ui.SetNextWindowPos(origin, Cond.Always);
        Ui.SetNextWindowSize(size, Cond.Always);
        try
        {
            if (Ui.Begin("###partyhud-drag", WindowFlags.NoDecoration | WindowFlags.NoBackground | WindowFlags.NoSavedSettings
                                              | WindowFlags.NoFocusOnAppearing | WindowFlags.NoNav))
            {
                var p = Ui.WindowPos;
                var d = Ui.DisplaySize;
                if (dragging && Vector2.DistanceSquared(p, origin) > 0.25f && d.X > 0 && d.Y > 0)
                {
                    var clamped = PanelOrigin(p.X / d.X * 100f, (p.Y + size.Y) / d.Y * 100f, d, size, Buffs() * _config.Scale);
                    _config.X = clamped.X / d.X * 100f;
                    _config.Y = Math.Clamp((clamped.Y + size.Y) / d.Y * 100f, 0f, 100f);
                    origin = clamped;
                    QueueSave();
                }
                _lastOrigin = origin;
                _dragging = Ui.IsWindowHovered() && Input.MouseButtonHeld();
                ChaosGate.Draw.Rect(origin, origin + size, Colors.Accent, 4f, 1.5f, true);
                if (!_src.Live)
                    ChaosGate.Draw.Text(origin + new Vector2(8f, 6f), Colors.Accent, "Party plates: drag to move", Font.Body, 0f, true);
            }
        }
        finally
        {
            Ui.End();
        }
        return origin;
    }

    private void DrawRow(in Member m, Vector2 o, float s, double now, float dt)
    {
        var a = _config.Opacity;
        Vector2 P(float x, float y) => o + new Vector2(x * s, y * s);
        var hpFrac = m.MaxHp > 0 ? (float)m.Hp / m.MaxHp : 0f;
        var spFrac = m.MaxSp > 0 ? (float)m.Sp / m.MaxSp : 0f;
        var down = m.Hp <= 0;
        var off = m.Offline;
        var low = !down && !off && hpFrac < 0.2f;

        // Plate: one convex hexagon, so the translucent fill has no seams; thin grey outline, brighter on your own row.
        const float mid = RowH / 2f;
        Span<Vector2> hex = stackalloc Vector2[] { P(0, mid), P(Point, 0), P(RowW - Point, 0), P(RowW, mid), P(RowW - Point, RowH), P(Point, RowH) };
        ChaosGate.Draw.Polygon(hex, Hud.A(Hud.Fill, a));
        ChaosGate.Draw.Polyline(hex, Hud.A(m.Self ? Hud.SelfEdge : Hud.Edge, a), MathF.Max(1f, s * 0.75f), closed: true);
        if (low)
        {
            var glow = Hud.A(Hud.Danger, a * (0.35f + 0.45f * Hud.Pulse(now)));
            ChaosGate.Draw.Polyline(hex, glow, 2f * s, closed: true);
        }

        // Eye-level strip of the HUD portrait with slanted ends, as G.U. does.
        var tex = _config.ShowPortraits ? _portraits.Get(m.Face) : null;
        var p0 = P(PortX0, PortY0);
        var p1 = P(PortX1, PortY1);
        // Zoom below 1 shows more of the face: the crop widens until it reaches the portrait's edges.
        var span = Math.Min(0.88f / _config.PortraitZoom, 1f);
        var band = Math.Min(span * (PortY1 - PortY0) / (PortX1 - PortX0), 1f);
        float u0 = 0.5f - span / 2f, u1 = 0.5f + span / 2f;
        var v0 = Math.Clamp(_config.PortraitEyeLine - band / 2f, 0f, 1f - band);
        var pulse = 0.55f + 0.45f * (1f - Hud.Pulse(now));
        var tint = down || off ? new Vector4(0.45f, 0.45f, 0.45f, a) : low ? new Vector4(1f, pulse, pulse, a) : new Vector4(1f, 1f, 1f, a);
        Hud.Portrait(tex, p0, p1, PortSlant * s, new Vector2(u0, v0), new Vector2(u1, v0 + band), tint, a);
        if (_config.ShowNames)
            DrawTab(m, o - new Vector2(0, TabHeight * s), s, a, down, off);
        if (_config.ShowBuffs)
            DrawBuffs(m, o - new Vector2(0, Tab() * s), s, a);
        if (tex == null && !_config.ShowNames)
        {
            var name = m.Name.Length > 0 ? m.Name : "?";
            var size = Hud.FitSize(name, 15f * s, (PortX1 - PortX0 - PortSlant * 2f - 6f) * s);
            Hud.Text(P(PortX0 + PortSlant + 3f, 0).X, P(0, mid).Y, name, size, down || off ? Hud.Grey : Hud.White, a);
        }

        var t = TrailsFor(m.Id);
        var hpTrail = Step(ref t.Hp, ref t.HpHold, hpFrac, now, dt);
        var spTrail = Step(ref t.Sp, ref t.SpHold, spFrac, now, dt);

        // The game greys its panel and centres this label over it.
        if (off)
        {
            var size = Hud.FitSize(OfflineText, TextSize * s, (SpX1 - HpX0) * s);
            Hud.Text(P((HpX0 + SpX1) / 2f, 0).X, P(0, mid).Y, OfflineText, size, Hud.Danger, a, 0);
            return;
        }

        var numCol = down ? Hud.Grey : low ? Hud.Danger : Hud.White;
        Stat(o, s, a, HpX0, HpX1, "HP", t.HpText.Get(m.Hp), hpFrac, hpTrail, Hud.HpBands, numCol);
        Stat(o, s, a, SpX0, SpX1, "SP", t.SpText.Get(m.Sp), spFrac, spTrail, Hud.SpBands, down ? Hud.Grey : Hud.White);
    }

    // Name tab on the plate's top edge in G.U.'s strip style: name left, level right in gold, EXP as a thin line under them.
    private void DrawTab(in Member m, Vector2 o, float s, float a, bool down, bool off)
    {
        Vector2 P(float x, float y) => o + new Vector2(x * s, y * s);
        var k = _config.NameScale;
        float x0 = Point, x1 = Point + TabW * k;
        var h = TabHeight - 1f;
        var tip = h / 2f;
        Span<Vector2> q = stackalloc Vector2[] { P(x0, h), P(x0 + TabSlant, 0), P(x1 - tip, 0), P(x1, tip), P(x1 - tip, h) };
        ChaosGate.Draw.Polygon(q, Hud.A(Hud.StripFill, a * 0.92f));
        ChaosGate.Draw.Polyline(q, Hud.A(Hud.Ink, a * 0.85f), 1f, closed: true);
        if (m.Self)
            ChaosGate.Draw.RectFilled(P(x0 + TabSlant + 1, 3), P(x0 + TabSlant + 3, h - 3), Hud.A(Hud.Gold, a));

        var size = 15f * k * s;
        var cy = P(0, h / 2f).Y;
        var lv = down ? "DOWN" : m.Level > 0 ? LevelText(m.Level) : "";
        var lw = lv.Length > 0 ? Hud.Measure(lv, size) : 0f;
        var name = m.Name.Length > 0 ? m.Name : "?";
        var nameSize = Hud.FitSize(name, size, (x1 - x0 - TabSlant - tip - 14) * s - lw - 8f * s);
        Hud.Text(P(x0 + TabSlant + 6, 0).X, cy, name, nameSize, down || off ? Hud.Grey : Hud.White, a);
        if (lv.Length > 0)
            Hud.Text(P(x1 - tip - 2, 0).X, cy, lv, size, down ? Hud.Danger : off ? Hud.Grey : Hud.Gold, a, 1);

        if (_config.ShowExp && m.HasExp)
        {
            var e0 = P(x0 + TabSlant, h - 2f);
            var e1 = P(x1 - tip - 1, h - 0.5f);
            ChaosGate.Draw.RectFilled(e0, e1, Hud.A(Hud.Slot, a));
            ChaosGate.Draw.RectFilled(e0, new Vector2(e0.X + (e1.X - e0.X) * Math.Clamp(m.Exp, 0f, 1f), e1.Y), Hud.A(Hud.Gold, a));
        }
    }

    // Icons sit above the name tab, left to right, wrapping upward.
    private void DrawBuffs(in Member m, Vector2 top, float s, float a)
    {
        var atlas = _portraits.Icons;
        if (atlas == null || m.Conditions == 0)
            return;
        var perLine = Math.Max(1, _config.IconsPerLine);
        var size = Icon * s;
        var n = 0;
        foreach (var (down, up) in IconPairs)
        {
            var bit = (m.Conditions >> down & 1) != 0 ? down : (m.Conditions >> up & 1) != 0 ? up : -1;
            if (bit < 0)
                continue;
            var col = n % perLine;
            var row = n / perLine;
            n++;
            var p = top + new Vector2((Point + col * (Icon + IconGap)) * s, -(row + 1) * IconLine * s);
            var u0 = new Vector2(bit % 4 * 32f / atlas.Width, bit / 4 * 32f / atlas.Height);
            var u1 = u0 + new Vector2(32f / atlas.Width, 32f / atlas.Height);
            ChaosGate.Draw.Image(atlas, p, p + new Vector2(size, size), u0, u1, new Vector4(1f, 1f, 1f, a));
            if (bit is >= 0x14 and <= 0x22 && _src.TimersOn && m.Timers != null)
            {
                var b0 = p + new Vector2(0, size + 1f * s);
                var fill = m.Timers[bit - 0x14] / 255f;
                ChaosGate.Draw.RectFilled(b0, b0 + new Vector2(size, IconBar * s), Hud.A(Hud.LostBands[1], a));
                ChaosGate.Draw.RectFilled(b0, b0 + new Vector2(size * fill, IconBar * s), Hud.A(Hud.TimerFill, a));
            }
        }
    }

    // "HP 3199" with the value right-aligned over its line, as on G.U.'s party plates.
    private void Stat(Vector2 o, float s, float a, float x0, float x1, string label, string value, float frac, float trail, Vector4[] bands, Vector4 numCol)
    {
        Vector2 P(float px, float py) => o + new Vector2(px * s, py * s);
        var size = TextSize * s;
        var cy = P(0, TextY).Y;
        Hud.Text(P(x0 + 10, 0).X, cy, label, size, Hud.White, a, bold: true);
        if (_config.ShowNumbers)
            Hud.Text(P(x1 - 4, 0).X, cy, value, size, numCol, a, 1, true);
        Hud.Line(P(x0, 0).X, P(x1, 0).X, P(0, LineY).Y, LineH * s, frac, trail, bands, a);
    }

    private Trails TrailsFor(ulong id)
    {
        if (!_trails.TryGetValue(id, out var t))
        {
            if (_trails.Count > 16)
                _trails.Clear();
            _trails[id] = t = new Trails();
        }
        return t;
    }

    // The trail waits briefly after a loss, then drains toward the current value.
    private static float Step(ref float trail, ref double hold, float frac, double now, float dt)
    {
        if (trail < 0f || frac >= trail)
        {
            trail = frac;
            hold = now + 0.6;
            return trail;
        }
        if (now >= hold)
            trail = Math.Max(frac, trail - dt * 0.6f);
        return trail;
    }

    private Vector2 TargetOrigin() => TargetSpot(_config, Ui.DisplaySize, TargetSize(), DefaultTop(_pingLine, _config.TargetScale));

    // Ping's default window: top right, 40 px in, theme padding 10, one Mono 18 line, item spacing 6, then its 36 px graph.
    internal const float PingTop = 40f, PingPadY = 10f, PingSpacingY = 6f, PingGraphH = 36f, PingFontSize = 18f, PingClearGap = 4f;

    // The UI size setting scales Ping's text line but not its padding or graph.
    private static float PingLine()
    {
        Ui.PushFont(Font.Mono, PingFontSize);
        try
        {
            var h = Ui.CalcTextSize("0").Y;
            return float.IsFinite(h) && h > 0f ? h : PingFontSize;
        }
        finally { Ui.PopFont(); }
    }

    /// <summary>Lowest default top that keeps a target-spot element and one icon row above it clear of Ping's default window.</summary>
    internal static float DefaultTop(float pingLine, float s) =>
        PingTop + 2f * PingPadY + pingLine + PingSpacingY + PingGraphH + PingClearGap + (TargetPlate.IconStep + CardPlate.TabIconLift) * s;

    /// <summary>Top-left of a target-spot element of this size: the dragged spot, or right-aligned at the default margin
    /// and no higher than top; kept on screen.</summary>
    internal static Vector2 TargetSpot(Config c, Vector2 display, Vector2 size, float top)
    {
        float x, y;
        if (c.TargetDragged())
        {
            x = c.TargetX / 100f * display.X;
            y = c.TargetY / 100f * display.Y;
        }
        else
        {
            x = display.X - MathF.Round(display.X * Config.TargetMarginX / 100f) - size.X;
            y = MathF.Max(MathF.Round(display.Y * Config.TargetMarginY / 100f), MathF.Ceiling(top));
        }
        // Rounded: ImGui truncates window positions, which would read as a drag.
        return new Vector2(MathF.Round(Math.Clamp(x, 0f, MathF.Max(0f, display.X - size.X))), MathF.Round(Math.Clamp(y, 0f, MathF.Max(0f, display.Y - size.Y))));
    }

    private Vector2 TargetSize() => new Vector2(TargetPlate.PlateW, TargetPlate.PlateH) * _config.TargetScale;

    private void DrawTarget(bool menuOpen, bool dragging)
    {
        TargetPlate.NameScale = _config.NameScale;
        var origin = TargetOrigin();
        if (menuOpen)
            origin = TargetDragHandle(origin, dragging);
        var prompts = _prompts.Count;
        var menuRows = _menu.Visible && _targetPatches.MenuHidden ? _menu.Count : 0;
        if (!_target.Visible && prompts == 0 && menuRows == 0)
            return;
        var s = _config.TargetScale;
        var atlas = _portraits.Icons;
        var above = _target.Visible && atlas != null ? TargetPlate.IconRows(_target.View.Conditions) * TargetPlate.IconStep * s : 0f;
        var h = _target.Visible ? TargetPlate.PlateH : -TargetPlate.StackGap;
        for (var i = 0; i < prompts; i++)
            h += TargetPlate.StackGap + TargetPlate.PromptHeight(_prompts.Items[i]);
        if (menuRows > 0)
        {
            h += TargetPlate.StackGap + TargetPlate.MenuHeight(menuRows);
            if (!menuOpen)
                origin.Y = MathF.Max(above, MathF.Min(origin.Y, Ui.DisplaySize.Y - h * s));
        }
        else if (!menuOpen)
            origin.Y = MathF.Max(origin.Y, MathF.Min(above, MathF.Max(0f, Ui.DisplaySize.Y - TargetPlate.PlateH * s)));
        var width = TargetPlate.PlateW * s;
        // Prompt strips lean toward the nearer screen edge.
        var right = origin.X + width / 2f > Ui.DisplaySize.X / 2f;
        var margin = new Vector2(6f);
        Ui.SetNextWindowPos(origin - margin - new Vector2(0, above), Cond.Always);
        Ui.SetNextWindowSize(new Vector2(width, h * s + above) + margin * 2f, Cond.Always);
        NoteStack(origin.Y - above, origin.Y + h * s);
        try
        {
            if (!BeginHost("###partyhud-target"))
                return;
            var o = origin;
            if (_target.Visible)
            {
                _plate.Draw(_target.View, o, s, _config.TargetOpacity, atlas);
                o.Y += (TargetPlate.PlateH + TargetPlate.StackGap) * s;
            }
            for (var i = 0; i < prompts; i++)
            {
                TargetPlate.DrawPrompt(_prompts.Items[i], o, s, _config.TargetOpacity, right);
                o.Y += (TargetPlate.PromptHeight(_prompts.Items[i]) + TargetPlate.StackGap) * s;
            }
            if (menuRows > 0)
                TargetPlate.DrawMenu(_menu, o, s, _config.TargetOpacity, right, _config.CardStyle);
        }
        finally
        {
            Ui.End();
        }
    }

    private void DrawCard()
    {
        var menu = _target.CardMenu && _targetPatches.CardMenuHidden;
        var prompt = _target.CardVisible && !_target.CardMenu && _targetPatches.CardHidden && (_targetPatches.InteractHidden || !_target.Interact);
        var verb = _target.Interact && _targetPatches.InteractHidden;
        var card = menu || prompt;
        if (!card && !verb)
            return;
        var d = Ui.DisplaySize;
        if (d.X <= 0 || d.Y <= 0)
            return;
        var style = _config.CardStyle;
        var s = _config.TargetScale;
        var margin = new Vector2(6f);
        if (!card)
        {
            var size = new Vector2(TargetPlate.PlateW, TargetPlate.StripH) * s;
            var spot = TargetSpot(_config, d, size, DefaultTop(_pingLine, s));
            var at = new Vector2(MathF.Round(spot.X), MathF.Round(spot.Y));
            Ui.SetNextWindowPos(at - margin, Cond.Always);
            Ui.SetNextWindowSize(size + margin * 2f, Cond.Always);
            NoteStack(at.Y, at.Y + size.Y);
            try
            {
                if (BeginHost("###partyhud-card"))
                    TargetPlate.DrawVerb(PromptSource.Interact, at, s, _config.TargetOpacity, at.X + size.X / 2f > d.X / 2f);
            }
            finally
            {
                Ui.End();
            }
            return;
        }
        var atlas = _portraits.Icons;
        var room = CardPlate.IconRoom(style, atlas != null ? TargetPlate.IconRows(_target.Card.Conditions) : 0) * s;
        var (left, width, height) = CardPlate.Footprint(style);
        // Same spot as the target plate: the card is the target plate for the player being faced.
        var t = TargetSpot(_config, d, new Vector2(width, height) * s, DefaultTop(_pingLine, s));
        var o = new Vector2(MathF.Round(t.X + left * s), MathF.Round(Math.Clamp(t.Y, room, MathF.Max(room, d.Y - height * s))));
        Ui.SetNextWindowPos(o - new Vector2(left * s, room) - margin, Cond.Always);
        Ui.SetNextWindowSize(new Vector2(width * s, height * s + room) + margin * 2f, Cond.Always);
        NoteStack(o.Y - room, o.Y + height * s);
        try
        {
            if (!BeginHost("###partyhud-card"))
                return;
            // The card stays while its rows are briefly unreadable; the game's menu returns if that lasts.
            var rows = menu && _cardMenu.Visible;
            _card.Draw(style, _target.Card, o, s, _config.TargetOpacity, atlas, verb && !menu, rows ? _cardMenu.Rows : null, _cardMenu.Enabled,
                _cardMenu.Cursor, _cardMenu.Alpha);
        }
        finally
        {
            Ui.End();
        }
    }

    private void DrawMarker(double now)
    {
        if (!_marker.Visible || _ctx.Game.TextInputOpen)
            return;
        var d = Ui.DisplaySize;
        if (d.X <= 0 || d.Y <= 0)
            return;
        var mode = MarkerMath.AspectMode(_marker.Widescreen, _aspect.Mode);
        var tip = MarkerMath.CanvasToWindow(_marker.Cx, _marker.Cy, d.X, d.Y, mode);
        if (!MarkerMath.InViewport(tip, d.X, d.Y, mode))
            return;
        MarkerMath.Viewport(d.X, d.Y, mode, out _, out _, out _, out var vh);
        var k = _config.MarkerScale * MathF.Max(0.5f, vh / 768f);
        tip.X = MathF.Round(tip.X);
        if (_config.MarkerBob)
            tip.Y -= MarkerArt.Bob(now) * k;
        var (light, dark) = MarkerArt.Colours(_marker.Kind, _config.MarkerByType);
        var size = new Vector2(MarkerArt.BaseW, MarkerArt.BaseH) * k;
        // The rim reaches about 4.5k below the tip.
        var pad = new Vector2(4f + 5f * k);
        Ui.SetNextWindowPos(tip - new Vector2(size.X / 2f, size.Y) - pad, Cond.Always);
        Ui.SetNextWindowSize(size + pad * 2f, Cond.Always);
        try
        {
            if (!BeginHost("###partyhud-marker", WindowFlags.NoNav))
                return;
            MarkerArt.Draw(tip, k, light, dark, _marker.Alpha);
        }
        finally
        {
            Ui.End();
        }
    }

    private Vector2 TargetDragHandle(Vector2 origin, bool dragging)
    {
        var size = TargetSize();
        if (!dragging || Vector2.DistanceSquared(origin, _targetLastOrigin) > 0.25f)
            Ui.SetNextWindowPos(origin, Cond.Always);
        Ui.SetNextWindowSize(size, Cond.Always);
        try
        {
            if (Ui.Begin("###partyhud-target-drag", WindowFlags.NoDecoration | WindowFlags.NoBackground | WindowFlags.NoSavedSettings
                                                     | WindowFlags.NoFocusOnAppearing | WindowFlags.NoNav))
            {
                var p = Ui.WindowPos;
                var d = Ui.DisplaySize;
                if (dragging && Vector2.DistanceSquared(p, origin) > 0.25f && d.X > 0 && d.Y > 0)
                {
                    _config.TargetX = Math.Clamp(p.X / d.X * 100f, 0f, 100f);
                    _config.TargetY = Math.Clamp(p.Y / d.Y * 100f, 0f, 100f);
                    _config.TargetMoved = true;
                    origin = p;
                    QueueSave();
                }
                _targetLastOrigin = origin;
                _targetDragging = Ui.IsWindowHovered() && Input.MouseButtonHeld();
                ChaosGate.Draw.Rect(p, p + size, Colors.Accent, 4f, 1.5f, true);
                if (!_target.Visible)
                    ChaosGate.Draw.Text(p + new Vector2(8f, 6f), Colors.Accent, "Target plate: drag to move", Font.Body, 0f, true);
            }
        }
        finally
        {
            Ui.End();
        }
        return origin;
    }

    // One row taller than its content while empty, so the drag frame has room for its caption.
    private Vector2 ListSize(int rows) => new Vector2(TargetPlate.PlateW, TargetPlate.MenuHeight(Math.Max(rows, 2))) * _config.TargetScale;

    private void NoteStack(float top, float bottom)
    {
        _stackTop = float.IsNaN(_stackTop) ? top : MathF.Min(_stackTop, top);
        _stackBottom = float.IsNaN(_stackBottom) ? bottom : MathF.Max(_stackBottom, bottom);
    }

    /// <summary>Top-left of the target list: the dragged spot, or under what the target spot drew (above it when there is no
    /// room below). With nothing drawn, top and bottom are those of the plate at <paramref name="plate"/>.</summary>
    internal static Vector2 ListSpot(Config c, Vector2 display, Vector2 size, Vector2 plate, float top = float.NaN, float bottom = float.NaN)
    {
        float x, y;
        if (c.ListMoved)
        {
            x = c.ListX / 100f * display.X;
            y = c.ListY / 100f * display.Y;
        }
        else
        {
            var s = c.TargetScale;
            if (float.IsNaN(top) || float.IsNaN(bottom))
            {
                top = plate.Y;
                bottom = plate.Y + TargetPlate.PlateH * s;
            }
            x = plate.X;
            y = bottom + TargetPlate.StackGap * s;
            if (y + size.Y > display.Y)
                y = top - TargetPlate.StackGap * s - size.Y;
        }
        return new Vector2(MathF.Round(Math.Clamp(x, 0f, MathF.Max(0f, display.X - size.X))), MathF.Round(Math.Clamp(y, 0f, MathF.Max(0f, display.Y - size.Y))));
    }

    private void DrawTargetList(bool menuOpen, bool dragging)
    {
        var size = ListSize(_list.Visible ? _list.Count : 0);
        var origin = ListSpot(_config, Ui.DisplaySize, size, TargetOrigin(), _stackTop, _stackBottom);
        if (menuOpen)
            origin = ListDragHandle(origin, size, dragging);
        if (!_list.Visible || !_listSite.Hidden)
            return;
        var margin = new Vector2(6f);
        Ui.SetNextWindowPos(origin - margin, Cond.Always);
        Ui.SetNextWindowSize(size + margin * 2f, Cond.Always);
        try
        {
            if (!BeginHost("###partyhud-targetlist"))
                return;
            TargetPlate.DrawList(_list, origin, _config.TargetScale, _config.TargetOpacity, _config.CardStyle);
        }
        finally
        {
            Ui.End();
        }
    }

    private Vector2 ListDragHandle(Vector2 origin, Vector2 size, bool dragging)
    {
        if (!dragging || Vector2.DistanceSquared(origin, _listLastOrigin) > 0.25f)
            Ui.SetNextWindowPos(origin, Cond.Always);
        Ui.SetNextWindowSize(size, Cond.Always);
        try
        {
            if (Ui.Begin("###partyhud-targetlist-drag", WindowFlags.NoDecoration | WindowFlags.NoBackground | WindowFlags.NoSavedSettings
                                                         | WindowFlags.NoFocusOnAppearing | WindowFlags.NoNav))
            {
                var p = Ui.WindowPos;
                var d = Ui.DisplaySize;
                if (dragging && Vector2.DistanceSquared(p, origin) > 0.25f && d.X > 0 && d.Y > 0)
                {
                    _config.ListX = Math.Clamp(p.X / d.X * 100f, 0f, 100f);
                    _config.ListY = Math.Clamp(p.Y / d.Y * 100f, 0f, 100f);
                    _config.ListMoved = true;
                    origin = p;
                    QueueSave();
                }
                _listLastOrigin = origin;
                _listDragging = Ui.IsWindowHovered() && Input.MouseButtonHeld();
                ChaosGate.Draw.Rect(p, p + size, Colors.Accent, 4f, 1.5f, true);
                if (!_list.Visible)
                    ChaosGate.Draw.Text(p + new Vector2(8f, 6f), Colors.Accent, "Target list: drag to move", Font.Body, 0f, true);
            }
        }
        finally
        {
            Ui.End();
        }
        return origin;
    }

    public void DrawSettings()
    {
        var c = _config;
        var changed = false;
        Problem(_layout.Status, _layout.Warn);
        Problem(_src.Status, _src.Warn);
        Ui.SeparatorText("Party plates");
        var enabled = c.Enabled;
        if (Ui.Checkbox("Enabled", ref enabled)) { c.Enabled = enabled; changed = true; }
        var hide = c.HideGamePanel;
        if (Ui.Checkbox("Hide game party panel", ref hide)) { c.HideGamePanel = hide; changed = true; }
        if (c.HideGamePanel && KeepPanelForBuffs())
            Ui.TextColored(Colors.Warn, "The game's party panel stays on to show buffs and debuffs.");
        Problem(_panel.Status, _panel.Warn);
        Problem(_portraits.Status, _portraits.Warn);
        var v = c.Scale;
        if (Ui.SliderFloat("Size", ref v, 0.6f, 4f)) { c.Scale = v; changed = true; }
        v = c.Opacity;
        if (Ui.SliderFloat("Opacity", ref v, 0.2f, 1.0f)) { c.Opacity = v; changed = true; }
        var b = c.Horizontal;
        if (Ui.Checkbox("Side by side", ref b)) { c.Horizontal = b; changed = true; }
        Ui.BeginDisabled(!c.Horizontal);
        var lift = c.SkillListLift;
        if (Ui.SliderFloat("Raise skill list", ref lift, 0f, 80f, "%.0f")) { c.SkillListLift = MathF.Round(lift); changed = true; }
        Ui.EndDisabled();
        Tip("Moves the game's skill list up, clear of side-by-side plates.", !c.Horizontal);
        if (c.Horizontal)
            Problem(_skills.Status, _skills.Warn);
        b = c.SelfFirst;
        if (Ui.Checkbox("Your row first", ref b)) { c.SelfFirst = b; changed = true; }
        b = c.ShowNumbers;
        if (Ui.Checkbox("HP and SP numbers", ref b)) { c.ShowNumbers = b; changed = true; }
        b = c.ShowPortraits;
        if (Ui.Checkbox("Portraits", ref b)) { c.ShowPortraits = b; changed = true; }
        v = c.PortraitEyeLine;
        if (Ui.SliderFloat("Eye line", ref v, 0.2f, 0.8f)) { c.PortraitEyeLine = v; changed = true; }
        Tip("Height of the face crop in the portrait.");
        v = c.PortraitZoom;
        if (Ui.SliderFloat("Portrait zoom", ref v, 0.6f, 2f, "%.2f")) { c.PortraitZoom = v; changed = true; }
        Tip("Lower shows more of the face, higher shows it closer.");
        b = c.ShowNames;
        if (Ui.Checkbox("Name tabs", ref b)) { c.ShowNames = b; changed = true; }
        Tip("Name, level and EXP.");
        v = c.NameScale;
        if (Ui.SliderFloat("Name size", ref v, 1f, 1.3f, "%.2f")) { c.NameScale = v; changed = true; }
        Tip("Party and target names.");
        Ui.BeginDisabled(!c.ShowNames);
        b = c.ShowExp;
        if (Ui.Checkbox("EXP bar", ref b)) { c.ShowExp = b; changed = true; }
        Ui.EndDisabled();
        Tip("Shows in the name tab, so it needs name tabs on.", !c.ShowNames);
        b = c.ShowBuffs;
        if (Ui.Checkbox("Buffs and debuffs", ref b)) { c.ShowBuffs = b; changed = true; }
        var ipl = c.IconsPerLine;
        if (Ui.SliderInt("Icons per line", ref ipl, 3, 14)) { c.IconsPerLine = ipl; changed = true; }
        b = c.HideWhileChatOpen;
        if (Ui.Checkbox("Hide while chatting", ref b)) { c.HideWhileChatOpen = b; changed = true; }
        if (Ui.Button("Reset position")) { c.X = 1.5f; c.Y = 90f; changed = true; }

        Ui.SeparatorText("Text");
        var ti = c.TextColour;
        if (Ui.Combo("Colour##text", ref ti, TextColours)) { c.TextColour = ti; changed = true; }
        if (Ui.IsItemHovered())
            Ui.SetTooltip("Auto turns the text dark on light plates.");
        ti = c.TextEdge;
        if (Ui.Combo("Edge##text", ref ti, TextEdges)) { c.TextEdge = ti; changed = true; }
        var pf = (int)c.Plates;
        if (Ui.Combo("Plates", ref pf, PlateFills)) { c.Plates = (PlateFill)pf; changed = true; }
        Tip("Fill with the ChaosGate theme linked. Auto darkens strong colours so white text stays readable.");

        Ui.SeparatorText("Target plate");
        b = c.TargetEnabled;
        if (Ui.Checkbox("Enabled##target", ref b)) { c.TargetEnabled = b; changed = true; }
        b = c.TargetHideGame;
        if (Ui.Checkbox("Hide game target windows", ref b)) { c.TargetHideGame = b; changed = true; }
        Tip("Target window, prompts and the skill target list.");
        Problem(_targetPatches.Status, _targetPatches.Warn);
        v = c.TargetScale;
        if (Ui.SliderFloat("Size##target", ref v, 0.6f, 4f)) { c.TargetScale = v; changed = true; }
        v = c.TargetOpacity;
        if (Ui.SliderFloat("Opacity##target", ref v, 0.2f, 1.0f)) { c.TargetOpacity = v; changed = true; }
        var cs = (int)c.CardStyle;
        if (Ui.Combo("Card style", ref cs, CardStyles)) { c.CardStyle = (CardStyle)cs; changed = true; }
        Tip("The card of a player you face in town.");
        Problem(_targetPatches.CardStatus, _targetPatches.CardWarn);
        Problem(_cardMenu.Status, _cardMenu.Warn);
        Problem(_list.Status, _list.Warn);
        Problem(_listSite.Status, _listSite.Warn);
        if (Ui.Button("Reset position##target")) { c.TargetX = Config.TargetDefaultX; c.TargetY = Config.TargetDefaultY; c.TargetMoved = false; changed = true; }
        Ui.SameLine();
        if (Ui.Button("Reset target list position")) { c.ListMoved = false; changed = true; }

        Ui.SeparatorText("Target marker");
        b = c.MarkerEnabled;
        if (Ui.Checkbox("Enabled##marker", ref b)) { c.MarkerEnabled = b; changed = true; }
        b = c.MarkerByType;
        if (Ui.Checkbox("Colour by type", ref b)) { c.MarkerByType = b; changed = true; }
        Tip("Players blue, enemies red, NPCs, shops and objects gold. When off, every marker is teal.");
        v = c.MarkerScale;
        if (Ui.SliderFloat("Size##marker", ref v, 0.6f, 2.0f)) { c.MarkerScale = v; changed = true; }
        b = c.MarkerBob;
        if (Ui.Checkbox("Bob", ref b)) { c.MarkerBob = b; changed = true; }
        b = c.MarkerHideCursor;
        if (Ui.Checkbox("Hide game cursor", ref b)) { c.MarkerHideCursor = b; changed = true; }
        Tip("The game's target cursor in fields.");
        Problem(_targetPatches.CursorStatus, _targetPatches.CursorWarn);
        Problem(_markerSigs.Status, _markerSigs.Warn);

        if (Ui.CollapsingHeader("Diagnostics"))
        {
            b = c.DiagnosticWindow;
            if (Ui.Checkbox("Readout window", ref b)) { c.DiagnosticWindow = b; changed = true; }
            if (Ui.SmallButton("Re-arm")) _src.Rearm();
            Ui.TextDisabled(_link.Linked ? $"colour: Interface Link ({_link.Colour})" : "colour: own");
            Ui.TextDisabled($"party panel: {_panel.Status}");
            Ui.TextDisabled($"skill list: {_skills.Status}");
            Ui.TextDisabled($"target windows: {_targetPatches.Status}");
            Ui.TextDisabled($"town player menu: {(_targetPatches.CardMenuHidden ? "drawn by Custom HUD" : "game's own")}");
            Ui.TextDisabled($"cursor: {_targetPatches.CursorStatus}");
            Ui.TextDisabled($"target list: {(_list.Warn ? _list.Status : _listSite.Hidden ? "drawn by Custom HUD" : "game's own")}");
            Ui.TextDisabled($"town targets: {_markerSigs.Status}");
        }
        if (changed)
            QueueSave();
    }

    // Failures show here; the normal shown/hidden states stay in Diagnostics.
    private static void Problem(string status, bool warn)
    {
        if (warn)
            Ui.TextColored(Colors.Warn, status);
    }

    // IsItemHovered is false over a disabled item, so its rect is tested instead.
    private static void Tip(string text, bool disabled = false)
    {
        if (Ui.IsItemHovered() || (disabled && Ui.IsWindowHovered() && Inside(Ui.MousePos, Ui.ItemRectMin, Ui.ItemRectMax)))
            Ui.SetTooltip(text);
    }

    private static bool Inside(Vector2 p, Vector2 min, Vector2 max) => p.X >= min.X && p.Y >= min.Y && p.X < max.X && p.Y < max.Y;

    private string CardMenuRows() =>
        string.Join(", ", _cardMenu.Rows.Select((r, i) => _cardMenu.Enabled[i] ? r : r + " (grey)"));

    private void DrawDiagnostics()
    {
        var open = true;
        Ui.SetNextWindowSize(new Vector2(420f, 220f), Cond.FirstUseEver);
        try
        {
            if (Ui.Begin("Custom HUD readout###partyhud-diag", ref open))
            {
                Ui.Text($"source: {_src.Status}");
                Ui.Text($"H=0x{_src.H:X} live={_src.Live} list={_src.RawCount}");
                Ui.Text($"portraits: {_portraits.Status}");
                var t = _target.View;
                Ui.Text(_target.Visible ? $"target: {t.Kind} {t.Name} HP {(t.MaxHp >= NumberText.MaskFrom ? NumberText.Mask(t.Hp) + "/" + NumberText.Mask(t.MaxHp) : t.Hp + "/" + t.MaxHp)} SP {t.Sp}/{t.MaxSp} cond {t.Conditions:X} alpha {t.Alpha:0.00}"
                    : $"target: none (ok={_target.Ok})");
                if (_target.Interact)
                    Ui.Text("prompt: Interact");
                var cv = _target.Card;
                if (_target.CardVisible)
                    Ui.Text($"card: {cv.Name} HP {cv.Hp}/{cv.MaxHp} SP {cv.Sp}/{cv.MaxSp} cond {cv.Conditions:X} scale {_hudScale:0.00}");
                if (_target.CardMenu)
                    Ui.Text(_cardMenu.Visible ? $"card menu: {CardMenuRows()}; cursor {_cardMenu.Cursor} alpha {_cardMenu.Alpha:0.00}{(_cardMenu.IdMismatch ? " id differs" : "")}"
                        : $"card menu: rows not read (ok={_cardMenu.Ok})");
                Ui.Text(_marker.Visible ? $"marker: {_marker.Kind} canvas {_marker.Cx:0.0},{_marker.Cy:0.0} aspect {MarkerMath.AspectMode(_marker.Widescreen, _aspect.Mode)} crown {(float.IsFinite(_marker.Crown) ? _marker.Crown.ToString("0.0") : "shared")}"
                    : $"marker: none ({_marker.Kind}, ok={_marker.Ok})");
                if (_list.Visible)
                    Ui.Text($"target list: {string.Join(", ", _list.Rows.Take(_list.Count))}; cursor {_list.Cursor} alpha {_list.Alpha:0.00}/{_list.TextAlpha:0.00}");
                else if (_list.Warn)
                    Ui.Text(_list.Status);
                for (var i = 0; i < _prompts.Count; i++)
                    Ui.Text($"prompt: {_prompts.Items[i].Label} {_prompts.Items[i].Verb} alpha {_prompts.Items[i].Alpha:0.00}");
                for (var i = 0; i < _src.Count; i++)
                {
                    var m = _src.Members[i];
                    Ui.Text($"{i}: {m.Name} self={m.Self}{(m.Offline ? " disconnected" : "")} HP {m.Hp}/{m.MaxHp} SP {m.Sp}/{m.MaxSp} Lv {m.Level} exp {m.Exp:0.00} face {m.Face} cond {m.Conditions:X}");
                }
            }
        }
        finally
        {
            Ui.End();
        }
        if (!open)
        {
            _config.DiagnosticWindow = false;
            QueueSave();
        }
    }
}
