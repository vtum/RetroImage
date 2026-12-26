namespace RetroImage.Core.FileSystems.Fat12;

/// <summary>
/// IBM PC code page 437, the character set DOS uses for 8.3 file names.
/// Built in so the engine does not depend on platform encoding providers.
/// </summary>
public static class CodePage437
{
    private const string Upper =
        "ÇüéâäàåçêëèïîìÄÅÉæÆôöòûùÿÖÜ¢£¥₧ƒáíóúñÑªº¿⌐¬½¼¡«»░▒▓│┤╡╢╖╕╣║╗╝╜╛┐└┴┬├─┼╞╟╚╔╩╦╠═╬╧╨╤╥╙╘╒╓╫╪┘┌█▄▌▐▀αßΓπΣσµτΦΘΩδ∞φε∩≡±≥≤⌠⌡÷≈°∙·√ⁿ²■ ";

    private static readonly Dictionary<char, byte> Reverse = BuildReverse();

    public static char ToChar(byte b) => b < 0x80 ? (char)b : Upper[b - 0x80];

    public static string GetString(ReadOnlySpan<byte> bytes)
    {
        var chars = new char[bytes.Length];
        for (int i = 0; i < bytes.Length; i++) chars[i] = ToChar(bytes[i]);
        return new string(chars);
    }

    /// <summary>Returns false when <paramref name="c"/> has no CP437 representation.</summary>
    public static bool TryGetByte(char c, out byte b)
    {
        if (c < 0x80) { b = (byte)c; return true; }
        return Reverse.TryGetValue(c, out b);
    }

    private static Dictionary<char, byte> BuildReverse()
    {
        var map = new Dictionary<char, byte>();
        for (int i = 0; i < Upper.Length; i++) map.TryAdd(Upper[i], (byte)(0x80 + i));
        return map;
    }
}
