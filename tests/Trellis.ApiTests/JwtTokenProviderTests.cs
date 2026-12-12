using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Shouldly;
using Trellis.ApiTests.InProcess;
using Trellis.Application.Abstractions;
using Trellis.Application.Authorization;
using Trellis.Infrastructure;
using Xunit;

namespace Trellis.ApiTests;

/// <summary>
/// What an access token says of its sign-in, read from the payload as JSON, the way a client or an RFC 9068 reader
/// sees it: the token provider as <c>AddInfrastructure</c> registers it, resolved from a container of its own (no
/// host, no database, no Docker).
/// </summary>
public sealed class JwtTokenProviderTests
{
    private static readonly AuthenticatedUser User = new(
        Guid.CreateVersion7(), "provider@inprocess.test", ["invoices:read"], SecondFactorRequired: false, HasSecondFactor: false
#if (UseMultitenancy)
        , "tenant-a"
#endif
        );

    /// <summary>
    /// <c>amr</c> is a JSON array also for one value (RFC 8176: "a JSON array of strings"), <c>auth_time</c> a number of
    /// seconds and absent when the chain's instant is not known, <c>session_epoch</c> a number.
    /// </summary>
    [Fact]
    public void The_token_says_when_how_and_under_which_epoch()
    {
        using ServiceProvider services = TokenProviderContainer();
        using IServiceScope scope = services.CreateScope();
        var provider = scope.ServiceProvider.GetRequiredService<ITokenProvider>();
        var signedIn = new DateTimeOffset(2026, 7, 20, 11, 42, 7, TimeSpan.Zero);

        using JsonDocument byPassword = Payload(provider.CreateAccessToken(
            User, new SessionOrigin(7, signedIn, AuthenticationMethods.Password), false));
        JsonElement amr = byPassword.RootElement.GetProperty(AuthClaims.AuthenticationMethods);
        amr.ValueKind.ShouldBe(JsonValueKind.Array);
        amr.EnumerateArray().Select(static name => name.GetString()).ShouldBe(["pwd"]);
        JsonElement authTime = byPassword.RootElement.GetProperty(AuthClaims.AuthenticationTime);
        authTime.ValueKind.ShouldBe(JsonValueKind.Number);
        authTime.GetInt64().ShouldBe(signedIn.ToUnixTimeSeconds());
        JsonElement epoch = byPassword.RootElement.GetProperty(AuthClaims.SessionEpoch);
        epoch.ValueKind.ShouldBe(JsonValueKind.Number);
        epoch.GetInt32().ShouldBe(7);

        using JsonDocument byTwoFactors = Payload(provider.CreateAccessToken(
            User, new SessionOrigin(0, null, AuthenticationMethods.Password | AuthenticationMethods.OneTimePassword | AuthenticationMethods.MultipleFactors), false));
        byTwoFactors.RootElement.GetProperty(AuthClaims.AuthenticationMethods).EnumerateArray().Select(static name => name.GetString())
            .ShouldBe(["pwd", "otp", "mfa"]);
        byTwoFactors.RootElement.TryGetProperty(AuthClaims.AuthenticationTime, out _).ShouldBeFalse("a chain whose instant is not known says none");
        byTwoFactors.RootElement.GetProperty(AuthClaims.SessionEpoch).GetInt32().ShouldBe(0);

        // The subject and the permissions are as they were.
        byPassword.RootElement.GetProperty(JwtRegisteredClaimNames.Sub).GetString().ShouldBe(User.Id.ToString());
        byPassword.RootElement.GetProperty(AuthClaims.Permission).ToString().ShouldContain("invoices:read");
    }

    [Theory]
    [InlineData(AuthenticationMethods.Password, new[] { "pwd" })]
    [InlineData(AuthenticationMethods.OneTimePassword | AuthenticationMethods.MultipleFactors, new[] { "otp", "mfa" })]
    [InlineData(AuthenticationMethods.SoftwareKey | AuthenticationMethods.MultipleFactors, new[] { "swk", "mfa" })]
    [InlineData(AuthenticationMethods.None, new string[0])]
    public void The_method_names_are_RFC_8176s_and_read_back_to_the_same_methods(AuthenticationMethods methods, string[] names)
    {
        AuthClaims.NamesOf(methods).ShouldBe(names);
        AuthClaims.Parse(names).ShouldBe(methods);
    }

    [Fact]
    public void A_method_name_this_code_does_not_know_is_ignored()
        => AuthClaims.Parse(["pwd", "hwk", "user"]).ShouldBe(AuthenticationMethods.Password);

    private static ServiceProvider TokenProviderContainer()
    {
        IConfiguration configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                ["Authentication:SigningKey"] = ApiFactory.SigningKey,
            })
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddInfrastructure(configuration);
        return services.BuildServiceProvider();
    }

    private static JsonDocument Payload(string accessToken)
        => JsonDocument.Parse(Base64UrlEncoder.Decode(new JsonWebToken(accessToken).EncodedPayload));
}
