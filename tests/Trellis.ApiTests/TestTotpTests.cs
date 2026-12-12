using System.Text;
using Shouldly;
using Trellis.TestSupport.Totp;
using Xunit;

namespace Trellis.ApiTests;

/// <summary>
/// The test-side authenticator (<c>tests/TestSupport/Totp/TestTotp.cs</c>) against its two RFCs, with no Docker and no
/// server: RFC 6238's SHA-1 rows (the last six digits of each eight-digit value), RFC 4648's base32 vectors, and the
/// three promises of <see cref="TestTotp.NextCode"/> the API facts lean on. The RFC seed is built at run time, so no
/// literal here reads as a key.
/// </summary>
public sealed class TestTotpTests
{
    [Theory]
    [InlineData(59L, "287082")]
    [InlineData(1111111109L, "081804")]
    [InlineData(1111111111L, "050471")]
    [InlineData(1234567890L, "005924")]
    [InlineData(2000000000L, "279037")]
    [InlineData(20000000000L, "353130")]
    public void A_code_is_RFC_6238s_for_its_step(long unixSeconds, string expected)
    {
        string text = RfcSeedAsBase32();

        TestTotp.CodeAt(text, TestTotp.StepOf(DateTimeOffset.FromUnixTimeSeconds(unixSeconds))).ShouldBe(expected);
    }

    [Theory]
    [InlineData("", "")]
    [InlineData("MY======", "f")]
    [InlineData("MZXQ====", "fo")]
    [InlineData("MZXW6===", "foo")]
    [InlineData("MZXW6YQ=", "foob")]
    [InlineData("MZXW6YTB", "fooba")]
    [InlineData("MZXW6YTBOI======", "foobar")]
    [InlineData("mzxw 6ytb oi", "foobar")]
    public void Base32_decodes_RFC_4648s_vectors(string text, string expected) =>
        Encoding.ASCII.GetString(TestTotp.DecodeBase32(text)).ShouldBe(expected);

    [Fact]
    public void The_first_code_is_the_current_steps()
    {
        var clock = new StepClock(DateTimeOffset.FromUnixTimeSeconds(1_800_000_015));
        string text = RfcSeedAsBase32();

        new TestTotp(text, clock).NextCode().ShouldBe(TestTotp.CodeAt(text, TestTotp.StepOf(clock.GetUtcNow())));
    }

    [Fact]
    public void A_step_is_never_answered_twice()
    {
        var clock = new StepClock(DateTimeOffset.FromUnixTimeSeconds(1_800_000_015));
        string text = RfcSeedAsBase32();
        var app = new TestTotp(text, clock);
        long current = TestTotp.StepOf(clock.GetUtcNow());

        string first = app.NextCode();
        string second = app.NextCode();
        clock.Now -= TimeSpan.FromSeconds(60);
        string third = app.NextCode();

        first.ShouldBe(TestTotp.CodeAt(text, current));
        second.ShouldBe(TestTotp.CodeAt(text, current + 1));
        third.ShouldBe(TestTotp.CodeAt(text, current + 2));
    }

    [Fact]
    public void A_step_before_the_current_one_is_never_answered()
    {
        var clock = new StepClock(DateTimeOffset.FromUnixTimeSeconds(1_800_000_015));
        string text = RfcSeedAsBase32();
        var app = new TestTotp(text, clock);
        _ = app.NextCode(); // answers the step the clock starts in

        clock.Now += TimeSpan.FromMinutes(5);

        app.NextCode().ShouldBe(TestTotp.CodeAt(text, TestTotp.StepOf(clock.GetUtcNow())));
    }

    /// <summary>RFC 6238's SHA-1 seed, the ASCII digits 1 to 0 twice, in base32 as the API's setup would answer it.</summary>
    private static string RfcSeedAsBase32()
    {
        byte[] seed = Encoding.ASCII.GetBytes(string.Concat(Enumerable.Repeat("1234567890", 2)));
        const string Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";
        var text = new StringBuilder();
        int buffer = 0;
        int bits = 0;
        foreach (byte b in seed)
        {
            buffer = (buffer << 8) | b;
            bits += 8;
            while (bits >= 5)
            {
                bits -= 5;
                text.Append(Alphabet[(buffer >> bits) & 0x1F]);
            }
        }

        if (bits > 0)
        {
            text.Append(Alphabet[(buffer << (5 - bits)) & 0x1F]);
        }

        return text.ToString();
    }

    private sealed class StepClock(DateTimeOffset start) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = start;

        public override DateTimeOffset GetUtcNow() => Now;
    }
}
