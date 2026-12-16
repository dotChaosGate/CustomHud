using System.Buffers.Binary;
using System.Text;
using ChaosGate;

namespace PartyHud;

/// <summary>The town player card's menu (player_interaction 0x1406EF0D0, menu state): four rows, their grey state, cursor
/// and fade. Rows follow the game's row builder 0x1406EEBB0 from list membership by player id only.</summary>
public sealed class CardMenuSource
{
    // Label base = match + 7 + disp32@3; the ten labels follow it back to back without terminators.
    public const string LabelSig = "48 8D 0D ?? ?? ?? ?? 48 89 8D ?? ?? ?? ?? 84 C0 74 ?? B8 09 00 00 00";
    // Input handler 0x1406F0400 loads the menu block, then closes it: disp32 @3 id lo, @10 id hi, @17 cursor, @24 alpha,
    // @31 state load, @37 state store.
    public const string InputStateSig = "4C 8B A1 ?? ?? ?? ?? 4C 8B B9 ?? ?? ?? ?? 48 8B 99 ?? ?? ?? ?? 44 8B B1 ?? ?? ?? ?? 0F B6 B9 ?? ?? ?? ?? C6 81 ?? ?? ?? ?? 02";
    // Draw menu branch 0x1406EF99B: disp32 @2 state, @15 alpha.
    public const string DrawStateSig = "80 BB ?? ?? ?? ?? 02 0F 84 ?? ?? ?? ?? 8B 9B ?? ?? ?? ?? 48 8D 8D ?? ?? ?? ?? 4C 89 F2 E8 ?? ?? ?? ?? 90 31 C0 41 BE 48 48 48 00 F3 0F 10 35 ?? ?? ?? ??";

    public const int H_State = Gates.MenuState, H_MenuId = 0x37D0, H_Cursor = 0x37E0, H_Alpha = 0x38E8, H_Target = 0x51F7;
    public const int RowCount = 4, MaxList = 1024;
    private const double Hold = 0.2;

    /// <summary>Label index into the game's table, in table order.</summary>
    public enum Label { SendCard, CardSent, CardExchanged, ReceiveCard, PartyInvite, InviteSent, InParty, AcceptInvite, Inspect, Trade }
    // (offset, length) of each label from the base.
    public static readonly (int At, int Len)[] LabelSpans = { (0x00, 9), (0x09, 9), (0x12, 14), (0x20, 12), (0x2C, 12), (0x38, 11), (0x43, 8), (0x4B, 13), (0x58, 7), (0x5F, 5) };
    public static readonly string[] Expected = { "Send Card", "Card Sent", "Card Exchanged", "Receive Card", "Party Invite", "Invite Sent", "In Party", "Accept Invite", "Inspect", "Trade" };

    // Vec {cap, ptr, len}: ptr offset in H, entry stride, id offset in the entry.
    public readonly record struct ListAt(int Ptr, int Stride, int Id);
    public static readonly ListAt IncomingCards = new(0xCC8, 0xA8, 0x18), CardList = new(0xCB0, 0xB0, 0x18), SentCards = new(0xCF8, 0x10, 0x00);
    public static readonly ListAt IncomingInvites = new(0xCE0, 0xA8, 0x18), PartyRecords = new(0xE60, 0xA8, 0x18), SentInvites = new(0xD10, 0x10, 0x00);
    // Option tag of the party records; None (-1) means no party.
    public const int H_PartyTag = 0xE58;
    // Vec headers re-read after the rows are decided, to catch a list rebuilt mid-read.
    private const int ListsFrom = 0xCA8, ListsTo = 0xD20, PartyFrom = 0xE58, PartyTo = 0xE70;

    private readonly PluginContext _ctx;
    private readonly ReadFn _read;
    private readonly byte[] _check = new byte[ListsTo - ListsFrom], _checkParty = new byte[PartyTo - PartyFrom];
    private readonly Label[] _labelsNow = new Label[RowCount];
    private readonly bool[] _enabledNow = new bool[RowCount];
    private string[]? _labels;
    private bool _failed, _held;
    private double _nextTry, _lastShown = double.NegativeInfinity;

    public readonly string[] Rows = { "", "", "", "" };
    public readonly bool[] Enabled = new bool[RowCount];
    public int Cursor { get; private set; }
    /// <summary>0..1, the menu's fade-in; rows and cursor use it, the card does not.</summary>
    public float Alpha { get; private set; }
    public bool Visible { get; private set; }
    /// <summary>Labels and offsets checked and this frame read cleanly, so the game's menu may be hidden.</summary>
    public bool Ok { get; private set; }
    /// <summary>The menu's own target id differs from the facing id; the game closes the menu on its next input step.</summary>
    public bool IdMismatch { get; private set; }
    public string Status { get; private set; } = "";
    public bool Warn => _failed;

    public CardMenuSource(PluginContext ctx, ReadFn read)
    {
        _ctx = ctx;
        _read = read;
    }

    /// <summary>hud = snapshot of H bytes 0..Gates.Size; open = TargetSource.CardMenu, eligible = TargetSource.CardEligible.</summary>
    public void Update(nint h, ReadOnlySpan<byte> hud, bool open, bool eligible, double now)
    {
        Visible = Ok = IdMismatch = false;
        if (hud.Length < Gates.Size)
        {
            _held = false;
            return;
        }
        LoadLabels();
        if (_labels == null)
            return;
        if (!open)
        {
            _held = false;
            Ok = true;
            return;
        }
        var alpha = Gates.U32(hud, H_Alpha);
        var cursor = Gates.U64(hud, H_Cursor);
        if (alpha > 0x80 || cursor >= RowCount)
        {
            _held = false;
            return;
        }
        Cursor = (int)cursor;
        Alpha = alpha / 128f;
        IdMismatch = !hud.Slice(H_MenuId, 16).SequenceEqual(hud.Slice(H_Target, 16));
        if (Decide(hud, eligible, _read, _labelsNow, _enabledNow) && Unchanged(h, hud))
        {
            for (var i = 0; i < RowCount; i++)
            {
                Rows[i] = _labels[(int)_labelsNow[i]];
                Enabled[i] = _enabledNow[i];
            }
            Visible = Ok = _held = true;
            _lastShown = now;
            return;
        }
        // A list moved while it was read: keep the last rows briefly.
        Visible = Ok = _held && now - _lastShown < Hold;
    }

    private bool Unchanged(nint h, ReadOnlySpan<byte> hud) =>
        _read(h + ListsFrom, _check) == _check.Length && _check.AsSpan().SequenceEqual(hud[ListsFrom..ListsTo])
        && _read(h + PartyFrom, _checkParty) == _checkParty.Length && _checkParty.AsSpan().SequenceEqual(hud[PartyFrom..PartyTo]);

    /// <summary>The four rows' labels and enabled states, first match wins per row as in the game; false when a list cannot be read.</summary>
    public static bool Decide(ReadOnlySpan<byte> h, bool eligible, ReadFn read, Span<Label> labels, Span<bool> enabled)
    {
        var id = h.Slice(H_Target, 16);
        // Rows 0, 2 and 3 are inline in the draw and test bit 0 of H+0x5344; row 1 comes from the row builder, which tests the byte.
        var e = Gates.U32(h, 0x5170) == 0 && (Gates.U8(h, 0x5344) & 1) != 0 && eligible;
        var e1 = Gates.U32(h, 0x5170) == 0 && Gates.U8(h, 0x5344) != 0 && eligible;
        var party = (long)Gates.U64(h, H_PartyTag) != -1;

        int m;
        if ((m = In(h, IncomingCards, id, read)) < 0)
            return false;
        if (m == 1)
            (labels[0], enabled[0]) = (Label.ReceiveCard, e);
        else
        {
            if ((m = In(h, CardList, id, read)) < 0)
                return false;
            if (m == 1)
                (labels[0], enabled[0]) = (Label.CardExchanged, false);
            else
            {
                if ((m = In(h, SentCards, id, read)) < 0)
                    return false;
                (labels[0], enabled[0]) = m == 1 ? (Label.CardSent, false) : (Label.SendCard, e);
            }
        }

        if ((m = In(h, IncomingInvites, id, read)) < 0)
            return false;
        if (m == 1)
            (labels[1], enabled[1]) = (Label.AcceptInvite, e1 && (Gates.U8(h, 0x5375) & 1) == 0 && Gates.U8(h, 0x5380) == 0);
        else
        {
            m = party ? In(h, PartyRecords, id, read) : 0;
            if (m < 0)
                return false;
            if (m == 1)
                (labels[1], enabled[1]) = (Label.InParty, false);
            else
            {
                if ((m = In(h, SentInvites, id, read)) < 0)
                    return false;
                if (m == 1)
                    (labels[1], enabled[1]) = (Label.InviteSent, false);
                else
                {
                    // 0x1406C8AE0 for a target in none of the invite, party or sent lists.
                    var ok = e1 && Gates.U8(h, 0x5375) == 0 && Gates.U16(h, 0x51A4) == 0 && Gates.U8(h, 0x5380) != 2
                             && (!party || Gates.U64(h, PartyRecords.Ptr + 8) <= 2);
                    if (ok)
                    {
                        if ((m = In(h, CardList, id, read)) < 0)
                            return false;
                        ok = m == 1;
                    }
                    (labels[1], enabled[1]) = (Label.PartyInvite, ok);
                }
            }
        }

        (labels[2], enabled[2]) = (Label.Inspect, e);
        // H+0x2788 is the own status entry's HP: no trade while at 0 HP.
        var trade = e && Gates.U64(h, 0x1BE0) == ulong.MaxValue && (Gates.U64(h, 0x2770) == ulong.MaxValue || BinaryPrimitives.ReadInt16LittleEndian(h[0x2788..]) != 0);
        (labels[3], enabled[3]) = (Label.Trade, trade);
        return true;
    }

    // 1 when an entry's 16-byte id equals id, 0 when none does, -1 when the list cannot be read. Reads only the id bytes.
    public static int In(ReadOnlySpan<byte> h, ListAt list, ReadOnlySpan<byte> id, ReadFn read)
    {
        var ptr = (nint)Gates.U64(h, list.Ptr);
        var len = (long)Gates.U64(h, list.Ptr + 8);
        if (len == 0)
            return 0;
        if (len is < 0 or > MaxList || ptr == 0)
            return -1;
        Span<byte> buf = stackalloc byte[16];
        for (var i = 0; i < len; i++)
        {
            if (read(ptr + (nint)(i * list.Stride) + list.Id, buf) != 16)
                return -1;
            if (buf.SequenceEqual(id))
                return 1;
        }
        return 0;
    }

    private void LoadLabels()
    {
        if (_labels != null || _failed || _ctx.Game.Time < _nextTry)
            return;
        _nextTry = _ctx.Game.Time + 5.0;
        var mem = _ctx.Memory;
        if (!mem.Available)
            return;
        if (!OffsetsMatch(mem))
        {
            Fail("town player menu: menu fields not found or different on this client build; the game's menu stays");
            return;
        }
        var match = mem.Resolve("partyhud-cardlabels", LabelSig);
        if (match == 0 || !mem.Read<int>(match + 3, out var disp))
        {
            Fail("town player menu: labels not found on this client build; the game's menu stays");
            return;
        }
        var last = LabelSpans[^1];
        var blob = new byte[last.At + last.Len];
        if (mem.ReadBytes(match + 7 + disp, blob) != blob.Length)
            return;
        var labels = ParseLabels(blob);
        if (labels == null)
        {
            Fail("town player menu: labels not readable; the game's menu stays");
            return;
        }
        _labels = labels;
        _ctx.Log.Info($"town player menu: {string.Join(", ", labels)}");
    }

    private static bool OffsetsMatch(GameMemory mem)
    {
        var input = mem.Resolve("partyhud-cardmenu-input", InputStateSig);
        var draw = mem.Resolve("partyhud-cardmenu-draw", DrawStateSig);
        if (input == 0 || draw == 0)
            return false;
        bool Is(nint at, int want) => mem.Read<int>(at, out var v) && v == want;
        return Is(input + 3, H_MenuId) && Is(input + 10, H_MenuId + 8) && Is(input + 17, H_Cursor) && Is(input + 24, H_Alpha)
               && Is(input + 31, H_State) && Is(input + 37, H_State) && Is(draw + 2, H_State) && Is(draw + 15, H_Alpha);
    }

    /// <summary>The ten labels from the back-to-back table; null unless each is the game's known text.</summary>
    public static string[]? ParseLabels(ReadOnlySpan<byte> blob)
    {
        var labels = new string[LabelSpans.Length];
        for (var i = 0; i < LabelSpans.Length; i++)
        {
            var (at, len) = LabelSpans[i];
            if (at + len > blob.Length)
                return null;
            var b = blob.Slice(at, len);
            if (!PromptSource.IsText(b))
                return null;
            labels[i] = Encoding.ASCII.GetString(b);
            if (labels[i] != Expected[i])
                return null;
        }
        return labels;
    }

    private void Fail(string log)
    {
        _failed = true;
        Status = log;
        _ctx.Log.Info(log);
    }
}
