using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Options;

namespace Trellis.Persistence.Identity.SecondFactor;

/// <summary>
/// Writes and reads the envelope an authenticator's seed is stored in (D21): <c>v1.</c> and the base64 of nonce (12),
/// ciphertext and tag (16), AES-256-GCM under HKDF-SHA256 of a configured key with the info <c>totp-secret/v1</c>, the
/// user's id as associated data, so a row copied under another user does not open. The first key of
/// <c>Authentication:SecondFactor:ProtectionKeys</c> protects; every key is tried to read. With no key configured both
/// directions throw: a host that enrols without a key is a programming error, never a seed written in clear. The
/// options are read when a member is called, so a host that binds nothing (the migration job) still constructs it.
/// </summary>
internal sealed class SecondFactorProtector(IOptions<SecondFactorOptions> options)
{
    private const string Prefix = "v1.";
    private const int NonceSize = 12;
    private const int TagSize = 16;
    private const int AesKeySize = 32;
    private const int UserIdSize = 16;

    private static readonly byte[] Info = Encoding.ASCII.GetBytes("totp-secret/v1");

    /// <summary>The envelope of <paramref name="secret"/> for <paramref name="userId"/>, under the first key, with a fresh nonce.</summary>
    public string Protect(Guid userId, ReadOnlySpan<byte> secret)
    {
        IReadOnlyList<string> keys = Keys();
        byte[] body = new byte[NonceSize + secret.Length + TagSize];
        Span<byte> nonce = body.AsSpan(0, NonceSize);
        RandomNumberGenerator.Fill(nonce);
        Span<byte> associated = stackalloc byte[UserIdSize];
        WriteUserId(userId, associated);

        using var aes = new AesGcm(Derive(keys[0]), TagSize);
        aes.Encrypt(nonce, secret, body.AsSpan(NonceSize, secret.Length), body.AsSpan(NonceSize + secret.Length), associated);
        return Prefix + Convert.ToBase64String(body);
    }

    /// <summary>
    /// Opens an envelope for <paramref name="userId"/>; false when it is not an envelope or no key opens it.
    /// <paramref name="underCurrentKey"/> says it opened under the first key; false asks the caller to write it back.
    /// </summary>
    public bool TryUnprotect(Guid userId, string envelope, out byte[] secret, out bool underCurrentKey)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        IReadOnlyList<string> keys = Keys();
        secret = [];
        underCurrentKey = false;

        if (!envelope.StartsWith(Prefix, StringComparison.Ordinal))
        {
            return false;
        }

        byte[] body;
        try
        {
            body = Convert.FromBase64String(envelope[Prefix.Length..]);
        }
        catch (FormatException)
        {
            return false;
        }

        if (body.Length < NonceSize + 1 + TagSize)
        {
            return false;
        }

        Span<byte> associated = stackalloc byte[UserIdSize];
        WriteUserId(userId, associated);
        int length = body.Length - NonceSize - TagSize;
        byte[] plain = new byte[length];
        for (int i = 0; i < keys.Count; i++)
        {
            using var aes = new AesGcm(Derive(keys[i]), TagSize);
            try
            {
                aes.Decrypt(body.AsSpan(0, NonceSize), body.AsSpan(NonceSize, length), body.AsSpan(NonceSize + length), plain, associated);
            }
            catch (AuthenticationTagMismatchException)
            {
                continue;
            }

            secret = plain;
            underCurrentKey = i == 0;
            return true;
        }

        return false;
    }

    private IReadOnlyList<string> Keys()
    {
        IReadOnlyList<string> keys = options.Value.ProtectionKeys;
        if (keys.Count == 0)
        {
            throw new InvalidOperationException(
                "Authentication:SecondFactor:ProtectionKeys holds no key, so no authenticator can be protected or read. " +
                "Configure at least one key of 32 characters or more.");
        }

        return keys;
    }

    private static byte[] Derive(string configured) =>
        HKDF.DeriveKey(HashAlgorithmName.SHA256, Encoding.UTF8.GetBytes(configured), AesKeySize, salt: [], info: Info);

    private static void WriteUserId(Guid userId, Span<byte> destination)
    {
        if (!userId.TryWriteBytes(destination))
        {
            throw new InvalidOperationException("A user id is 16 bytes.");
        }
    }
}
