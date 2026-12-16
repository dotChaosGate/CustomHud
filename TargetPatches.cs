using ChaosGate;

namespace PartyHud;

/// <summary>Switches the game's own target window, town player card and its menu, and interaction prompts off while the plates run.</summary>
internal sealed class TargetPatches : IDisposable
{
    // Target window wrapper 0x1407F5370: void, every caller ignores rax, so a ret at entry skips only the drawing.
    private const string WindowSig = "?? 41 57 41 56 56 57 53 48 81 EC A8 00 00 00 48 8D AC 24 80 00 00 00 0F 29 75 10 48 C7 45 08 FE FF FF FF 44 89 CF 4C 89 C6 48 89 D3 49 89 CE";
    // Window body 0x1407F5520, the expected target of the card call.
    private const string BodySig = "55 41 57 41 56 41 55 41 54 56 57 53 48 81 EC ?? ?? 00 00 48 8D AC 24 80 00 00 00 44 0F 29 85 ?? ?? 00 00 0F 29 BD ?? ?? 00 00 0F 29 B5 ?? ?? 00 00 48 C7 85 ?? ?? 00 00 FE FF FF FF 45 89 CE 4D 89 C5 49 89 D4 48 89 8D ?? ?? 00 00 0F B6 5A 3B 80 FB 06 0F 92 C0 22 42 3A";
    // Card body call at match + 40 (0x1406EF6A0) in player_interaction, followed by a nop at +5. The ": Interact" prompt stays.
    // disp32@2 is the HUD-up byte.
    internal const string CardSig = "80 BB ?? ?? ?? ?? 00 75 ?? 48 8D 87 ?? ?? ?? ?? 48 89 44 24 20 48 8D 95 ?? ?? ?? ?? 48 89 F9 49 89 F0 41 B9 80 00 00 00 E8 ?? ?? ?? ?? 90";
    // Talk card 0x1406FA710: void, called only by the shop and NPC prompts.
    private const string TalkSig = "?? 41 57 41 56 41 55 41 54 56 57 53 48 81 EC 38 01 00 00 48 8D AC 24 80 00 00 00 0F 29 B5 A0 00 00 00 48 C7 85 98 00 00 00 FE FF FF FF 4C 89 CE 4C 89 C7 0F 28 F1 89 CB";
    // Chaos Gate card 0x140688AE0: void; also its banner over the warp menu. The bool gate 0x140397650 is never patched.
    private const string GateSig = "?? 41 57 41 56 41 55 41 54 56 57 53 48 81 EC 18 01 00 00 48 8D AC 24 80 00 00 00 48 C7 85 90 00 00 00 FE FF FF FF 4C 89 C6 48 89 D3 48 89 CF";
    // player_interaction prompt state: "(button)" via 0x1407EA370 into a local draw list, then ": Interact" via
    // 0x140703D40 with a borrowed .rdata string. Neither result is used and a nop follows each call.
    private const string GlyphCallSig = "0F B6 87 ?? ?? ?? ?? 8D 14 40 44 8B 83 ?? ?? ?? ?? 4C 8D 75 C0 4C 89 F1 41 B9 02 00 00 00 E8 ?? ?? ?? ?? 90";
    private const string TextCallSig = "48 8D 05 ?? ?? ?? ?? 48 89 44 24 28 C7 44 24 38 80 80 80 00 48 C7 44 24 30 0A 00 00 00 C7 44 24 20 00 00 28 43 F3 0F 10 1D ?? ?? ?? ?? 48 89 F9 48 89 F2 41 B8 80 00 00 00 E8 ?? ?? ?? ?? 90";
    private const string GlyphFnSig = "41 57 41 56 41 55 41 54 56 57 55 53 48 81 EC 88 00 00 00 0F 29 74 24 70 44 89 C0 89 D7 41 83 F9 02 BA 18 00 00 00 41 B8 30 00 00 00";
    private const string TextFnSig = "55 56 57 53 48 81 EC D8 00 00 00 48 8D AC 24 80 00 00 00 0F 29 75 40 48 C7 45 38 FE FF FF FF 0F 28 F3 44 89 C3 48 89 D6 48 89 CF 41 B8 00 20 00 00 BA 08 00 00 00";
    // Screen-space target cursor 0x1407F7820 (field brackets and centre mark): void, a nop follows every call.
    private const string CursorSig = "?? 41 57 41 56 41 55 41 54 56 57 53 48 81 EC 88 01 00 00 48 8D AC 24 80 00 00 00 44 0F 29 8D F0 00 00 00 44 0F 29 85 E0 00 00 00 0F 29 BD D0 00 00 00 0F 29 B5 C0 00 00 00 48 C7 85 B8 00 00 00 FE FF FF FF 0F 28 F3";
    // The glyph jmp sits on the call; the mov before it straddles an 8-byte block.
    private const int CardCallOffset = 40, GlyphJumpOffset = 30, GlyphCallOffset = 30, TextCallOffset = 57;
    // player_interaction menu state (0x1406EF99B..0x1406EFB4B): row labels, cursor flush, card body, frame flush. Each call is
    // void with a nop after it. The cursor builder call 0x1406EF9B8 must keep running: it owns the H+0x37E8 block and its list.
    internal const string MenuTextCallSig = "80 7C 05 ?? FF 0F 10 4C 05 ?? B8 80 80 80 FF 41 0F 44 C6 89 44 24 38 0F 11 4C 24 28 F3 0F 11 44 24 20 48 89 F9 48 89 F2 41 89 D8 0F 28 DE E8 ?? ?? ?? ?? 90";
    internal const string MenuCursorFlushSig = "48 8B 8D ?? ?? ?? ?? 48 8B 95 ?? ?? ?? ?? C7 44 24 20 00 00 80 3F 49 89 F8 49 89 F1 E8 ?? ?? ?? ?? 90 48 8D 87 ?? ?? ?? ?? 48 89 44 24 20";
    internal const string MenuBodyCallSig = "48 8D 87 ?? ?? ?? ?? 48 89 44 24 20 48 8D 95 ?? ?? ?? ?? 48 89 F9 49 89 F0 41 B9 80 00 00 00 E8 ?? ?? ?? ?? 90 48 8D 8D ?? ?? ?? ?? 41 B9 ?? ?? ?? ?? 31 D2 E8";
    // Anchored on the frame's conversion call: the same flush shape also sits twice in 0x1406BAB60.
    internal const string MenuFrameFlushSig = "48 8D 95 ?? ?? ?? ?? E8 ?? ?? ?? ?? 90 48 8B 8D ?? ?? ?? ?? 48 8B 95 ?? ?? ?? ?? C7 44 24 20 00 00 80 3F 49 89 F8 49 89 F1 E8 ?? ?? ?? ?? 90";
    // Flush wrapper 0x1407F2BE0 (empty-list exit, transform setup, tail call to the sprite flush), the target of both flush calls.
    internal const string FlushWrapFnSig = "41 57 41 56 56 57 55 53 48 83 EC 68 0F 29 74 24 50 48 85 D2 0F 84 ?? ?? ?? ?? 4C 89 CE 4C 89 C7 48 89 D3 49 89 CE";
    internal const int MenuTextCallOffset = 46, MenuCursorFlushOffset = 28, MenuBodyCallOffset = 31, MenuFrameFlushOffset = 41;

    private static readonly (string Id, string Sig, int Call, string CalleeId, string CalleeSig)[] MenuParts =
    {
        ("partyhud-cardmenu-text", MenuTextCallSig, MenuTextCallOffset, "partyhud-textfn", TextFnSig),
        ("partyhud-cardmenu-cursor", MenuCursorFlushSig, MenuCursorFlushOffset, "partyhud-flushwrapfn", FlushWrapFnSig),
        ("partyhud-cardmenu-body", MenuBodyCallSig, MenuBodyCallOffset, "partyhud-targetbody", BodySig),
        ("partyhud-cardmenu-frame", MenuFrameFlushSig, MenuFrameFlushOffset, "partyhud-flushwrapfn", FlushWrapFnSig),
    };
    private static readonly byte[] Push = { 0x55 }, Ret = { 0xC3 };

    // One patch, or a group that is applied, undone and given back as a whole.
    private sealed class Site
    {
        public readonly string Name;
        private readonly List<CodePatch> _patches = new();
        public bool Failed;
        public bool Wanted;
        public Site(string name) => Name = name;
        public double RetryAt;
        public bool Applied => _patches.Count > 0;
        // Some patch could not be restored; the site counts as neither hidden nor free until it is.
        public bool Stuck { get; private set; }
        public bool Active
        {
            get
            {
                if (Stuck)
                    return false;
                foreach (var p in _patches)
                    if (!p.Active)
                        return false;
                return _patches.Count > 0;
            }
        }
        // A listed site is hidden or being given back; either way nothing new is applied over it.
        public bool Done => Applied || Failed;
        public void Add(CodePatch p) => _patches.Add(p);

        public void Restore()
        {
            foreach (var p in _patches)
                p.Dispose();
            _patches.RemoveAll(static p => !p.Active);
            Stuck = _patches.Count > 0;
        }
    }

    private readonly PluginContext _ctx;
    private readonly PatchWatchdog _watch;
    private readonly Site _window = new("target window"), _card = new("town player card"), _talk = new("shop and NPC prompts"), _gate = new("Chaos Gate prompt");
    private readonly Site _glyph = new("Interact button"), _text = new("Interact text"), _cursor = new("target cursor"), _menu = new("Chaos Gate menu");
    private readonly Site _cardMenu = new("town player menu");
    private readonly Site[] _all;
    private double _nextTry;
    private bool _anyChange = true;
    private int _wanted = -1;

    public string Status { get; private set; } = "game windows shown";
    public string CursorStatus { get; private set; } = "game cursor shown";
    public bool Warn { get; private set; }
    public bool CursorWarn => _cursor.Failed;
    public bool WindowHidden => _window.Active;
    public bool MenuHidden => _menu.Active;
    public bool CardHidden => _card.Active;
    public bool InteractHidden => _glyph.Active && _text.Active;
    public bool CardMenuHidden => _cardMenu.Active;
    public string CardStatus { get; private set; } = "";
    public bool CardWarn => CardStatus.Length > 0;

    public TargetPatches(PluginContext ctx, PatchWatchdog watch)
    {
        _ctx = ctx;
        _watch = watch;
        _all = new[] { _window, _card, _glyph, _text, _talk, _gate, _menu, _cardMenu, _cursor };
    }

    /// <summary>cardMenuClosed: the town player menu is not open, so its four sites can change without a half-drawn frame.</summary>
    public void Update(bool hideTarget, bool hideTalk, bool hideGate, bool hideCursor, bool hideMenu, bool hideCardMenu, bool cardMenuClosed)
    {
        foreach (var s in _all)
            if (s.Applied && !s.Active && TryRestore(s))
            {
                // Undone by the watchdog, or one part of a group was; wait for the next clean stretch.
                _nextTry = Math.Max(_nextTry, _ctx.Game.Time + 1.0);
                _anyChange = true;
            }
        // The card and its Interact line go together: the game's card stays when the line cannot be hidden.
        var pairFailed = _glyph.Failed || _text.Failed;
        _anyChange |= Release(_window, !hideTarget) | Release(_card, !hideTarget || pairFailed) | Release(_glyph, !hideTarget) | Release(_text, !hideTarget)
                      | Release(_talk, !hideTalk) | Release(_gate, !hideGate) | Release(_menu, !hideMenu) | Release(_cardMenu, !hideCardMenu)
                      | Release(_cursor, !hideCursor);
        // The Interact button and text go together: the button only over a hidden text, neither if one cannot be hidden.
        var pair = hideTarget && !pairFailed;
        _window.Wanted = hideTarget;
        _card.Wanted = pair;
        // Each half of the Interact pair is given up when the other one fails.
        _text.Wanted = hideTarget && !_glyph.Failed;
        _glyph.Wanted = hideTarget && !_text.Failed;
        _talk.Wanted = hideTalk;
        _gate.Wanted = hideGate;
        _menu.Wanted = hideMenu;
        _cardMenu.Wanted = hideCardMenu;
        var wanted = 0;
        for (var i = 0; i < _all.Length; i++)
            if (_all[i].Wanted)
                wanted |= 1 << i;
        _anyChange |= wanted != _wanted;
        _wanted = wanted;
        if (hideTarget && (!pair || !_text.Applied))
            _anyChange |= Drop(_glyph) | (!pair && Drop(_text));
        // The game's card is skipped only behind a hidden Interact line, or nothing would draw the card.
        if (_card.Applied && !(_text.Active && _glyph.Active))
            _anyChange |= Drop(_card);
        var pending = (hideTarget && !_window.Done) || (pair && !_card.Done) || (pair && (!_text.Done || !_glyph.Done)) || (hideTalk && !_talk.Done) || (hideGate && !_gate.Done)
                      || (hideCursor && !_cursor.Done) || (hideMenu && !_menu.Done) || (hideCardMenu && cardMenuClosed && !_cardMenu.Done);
        if (pending && _ctx.Game.Time >= _nextTry)
        {
            _nextTry = _ctx.Game.Time + 5.0;
            var mem = _ctx.Memory;
            if (mem.Available)
            {
                if (hideTarget && !_window.Done)
                    HideEntry(mem, _window, "partyhud-targetwindow", WindowSig);
                if (pair && !_text.Done)
                    HideCall(mem, _text, "partyhud-interacttext", TextCallSig, TextCallOffset, TextCallOffset, "partyhud-textfn", TextFnSig);
                if (pair && _text.Active && !_glyph.Done)
                    HideCall(mem, _glyph, "partyhud-interactglyph", GlyphCallSig, GlyphJumpOffset, GlyphCallOffset, "partyhud-glyphfn", GlyphFnSig);
                if (_glyph.Failed)
                    Drop(_text);
                if (pair && _text.Active && _glyph.Active && !_card.Done)
                    HideCall(mem, _card, "partyhud-cardcall", CardSig, CardCallOffset, CardCallOffset, "partyhud-targetbody", BodySig);
                if (hideTalk && !_talk.Done)
                    HideEntry(mem, _talk, "partyhud-talkcard", TalkSig);
                if (hideGate && !_gate.Done)
                    HideEntry(mem, _gate, "partyhud-gatecard", GateSig);
                if (hideCursor && !_cursor.Done)
                    HideEntry(mem, _cursor, "partyhud-targetcursor", CursorSig);
                if (hideMenu && !_menu.Done)
                    HideMenu(mem);
                if (hideCardMenu && cardMenuClosed && !_cardMenu.Done)
                    HideCardMenu(mem);
                _anyChange = true;
            }
        }
        if (_anyChange)
        {
            _anyChange = false;
            Status = Summary();
            CursorStatus = _cursor.Active ? "game cursor hidden" : _cursor.Failed ? "game cursor could not be hidden" : "game cursor shown";
            CardStatus = hideTarget && pairFailed ? "The game's Interact prompt could not be hidden, so the game's town player card shows instead."
                : _card.Failed && _cardMenu.Failed ? "The game's town player card and menu could not be hidden, so they show instead."
                : _card.Failed ? "The game's town player card could not be hidden, so it shows instead."
                : _cardMenu.Failed ? "The game's town player menu could not be hidden, so it shows instead."
                : "";
        }
    }

    // Counts only the parts that should be hidden now; the cursor has its own status.
    private string Summary()
    {
        var wanted = 0;
        var hidden = 0;
        var failed = 0;
        foreach (var s in _all)
        {
            if (s == _cursor || !s.Wanted)
                continue;
            wanted++;
            if (s.Active)
                hidden++;
            else if (s.Failed)
                failed++;
        }
        Warn = failed > 0;
        return hidden == 0 && failed == 0 ? "game windows shown"
            : failed == 0 ? $"{hidden} of {wanted} game parts hidden"
            : $"{hidden} of {wanted} game parts hidden, {failed} could not be";
    }

    // Restores a site when it should be shown; true when something changed.
    private bool Release(Site s, bool show)
    {
        if (!show)
            return false;
        var changed = s.Applied || s.Failed;
        if (s.Applied && TryRestore(s) && !s.Applied)
            _ctx.Log.Info($"game {s.Name} restored");
        s.Failed = false;
        return changed;
    }

    // Restores a site, at most once a second while a patch refuses to go; true when it tried.
    private bool TryRestore(Site s)
    {
        if (s.Stuck && _ctx.Game.Time < s.RetryAt)
            return false;
        s.Restore();
        if (s.Stuck)
            s.RetryAt = _ctx.Game.Time + 1.0;
        return true;
    }

    // Gives a site back without clearing its failure; true when something changed.
    private bool Drop(Site s)
    {
        if (!s.Applied || !TryRestore(s))
            return false;
        if (!s.Applied)
            _ctx.Log.Info($"game {s.Name} restored");
        return true;
    }

    private void HideEntry(GameMemory mem, Site s, string id, string sig)
    {
        var addr = mem.Resolve(id, sig);
        if (addr == 0)
        {
            Fail(s, $"{s.Name}: signature not found");
            return;
        }
        if (!mem.Read<byte>(addr, out var first))
            return;
        if (first == Ret[0])
        {
            Fail(s, $"game {s.Name} already switched off by another tool (0x{addr:X})");
            return;
        }
        var patch = mem.PatchCode(addr, Push, Ret);
        if (patch == null)
        {
            Fail(s, $"could not switch the game {s.Name} off (byte 0x{first:X2})");
            return;
        }
        s.Add(patch);
        _watch.Track(patch);
        _ctx.Log.Info($"game {s.Name} hidden (0x{addr:X})");
    }

    // A 2-byte jmp at match + jumpAt onto the nop after the call at match + callAt, once the call is checked to reach
    // the function its own signature finds.
    private void HideCall(GameMemory mem, Site s, string id, string sig, int jumpAt, int callAt, string calleeId, string calleeSig)
    {
        var match = mem.Resolve(id, sig);
        var callee = mem.Resolve(calleeId, calleeSig);
        if (match == 0 || callee == 0)
        {
            Fail(s, $"{s.Name}: signatures not found");
            return;
        }
        var site = match + jumpAt;
        var lead = callAt - jumpAt;
        Span<byte> code = stackalloc byte[lead + 6];
        if (mem.ReadBytes(site, code) != code.Length)
            return;
        switch (PatchChecks.CheckCall(code, site, lead, callee))
        {
            case PatchChecks.CallCheck.Changed:
                Fail(s, $"game {s.Name} already changed by another tool (0x{site:X})");
                return;
            case PatchChecks.CallCheck.Other:
                Fail(s, $"{s.Name}: call at 0x{site + lead:X} is not the expected one");
                return;
        }
        Span<byte> jump = stackalloc byte[] { 0xEB, (byte)(lead + 3) };
        var patch = mem.PatchCode(site, code[..2], jump);
        if (patch == null)
        {
            Fail(s, $"could not switch the game {s.Name} off (0x{site:X})");
            return;
        }
        s.Add(patch);
        _watch.Track(patch);
        _ctx.Log.Info($"game {s.Name} hidden (0x{site:X})");
    }

    // All four menu sites or none: each is checked first, and a refused patch gives back the ones already made.
    private void HideCardMenu(GameMemory mem)
    {
        var sites = new nint[MenuParts.Length];
        var originals = new byte[MenuParts.Length * 2];
        Span<byte> code = stackalloc byte[6];
        for (var i = 0; i < MenuParts.Length; i++)
        {
            var (id, sig, call, calleeId, calleeSig) = MenuParts[i];
            var match = mem.Resolve(id, sig);
            var callee = mem.Resolve(calleeId, calleeSig);
            if (match == 0 || callee == 0)
            {
                Fail(_cardMenu, $"{_cardMenu.Name}: signatures not found (part {i + 1})");
                return;
            }
            var site = match + call;
            if (mem.ReadBytes(site, code) != code.Length)
                return;
            switch (PatchChecks.CheckCall(code, site, 0, callee))
            {
                case PatchChecks.CallCheck.Changed:
                    Fail(_cardMenu, $"game {_cardMenu.Name} already changed by another tool (0x{site:X})");
                    return;
                case PatchChecks.CallCheck.Other:
                    Fail(_cardMenu, $"{_cardMenu.Name}: call at 0x{site:X} is not the expected one");
                    return;
            }
            sites[i] = site;
            originals[i * 2] = code[0];
            originals[i * 2 + 1] = code[1];
        }
        var jump = new byte[] { 0xEB, 0x03 };
        var made = PatchChecks.ApplyAll(sites.Length, i => mem.PatchCode(sites[i], originals.AsSpan(i * 2, 2), jump), p => p.Dispose());
        if (made == null)
        {
            Fail(_cardMenu, $"could not switch the game {_cardMenu.Name} off; nothing of it changed");
            return;
        }
        foreach (var p in made)
        {
            _cardMenu.Add(p);
            _watch.Track(p);
        }
        _ctx.Log.Info($"game {_cardMenu.Name} hidden (0x{sites[0]:X}, 0x{sites[1]:X}, 0x{sites[2]:X}, 0x{sites[3]:X})");
    }

    private void HideMenu(GameMemory mem)
    {
        var entry = WarpMenuSource.FindHide(mem, out var original, out var replacement);
        if (entry == 0)
        {
            Fail(_menu, $"{_menu.Name}: code not found or already changed by another tool");
            return;
        }
        var patch = mem.PatchCode(entry, BitConverter.GetBytes(original), BitConverter.GetBytes(replacement));
        if (patch == null)
        {
            Fail(_menu, $"could not switch the game {_menu.Name} off (0x{entry:X})");
            return;
        }
        _menu.Add(patch);
        _watch.Track(patch);
        _ctx.Log.Info($"game {_menu.Name} hidden (0x{entry:X})");
    }

    private void Fail(Site s, string log)
    {
        s.Failed = true;
        _ctx.Log.Info(log);
    }

    public void Dispose()
    {
        foreach (var s in _all)
            s.Restore();
    }
}

/// <summary>Checks and grouping for code patches, kept free of game memory so they can be tested offline.</summary>
public static class PatchChecks
{
    public enum CallCheck { Ok, Changed, Other }

    /// <summary>code = bytes from the jump site: lead bytes, then E8 rel32 and a nop. Ok when the call reaches callee.</summary>
    public static CallCheck CheckCall(ReadOnlySpan<byte> code, nint site, int lead, nint callee)
    {
        if (code.Length < lead + 6)
            return CallCheck.Other;
        if (code[0] == 0xEB && code[1] == lead + 3)
            return CallCheck.Changed;
        var call = code[lead..];
        var target = site + lead + 5 + BitConverter.ToInt32(call[1..5]);
        return call[0] == 0xE8 && call[5] == 0x90 && target == callee ? CallCheck.Ok : CallCheck.Other;
    }

    /// <summary>Makes n changes in order; when one is refused, undoes the earlier ones and returns null.</summary>
    public static T[]? ApplyAll<T>(int n, Func<int, T?> apply, Action<T> undo) where T : class
    {
        var made = new T[n];
        for (var i = 0; i < n; i++)
        {
            var p = apply(i);
            if (p == null)
            {
                for (var k = i - 1; k >= 0; k--)
                    undo(made[k]);
                return null;
            }
            made[i] = p;
        }
        return made;
    }
}
