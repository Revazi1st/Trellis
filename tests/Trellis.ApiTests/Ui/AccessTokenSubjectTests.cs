#if (IncludeUI)
using System.Globalization;
using System.Text;
using Shouldly;
using Trellis.UI.Common.Auth;
using Xunit;

namespace Trellis.ApiTests.Ui;

/// <summary>
/// The subject an access token names, read without validating it (the API is the authority): what the web
/// host counts a user's sessions by, and nothing else. A token that is not a JWT, or names no subject, has none.
/// </summary>
public sealed class AccessTokenSubjectTests
{
    [Theory]
    [InlineData("a token whose sub is user-1", "user-1")]
    [InlineData("opaque", null)]
    [InlineData("a.b.c", null)]
    [InlineData("a well-formed token without sub", null)]
    public void The_subject_is_the_token_s_sub_claim_and_nothing_when_there_is_none(string token, string? subject)
    {
        string accessToken = token switch
        {
            "a token whose sub is user-1" => TestJwt.ExpiringAt(UiHarness.Start.AddHours(1), subject: "user-1"),
            "a well-formed token without sub" => Unsigned(string.Create(
                CultureInfo.InvariantCulture, $$"""{"email":"someone@example.com","exp":{{UiHarness.Start.AddHours(1).ToUnixTimeSeconds()}}}""")),
            _ => token,
        };

        AccessTokenSubject.Read(accessToken).ShouldBe(subject, $"the subject of {token}");
    }

    /// <summary>An unsigned JWT over <paramref name="payload"/>, as <see cref="TestJwt"/> writes one.</summary>
    private static string Unsigned(string payload)
        => $"{Base64Url("""{"alg":"HS256","typ":"JWT"}""")}.{Base64Url(payload)}.not-a-signature";

    private static string Base64Url(string json)
        => Convert.ToBase64String(Encoding.UTF8.GetBytes(json)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
#endif
