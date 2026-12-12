using System.Security.Cryptography;
using System.Text;

namespace Trellis.Persistence.Identity.SecondFactor;

/// <summary>
/// Recovery codes (D25): ten of 25 symbols from Identity's alphabet of 26 (no vowels, nothing that reads as another),
/// 117 random bits each, shown as five groups of five; read back without spaces or dashes, upper-cased; stored as the
/// lower-case hex of SHA-256.
/// </summary>
internal static class RecoveryCodes
{
    public const int Count = 10;

    public const int Length = 25;

    private const int GroupLength = 5;

    private const string Alphabet = "23456789BCDFGHJKMNPQRTVWXY";

    /// <summary>Ten fresh codes, as they are shown: <c>XXXXX-XXXXX-XXXXX-XXXXX-XXXXX</c>.</summary>
    public static IReadOnlyList<string> Generate()
    {
        var codes = new string[Count];
        for (int i = 0; i < Count; i++)
        {
            var text = new StringBuilder(Length + (Length / GroupLength) - 1);
            for (int j = 0; j < Length; j++)
            {
                if (j > 0 && j % GroupLength == 0)
                {
                    text.Append('-');
                }

                text.Append(Alphabet[RandomNumberGenerator.GetInt32(Alphabet.Length)]);
            }

            codes[i] = text.ToString();
        }

        return codes;
    }

    /// <summary>A code as typed, read back: spaces and dashes removed, upper-cased.</summary>
    public static string Normalise(string code)
    {
        ArgumentNullException.ThrowIfNull(code);
        return string.Concat(code.Where(static c => c is not (' ' or '-')).Select(char.ToUpperInvariant));
    }

    /// <summary>What is stored for a code: the lower-case hex SHA-256 of its normalised form.</summary>
    public static string HashOf(string code) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Normalise(code))));
}
