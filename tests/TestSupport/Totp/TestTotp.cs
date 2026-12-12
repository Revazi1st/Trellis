using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;

namespace Trellis.TestSupport.Totp;

/// <summary>
/// The authenticator app a test plays: six-digit codes over 30-second steps (RFC 6238, HMAC-SHA1) from the base32 shared
/// key the API's setup answers (RFC 4648), written from the two RFCs with the BCL so a fact checks the server against code
/// it does not share. <see cref="NextCode"/> answers the current step's code, and never a step it already answered or a
/// step before the current one: the server takes each step once, so two calls inside one step give the current step and
/// the next (D22 accepts one step ahead). A fact that needs more than two codes moves its clock back first (spec 9.6.6,
/// FEA8); none moves the API's clock forward to get one. One source file, linked into IntegrationTests, ApiTests and
/// UiTests; <c>TestTotpTests</c> holds it to the RFCs' vectors.
/// </summary>
internal sealed class TestTotp(string base32Key, TimeProvider clock)
{
    private const int StepSeconds = 30;
    private const int Digits = 6;

    private readonly Lock _gate = new();
    private long? _lastStep;

    /// <summary>The current step's code; the step after the last one answered when that is later.</summary>
    public string NextCode()
    {
        lock (_gate)
        {
            long step = StepOf(clock.GetUtcNow());
            if (_lastStep is { } last && step <= last)
            {
                step = last + 1;
            }

            _lastStep = step;
            return CodeAt(base32Key, step);
        }
    }

    /// <summary>The code of a named step, for a fact that pins one or picks a code that is wrong.</summary>
    public static string CodeAt(string base32Key, long step)
    {
        byte[] key = DecodeBase32(base32Key);
        Span<byte> counter = stackalloc byte[sizeof(long)];
        BinaryPrimitives.WriteInt64BigEndian(counter, step);

#pragma warning disable CA5350 // RFC 6238's authenticators use HMAC-SHA1; this plays one.
        byte[] hash = HMACSHA1.HashData(key, counter);
#pragma warning restore CA5350

        int offset = hash[^1] & 0x0F;
        int binary = (BinaryPrimitives.ReadInt32BigEndian(hash.AsSpan(offset, 4)) & 0x7FFF_FFFF) % 1_000_000;
        return binary.ToString(CultureInfo.InvariantCulture).PadLeft(Digits, '0');
    }

    /// <summary>The step an instant falls in: whole 30-second periods since the Unix epoch.</summary>
    public static long StepOf(DateTimeOffset instant) => instant.ToUnixTimeSeconds() / StepSeconds;

    /// <summary>
    /// RFC 4648's base32 (A to Z, 2 to 7): padding, spaces and case ignored, as an authenticator app reads a typed key.
    /// </summary>
    public static byte[] DecodeBase32(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        const string Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";

        var bytes = new List<byte>(text.Length * 5 / 8);
        int buffer = 0;
        int bits = 0;
        foreach (char raw in text)
        {
            if (raw is '=' or ' ')
            {
                continue;
            }

            int value = Alphabet.IndexOf(char.ToUpperInvariant(raw), StringComparison.Ordinal);
            if (value < 0)
            {
                throw new FormatException($"'{raw}' is not a base32 character.");
            }

            buffer = (buffer << 5) | value;
            bits += 5;
            if (bits >= 8)
            {
                bits -= 8;
                bytes.Add((byte)(buffer >> bits));
                buffer &= (1 << bits) - 1;
            }
        }

        return [.. bytes];
    }
}
