using System.Text;
using Shouldly;
using Trellis.Persistence.Identity.SecondFactor;
using Xunit;

namespace Trellis.IntegrationTests.SecondFactor;

/// <summary>
/// The server's own authenticator arithmetic against its two RFCs, with no Docker (X1): RFC 6238 Appendix B's SHA-1 rows
/// (the last six digits of each eight-digit value) and RFC 4648's base32 vectors, unpadded as an <c>otpauth</c> address
/// wants them. The RFC seed is built at run time, so no literal here reads as a key.
/// </summary>
public sealed class TotpTests
{
    [Theory]
    [InlineData(59L, "287082")]
    [InlineData(1111111109L, "081804")]
    [InlineData(1111111111L, "050471")]
    [InlineData(1234567890L, "005924")]
    [InlineData(2000000000L, "279037")]
    [InlineData(20000000000L, "353130")]
    public void The_codes_of_RFC_6238_Appendix_B(long unixSeconds, string expected)
    {
        byte[] seed = RfcSeed();

        Totp.Compute(seed, Totp.StepOf(DateTimeOffset.FromUnixTimeSeconds(unixSeconds))).ShouldBe(expected);
    }

    [Theory]
    [InlineData("", "")]
    [InlineData("f", "MY")]
    [InlineData("fo", "MZXQ")]
    [InlineData("foo", "MZXW6")]
    [InlineData("foob", "MZXW6YQ")]
    [InlineData("fooba", "MZXW6YTB")]
    [InlineData("foobar", "MZXW6YTBOI")]
    public void Base32_encodes_as_RFC_4648(string input, string expected) =>
        Base32.Encode(Encoding.ASCII.GetBytes(input)).ShouldBe(expected);

    [Fact]
    public void A_step_is_thirty_seconds_since_the_Unix_epoch()
    {
        Totp.StepOf(DateTimeOffset.FromUnixTimeSeconds(29)).ShouldBe(0);
        Totp.StepOf(DateTimeOffset.FromUnixTimeSeconds(30)).ShouldBe(1);
        Totp.StepOf(DateTimeOffset.FromUnixTimeSeconds(59)).ShouldBe(1);
    }

    /// <summary>RFC 6238's SHA-1 seed: the ASCII digits 1 to 0, twice.</summary>
    private static byte[] RfcSeed() => Encoding.ASCII.GetBytes(string.Concat(Enumerable.Repeat("1234567890", 2)));
}
