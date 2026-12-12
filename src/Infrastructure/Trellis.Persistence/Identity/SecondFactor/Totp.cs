using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;

namespace Trellis.Persistence.Identity.SecondFactor;

/// <summary>
/// RFC 6238 with the only parameters authenticator apps honour: HMAC-SHA-1, six digits, 30-second steps counted from
/// the Unix epoch (D22).
/// </summary>
internal static class Totp
{
    public const int StepSeconds = 30;

    public const int Digits = 6;

    /// <summary>The code of one step: HMAC-SHA-1 over the step as eight big-endian bytes, dynamic truncation, modulo 10⁶.</summary>
    public static string Compute(ReadOnlySpan<byte> secret, long step)
    {
        Span<byte> counter = stackalloc byte[sizeof(long)];
        BinaryPrimitives.WriteInt64BigEndian(counter, step);

        Span<byte> hash = stackalloc byte[HMACSHA1.HashSizeInBytes];
#pragma warning disable CA5350 // RFC 6238 as authenticator apps implement it is HMAC-SHA1; the key, not the hash, is the secret.
        HMACSHA1.HashData(secret, counter, hash);
#pragma warning restore CA5350

        int offset = hash[^1] & 0x0F;
        int binary = (BinaryPrimitives.ReadInt32BigEndian(hash.Slice(offset, 4)) & 0x7FFF_FFFF) % 1_000_000;
        return binary.ToString("D6", CultureInfo.InvariantCulture);
    }

    /// <summary>The step an instant falls in: whole 30-second periods since the Unix epoch.</summary>
    public static long StepOf(DateTimeOffset instant) => instant.ToUnixTimeSeconds() / StepSeconds;
}
