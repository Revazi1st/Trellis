using System.Globalization;
using System.Security.Claims;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using Shouldly;
using Trellis.Api.Common.Authentication;
using Trellis.Api.Common.Http;
using Trellis.ApiTests.InProcess;
using Trellis.Application.Abstractions;
using Trellis.Application.Authorization;
using Trellis.Infrastructure;
using Xunit;

namespace Trellis.ApiTests;

/// <summary>
/// What <see cref="ICurrentUser.Session"/> reads from the caller's principal, on a bare <see cref="DefaultHttpContext"/>
/// (no host, no database, no Docker). The bearer handler's inbound claim map renames <c>amr</c>, so the reader takes
/// the method names and the instant under their short names and under the names the map gives; a token that carries
/// no session epoch says nothing of its session. The last fact runs a token the host's provider mints through the
/// bearer pipeline's own handler, so the renaming is the framework's, not the test's.
/// </summary>
public sealed class CurrentUserSessionTests
{
    /// <summary>The name the inbound claim map gives <c>amr</c> (Microsoft.IdentityModel's map).</summary>
    private const string MappedAuthenticationMethods = "http://schemas.microsoft.com/claims/authnmethodsreferences";

    private static readonly DateTimeOffset SignedIn = new(2026, 7, 20, 11, 42, 7, TimeSpan.Zero);

    [Fact]
    public void The_session_is_read_under_the_short_claim_names()
    {
        CurrentSession? session = SessionOf(
            new Claim(AuthClaims.SessionEpoch, "3"),
            new Claim(AuthClaims.AuthenticationTime, Seconds(SignedIn)),
            new Claim(AuthClaims.AuthenticationMethods, "pwd"),
            new Claim(AuthClaims.AuthenticationMethods, "otp"),
            new Claim(AuthClaims.AuthenticationMethods, "mfa"));

        session.ShouldBe(new CurrentSession(
            3, SignedIn, AuthenticationMethods.Password | AuthenticationMethods.OneTimePassword | AuthenticationMethods.MultipleFactors));
    }

    [Fact]
    public void The_session_is_read_under_the_names_the_inbound_claim_map_gives()
    {
        CurrentSession? session = SessionOf(
            new Claim(AuthClaims.SessionEpoch, "0"),
            new Claim(ClaimTypes.AuthenticationInstant, Seconds(SignedIn)),
            new Claim(MappedAuthenticationMethods, "pwd"));

        session.ShouldBe(new CurrentSession(0, SignedIn, AuthenticationMethods.Password));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("three")]
    [InlineData("-1")]
    [InlineData("2147483648")]
    public void A_token_without_a_session_epoch_it_can_read_has_no_session(string? epoch)
    {
        List<Claim> claims =
        [
            new(AuthClaims.AuthenticationTime, Seconds(SignedIn)),
            new(AuthClaims.AuthenticationMethods, "pwd"),
        ];
        if (epoch is not null)
        {
            claims.Add(new Claim(AuthClaims.SessionEpoch, epoch));
        }

        SessionOf([.. claims]).ShouldBeNull("a token from before the epoch existed, or one whose epoch is no epoch, says nothing of its session");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("yesterday")]
    [InlineData("-5")]
    [InlineData("999999999999999")]
    public void A_session_whose_instant_cannot_be_read_has_none(string? authTime)
    {
        List<Claim> claims =
        [
            new(AuthClaims.SessionEpoch, "2"),
            new(AuthClaims.AuthenticationMethods, "pwd"),
        ];
        if (authTime is not null)
        {
            claims.Add(new Claim(AuthClaims.AuthenticationTime, authTime));
        }

        SessionOf([.. claims]).ShouldBe(new CurrentSession(2, null, AuthenticationMethods.Password));
    }

    [Fact]
    public void An_anonymous_caller_has_no_session()
    {
        new CurrentUser(new HttpContextAccessor { HttpContext = new DefaultHttpContext() }).Session.ShouldBeNull();
        new CurrentUser(new HttpContextAccessor()).Session.ShouldBeNull();
    }

    /// <summary>
    /// The pipeline, held: the host's provider mints a token, the bearer handler's own token handler validates it with
    /// the options <c>AddApiAuthentication</c> registers (its inbound claim map included), and the session reads back as
    /// it was minted, whichever name each claim arrived under.
    /// </summary>
    [Fact]
    public async Task A_token_the_host_mints_reads_back_through_the_bearer_pipeline()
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
        services.AddApiAuthentication();
        await using ServiceProvider provider = services.BuildServiceProvider();
        using IServiceScope scope = provider.CreateScope();

        var user = new AuthenticatedUser(
            Guid.CreateVersion7(), "session@inprocess.test", [], SecondFactorRequired: false, HasSecondFactor: false
#if (UseMultitenancy)
            , "tenant-a"
#endif
            );
        var origin = new SessionOrigin(
            5, SignedIn, AuthenticationMethods.Password | AuthenticationMethods.OneTimePassword | AuthenticationMethods.MultipleFactors);
        string accessToken = scope.ServiceProvider.GetRequiredService<ITokenProvider>().CreateAccessToken(user, origin, false);

        // Validated now, whatever instant the token says it was minted at: the lifetime is not this fact's subject.
        JwtBearerOptions bearer = provider.GetRequiredService<IOptionsMonitor<JwtBearerOptions>>().Get(JwtBearerDefaults.AuthenticationScheme);
        TokenValidationParameters parameters = bearer.TokenValidationParameters.Clone();
        parameters.ValidateLifetime = false;
        TokenValidationResult validated = await bearer.TokenHandlers.ShouldHaveSingleItem().ValidateTokenAsync(accessToken, parameters);
        validated.IsValid.ShouldBeTrue(validated.Exception?.Message);
        var principal = new ClaimsPrincipal(validated.ClaimsIdentity);

        principal.FindAll(MappedAuthenticationMethods).ShouldNotBeEmpty("the inbound claim map renames amr, which is why the reader takes both names");
        new CurrentUser(new HttpContextAccessor { HttpContext = new DefaultHttpContext { User = principal } }).Session
            .ShouldBe(new CurrentSession(origin.Epoch, origin.AuthenticatedAtUtc, origin.Methods));
    }

    private static CurrentSession? SessionOf(params Claim[] claims)
    {
        var principal = new ClaimsPrincipal(new ClaimsIdentity(claims, JwtBearerDefaults.AuthenticationScheme));
        return new CurrentUser(new HttpContextAccessor { HttpContext = new DefaultHttpContext { User = principal } }).Session;
    }

    private static string Seconds(DateTimeOffset instant) => instant.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
}
