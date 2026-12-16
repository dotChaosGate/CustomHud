using System.Text;
using ChaosGate;

namespace PartyHud;

public struct Member
{
    public string Name;
    public int Hp, MaxHp, Sp, MaxSp;
    public int Level;
    public float Exp;
    public bool HasExp;
    public bool Self;
    /// <summary>The game's own "Disconnected" condition for this member.</summary>
    public bool Offline;
    public ulong Id;
    public ulong Conditions;
    public string Face;
    public byte[] Timers;
}

/// <summary>Read-only view of the client's party status.</summary>
public sealed class HudSource : IDisposable
{
    public const string BuildPinned = "0.1.825";
    // hud_draw entry; RCX is the HUD context H in fields, dungeons and towns.
    private const string HudDrawSig = "55 41 57 41 56 41 55 41 54 56 57 53 48 81 EC 48 04 00 00 48 8D AC 24 80 00 00 00 44 0F 29 BD B0 03 00 00";
    private const long HudDrawIda = 0x1406E0450;

    private const int H_Members = 0x15A0, H_MemberCount = 0x15A8, MemberStride = 0x38;
    private const int H_Self = 0x2770;
    private const int H_ExpEnabled = 0x537C, H_Exp = 0x4F84, ExpStride = 0x1C;
    private const int E_Name = 0x08, E_NameLen = 0x10, E_Hp = 0x18, E_MaxHp = 0x1A, E_Sp = 0x1C, E_MaxSp = 0x1E, E_Cond = 0x20;
    private const int X_Tag = 0x00, X_Level = 0x12, X_Shown = 0x14;
    // Portrait textures: Vec of 0x38-byte entries; the face file name is a String at +0x08 cap / +0x10 ptr / +0x18 len.
    // Buff timer bars: 15 bytes (condition bits 0x14..0x22), 255 = full. Own solo at H+0x5388, members in the identity record +0x56.
    // Identity +0x54 is a bool; the roots draw the game's "Disconnected" label when it is 0.
    private const int H_TimersOn = 0x537B, H_OwnTimers = 0x5388, I_Connected = 0x54, I_Timers = 0x56, TimerBytes = 15;
    internal const int H_IdentCap = 0xE58, H_Idents = 0xE60, H_IdentCount = 0xE68, IdentStride = 0xA8;
    private const int H_PortraitPtr = 0x2288, H_PortraitLen = 0x2290, PortraitStride = 0x38, E_Portrait = 0x30;

    private readonly PluginContext _ctx;
    private readonly GameMemory _mem;
    private nint _hudDraw;
    private RootWatch? _watch;
    private ulong _lastHits;
    private double _lastHitTime = -1;
    private double _nextArmAttempt;
    private bool _sigFailed;
    private readonly byte[] _nameBuf = new byte[64];
    // Bulk-read spans: list entry through the portrait slot, own entry through the conditions, EXP tag through the shown value.
    private const int SelfEntryBytes = E_Cond + 8;
    private readonly byte[] _entryBuf = new byte[E_Portrait + 1], _expBuf = new byte[X_Shown + 4], _identBuf = new byte[0x18];
    private readonly byte[] _flagBuf = new byte[2], _headBuf = new byte[0x10], _faceHeadBuf = new byte[0x10], _faceBuf = new byte[0x10];
    private readonly byte[] _identTail = new byte[I_Timers - I_Connected + TimerBytes];
    private readonly TextCache _names = new(Encoding.UTF8), _faces = new(Encoding.ASCII);

    public readonly Member[] Members = new Member[3];
    public int Count { get; private set; }
    public nint H { get; private set; }
    public bool Live { get; private set; }
    /// <summary>hud_draw ran recently, so H is current.</summary>
    public bool Fresh { get; private set; }
    public string Status { get; private set; } = "not armed";
    /// <summary>Status reports a failure the player should see.</summary>
    public bool Warn { get; private set; }
    public long RawCount { get; private set; }
    public bool TimersOn { get; private set; }

    public HudSource(PluginContext ctx)
    {
        _ctx = ctx;
        _mem = ctx.Memory;
    }

    public void Dispose() => Disarm();

    public void Disarm()
    {
        _watch?.Dispose();
        _watch = null;
        _lastHits = 0;
        _lastHitTime = -1;
        _nextArmAttempt = 0;
        Live = false;
        Fresh = false;
        H = 0;
        Count = 0;
        if (_sigFailed)
            return;
        Status = "not armed";
        Warn = false;
    }

    public void Rearm()
    {
        Disarm();
        _sigFailed = false;
        _hudDraw = 0;
    }

    private void EnsureArmed()
    {
        if (_watch != null || _sigFailed || _ctx.Game.Time < _nextArmAttempt)
            return;
        _nextArmAttempt = _ctx.Game.Time + 5.0;
        if (!_mem.Available)
        {
            Status = "Memory access is unavailable. ChaosGate needs an update.";
            Warn = true;
            return;
        }
        if (_hudDraw == 0)
            _hudDraw = _mem.Resolve("partyhud-huddraw", HudDrawSig);
        if (_hudDraw == 0)
        {
            var abs = _mem.Absolute(HudDrawIda);
            var want = Convert.FromHexString(HudDrawSig.Replace(" ", ""));
            var got = new byte[want.Length];
            if (abs != 0 && _mem.ReadBytes(abs, got) == got.Length && got.AsSpan().SequenceEqual(want))
                _hudDraw = abs;
        }
        if (_hudDraw == 0)
        {
            _sigFailed = true;
            Status = "The game's HUD data was not found in this game version.";
            Warn = true;
            _ctx.Log.Info(Status);
            return;
        }
        foreach (var slot in new[] { 2, 3, 1, 0 })
        {
            _watch = _mem.ArmRoot(slot, _hudDraw, out var why);
            if (_watch != null)
            {
                Status = $"armed at 0x{_hudDraw:X}, slot {slot}";
                Warn = false;
                _ctx.Log.Info(Status);
                return;
            }
            if (why == RootArmFailure.SlotBusy)
                continue;
            if (why.IsPermanent())
            {
                _sigFailed = true;
                Status = "Party data can't be read on this system.";
                Warn = true;
                _ctx.Log.Info($"{Status} ({why})");
                return;
            }
            Status = $"Waiting for the memory watch ({why}).";
            Warn = false;
            return;
        }
        Status = "No free memory watch slot. Other plugins are using all of them.";
        Warn = true;
    }

    public void Poll()
    {
        EnsureArmed();
        Live = false;
        Fresh = false;
        var now = _ctx.Game.Time;
        if (_watch == null || !_watch.Latest(out var args, out var hits))
            return;
        if (hits != _lastHits)
        {
            _lastHits = hits;
            _lastHitTime = now;
            H = (nint)args.Arg1;
        }
        // hud_draw stops on the login and loading screens; the context may be freed then.
        if (_lastHitTime < 0 || now - _lastHitTime > 0.5 || H == 0)
            return;
        Fresh = true;
        Live = ReadParty();
    }

    private bool ReadParty()
    {
        var h = H;
        if (!_mem.Read<ulong>(h + H_Self, out var selfId))
            return false;
        var flags = new MemView(_mem, h + H_TimersOn, _flagBuf);
        var expOn = flags.Read<byte>(h + H_ExpEnabled, out var e) && e != 0;
        TimersOn = flags.Read<byte>(h + H_TimersOn, out var t) && t != 0;
        var head = new MemView(_mem, h + H_Members, _headBuf);
        if (!head.Read<nint>(h + H_Members, out var list) || !head.Read<long>(h + H_MemberCount, out var n))
            return false;
        RawCount = n;
        if (n is < 0 or > 3)
            return false;
        Count = 0;
        var faces = new MemView(_mem, h + H_PortraitPtr, _faceHeadBuf);
        if (n == 0)
        {
            var self = new MemView(_mem, h + H_Self, _entryBuf.AsSpan(0, SelfEntryBytes));
            if (selfId == ulong.MaxValue || !ReadEntry(self, h + H_Self, ref Members[0]))
                return false;
            Members[0].Self = true;
            Members[0].Offline = false;
            Members[0].Face = FaceAt(faces, 0);
            ReadTimers(h + H_OwnTimers, ref Members[0]);
            ReadExp(h, 0, expOn, ref Members[0]);
            Count = 1;
            return true;
        }
        var idents = new MemView(_mem, h + H_IdentCap, _identBuf);
        for (var i = 0; i < n; i++)
        {
            ref var m = ref Members[Count];
            var entry = list + i * MemberStride;
            var view = new MemView(_mem, entry, _entryBuf);
            if (!ReadEntry(view, entry, ref m))
                continue;
            m.Self = m.Id == selfId;
            m.Face = m.Self ? FaceAt(faces, 0) : view.Read<byte>(entry + E_Portrait, out var slot) ? FaceAt(faces, slot) : "";
            ReadIdent(IdentRecord(idents, h, i), ref m);
            ReadExp(h, i, expOn, ref m);
            Count++;
        }
        return Count > 0;
    }

    private bool ReadEntry(in MemView v, nint entry, ref Member m)
    {
        if (!v.Read<ulong>(entry, out var id) || id == ulong.MaxValue)
            return false;
        if (!v.Read<short>(entry + E_Hp, out var hp) || !v.Read<ushort>(entry + E_MaxHp, out var maxHp)
            || !v.Read<short>(entry + E_Sp, out var sp) || !v.Read<ushort>(entry + E_MaxSp, out var maxSp))
            return false;
        if (maxHp is 0 or > 9999 || maxSp > 9999)
            return false;
        m.Id = id;
        m.Hp = Math.Clamp((int)hp, 0, maxHp);
        m.MaxHp = maxHp;
        m.Sp = Math.Clamp((int)sp, 0, Math.Max(maxSp, (ushort)1));
        m.MaxSp = maxSp;
        m.Conditions = v.Read<ulong>(entry + E_Cond, out var c) ? c : 0;
        m.Name = ReadName(v, entry);
        return true;
    }

    private string ReadName(in MemView v, nint entry)
    {
        if (!v.Read<nint>(entry + E_Name, out var p) || !v.Read<long>(entry + E_NameLen, out var len) || p == 0 || len is <= 0 or > 64)
            return "";
        var got = _mem.ReadBytes(p, _nameBuf.AsSpan(0, (int)len));
        return got == len ? _names.Get(p, _nameBuf.AsSpan(0, got)) : "";
    }

    // Same tests as the roots: no list (cap -1), a null pointer or an index past the length gives no record.
    private static nint IdentRecord(in MemView v, nint h, int i)
    {
        if (!v.Read<long>(h + H_IdentCap, out var cap) || cap == -1 || !v.Read<nint>(h + H_Idents, out var list)
            || !v.Read<long>(h + H_IdentCount, out var n) || i >= n || list == 0)
            return 0;
        return list + i * IdentStride;
    }

    private void ReadIdent(nint rec, ref Member m)
    {
        m.Timers ??= new byte[TimerBytes];
        m.Offline = false;
        if (rec == 0 || _mem.ReadBytes(rec + I_Connected, _identTail) != _identTail.Length)
        {
            Array.Clear(m.Timers);
            return;
        }
        m.Offline = _identTail[0] == 0;
        _identTail.AsSpan(I_Timers - I_Connected, TimerBytes).CopyTo(m.Timers);
    }

    private void ReadTimers(nint at, ref Member m)
    {
        m.Timers ??= new byte[TimerBytes];
        if (at == 0 || _mem.ReadBytes(at, m.Timers) != TimerBytes)
            Array.Clear(m.Timers);
    }

    // The own portrait is always slot 0; members carry their slot (1..3) at status entry +0x30.
    private string FaceAt(in MemView head, int slot)
    {
        if (!head.Read<nint>(H + H_PortraitPtr, out var list) || !head.Read<long>(H + H_PortraitLen, out var n) || slot >= n || n > 8)
            return "";
        var e = list + slot * PortraitStride;
        var str = new MemView(_mem, e + 0x10, _faceBuf);
        if (!str.Read<nint>(e + 0x10, out var p) || !str.Read<long>(e + 0x18, out var len) || p == 0 || len is <= 0 or > 16)
            return "";
        var got = _mem.ReadBytes(p, _nameBuf.AsSpan(0, (int)len));
        return got == len ? _faces.Get(p, _nameBuf.AsSpan(0, got)) : "";
    }

    private void ReadExp(nint h, int index, bool expOn, ref Member m)
    {
        m.HasExp = false;
        m.Level = 0;
        m.Exp = 0f;
        var block = h + H_Exp + index * ExpStride;
        if (!expOn)
            return;
        var v = new MemView(_mem, block, _expBuf);
        if (!v.Read<byte>(block + X_Tag, out var tag) || tag != 1)
            return;
        if (v.Read<ushort>(block + X_Level, out var lv) && lv is >= 1 and <= 99)
            m.Level = lv;
        if (v.Read<float>(block + X_Shown, out var f) && float.IsFinite(f))
        {
            m.Exp = Math.Clamp(f, 0f, 1f);
            m.HasExp = true;
        }
    }
}

/// <summary>Strings read every frame, decoded again only when the pointer, length or bytes change.</summary>
internal sealed class TextCache
{
    private readonly Encoding _encoding;
    private readonly nint[] _ptr = new nint[8];
    private readonly byte[][] _bytes = new byte[8][];
    private readonly string[] _text = new string[8];
    private int _next;

    public TextCache(Encoding encoding) => _encoding = encoding;

    public string Get(nint ptr, ReadOnlySpan<byte> bytes)
    {
        for (var i = 0; i < _ptr.Length; i++)
            if (_ptr[i] == ptr && _bytes[i] != null && bytes.SequenceEqual(_bytes[i]))
                return _text[i];
        var k = _next;
        _next = (_next + 1) % _ptr.Length;
        _ptr[k] = ptr;
        _bytes[k] = bytes.ToArray();
        return _text[k] = _encoding.GetString(bytes);
    }
}
