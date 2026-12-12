using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Options;
using Shouldly;
using Trellis.Persistence.Identity;
using Trellis.Persistence.Identity.SecondFactor;
using Xunit;

namespace Trellis.IntegrationTests.SecondFactor;

/// <summary>
/// The envelope an authenticator's seed is stored in (X2, D21): AES-256-GCM under a key derived from the configured one,
/// bound to the user's id. Every configured value here is built at run time.
/// </summary>
public sealed class SecondFactorProtectorTests
{
    private static readonly string First = string.Concat("protector-tests-first-", new string('a', 16));
    private static readonly string Second = string.Concat("protector-tests-second-", new string('b', 16));

    [Fact]
    public void A_seed_comes_back_from_its_envelope_under_the_first_key()
    {
        var protector = Protector(First);
        var user = Guid.NewGuid();
        byte[] seed = RandomNumberGenerator.GetBytes(20);

        string envelope = protector.Protect(user, seed);

        envelope.ShouldStartWith("v1.");
        protector.TryUnprotect(user, envelope, out byte[] read, out bool underCurrent).ShouldBeTrue();
        read.ShouldBe(seed);
        underCurrent.ShouldBeTrue();
    }

    [Fact]
    public void The_envelope_holds_neither_the_seeds_bytes_nor_its_base32()
    {
        var protector = Protector(First);
        var user = Guid.NewGuid();
        byte[] seed = RandomNumberGenerator.GetBytes(20);

        string envelope = protector.Protect(user, seed);
        byte[] body = Convert.FromBase64String(envelope["v1.".Length..]);

        envelope.ShouldNotContain(Base32.Encode(seed), Case.Insensitive);
        envelope.ShouldNotContain(Convert.ToBase64String(seed), Case.Sensitive);
        body.AsSpan().IndexOf(seed).ShouldBe(-1);
        body.Length.ShouldBe(12 + seed.Length + 16);
    }

    [Fact]
    public void Two_envelopes_of_one_seed_differ()
    {
        var protector = Protector(First);
        var user = Guid.NewGuid();
        byte[] seed = RandomNumberGenerator.GetBytes(20);

        protector.Protect(user, seed).ShouldNotBe(protector.Protect(user, seed), StringComparer.Ordinal);
    }

    [Fact]
    public void An_envelope_copied_to_another_user_does_not_read()
    {
        var protector = Protector(First);
        string envelope = protector.Protect(Guid.NewGuid(), RandomNumberGenerator.GetBytes(20));

        protector.TryUnprotect(Guid.NewGuid(), envelope, out _, out _).ShouldBeFalse();
    }

    [Fact]
    public void An_envelope_with_a_flipped_byte_does_not_read()
    {
        var protector = Protector(First);
        var user = Guid.NewGuid();
        string envelope = protector.Protect(user, RandomNumberGenerator.GetBytes(20));
        byte[] body = Convert.FromBase64String(envelope["v1.".Length..]);
        body[20] ^= 0x01;

        protector.TryUnprotect(user, "v1." + Convert.ToBase64String(body), out _, out _).ShouldBeFalse();
    }

    [Theory]
    [InlineData("")]
    [InlineData("v1.")]
    [InlineData("v2.AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    [InlineData("v1.not base64 at all")]
    [InlineData("v1.AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA==")] // 28 bytes: one short of nonce, one byte and tag
    [InlineData("plain text")]
    public void Text_that_is_no_envelope_does_not_read(string text) =>
        Protector(First).TryUnprotect(Guid.NewGuid(), text, out _, out _).ShouldBeFalse();

    [Fact]
    public void A_seed_under_the_second_key_reads_and_says_so()
    {
        var user = Guid.NewGuid();
        byte[] seed = RandomNumberGenerator.GetBytes(20);
        string envelope = Protector(Second).Protect(user, seed);

        Protector(First, Second).TryUnprotect(user, envelope, out byte[] read, out bool underCurrent).ShouldBeTrue();

        read.ShouldBe(seed);
        underCurrent.ShouldBeFalse();
        Protector(First).TryUnprotect(user, envelope, out _, out _).ShouldBeFalse();
    }

    [Fact]
    public void With_no_key_configured_protecting_and_reading_throw_naming_the_setting()
    {
        var protector = new SecondFactorProtector(Options.Create(new SecondFactorOptions()));
        string envelope = Protector(First).Protect(Guid.NewGuid(), RandomNumberGenerator.GetBytes(20));

        Should.Throw<InvalidOperationException>(() => protector.Protect(Guid.NewGuid(), RandomNumberGenerator.GetBytes(20)))
            .Message.ShouldContain("Authentication:SecondFactor:ProtectionKeys");
        Should.Throw<InvalidOperationException>(() => protector.TryUnprotect(Guid.NewGuid(), envelope, out _, out _))
            .Message.ShouldContain("Authentication:SecondFactor:ProtectionKeys");
    }

    [Fact]
    public void The_text_of_a_configured_key_is_not_the_key_that_encrypts()
    {
        // The envelope is AES-GCM under HKDF-SHA256(configured, info "totp-secret/v1"), not under the configured text's
        // own bytes: decrypting with the raw text fails.
        var user = Guid.NewGuid();
        byte[] seed = RandomNumberGenerator.GetBytes(20);
        byte[] body = Convert.FromBase64String(Protector(First).Protect(user, seed)["v1.".Length..]);
        byte[] raw = SHA256.HashData(Encoding.UTF8.GetBytes(First));
        byte[] derived = HKDF.DeriveKey(HashAlgorithmName.SHA256, Encoding.UTF8.GetBytes(First), 32, [], Encoding.ASCII.GetBytes("totp-secret/v1"));

        Decrypts(raw, user, body).ShouldBeFalse();
        Decrypts(derived, user, body).ShouldBeTrue();
    }

    private static bool Decrypts(byte[] aesKey, Guid user, byte[] body)
    {
        using var aes = new AesGcm(aesKey, 16);
        byte[] plain = new byte[body.Length - 28];
        try
        {
            aes.Decrypt(body.AsSpan(0, 12), body.AsSpan(12, plain.Length), body.AsSpan(12 + plain.Length), plain, user.ToByteArray());
            return true;
        }
        catch (AuthenticationTagMismatchException)
        {
            return false;
        }
    }

    private static SecondFactorProtector Protector(params string[] keys) =>
        new(Options.Create(new SecondFactorOptions { ProtectionKeys = keys }));
}
