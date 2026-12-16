using System.Buffers.Binary;
using System.Numerics;
using System.Xml.Linq;
using ChaosGate;

namespace PartyHud;

public enum MarkerKind : byte { None, Player, Npc, Shop, Gate, Enemy, FieldNpc, Object }

public delegate int ReadFn(nint addr, Span<byte> dest);

/// <summary>World to canvas to window maths of the client (projection 0x140183FD0 and the mouse map).</summary>
public static class MarkerMath
{
    public const float CanvasW = 512f, CanvasH = 448f;

    /// <summary>Row-vector M (clip = [x y z 1] * M, f32 index r*4+c); canvas = clip.xy / clip.w - (1792, 1824).</summary>
    public static bool Project(ReadOnlySpan<float> m, Vector3 p, out float cx, out float cy)
    {
        cx = cy = 0f;
        if (m.Length < 16)
            return false;
        double x = p.X, y = p.Y, z = p.Z;
        var w = x * m[3] + y * m[7] + z * m[11] + m[15];
        if (!(w > 0) || !double.IsFinite(w))
            return false;
        var X = (x * m[0] + y * m[4] + z * m[8] + m[12]) / w;
        var Y = (x * m[1] + y * m[5] + z * m[9] + m[13]) / w;
        var Z = (x * m[2] + y * m[6] + z * m[10] + m[14]) / w;
        // The game's depth gate: int(16 * Z) in 1..0x0FFFFFFE.
        var z16 = Z * 16.0;
        if (!(z16 >= 1.0 && z16 <= 0x0FFFFFFE))
            return false;
        cx = (float)(X - 1792.0);
        cy = (float)(Y - 1824.0);
        return float.IsFinite(cx) && float.IsFinite(cy);
    }

    /// <summary>M at H+0x7A48 belongs to the view at H+0x7A08: M column 3 is bit-equal to view column 2 and the view rotation rows are unit length.</summary>
    public static bool CameraValid(ReadOnlySpan<float> view, ReadOnlySpan<float> m)
    {
        if (view.Length < 16 || m.Length < 16)
            return false;
        for (var i = 0; i < 16; i++)
            if (!float.IsFinite(view[i]) || !float.IsFinite(m[i]))
                return false;
        for (var r = 0; r < 4; r++)
            if (BitConverter.SingleToInt32Bits(m[r * 4 + 3]) != BitConverter.SingleToInt32Bits(view[r * 4 + 2]))
                return false;
        for (var r = 0; r < 3; r++)
        {
            float a = view[r * 4], b = view[r * 4 + 1], c = view[r * 4 + 2];
            var len2 = a * a + b * b + c * c;
            if (len2 is < 0.96f or > 1.04f)
                return false;
        }
        return true;
    }

    /// <summary>The game's own visibility window for projected labels.</summary>
    public static bool InView(float cx, float cy) => cx > -128f && cx < 640f && cy > -32f && cy < 480f;

    /// <summary>0 original, 1 widescreen, 2 stretch. H+0x5379 set means widescreen; otherwise settings.xml tells original from stretch.</summary>
    public static int AspectMode(byte widescreenFlag, int fileMode) => widescreenFlag != 0 ? 1 : fileMode == 2 ? 2 : 0;

    public static void Viewport(float w, float h, int mode, out float ox, out float oy, out float vw, out float vh)
    {
        if (mode == 2 || w <= 0 || h <= 0)
        {
            ox = oy = 0f;
            vw = w;
            vh = h;
            return;
        }
        var a = mode == 1 ? 16f / 9f : 4f / 3f;
        if (w / h > a)
        {
            vw = h * a;
            vh = h;
        }
        else
        {
            vw = w;
            vh = w / a;
        }
        ox = (w - vw) / 2f;
        oy = (h - vh) / 2f;
    }

    /// <summary>Inverse of the client's mouse map: widescreen is a centred 16:9 viewport with the canvas over its middle 0.75.</summary>
    public static Vector2 CanvasToWindow(float cx, float cy, float w, float h, int mode)
    {
        Viewport(w, h, mode, out var ox, out var oy, out var vw, out var vh);
        var s = mode == 1 ? 0.75f : 1f;
        return new Vector2(ox + vw * (0.5f + s * (cx / CanvasW - 0.5f)), oy + vh * (cy / CanvasH));
    }

    /// <summary>The window point lies inside the game's picture, not in a black bar.</summary>
    public static bool InViewport(Vector2 p, float w, float h, int mode)
    {
        Viewport(w, h, mode, out var ox, out var oy, out var vw, out var vh);
        return p.X >= ox && p.X <= ox + vw && p.Y >= oy && p.Y <= oy + vh;
    }

    /// <summary>Byte offset of town t's row from the facing-point table base (row pick 0x1403A1B74); int.MinValue when out of range.</summary>
    public static int ShopRowOffset(int t) => t switch
    {
        >= 0 and <= 3 => 0x30 * t,
        4 => -0x30,
        5 => 0xC0,
        _ => int.MinValue,
    };

    internal static int ParseAspect(string? v) => v?.Trim().ToLowerInvariant() switch
    {
        "original" => 0,
        "widescreen" => 1,
        "stretch" => 2,
        _ => -1,
    };
}

/// <summary>Verified code facts the town marker needs; a false or zero member switches that target kind off.</summary>
public struct TownStatics
{
    public bool Camera, Height, Players, Npcs, Gate;
    // Model name path: chara/record -> Rc<Model> -> name String.
    public bool Models, OwnChara, RemoteChara, NpcModels;
    public nint ShopBase, GruntyLabel;
    public Vector3 GruntyPos;
}

/// <summary>Picks the game's current interaction target and its canvas point, read-only.</summary>
public sealed class MarkerSource
{
    internal const int H_CardKey = 0x51F7, H_NpcLabel = 0x4458, H_ShopShown = 0x51C2, H_ShopType = PromptSource.H_ShopType, H_GateAlpha = 0x515C;
    internal const int H_Current = 0x5343, H_FieldAlpha = Gates.Alpha, H_Widescreen = 0x5379, H_TiKind = 0x72F0;
    internal const int T_View = 0x7A08, T_Area = 0x7C80, T_Height = 0x68B8, T_Players = 0x6420, T_Npcs = 0x6BC8, T_Own = 0x6868;
    internal const int T_GateData = 0x56D0, GateSlot = 0x38, GateShapeLen = 21;
    internal const int BucketStride = 0x310, B_Key = 0x10, B_Pose = 0x2DC, MaxBuckets = 1024;
    internal const int NpcStride = 0x210, N_Label = 0x1E0, MaxNpcs = 256;
    // Chara: own T+0x5760, remote bucket+0x30 (key + 0x20); Rc<Model> at chara+0x108 or NPC record+0x178.
    internal const int T_OwnChara = 0x5760, B_Chara = 0x30, C_Model = 0x108, N_Model = 0x178, M_NamePtr = 0x18, M_NameLen = 0x20;
    internal const int H_OwnTag = 0x5346, H_OwnKey = 0x5347, ModelCache = 8;
    private const int TI = Gates.Info, TI_OnScreen = 0x20, TI_X = 0x24, TI_Y = 0x28, TI_HasSp = 0x34, TI_Investigate = 0x40;
    // Canvas units from the anchor to the marker tip. Town anchors are at head height already.
    internal const float TownLift = 6f, GateRise = 300f, HeadShare = 0.9f, DefaultHeight = 160f;
    // Above the table crown: covers the idle bob (6.4 at most).
    internal const float CrownPad = 8f;
    private const double Quiet = 0.3, Hold = 0.15;

    // 0x1410324C0: mov rax,rcx; movups xmm0,[rdx+disp32]; movups [rcx+4],xmm0; mov dword [rcx],1; ret.
    internal static readonly byte[] GateShape = { 0x48, 0x89, 0xC8, 0x0F, 0x10, 0x82, 0, 0, 0, 0, 0x0F, 0x11, 0x41, 0x04, 0xC7, 0x01, 0x01, 0x00, 0x00, 0x00, 0xC3 };

    private enum Read { None, Shown, Retry }

    private readonly ReadFn _read;
    private readonly byte[] _cam = new byte[0x80], _hdr = new byte[0x20], _hdr2 = new byte[0x20], _key = new byte[16], _pose = new byte[12];
    private byte[] _npcs = Array.Empty<byte>();
    private readonly byte[] _rec = new byte[0x14], _shape = new byte[GateShapeLen], _vec = new byte[16], _pair = new byte[16], _ctrl = new byte[MaxBuckets];
    private readonly float[] _view = new float[16], _m = new float[16];
    private readonly byte[] _model = new byte[M_NameLen + 8], _name = new byte[ModelHeights.NameLength];
    private readonly nint[] _cSlot = new nint[ModelCache], _cModel = new nint[ModelCache], _cName = new nint[ModelCache];
    private readonly float[] _cCrown = new float[ModelCache];
    private int _cNext;
    private nint _lastH;
    private int _lastScene, _lastArea, _gateDisp = -1;
    private nint _gateVtbl, _cacheCtrl, _cacheBucket;
    private double _quietUntil = double.NegativeInfinity, _lastShown = double.NegativeInfinity;
    // Which target this frame (player key, NPC label, shop index) and the one last shown, for the torn-read hold.
    private readonly byte[] _id = new byte[16], _shownId = new byte[16];
    private MarkerKind _shownKind;

    public TownStatics Statics;
    public bool Visible { get; private set; }
    public MarkerKind Kind { get; private set; }
    /// <summary>Canvas point of the marker tip.</summary>
    public float Cx { get; private set; }
    public float Cy { get; private set; }
    public float Alpha { get; private set; }
    /// <summary>The HUD snapshot was readable this frame.</summary>
    public bool Ok { get; private set; }
    public byte Widescreen { get; private set; }
    /// <summary>Crown height used for the last town marker, NaN when the shared height was used.</summary>
    public float Crown { get; private set; } = float.NaN;

    public MarkerSource(ReadFn read) => _read = read;

    /// <summary>hud = snapshot of H bytes 0..Gates.Size, empty when it could not be read. interact and playerMenu come from TargetSource.</summary>
    public void Update(nint h, ReadOnlySpan<byte> hud, bool interact, bool playerMenu, double now)
    {
        var wasVisible = Visible;
        Visible = false;
        Crown = float.NaN;
        Array.Clear(_id);
        Ok = false;
        if (h == 0 || hud.Length < Gates.Size)
        {
            _lastH = 0;
            Kind = MarkerKind.None;
            return;
        }
        Ok = true;
        Widescreen = hud[H_Widescreen];
        if (h != _lastH)
        {
            _lastH = h;
            _quietUntil = now + Quiet;
            _cacheCtrl = _cacheBucket = 0;
            _gateVtbl = 0;
            _lastScene = 0;
            ClearModels();
        }
        var scene = 0;
        var r = Read.None;
        if (Gates.U64(hud, TI) == ulong.MaxValue && TownCamera(h, out var area))
        {
            scene = 1;
            if (area != _lastArea)
            {
                _lastArea = area;
                _quietUntil = now + Quiet;
                _cacheCtrl = _cacheBucket = 0;
                ClearModels();
            }
            r = Town(h, hud, area, interact, playerMenu);
        }
        else if (Gates.U64(hud, TI) != ulong.MaxValue)
        {
            scene = 2;
            r = Field(h, hud);
        }
        // A field without a target (TI None) is no scene of its own.
        if (scene != 0)
        {
            if (_lastScene != 0 && scene != _lastScene)
                _quietUntil = now + Quiet;
            _lastScene = scene;
        }
        switch (r)
        {
            case Read.Shown:
                _lastShown = now;
                _shownKind = Kind;
                _id.CopyTo(_shownId, 0);
                Visible = now >= _quietUntil;
                break;
            case Read.Retry:
                // A torn read of the same target: keep the last point briefly.
                Visible = wasVisible && Kind == _shownKind && _id.AsSpan().SequenceEqual(_shownId) && now - _lastShown < Hold && now >= _quietUntil;
                if (!Visible)
                    Kind = MarkerKind.None;
                break;
            default:
                Kind = MarkerKind.None;
                break;
        }
    }

    private bool TownCamera(nint h, out int area)
    {
        area = 0;
        if (!Statics.Camera || !Got(h + T_Area, _pair.AsSpan(0, 2)))
            return false;
        area = BinaryPrimitives.ReadUInt16LittleEndian(_pair);
        if (area is < 1 or > 6 || _read(h + T_View, _cam) != _cam.Length)
            return false;
        for (var i = 0; i < 16; i++)
        {
            _view[i] = BinaryPrimitives.ReadSingleLittleEndian(_cam.AsSpan(i * 4));
            _m[i] = BinaryPrimitives.ReadSingleLittleEndian(_cam.AsSpan(0x40 + i * 4));
        }
        return MarkerMath.CameraValid(_view, _m);
    }

    private bool Got(nint at, Span<byte> dest) => _read(at, dest) == dest.Length;

    /// <summary>Which town target the vanilla prompts show this frame, in the order player, NPC, shop, Chaos Gate.</summary>
    public static MarkerKind PickTown(ReadOnlySpan<byte> hud, bool interact, bool playerMenu)
    {
        if (hud.Length < Gates.Size)
            return MarkerKind.None;
        if (interact)
            return MarkerKind.Player;
        if (!Gates.ChainFree(hud, playerMenu))
            return MarkerKind.None;
        if (Gates.InteractionFree(hud))
        {
            if (Gates.U64(hud, H_NpcLabel) != 0)
                return MarkerKind.Npc;
            if (Gates.U8(hud, H_ShopShown) == 1 && Gates.U8(hud, H_ShopType) <= 3)
                return MarkerKind.Shop;
        }
        return Gates.GateCard(hud) ? MarkerKind.Gate : MarkerKind.None;
    }

    private Read Town(nint h, ReadOnlySpan<byte> hud, int area, bool interact, bool playerMenu)
    {
        var kind = PickTown(hud, interact, playerMenu);
        Kind = kind;
        if (kind == MarkerKind.None)
            return Read.None;
        switch (kind)
        {
            case MarkerKind.Player:
                hud.Slice(H_CardKey, 16).CopyTo(_id);
                break;
            case MarkerKind.Npc:
                BinaryPrimitives.WriteUInt64LittleEndian(_id, Gates.U64(hud, H_NpcLabel));
                break;
            case MarkerKind.Shop:
                _id[0] = Gates.U8(hud, H_ShopType);
                break;
        }
        var r = TownPoint(h, hud, kind, area, out var p, out var slot);
        if (r != Read.Shown)
            return r;
        var crown = kind == MarkerKind.Gate ? float.NaN : CrownAt(slot);
        Crown = crown;
        if (kind == MarkerKind.Gate)
            p.Z += GateRise;
        else if (float.IsFinite(crown))
            p.Z += crown + CrownPad;
        else
        {
            var height = DefaultHeight;
            if (Statics.Height && Got(h + T_Height, _pair.AsSpan(0, 4)))
            {
                var f = BinaryPrimitives.ReadSingleLittleEndian(_pair);
                if (float.IsFinite(f) && f is >= 40f and <= 400f)
                    height = f;
            }
            p.Z += HeadShare * height;
        }
        if (!MarkerMath.Project(_m, p, out var cx, out var cy) || !MarkerMath.InView(cx, cy))
            return Read.None;
        Cx = cx;
        Cy = cy - TownLift;
        Alpha = kind == MarkerKind.Gate ? Math.Clamp((int)Gates.U32(hud, H_GateAlpha), 0, 0x80) / 128f : 1f;
        return Alpha > 0f ? Read.Shown : Read.None;
    }

    /// <summary>World point of a town target before the head offset; slot = address of its Rc<Model> pointer, 0 when unknown.</summary>
    private Read TownPoint(nint h, ReadOnlySpan<byte> hud, MarkerKind kind, int area, out Vector3 p, out nint slot)
    {
        p = default;
        slot = 0;
        switch (kind)
        {
            case MarkerKind.Player:
            {
                if (!Statics.Players)
                    return Read.None;
                var key = hud.Slice(H_CardKey, 16);
                var r = PlayerPose(h, key, out p, out var bucket);
                if (r == Read.Shown && Statics.Models)
                {
                    if (hud[H_OwnTag] == 1 && key.SequenceEqual(hud.Slice(H_OwnKey, 16)))
                        slot = Statics.OwnChara ? h + T_OwnChara + C_Model : 0;
                    else
                        slot = Statics.RemoteChara ? bucket + B_Chara + C_Model : 0;
                }
                return r;
            }
            case MarkerKind.Npc:
            {
                var label = (nint)(long)Gates.U64(hud, H_NpcLabel);
                if (Statics.GruntyLabel != 0 && label == Statics.GruntyLabel)
                {
                    p = Statics.GruntyPos;
                    return Read.Shown;
                }
                if (!Statics.Npcs)
                    return Read.None;
                var r = NpcPos(h, label, out p, out var rec);
                if (r == Read.Shown && Statics.Models && Statics.NpcModels)
                    slot = rec + N_Model;
                return r;
            }
            case MarkerKind.Shop:
            {
                var row = MarkerMath.ShopRowOffset(area - 1);
                if (Statics.ShopBase == 0 || row == int.MinValue)
                    return Read.None;
                var k = Gates.U8(hud, H_ShopType);
                if (_read(Statics.ShopBase + row + 12 * k, _pose) != _pose.Length)
                    return Read.None;
                return Vec3(_pose, out p) ? Read.Shown : Read.None;
            }
            case MarkerKind.Gate:
                return Statics.Gate ? GatePos(h, out p) : Read.None;
            default:
                return Read.None;
        }
    }

    // T+0x6420 hashbrown: {ctrl, mask, growth_left, items}; bucket i = ctrl - (i+1)*stride, full when the ctrl byte's top bit is clear.
    private Read PlayerPose(nint h, ReadOnlySpan<byte> key, out Vector3 p, out nint bucket)
    {
        p = default;
        bucket = 0;
        if (_read(h + T_Players, _hdr) != _hdr.Length)
            return Read.Retry;
        var ctrl = (nint)BinaryPrimitives.ReadInt64LittleEndian(_hdr);
        var mask = BinaryPrimitives.ReadInt64LittleEndian(_hdr.AsSpan(8));
        var items = BinaryPrimitives.ReadInt64LittleEndian(_hdr.AsSpan(0x18));
        var n = mask + 1;
        if (ctrl == 0 || items <= 0)
            return Read.None;
        if (n <= 0 || n > MaxBuckets || (n & (n - 1)) != 0 || items > n)
            return Read.Retry;
        if (_cacheCtrl == ctrl && _cacheBucket != 0 && CachedFull(ctrl, n) && _read(_cacheBucket + B_Key, _key) == 16 && key.SequenceEqual(_key))
            bucket = _cacheBucket;
        else
        {
            var ctrlBytes = _ctrl.AsSpan(0, (int)n);
            if (_read(ctrl, ctrlBytes) != ctrlBytes.Length)
                return Read.Retry;
            for (var i = 0; i < n && bucket == 0; i++)
            {
                if ((ctrlBytes[i] & 0x80) != 0)
                    continue;
                var b = ctrl - (nint)(i + 1) * BucketStride;
                if (_read(b + B_Key, _key) == 16 && key.SequenceEqual(_key))
                    bucket = b;
            }
            if (bucket == 0)
                return Read.Retry;
        }
        // ctrl, mask, growth_left and items unchanged across the pass.
        if (_read(bucket + B_Pose, _pose) != _pose.Length || _read(h + T_Players, _hdr2) != _hdr2.Length || !_hdr.AsSpan().SequenceEqual(_hdr2))
        {
            _cacheCtrl = _cacheBucket = 0;
            return Read.Retry;
        }
        _cacheCtrl = ctrl;
        _cacheBucket = bucket;
        return Vec3(_pose, out p) ? Read.Shown : Read.Retry;
    }

    // The cached bucket's ctrl byte must still mark a full slot (an in-place rehash can empty or move it).
    private bool CachedFull(nint ctrl, long n)
    {
        var index = (long)(ctrl - _cacheBucket) / BucketStride - 1;
        return (ctrl - _cacheBucket) % BucketStride == 0 && index >= 0 && index < n
               && Got(ctrl + (nint)index, _pair.AsSpan(0, 1)) && (_pair[0] & 0x80) == 0;
    }

    // Records at T+0x6BC8 (count T+0x6BD0), label pointer +0x1E0, x/y/z +0x1E8. Shared labels: the nearest one.
    private Read NpcPos(nint h, nint label, out Vector3 p, out nint rec)
    {
        p = default;
        rec = 0;
        if (_read(h + T_Npcs, _pair) != 16)
            return Read.Retry;
        var list = (nint)BinaryPrimitives.ReadInt64LittleEndian(_pair);
        var n = BinaryPrimitives.ReadInt64LittleEndian(_pair.AsSpan(8));
        if (n is < 0 or > MaxNpcs || (n > 0 && list == 0))
            return Read.Retry;
        var own = Vector3.Zero;
        if (_read(h + T_Own, _pose) == _pose.Length)
            Vec3(_pose, out own);
        var best = float.PositiveInfinity;
        var listHdr = BinaryPrimitives.ReadInt128LittleEndian(_pair);
        // One read spans every record's label and position; records past a short read are read one by one.
        var span = n > 0 ? (int)((n - 1) * NpcStride + _rec.Length) : 0;
        if (_npcs.Length < span)
            _npcs = new byte[MaxNpcs * NpcStride];
        var got = n > 0 ? Math.Clamp(_read(list + N_Label, _npcs.AsSpan(0, span)), 0, span) : 0;
        for (var i = 0; i < n; i++)
        {
            var off = (int)i * NpcStride;
            ReadOnlySpan<byte> r;
            if (off + _rec.Length <= got)
                r = _npcs.AsSpan(off, _rec.Length);
            else if (_read(list + (nint)i * NpcStride + N_Label, _rec) != _rec.Length)
                return Read.Retry;
            else
                r = _rec;
            if ((nint)BinaryPrimitives.ReadInt64LittleEndian(r) != label || !Vec3(r[8..], out var q))
                continue;
            var d = Vector3.DistanceSquared(q, own);
            if (d < best)
            {
                best = d;
                p = q;
                rec = list + (nint)i * NpcStride;
            }
        }
        if (_read(h + T_Npcs, _pair) != 16 || BinaryPrimitives.ReadInt128LittleEndian(_pair) != listHdr)
            return Read.Retry;
        return float.IsFinite(best) ? Read.Shown : Read.Retry;
    }

    // Provider data T+0x56D0, vtable T+0x56D8; the getter at [vtable+0x38] is only read and shape-checked, never called.
    private Read GatePos(nint h, out Vector3 p)
    {
        p = default;
        if (_read(h + T_GateData, _pair) != 16)
            return Read.Retry;
        var data = (nint)BinaryPrimitives.ReadInt64LittleEndian(_pair);
        var vtbl = (nint)BinaryPrimitives.ReadInt64LittleEndian(_pair.AsSpan(8));
        if (data == 0 || vtbl == 0)
            return Read.None;
        if (vtbl != _gateVtbl)
        {
            _gateVtbl = vtbl;
            _gateDisp = -1;
            if (_read(vtbl + GateSlot, _pair.AsSpan(0, 8)) == 8)
            {
                var fn = (nint)BinaryPrimitives.ReadInt64LittleEndian(_pair);
                if (fn != 0 && _read(fn, _shape) == _shape.Length)
                    _gateDisp = GateDisp(_shape);
            }
        }
        if (_gateDisp < 0 || _read(data + _gateDisp, _vec) != _vec.Length)
            return Read.None;
        return Vec3(_vec, out p) ? Read.Shown : Read.Retry;
    }

    // Rc<Model> at [slot]: strong count +0, name String ptr +0x18, len +0x20. NaN = use the shared height.
    private float CrownAt(nint slot)
    {
        if (slot == 0 || !Got(slot, _pair.AsSpan(0, 8)))
            return float.NaN;
        var model = (nint)BinaryPrimitives.ReadInt64LittleEndian(_pair);
        if (model == 0 || !Got(model, _model))
            return float.NaN;
        var strong = BinaryPrimitives.ReadInt64LittleEndian(_model);
        var name = (nint)BinaryPrimitives.ReadInt64LittleEndian(_model.AsSpan(M_NamePtr));
        var len = BinaryPrimitives.ReadInt64LittleEndian(_model.AsSpan(M_NameLen));
        if (strong is <= 0 or > 0xFFFFFF || len != ModelHeights.NameLength || name == 0)
            return float.NaN;
        for (var i = 0; i < ModelCache; i++)
            if (_cSlot[i] == slot && _cModel[i] == model && _cName[i] == name)
                return _cCrown[i];
        if (!Got(name, _name))
            return float.NaN;
        var crown = ModelHeights.Crown(_name);
        // The slot must still hold the same model after the name read.
        if (!Got(slot, _pair.AsSpan(0, 8)) || (nint)BinaryPrimitives.ReadInt64LittleEndian(_pair) != model)
            return float.NaN;
        var k = _cNext;
        _cNext = (_cNext + 1) % ModelCache;
        _cSlot[k] = slot;
        _cModel[k] = model;
        _cName[k] = name;
        _cCrown[k] = crown;
        return crown;
    }

    private void ClearModels()
    {
        Array.Clear(_cSlot);
        Array.Clear(_cModel);
        Array.Clear(_cName);
        _cNext = 0;
    }

    /// <summary>Data offset of the gate getter when its bytes have the known shape, else -1.</summary>
    public static int GateDisp(ReadOnlySpan<byte> code)
    {
        if (code.Length < GateShapeLen)
            return -1;
        for (var i = 0; i < GateShapeLen; i++)
            if (i is < 6 or > 9 && code[i] != GateShape[i])
                return -1;
        var disp = BinaryPrimitives.ReadInt32LittleEndian(code[6..]);
        return disp is >= 0 and < 0x10000 ? disp : -1;
    }

    private static bool Vec3(ReadOnlySpan<byte> b, out Vector3 v)
    {
        v = new Vector3(BinaryPrimitives.ReadSingleLittleEndian(b), BinaryPrimitives.ReadSingleLittleEndian(b[4..]), BinaryPrimitives.ReadSingleLittleEndian(b[8..]));
        return float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z) && MathF.Abs(v.X) < 1e6f && MathF.Abs(v.Y) < 1e6f && MathF.Abs(v.Z) < 1e6f;
    }

    // Field: the vanilla cursor's own point (TI +0x24/+0x28), drawn only while H+0x5343 is set.
    private Read Field(nint h, ReadOnlySpan<byte> hud)
    {
        Kind = MarkerKind.None;
        if (hud[H_Current] == 0 || !Gates.WindowShown(hud) || Gates.U32(hud, TI + TI_OnScreen) != 1)
            return Read.None;
        var cx = (int)Gates.U32(hud, TI + TI_X);
        var cy = (int)Gates.U32(hud, TI + TI_Y);
        if (!MarkerMath.InView(cx, cy))
            return Read.None;
        var kind = FieldKind(hud[TI + TI_Investigate] != 0, hud[TI + TI_HasSp] != 0, Got(h + H_TiKind, _pair.AsSpan(0, 4)) ? (int)BinaryPrimitives.ReadUInt32LittleEndian(_pair) : -1);
        Kind = kind;
        Cx = cx;
        Cy = cy - FieldLift(kind);
        Alpha = Math.Clamp((int)Gates.U32(hud, H_FieldAlpha), 0, 0x80) / 128f;
        return Alpha > 0f ? Read.Shown : Read.None;
    }

    /// <summary>S+0x7370 kind 0..5 (enemy, player, NPC, symbol, treasure, spring); other values fall back to the TI flags.</summary>
    public static MarkerKind FieldKind(bool investigate, bool hasSp, int tiKind) => tiKind switch
    {
        0 => MarkerKind.Enemy,
        1 => MarkerKind.Player,
        2 => MarkerKind.FieldNpc,
        3 or 4 or 5 => MarkerKind.Object,
        _ => investigate ? MarkerKind.Object : hasSp ? MarkerKind.Player : MarkerKind.Enemy,
    };

    // Enemies sit mid-body (0.45 h), NPCs and objects at the feet or pivot; heights are not readable, so constant canvas lifts.
    public static float FieldLift(MarkerKind kind) => kind switch
    {
        MarkerKind.Enemy => 34f,
        MarkerKind.Player => 40f,
        MarkerKind.FieldNpc => 62f,
        _ => 22f,
    };
}

/// <summary>Resolves and checks the town marker's code facts, one signature per call so start-up has no long scan.</summary>
internal sealed class MarkerSigs
{
    // Extract checks: (offset in match, expected i32).
    internal const string CameraSig = "48 8B 8D ?? ?? ?? ?? 0F B6 81 ?? ?? ?? ?? 88 85 ?? ?? ?? ?? 48 8D 91 ?? ?? ?? ?? C6 85 ?? ?? ?? ?? 01 48 8D 8D ?? ?? ?? ?? 48 89 95 ?? ?? ?? ??";
    internal const string AreaSig = "41 8B B7 ?? ?? ?? ?? 66 89 B5 ?? ?? ?? ?? FF CE 66 83 FE 05 76 ?? 48 8D 85 ?? ?? ?? ?? 48 89 85 ?? ?? ?? ?? 48 8D 05 ?? ?? ?? ?? 48 89 85 ?? ?? ?? ??";
    internal const string HeightSig = "48 8B 85 ?? ?? ?? ?? 0F 10 00 0F 10 48 10 0F 10 50 20 0F 10 58 30 0F 29 9D ?? ?? ?? ?? 0F 29 95 ?? ?? ?? ?? 0F 29 8D ?? ?? ?? ?? 0F 29 85 ?? ?? ?? ?? 49 8D 87 ?? ?? ?? ??";
    internal const string PlayerMapSig = "49 8B 80 ?? ?? ?? ?? 49 8B 88 ?? ?? ?? ?? 48 01 C1 48 FF C1 66 0F 6F 00 66 0F D7 D0 F7 D2 66 89 95 ?? ?? ?? ?? 48 89 85 ?? ?? ?? ?? 48 83 C0 10 48 89 85 ?? ?? ?? ?? 48 89 8D ?? ?? ?? ?? 49 8B 80 ?? ?? ?? ?? 48 89 85 ?? ?? ?? ?? 4C 89 85 ?? ?? ?? ?? 4C 89 85 ?? ?? ?? ?? C6 85 ?? ?? ?? ?? 01 48 8D 8D ?? ?? ?? ?? 48 8D 95 ?? ?? ?? ?? E8 ?? ?? ?? ??";
    internal const string NpcListSig = "49 8B 87 ?? ?? ?? ?? 48 85 C0 0F 84 ?? ?? ?? ?? 89 B5 ?? ?? ?? ?? 49 8B 9F ?? ?? ?? ?? 48 69 F0 10 02 00 00 31 FF F3 44 0F 10 1D ?? ?? ?? ??";
    internal const string NpcLabelSig = "48 8B BF ?? ?? ?? ?? 8B B5 ?? ?? ?? ?? 49 8D 87 ?? ?? ?? ?? 48 89 85 ?? ?? ?? ?? 45 84 ED 0F 85 ?? ?? ?? ??";
    internal const string NpcPosSig = "41 8B 97 ?? ?? ?? ?? F3 41 0F 10 B7 ?? ?? ?? ?? 8B 8B ?? ?? ?? ?? 41 B0 01 E8 ?? ?? ?? ?? 25 FF FF FF 7F 66 0F 6E C0 44 0F 2E D8 72 ?? 8B 8B ?? ?? ?? ?? 41 8B 97 ?? ?? ?? ?? 41 B0 01";
    internal const string GruntyLabelSig = "F3 0F 10 0D ?? ?? ?? ?? 0F 2E C8 72 ?? 48 8D 3D ?? ?? ?? ?? 31 C0 41 F6 87 ?? ?? ?? ?? 01 B9 00 00 00 00 48 0F 44 CF 48 85 FF 48 0F 44 CF 49 89 8F ?? ?? ?? ?? 41 80 BF ?? ?? ?? ?? 02";
    internal const string GruntyPosSig = "41 8B 97 ?? ?? ?? ?? F3 41 0F 10 B7 ?? ?? ?? ?? B9 ?? ?? ?? ?? 41 B0 01 E8 ?? ?? ?? ?? 25 FF FF FF 7F 66 0F 6E C0 F3 44 0F 10 0D ?? ?? ?? ?? 44 0F 2E C8 0F 82 ?? ?? ?? ?? 41 8B 97 ?? ?? ?? ?? B9 ?? ?? ?? ?? 41 B0 01 E8 ?? ?? ?? ?? 89 F3 89 C6 41 8B 97 ?? ?? ?? ?? B9 ?? ?? ?? ?? 41 B0 01";
    internal const string ShopSig = "89 ?? C1 E0 04 48 8D 04 40 48 8D 0D ?? ?? ?? ?? 48 01 C1 48 89 8D ?? ?? ?? ?? 48 8D 0D ?? ?? ?? ?? 48 01 C1 48 89 8D ?? ?? ?? ??";
    internal const string GateSig = "49 8B 97 ?? ?? ?? ?? 49 8B 87 ?? ?? ?? ?? 48 8D 8D ?? ?? ?? ?? FF 50 38 83 BD ?? ?? ?? ?? 01 75 ?? F3 41 0F 10 BF ?? ?? ?? ?? F2 0F 10 B5 ?? ?? ?? ?? F2 41 0F 10 87 ?? ?? ?? ??";
    internal const string ModelSig = "48 8B 86 ?? ?? ?? ?? 48 8B 50 ?? 4C 8B 40 ?? 48 8D 8D ?? ?? ?? ?? E8 ?? ?? ?? ?? 90 48 8B 85 ?? ?? ?? ?? 0F 10 85";
    internal const string OwnCharaSig = "4C 89 EA 48 81 C2 ?? ?? ?? ?? 44 88 BD ?? ?? ?? ?? 44 88 BD ?? ?? ?? ?? 48 8D 8D ?? ?? ?? ?? 49 89 D8 41 89 C1 E8";
    internal const string RemoteCharaSig = "41 3B 86 ?? ?? ?? ?? 0F 94 C0 0F 98 C2 08 C2 0F 85 ?? ?? ?? ?? 49 8D 7E ?? 44 0F B6 8D ?? ?? ?? ?? 48 89 FA 4C 8B 85 ?? ?? ?? ?? E8";
    internal const string NpcModelSig = "49 8B 84 24 ?? ?? ?? ?? 49 8B 8C 24 ?? ?? ?? ?? 48 8B 49 10 48 8B 90 ?? ?? ?? ?? 48 39 D1 0F 83";
    // Shop table: lea rcx,[rip+disp] with disp at 12, instruction end 16. Grunty label: disp at 16, end 20; position immediates at 89/65/17.
    internal const int ShopDispAt = 12, ShopEnd = 16, GruntyDispAt = 16, GruntyEnd = 20, GruntyX = 89, GruntyY = 65, GruntyZ = 17;

    internal static readonly (string Id, string Pattern, (int At, int Want)[] Checks)[] All =
    {
        ("partyhud-marker-camera", CameraSig, new[] { (23, MarkerSource.T_View + 0x40), (10, MarkerSource.H_Widescreen) }),
        ("partyhud-marker-area", AreaSig, new[] { (3, MarkerSource.T_Area) }),
        ("partyhud-marker-height", HeightSig, new[] { (53, MarkerSource.T_Height) }),
        ("partyhud-marker-players", PlayerMapSig, new[] { (3, MarkerSource.T_Players), (10, MarkerSource.T_Players + 8), (65, MarkerSource.T_Players + 0x18) }),
        ("partyhud-marker-npcs", NpcListSig, new[] { (3, MarkerSource.T_Npcs + 8), (25, MarkerSource.T_Npcs) }),
        ("partyhud-marker-npclabel", NpcLabelSig, new[] { (3, MarkerSource.N_Label) }),
        ("partyhud-marker-npcpos", NpcPosSig, new[] { (18, MarkerSource.N_Label + 0x10), (47, MarkerSource.N_Label + 0xC), (3, MarkerSource.T_Own + 8), (54, MarkerSource.T_Own + 4) }),
        ("partyhud-marker-gruntylabel", GruntyLabelSig, new[] { (25, Gates.HudUp), (49, MarkerSource.H_NpcLabel) }),
        ("partyhud-marker-gruntypos", GruntyPosSig, new[] { (3, MarkerSource.T_Own + 8), (60, MarkerSource.T_Own + 4), (84, MarkerSource.T_Own) }),
        ("partyhud-marker-shops", ShopSig, Array.Empty<(int, int)>()),
        ("partyhud-marker-gate", GateSig, new[] { (3, MarkerSource.T_GateData), (10, MarkerSource.T_GateData + 8) }),
        ("partyhud-marker-model", ModelSig, new[] { (3, MarkerSource.C_Model) }),
        ("partyhud-marker-ownchara", OwnCharaSig, new[] { (6, MarkerSource.T_OwnChara) }),
        ("partyhud-marker-remotechara", RemoteCharaSig, Array.Empty<(int, int)>()),
        ("partyhud-marker-npcmodel", NpcModelSig, new[] { (4, MarkerSource.N_Model) }),
    };

    // disp8 checks: (signature id, offset in match, expected byte).
    internal static readonly (string Id, int At, byte Want)[] ByteChecks =
    {
        ("partyhud-marker-model", 10, MarkerSource.M_NamePtr),
        ("partyhud-marker-model", 14, MarkerSource.M_NameLen),
        ("partyhud-marker-remotechara", 24, MarkerSource.B_Chara - MarkerSource.B_Key),
    };

    private readonly PluginContext _ctx;
    private readonly nint[] _hits = new nint[All.Length];
    private int _next;
    private double _retry;

    public bool Done { get; private set; }
    public string Status { get; private set; } = "finding the game's town data";
    public bool Warn { get; private set; }

    public MarkerSigs(PluginContext ctx) => _ctx = ctx;

    public void Poll(MarkerSource m)
    {
        if (Done || _ctx.Game.Time < _retry)
            return;
        var mem = _ctx.Memory;
        if (!mem.Available)
        {
            _retry = _ctx.Game.Time + 5.0;
            return;
        }
        var (id, pattern, checks) = All[_next];
        var hit = mem.Resolve(id, pattern);
        foreach (var (at, want) in checks)
            if (hit != 0 && (!mem.Read<int>(hit + at, out var got) || got != want))
                hit = 0;
        foreach (var (bid, at, want) in ByteChecks)
            if (hit != 0 && bid == id && (!mem.Read<byte>(hit + at, out var got) || got != want))
                hit = 0;
        _hits[_next] = hit;
        if (++_next < All.Length)
            return;
        Done = true;
        m.Statics = Build(mem);
        _ctx.Log.Info($"target marker: {Status}");
    }

    private TownStatics Build(GameMemory mem)
    {
        nint Hit(int i) => _hits[i];
        var s = new TownStatics
        {
            Camera = Hit(0) != 0 && Hit(1) != 0,
            Height = Hit(2) != 0,
            Players = Hit(3) != 0,
            Npcs = Hit(4) != 0 && Hit(5) != 0 && Hit(6) != 0,
            Gate = Hit(10) != 0,
            Models = Hit(11) != 0,
            OwnChara = Hit(12) != 0,
            RemoteChara = Hit(13) != 0,
            NpcModels = Hit(14) != 0,
        };
        if (Hit(9) != 0 && mem.Read<int>(Hit(9) + ShopDispAt, out var sd))
            s.ShopBase = Hit(9) + ShopEnd + sd;
        if (Hit(7) != 0 && Hit(8) != 0 && mem.Read<int>(Hit(7) + GruntyDispAt, out var gd)
            && mem.Read<float>(Hit(8) + GruntyX, out var gx) && mem.Read<float>(Hit(8) + GruntyY, out var gy) && mem.Read<float>(Hit(8) + GruntyZ, out var gz))
        {
            s.GruntyLabel = Hit(7) + GruntyEnd + gd;
            s.GruntyPos = new Vector3(gx, gy, gz);
        }
        var missing = new List<string>();
        if (!s.Camera) missing.Add("town camera (no town marker)");
        if (!s.Height) missing.Add("head height (160 used)");
        if (!s.Players) missing.Add("players");
        if (!s.Npcs) missing.Add("NPCs");
        if (s.GruntyLabel == 0) missing.Add("Noble Grunty");
        if (s.ShopBase == 0) missing.Add("shops");
        if (!s.Gate) missing.Add("Chaos Gate");
        if (!s.Models || !s.OwnChara || !s.RemoteChara) missing.Add("player heights (fixed height used)");
        if (!s.Models || !s.NpcModels) missing.Add("NPC heights (fixed height used)");
        Status = missing.Count == 0 ? "all town targets found" : "not found on this client build: " + string.Join(", ", missing);
        Warn = missing.Count > 0;
        return s;
    }
}

/// <summary>aspect_mode from settings.xml, re-read off the render thread every few seconds.</summary>
internal sealed class AspectSetting
{
    private volatile int _mode = -1;
    private int _busy;
    private double _next;

    /// <summary>0 original, 1 widescreen, 2 stretch, -1 unknown; a failed read keeps the last good value.</summary>
    public int Mode => _mode;

    public void Poll(double now)
    {
        if (now < _next || Interlocked.Exchange(ref _busy, 1) == 1)
            return;
        _next = now + 5.0;
        ThreadPool.QueueUserWorkItem(_ =>
        {
            try
            {
                var m = ReadMode();
                if (m >= 0)
                    _mode = m;
            }
            catch (Exception) { }
            finally { Volatile.Write(ref _busy, 0); }
        });
    }

    // <root>\Data\Epitaph.exe keeps its settings in <root>\Settings\Public (PTR: Settings\PTR).
    private static int ReadMode()
    {
        var exe = Environment.ProcessPath;
        var dir = exe == null ? null : Path.GetDirectoryName(Path.GetFullPath(exe));
        if (dir == null || !Path.GetFileName(dir).Equals("Data", StringComparison.OrdinalIgnoreCase))
            return -1;
        var root = Path.GetDirectoryName(dir);
        if (root == null)
            return -1;
        var channel = Path.GetFileName(exe!).Contains("PTR", StringComparison.OrdinalIgnoreCase) ? "PTR" : "Public";
        var path = Path.Combine(root, "Settings", channel, "settings.xml");
        if (!File.Exists(path))
            return -1;
        using var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return MarkerMath.ParseAspect(XDocument.Load(f).Root?.Element("aspect_mode")?.Value);
    }
}

/// <summary>A small faceted downward triangle with a dark rim; tip = the point it marks.</summary>
internal static class MarkerArt
{
    internal const float BaseW = 13f, BaseH = 17f, BobPx = 1.5f, BobPeriod = 1.6f;

    internal static readonly Vector4 TealLight = Hud.Rgb(0x46E8D2), TealDark = Hud.Rgb(0x129886);
    internal static readonly Vector4 BlueLight = Hud.Rgb(0x8CCBFF), BlueDark = Hud.Rgb(0x2F6CD0);
    internal static readonly Vector4 GoldLight = Hud.Rgb(0xFFE27E), GoldDark = Hud.Rgb(0xC48E1A);
    internal static readonly Vector4 RedLight = Hud.Rgb(0xFF8470), RedDark = Hud.Rgb(0xBE2A1E);
    internal static readonly Vector4 Rim = Hud.Rgb(0x06120F);

    internal static (Vector4 Light, Vector4 Dark) Colours(MarkerKind kind, bool byType) => !byType ? (TealLight, TealDark) : kind switch
    {
        MarkerKind.Player => (BlueLight, BlueDark),
        MarkerKind.Enemy => (RedLight, RedDark),
        _ => (GoldLight, GoldDark),
    };

    internal static float Bob(double now) => BobPx * (0.5f + 0.5f * MathF.Sin((float)(now % 3600.0) * MathF.Tau / BobPeriod));

    internal static void Draw(Vector2 tip, float k, Vector4 light, Vector4 dark, float a)
    {
        var hw = BaseW * k / 2f;
        var h = BaseH * k;
        var rim = MathF.Max(1.2f, 1.6f * k);
        var tl = tip + new Vector2(-hw, -h);
        var tr = tip + new Vector2(hw, -h);
        var top = tip + new Vector2(0f, -h);
        // Rim: the same triangle grown by the rim width, so the outline has sharp corners.
        var s = rim / MathF.Sin(MathF.Atan2(h, hw));
        var sx = s + hw * rim / h;
        Span<Vector2> outer = stackalloc Vector2[] { tl + new Vector2(-sx, -rim), tr + new Vector2(sx, -rim), tip + new Vector2(0f, s * h / hw) };
        ChaosGate.Draw.Polygon(outer, Hud.A(Rim, a * 0.9f));
        ChaosGate.Draw.Triangle(tl, top, tip, Hud.A(light, a));
        ChaosGate.Draw.Triangle(top, tr, tip, Hud.A(dark, a));
        // Thin bright edge along the top for the facet look.
        ChaosGate.Draw.Line(tl + new Vector2(1f, 0.5f), top + new Vector2(0f, 0.5f), Hud.A(Hud.White, a * 0.55f), MathF.Max(1f, k * 0.8f));
    }
}
