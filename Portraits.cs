using System.Collections.Concurrent;
using System.IO.Compression;
using System.Text;
using ChaosGate;

namespace PartyHud;

/// <summary>Decodes the HUD portraits (xf*.ccs in DATA.BIN) from the player's own ISO, on a worker thread.</summary>
public sealed class Portraits : IDisposable
{
    private const int Sector = 0x800, Crop = 96;
    private static readonly byte[] FaceGroupPath = Encoding.ASCII.GetBytes("cdrom0:\\DATA\\face.bin\0");

    private readonly PluginContext _ctx;
    private readonly ConcurrentDictionary<string, GameTexture?> _textures = new();
    private readonly ConcurrentDictionary<string, byte> _pending = new();
    private readonly object _ioLock = new();
    // Guards texture creation against Dispose; never held during disc reads, so Dispose does not wait on them.
    private readonly object _texLock = new();
    private volatile bool _disposed;
    private Dictionary<string, (long Offset, int Packed)>? _index;
    private string? _iso;
    private long _dataOffset;
    private volatile bool _failed;

    private string _status = "idle";

    public string Status => _iconsState == IconsFailed && !_failed ? "Buff and debuff icons could not be read from the disc image." : _status;
    /// <summary>Status reports a failure the player should see.</summary>
    public bool Warn => _failed || _iconsState == IconsFailed;

    public Portraits(PluginContext ctx) => _ctx = ctx;

    /// <summary>The texture for a face name, or null while it loads or when it cannot be found.</summary>
    public GameTexture? Get(string face)
    {
        if (face.Length == 0 || _failed || _disposed)
            return null;
        if (_textures.TryGetValue(face, out var tex))
            return tex;
        if (_pending.TryAdd(face, 0))
            Task.Run(() => Load(face));
        return null;
    }

    // Condition icons: TEX_xicon00 in DATA.BIN member xwindow.cmp, 32x32 cells, 4 per row, cell k = condition bit k.
    private const long IconsOffset = 0x33800;
    private const int IconsPacked = 31320;
    private const int IconsIdle = 0, IconsLoading = 1, IconsReady = 2, IconsFailed = 3;
    private volatile GameTexture? _icons;
    private volatile int _iconsState;

    public GameTexture? Icons
    {
        get
        {
            if (_iconsState == IconsIdle && !_failed && !_disposed)
            {
                _iconsState = IconsLoading;
                Task.Run(LoadIcons);
            }
            return _icons;
        }
    }

    /// <summary>The condition icons cannot load this session (starts the load when it has not run yet).</summary>
    public bool IconsMissing => Icons == null && (_failed || _iconsState == IconsFailed);

    private void LoadIcons()
    {
        try
        {
            lock (_ioLock)
            {
                if (_failed || (_index == null && !Open()))
                    return;
                var blob = new byte[IconsPacked];
                using (var f = File.OpenRead(_iso!))
                {
                    f.Position = _dataOffset + IconsOffset;
                    f.ReadExactly(blob);
                }
                using var gz = new GZipStream(new MemoryStream(blob), CompressionMode.Decompress);
                using var ms = new MemoryStream();
                gz.CopyTo(ms);
                var rgba = Texture(ms.ToArray(), "TEX_xicon00", 0, 0, out var w, out var h);
                if (rgba == null)
                {
                    IconsFail("condition icons not found in the disc image");
                    return;
                }
                lock (_texLock)
                {
                    if (_disposed)
                        return;
                    _icons = GameTexture.Create(w, h, rgba);
                    if (_icons == null)
                        IconsFail("condition icons could not be uploaded");
                    else
                        _iconsState = IconsReady;
                }
            }
        }
        catch (Exception ex)
        {
            _ctx.Log.Error(ex, "condition icons");
            _iconsState = IconsFailed;
        }
    }

    private void IconsFail(string why)
    {
        _iconsState = IconsFailed;
        _ctx.Log.Info(why);
    }

    public void Dispose()
    {
        lock (_texLock)
        {
            _disposed = true;
            _icons?.Dispose();
            _icons = null;
            foreach (var t in _textures.Values)
                t?.Dispose();
            _textures.Clear();
        }
    }

    private void Load(string face)
    {
        try
        {
            var rgba = Decode(face);
            lock (_texLock)
            {
                if (!_disposed)
                    _textures[face] = rgba == null ? null : GameTexture.Create(Crop, Crop, rgba);
            }
        }
        catch (Exception ex)
        {
            _ctx.Log.Error(ex, $"portrait {face}");
            _textures[face] = null;
        }
        finally
        {
            _pending.TryRemove(face, out _);
        }
    }

    private byte[]? Decode(string face)
    {
        lock (_ioLock)
        {
            if (_failed || (_index == null && !Open()))
                return null;
            if (!_index!.TryGetValue(face.ToLowerInvariant(), out var e))
            {
                _status = $"{face} not on the disc";
                return null;
            }
            var blob = new byte[e.Packed];
            using (var f = File.OpenRead(_iso!))
            {
                f.Position = _dataOffset + e.Offset;
                f.ReadExactly(blob);
            }
            using var gz = new GZipStream(new MemoryStream(blob), CompressionMode.Decompress);
            using var ms = new MemoryStream();
            gz.CopyTo(ms);
            var rgba = Texture(ms.ToArray(), "TEX_" + face, Crop, Crop, out _, out _);
            if (rgba != null)
                _status = "portraits ready";
            return rgba;
        }
    }

    // Any failure here is final for the session, so the disc is not searched again for every face.
    private bool Open()
    {
        try
        {
            _iso = DiscImage.Find(out var why);
            if (_iso == null)
            {
                Fail(why);
                return false;
            }
            _ctx.Log.Info(why);
            using var f = File.OpenRead(_iso);
            var iso = new Iso9660(f);
            var (dataOff, _) = iso.Locate("DATA/DATA.BIN");
            var (elfOff, elfSize) = iso.Locate("HACK_01.ELF");
            _dataOffset = dataOff;
            var elf = new byte[elfSize];
            f.Position = elfOff;
            f.ReadExactly(elf);
            _index = FaceIndex(elf);
            _status = $"face index: {_index.Count} entries";
            return true;
        }
        catch (Exception ex)
        {
            _index = null;
            Fail($"game disc image could not be read ({ex.Message})");
            return false;
        }
    }

    private void Fail(string why)
    {
        _failed = true;
        _status = why;
        _ctx.Log.Info(why);
    }

    // HACK_01.ELF lists every face.bin member: name[0x20], offset, packed, expanded, from a u64 base in DATA.BIN.
    private static Dictionary<string, (long, int)> FaceIndex(byte[] elf)
    {
        var segs = new List<(uint Va, uint Off, uint Size)>();
        var phoff = BitConverter.ToUInt32(elf, 0x1C);
        int phentsize = BitConverter.ToUInt16(elf, 0x2A), phnum = BitConverter.ToUInt16(elf, 0x2C);
        for (var i = 0; i < phnum; i++)
        {
            var p = (int)phoff + i * phentsize;
            var filesz = BitConverter.ToUInt32(elf, p + 16);
            if (filesz != 0)
                segs.Add((BitConverter.ToUInt32(elf, p + 8), BitConverter.ToUInt32(elf, p + 4), filesz));
        }
        int VaToOff(uint va)
        {
            foreach (var s in segs)
                if (va >= s.Va && va < s.Va + s.Size)
                    return (int)(s.Off + va - s.Va);
            return -1;
        }
        uint OffToVa(int off)
        {
            foreach (var s in segs)
                if (off >= s.Off && off < s.Off + s.Size)
                    return (uint)(s.Va + off - s.Off);
            return 0;
        }

        var str = elf.AsSpan().IndexOf(FaceGroupPath);
        if (str < 0)
            throw new InvalidDataException("face.bin path not found in HACK_01.ELF");
        var needle = BitConverter.GetBytes(OffToVa(str));
        var ptr = -1;
        for (var from = 0; ;)
        {
            var hit = elf.AsSpan(from).IndexOf(needle);
            if (hit < 0)
                break;
            hit += from;
            if (hit % 4 == 0) { ptr = hit; break; }
            from = hit + 1;
        }
        if (ptr < 0)
            throw new InvalidDataException("face.bin path table not found");
        var first = ptr;
        while (true)
        {
            var q = VaToOff(BitConverter.ToUInt32(elf, first - 4));
            if (q < 0 || !Encoding.ASCII.GetString(elf, q, 13).StartsWith("cdrom0:\\DATA\\"))
                break;
            first -= 4;
        }
        var group = (ptr - first) / 4;
        var pathsVa = OffToVa(first);
        var tableVa = BitConverter.ToUInt32(elf, VaToOff(pathsVa + 0x60) + 4 * group);
        var bases = VaToOff(pathsVa + 0xC0);
        var baseOff = (long)BitConverter.ToUInt64(elf, bases + 8 * group);
        var t = VaToOff(tableVa);
        var map = new Dictionary<string, (long, int)>();
        while (t >= 0 && t + 0x2C <= elf.Length && elf[t] != 0)
        {
            var end = Array.IndexOf(elf, (byte)0, t, 0x20);
            var name = Encoding.ASCII.GetString(elf, t, (end < 0 ? t + 0x20 : end) - t).ToLowerInvariant();
            if (name.EndsWith(".ccs"))
                name = name[..^4];
            map[name] = (baseOff + BitConverter.ToUInt32(elf, t + 0x20), (int)BitConverter.ToUInt32(elf, t + 0x24));
            t += 0x2C;
        }
        return map;
    }

    // CCS: blocks of (u32 type, u32 words, payload). 0002 names objects, 0300 is a texture, 0400 a palette.
    private static byte[]? Texture(byte[] d, string texName, int cropW, int cropH, out int outW, out int outH)
    {
        var texId = -1;
        var cluts = new Dictionary<uint, (int Pos, int Count)>();
        int texPos = -1, texLen = 0;
        for (var p = 0; p + 8 <= d.Length;)
        {
            var type = BitConverter.ToUInt32(d, p);
            var words = BitConverter.ToUInt32(d, p + 4);
            var pl = p + 8;
            var len = (int)Math.Min((long)words * 4, d.Length - pl);
            if (type == 0xCCCC0002 && texId < 0)
            {
                var files = BitConverter.ToInt32(d, pl);
                var objs = BitConverter.ToInt32(d, pl + 4);
                var q = pl + 8 + files * 32;
                for (var i = 0; i < objs; i++)
                {
                    var o = q + i * 32;
                    var end = Array.IndexOf(d, (byte)0, o, 30);
                    if (Encoding.ASCII.GetString(d, o, (end < 0 ? o + 30 : end) - o) == texName) { texId = i; break; }
                }
            }
            else if (type == 0xCCCC0400)
                cluts[BitConverter.ToUInt32(d, pl)] = (pl + 20, BitConverter.ToInt32(d, pl + 16));
            else if (type == 0xCCCC0300 && texId >= 0 && BitConverter.ToUInt32(d, pl) == (uint)texId)
                (texPos, texLen) = (pl, len);
            p = pl + (int)Math.Min((long)words * 4, d.Length - pl);
        }
        outW = outH = 0;
        if (texPos < 0 || texLen < 28)
            return null;
        var clutId = BitConverter.ToUInt32(d, texPos + 4);
        int fmt = d[texPos + 13], w = 1 << d[texPos + 16], h = 1 << d[texPos + 17];
        if (cropW == 0) (cropW, cropH) = (w, h);
        if (!cluts.TryGetValue(clutId, out var clut) || w < cropW || h < cropH || fmt is not (0x13 or 0x14))
            return null;
        (outW, outH) = (cropW, cropH);
        var px = texPos + 28;
        if (px + (fmt == 0x13 ? w * h : w * h / 2) > d.Length)
            return null;
        var outRgba = new byte[cropW * cropH * 4];
        for (var y = 0; y < cropH; y++)
        {
            var srcRow = h - 1 - y;
            for (var x = 0; x < cropW; x++)
            {
                var i = srcRow * w + x;
                int index = fmt == 0x13 ? d[px + i] : (i & 1) == 0 ? d[px + i / 2] & 15 : d[px + i / 2] >> 4;
                if (index >= clut.Count)
                    continue;
                var c = clut.Pos + index * 4;
                var o = (y * cropW + x) * 4;
                outRgba[o] = d[c];
                outRgba[o + 1] = d[c + 1];
                outRgba[o + 2] = d[c + 2];
                outRgba[o + 3] = d[c + 3] >= 0x80 ? (byte)255 : (byte)(d[c + 3] * 2);
            }
        }
        return outRgba;
    }

    private sealed class Iso9660
    {
        private readonly Stream _f;
        private readonly byte[] _root = new byte[34];

        public Iso9660(Stream f)
        {
            _f = f;
            var pvd = new byte[Sector];
            f.Position = 16 * Sector;
            f.ReadExactly(pvd);
            if (Encoding.ASCII.GetString(pvd, 1, 5) != "CD001")
                throw new InvalidDataException("not an ISO9660 image");
            Array.Copy(pvd, 156, _root, 0, 34);
        }

        public bool Exists(string path)
        {
            try
            {
                Locate(path);
                return true;
            }
            catch (FileNotFoundException)
            {
                return false;
            }
        }

        public (long Offset, int Size) Locate(string path)
        {
            long lba = BitConverter.ToUInt32(_root, 2);
            var size = BitConverter.ToInt32(_root, 10);
            foreach (var part in path.Split('/'))
            {
                var data = new byte[size];
                _f.Position = lba * Sector;
                _f.ReadExactly(data);
                var found = false;
                for (var p = 0; p < data.Length;)
                {
                    int n = data[p];
                    if (n == 0) { p = (p / Sector + 1) * Sector; continue; }
                    var name = Encoding.ASCII.GetString(data, p + 33, data[p + 32]).Split(';')[0];
                    if (name.Equals(part, StringComparison.OrdinalIgnoreCase))
                    {
                        lba = BitConverter.ToUInt32(data, p + 2);
                        size = BitConverter.ToInt32(data, p + 10);
                        found = true;
                        break;
                    }
                    p += n;
                }
                if (!found)
                    throw new FileNotFoundException(path);
            }
            return (lba * Sector, size);
        }
    }
}
