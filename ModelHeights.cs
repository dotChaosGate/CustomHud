namespace PartyHud;

/// <summary>Crown height of the 369 PC bodies, from the disc (town idle pose), keyed by the model name.</summary>
public static partial class ModelHeights
{
    public const int NameLength = 8;
    private const string Classes = "tbhalw", Numbers = "123456789a", Sizes = "abcdefghi";
    private static readonly string[] Colours = { "rd", "bl", "yl", "gr", "br", "pp" };

    /// <summary>Table index of a model name `c` + class + number + size + `b_` + colour, or -1.</summary>
    public static int Index(ReadOnlySpan<byte> name)
    {
        if (name.Length != NameLength || name[0] != 'c' || name[4] != 'b' || name[5] != '_')
            return -1;
        var c = Classes.IndexOf((char)name[1]);
        var n = Numbers.IndexOf((char)name[2]);
        var s = Sizes.IndexOf((char)name[3]);
        if (c < 0 || n < 0 || s < 0 || !IsColour(name[6], name[7]))
            return -1;
        var i = (c * Numbers.Length + n) * Sizes.Length + s;
        return Crown10[i] != 0 ? i : -1;
    }

    private static bool IsColour(byte a, byte b)
    {
        foreach (var col in Colours)
            if (col[0] == a && col[1] == b)
                return true;
        return false;
    }

    /// <summary>Crown height above the feet, NaN when the name is not a PC body.</summary>
    public static float Crown(ReadOnlySpan<byte> name)
    {
        var i = Index(name);
        return i < 0 ? float.NaN : Crown10[i] / 10f;
    }

    /// <summary>Crown height of a body key such as "h1g", NaN when there is no such body.</summary>
    public static float CrownOfKey(string key)
    {
        if (key.Length != 3)
            return float.NaN;
        Span<byte> name = stackalloc byte[NameLength];
        name[0] = (byte)'c';
        for (var i = 0; i < 3; i++)
            name[1 + i] = (byte)key[i];
        "b_rd"u8.CopyTo(name[4..]);
        return Crown(name);
    }
}
