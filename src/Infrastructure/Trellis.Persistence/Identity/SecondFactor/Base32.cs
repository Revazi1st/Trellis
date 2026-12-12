namespace Trellis.Persistence.Identity.SecondFactor;

/// <summary>
/// RFC 4648's base32 (A to Z, 2 to 7) without padding: the form an <c>otpauth</c> address and a typed key take
/// (Key-Uri-Format). Written by hand because the framework's encoder is internal.
/// </summary>
internal static class Base32
{
    private const string Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";

    public static string Encode(ReadOnlySpan<byte> data)
    {
        if (data.IsEmpty)
        {
            return string.Empty;
        }

        Span<char> text = data.Length <= 64 ? stackalloc char[((data.Length * 8) + 4) / 5] : new char[((data.Length * 8) + 4) / 5];
        int written = 0;
        int buffer = 0;
        int bits = 0;
        foreach (byte b in data)
        {
            buffer = ((buffer << 8) | b) & 0xFFFF;
            bits += 8;
            while (bits >= 5)
            {
                bits -= 5;
                text[written++] = Alphabet[(buffer >> bits) & 0x1F];
            }
        }

        if (bits > 0)
        {
            text[written++] = Alphabet[(buffer << (5 - bits)) & 0x1F];
        }

        return new string(text[..written]);
    }
}
