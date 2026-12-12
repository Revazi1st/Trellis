using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Shouldly;
using Trellis.Api.Contracts.Auth;
using Trellis.Api.Contracts.Common;
using Trellis.Application.Abstractions;
using Trellis.Application.Options;
using Trellis.Persistence;
using Trellis.Persistence.Identity;
using Xunit;

namespace Trellis.ApiTests.InProcess;

/// <summary>
/// Step-up over real HTTP: the endpoints that change the account itself (a sign-out everywhere, a password change on
/// an account with a second factor) ask for a recent sign-in, by the second factor when the account has one; the
/// refusal is a 401 <c>Auth.StepUpRequired</c> with RFC 9470's challenge, decided before the handler runs; a password
/// sent again to <c>auth/reauthenticate</c> satisfies it; and under step-up an access token from before the account's
/// cut-off is refused as no valid token.
/// <para>
/// The API checks an access token's lifetime on the real clock, while the host mints with its own
/// (<see cref="AuthFlowTests.Factory.Clock"/>): a fact never mints a token after moving that clock forward. To age a
/// sign-in it moves the clock back before the sign-in and resets it after: the token's <c>auth_time</c> is then
/// eleven minutes old, and the token itself is valid for its last four minutes.
/// </para>
/// </summary>
public sealed class StepUpTests(AuthFlowTests.Factory factory) : IClassFixture<AuthFlowTests.Factory>
{
    private const string Password = "St3p-up-pass!";
    private const string WrongGuess = "Wr0ng-guess-5678";
    private const string NewPassword = "St3p-up-new-pass!";

    private const string RecentChallenge =
        "Bearer error=\"insufficient_user_authentication\", error_description=\"A more recent sign-in is required\", max_age=\"600\"";

    private const string SecondFactorChallenge =
        "Bearer error=\"insufficient_user_authentication\", error_description=\"A sign-in with a second factor is required\", max_age=\"600\"";

    private const string InvalidTokenChallenge = "Bearer error=\"invalid_token\"";

    /// <summary>The control of the next fact: a sign-in made now is recent, and the sign-out everywhere goes through.</summary>
    [Fact]
    public async Task A_fresh_sign_in_passes()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        HttpClient client = factory.CreateClient();
        string email = await RegisterAsync(client, ct);
        TokenResponse session = await LoginAsync(client, email, ct);

        (await RevokeAllAsync(client, session.AccessToken, ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
    }

    /// <summary>
    /// A sign-in eleven minutes old is refused at a sign-out everywhere: 401, the step-up code, RFC 9470's challenge with
    /// the window in seconds, a problem body. Nothing was ended: the caller's refresh token still rotates.
    /// </summary>
    [Fact]
    public async Task A_sign_in_older_than_the_window_is_asked_again()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        HttpClient client = factory.CreateClient();
        (string email, Guid userId) = await RegisterWithIdAsync(client, ct);
        TokenResponse session = await SignedInElevenMinutesAgoAsync(client, email, ct);

        HttpResponseMessage refused = await RevokeAllAsync(client, session.AccessToken, ct);

        await ShouldBeStepUpRequiredAsync(refused, RecentChallenge, ct);
        (await RefreshAsync(client, session.RefreshToken, ct)).RefreshToken.ShouldNotBe(session.RefreshToken, StringComparer.Ordinal);
        factory.Logs.ForUser(userId).ShouldNotContain(static e => e.EventName == "SessionsEnded", "a refused step-up ends nothing");
    }

    /// <summary>A refresh hands its successor the chain's sign-in instant: the new access token is no more recent than the old.</summary>
    [Fact]
    public async Task A_refresh_does_not_renew_a_sign_in()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        HttpClient client = factory.CreateClient();
        string email = await RegisterAsync(client, ct);
        TokenResponse aged = await SignedInElevenMinutesAgoAsync(client, email, ct);

        TokenResponse refreshed = await RefreshAsync(client, aged.RefreshToken, ct);
        HttpResponseMessage refused = await RevokeAllAsync(client, refreshed.AccessToken, ct);

        await ShouldBeStepUpRequiredAsync(refused, RecentChallenge, ct);
    }

    /// <summary>The password sent again answers a fresh pair, a new session signed in now, which step-up accepts.</summary>
    [Fact]
    public async Task Reauthentication_satisfies_it()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        HttpClient client = factory.CreateClient();
        string email = await RegisterAsync(client, ct);
        TokenResponse aged = await SignedInElevenMinutesAgoAsync(client, email, ct);
        await ShouldBeStepUpRequiredAsync(await RevokeAllAsync(client, aged.AccessToken, ct), RecentChallenge, ct);

        HttpResponseMessage reauthenticated = await ReauthenticateAsync(client, aged.AccessToken, Password, ct);

        reauthenticated.StatusCode.ShouldBe(HttpStatusCode.OK, await reauthenticated.Content.ReadAsStringAsync(ct));
        reauthenticated.Headers.CacheControl.ShouldNotBeNull().NoStore.ShouldBeTrue();
        TokenResponse fresh = (await reauthenticated.Content.ReadFromJsonAsync<TokenResponse>(ct)).ShouldNotBeNull();
        fresh.RefreshToken.ShouldNotBe(aged.RefreshToken, StringComparer.Ordinal);
        (await RevokeAllAsync(client, fresh.AccessToken, ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
    }

    /// <summary>
    /// A 400, not a 401: the bearer was good. A wrong password is answered at its field and counted toward lockout, a
    /// right one resets the count; on another account the fifth wrong one locks it (403, event 1103), and the right one
    /// is then refused too.
    /// </summary>
    [Fact]
    public async Task A_wrong_password_is_a_400_at_its_field_and_counts()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        HttpClient client = factory.CreateClient();
        string email = await RegisterAsync(client, ct);
        TokenResponse session = await LoginAsync(client, email, ct);

        for (int attempt = 1; attempt <= 4; attempt++)
        {
            HttpResponseMessage wrong = await ReauthenticateAsync(client, session.AccessToken, WrongGuess, ct);
            wrong.StatusCode.ShouldBe(HttpStatusCode.BadRequest, $"attempt {attempt}");
            ProblemResponse problem = await ProblemAsync(wrong, ct);
            problem.Code.ShouldBe("Auth.CurrentPasswordIncorrect");
            problem.Errors.ShouldNotBeNull().ShouldHaveSingleItem().Field.ShouldBe("password");
            wrong.Headers.WwwAuthenticate.ShouldBeEmpty();
        }

        (await AccessFailedCountAsync(email)).ShouldBe(4, "each wrong password counts toward lockout");
        (await ReauthenticateAsync(client, session.AccessToken, Password, ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await AccessFailedCountAsync(email)).ShouldBe(0, "a right password resets the count");

        // Another account (the per-user limit counts this one's calls apart): five wrong passwords lock it.
        HttpClient other = factory.CreateClient();
        (string otherEmail, Guid otherId) = await RegisterWithIdAsync(other, ct);
        TokenResponse otherSession = await LoginAsync(other, otherEmail, ct);
        for (int attempt = 1; attempt <= 4; attempt++)
        {
            (await ReauthenticateAsync(other, otherSession.AccessToken, WrongGuess, ct)).StatusCode.ShouldBe(HttpStatusCode.BadRequest, $"attempt {attempt}");
        }

        HttpResponseMessage locking = await ReauthenticateAsync(other, otherSession.AccessToken, WrongGuess, ct);
        locking.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await ProblemAsync(locking, ct)).Code.ShouldBe("Auth.AccountLockedOut");
        factory.Logs.ForUser(otherId)
            .Where(static e => e.EventName == "AccountLockedOut" && e.Level == LogLevel.Warning)
            .ShouldHaveSingleItem();
        HttpResponseMessage locked = await ReauthenticateAsync(other, otherSession.AccessToken, Password, ct);
        locked.StatusCode.ShouldBe(HttpStatusCode.Forbidden, "a 403 never confirms a password");
        (await ProblemAsync(locked, ct)).Code.ShouldBe("Auth.AccountLockedOut");
    }

    /// <summary>
    /// The strict limit keys a signed-in caller by user: one user's eleventh re-authentication inside the window is a
    /// 429, while another user signed in from the same address is not held back by it.
    /// </summary>
    [Fact]
    public async Task Reauthentication_is_limited_per_user()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        HttpClient client = factory.CreateClient();
        string first = await RegisterAsync(client, ct);
        TokenResponse firstSession = await LoginAsync(client, first, ct);
        string second = await RegisterAsync(client, ct);
        TokenResponse secondSession = await LoginAsync(client, second, ct);

        var answers = new List<HttpResponseMessage>();
        for (int call = 0; call < 11; call++)
        {
            answers.Add(await ReauthenticateAsync(client, firstSession.AccessToken, Password, ct));
        }

        answers.Take(10).ShouldAllBe(static answer => answer.StatusCode == HttpStatusCode.OK);
        HttpResponseMessage throttled = answers[10];
        throttled.StatusCode.ShouldBe(HttpStatusCode.TooManyRequests);
        (await ProblemAsync(throttled, ct)).Code.ShouldBe("RateLimit.Exceeded");

        (await ReauthenticateAsync(client, secondSession.AccessToken, Password, ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    /// <summary>
    /// An account with a second factor asks for it: a fresh session signed in by password alone is refused at a sign-out
    /// everywhere and at a password change, with the challenge that names the second factor. The refusal comes before
    /// the handler: the wrong current password sent with the change is never checked, so nothing is counted. Since the
    /// authenticator, such an account's sign-in asks for the code, so the session is minted at the account's epoch: the
    /// one a password change answers, or one from before the factor.
    /// </summary>
    [Fact]
    public async Task An_account_with_a_second_factor_is_asked_for_it()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        HttpClient client = factory.CreateClient();
        (string email, Guid userId) = await RegisterWithIdAsync(client, ct);
        await TurnOnTheSecondFactorAsync(email);
        string session = await MintAsync(userId, AuthenticationMethods.Password);
        int verifications = factory.Hasher.Verifications;

        await ShouldBeStepUpRequiredAsync(await RevokeAllAsync(client, session, ct), SecondFactorChallenge, ct);
        await ShouldBeStepUpRequiredAsync(
            await ChangePasswordAsync(client, session, WrongGuess, NewPassword, ct), SecondFactorChallenge, ct);

        factory.Hasher.Verifications.ShouldBe(verifications, "no password was checked");
        (await AccessFailedCountAsync(email)).ShouldBe(0, "a refused step-up costs no lockout strike");
    }

    /// <summary>
    /// The pair a password change answers is a sign-in by password and by nothing else (spec-2's SEC9): on an account
    /// with a second factor, a session that signed in with both may change the password, and the pair the change
    /// answers satisfies neither requirement, so it cannot reach what asks for the factor.
    /// </summary>
    [Fact]
    public async Task The_pair_a_password_change_issues_is_a_sign_in_by_password_alone()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        HttpClient client = factory.CreateClient();
        (string email, Guid userId) = await RegisterWithIdAsync(client, ct);
        await TurnOnTheSecondFactorAsync(email);
        string byTwoFactors = await MintAsync(
            userId, AuthenticationMethods.Password | AuthenticationMethods.OneTimePassword | AuthenticationMethods.MultipleFactors);
        StepUpStatusResponse before = await StepUpStatusAsync(client, byTwoFactors, ct);
        before.RecentSignIn.ShouldBeTrue("the control: a session signed in with both is recent and strong");
        before.SecondFactorIfEnrolled.ShouldBeTrue();

        HttpResponseMessage changed = await ChangePasswordAsync(client, byTwoFactors, Password, NewPassword, ct);

        changed.StatusCode.ShouldBe(HttpStatusCode.OK, await changed.Content.ReadAsStringAsync(ct));
        TokenResponse pair = (await changed.Content.ReadFromJsonAsync<TokenResponse>(ct)).ShouldNotBeNull();
        StepUpStatusResponse after = await StepUpStatusAsync(client, pair.AccessToken, ct);
        after.RecentSignIn.ShouldBeFalse("the change's pair records the password alone");
        after.SecondFactorIfEnrolled.ShouldBeFalse();
        await ShouldBeStepUpRequiredAsync(await RevokeAllAsync(client, pair.AccessToken, ct), SecondFactorChallenge, ct);
    }

    /// <summary>
    /// An access token from before a sign-out everywhere, still within its fifteen minutes and its sign-in still
    /// recent, is no valid token under step-up: 401 <c>Auth.Unauthenticated</c> with <c>invalid_token</c> at the sign-out
    /// everywhere, the password change (whose wrong current password is never checked, so nothing is counted) and the
    /// step-up status. Everywhere else it works until it expires: the named gap, pinned.
    /// </summary>
    [Fact]
    public async Task An_access_token_from_before_a_cut_off_is_refused_under_step_up_and_nowhere_else()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        HttpClient laptop = factory.CreateClient();
        HttpClient phone = factory.CreateClient();
        string email = await RegisterAsync(laptop, ct);
        TokenResponse laptopSession = await LoginAsync(laptop, email, ct);
        TokenResponse phoneSession = await LoginAsync(phone, email, ct);
        (await RevokeAllAsync(laptop, laptopSession.AccessToken, ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        int verifications = factory.Hasher.Verifications;

        await ShouldBeUnauthenticatedAsync(await ChangePasswordAsync(phone, phoneSession.AccessToken, WrongGuess, NewPassword, ct), ct);
        await ShouldBeUnauthenticatedAsync(await SendAsync(phone, HttpMethod.Get, "/api/v1/auth/step-up", phoneSession.AccessToken, ct), ct);
        await ShouldBeUnauthenticatedAsync(await RevokeAllAsync(phone, phoneSession.AccessToken, ct), ct);
        factory.Hasher.Verifications.ShouldBe(verifications, "no password was checked");
        (await AccessFailedCountAsync(email)).ShouldBe(0, "a refused stale token costs no lockout strike");

        HttpResponseMessage elsewhere = await SendAsync(phone, HttpMethod.Get, "/api/v1/invoices", phoneSession.AccessToken, ct);
        elsewhere.StatusCode.ShouldBe(HttpStatusCode.OK, "outside step-up an access token works until it expires");
    }

    /// <summary>
    /// A valid access token that says nothing of its session (no <c>session_epoch</c>, <c>auth_time</c> or <c>amr</c>:
    /// what the host wrote before the cut-off existed) is no valid token under step-up: 401 <c>Auth.Unauthenticated</c>
    /// with <c>invalid_token</c> at the step-up status, the password change (whose wrong current password is never
    /// checked) and the sign-out everywhere. The host's own provider always writes the session claims, so the token is
    /// signed by hand; the control, a read it has no permission for, shows it is otherwise valid.
    /// </summary>
    [Fact]
    public async Task A_token_that_says_nothing_of_its_session_is_refused_as_no_valid_token()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        HttpClient client = factory.CreateClient();
        (string email, Guid userId) = await RegisterWithIdAsync(client, ct);
        string sessionless = await MintWithoutSessionAsync(userId);
        (await SendAsync(client, HttpMethod.Get, "/api/v1/invoices", sessionless, ct))
            .StatusCode.ShouldBe(HttpStatusCode.Forbidden, "the control: authenticated, and holding no permission");
        int verifications = factory.Hasher.Verifications;

        await ShouldBeUnauthenticatedAsync(await SendAsync(client, HttpMethod.Get, "/api/v1/auth/step-up", sessionless, ct), ct);
        await ShouldBeUnauthenticatedAsync(await ChangePasswordAsync(client, sessionless, WrongGuess, NewPassword, ct), ct);
        await ShouldBeUnauthenticatedAsync(await RevokeAllAsync(client, sessionless, ct), ct);

        factory.Hasher.Verifications.ShouldBe(verifications, "no password was checked");
        (await AccessFailedCountAsync(email)).ShouldBe(0, "a refused token costs no lockout strike");
    }

    /// <summary>
    /// An access token the host minted for an account that does not exist (a session at epoch 0, nothing behind it) is
    /// no valid token under step-up either: 401 <c>Auth.Unauthenticated</c> with <c>invalid_token</c> at the same three
    /// endpoints, before any handler runs.
    /// </summary>
    [Fact]
    public async Task A_token_for_an_account_that_does_not_exist_is_refused_as_no_valid_token()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        HttpClient ghost = factory.CreateClientWithPermissions();
        int verifications = factory.Hasher.Verifications;

        await ShouldBeUnauthenticatedAsync(await ghost.GetAsync("/api/v1/auth/step-up", ct), ct);
        await ShouldBeUnauthenticatedAsync(
            await ghost.PostAsJsonAsync("/api/v1/auth/change-password", new ChangePasswordRequest(WrongGuess, NewPassword), ct), ct);
        await ShouldBeUnauthenticatedAsync(await ghost.PostAsync("/api/v1/auth/revoke-all", content: null, ct), ct);

        factory.Hasher.Verifications.ShouldBe(verifications, "no password was checked");
    }

    /// <summary>
    /// The status answers what the filter would decide, row by row, with the JSON names a client reads: a fresh sign-in
    /// satisfies both; an old one satisfies only the second factor's requirement where there is none (so the password
    /// change, which carries the password, is not asked); a password sign-in on an account with a second factor
    /// satisfies neither. The window is the option's, in seconds; the factor is the password, or the password and a code
    /// (<c>totp</c>) on an account with an authenticator.
    /// </summary>
    [Fact]
    public async Task The_status_says_what_the_filter_would()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;

        HttpClient freshClient = factory.CreateClient();
        TokenResponse fresh = await LoginAsync(freshClient, await RegisterAsync(freshClient, ct), ct);
        HttpResponseMessage freshStatus = await SendAsync(freshClient, HttpMethod.Get, "/api/v1/auth/step-up", fresh.AccessToken, ct);
        freshStatus.StatusCode.ShouldBe(HttpStatusCode.OK, await freshStatus.Content.ReadAsStringAsync(ct));
        using (JsonDocument body = JsonDocument.Parse(await freshStatus.Content.ReadAsStringAsync(ct)))
        {
            JsonElement root = body.RootElement;
            root.GetProperty("recentSignIn").GetBoolean().ShouldBeTrue();
            root.GetProperty("secondFactorIfEnrolled").GetBoolean().ShouldBeTrue();
            root.GetProperty("maxAgeSeconds").GetInt32().ShouldBe(600);
            root.GetProperty("factors").EnumerateArray().Select(static factor => factor.GetString()).ShouldBe(["password"]);
        }

        HttpClient agedClient = factory.CreateClient();
        TokenResponse aged = await SignedInElevenMinutesAgoAsync(agedClient, await RegisterAsync(agedClient, ct), ct);
        StepUpStatusResponse agedStatus = await StepUpStatusAsync(agedClient, aged.AccessToken, ct);
        (agedStatus.RecentSignIn, agedStatus.SecondFactorIfEnrolled, agedStatus.MaxAgeSeconds).ShouldBe((false, true, 600));
        agedStatus.Factors.ShouldBe(["password"]);

        // A session signed in by password alone on an account with a second factor (minted: since the authenticator, the
        // account's own sign-in asks for the code). The way to step up there is the password and a code.
        HttpClient factorClient = factory.CreateClient();
        (string factorEmail, Guid factorUserId) = await RegisterWithIdAsync(factorClient, ct);
        await TurnOnTheSecondFactorAsync(factorEmail);
        string byPassword = await MintAsync(factorUserId, AuthenticationMethods.Password);
        StepUpStatusResponse factorStatus = await StepUpStatusAsync(factorClient, byPassword, ct);
        (factorStatus.RecentSignIn, factorStatus.SecondFactorIfEnrolled).ShouldBe((false, false));
        factorStatus.Factors.ShouldBe(["totp"]);

        // What the filter does with each: the password change (with a wrong current password: a 400 means the filter let
        // it through to the handler), then the sign-out everywhere, last, since it ends the session it passes.
        (await ChangePasswordAsync(agedClient, aged.AccessToken, WrongGuess, NewPassword, ct)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        await ShouldBeStepUpRequiredAsync(await ChangePasswordAsync(factorClient, byPassword, WrongGuess, NewPassword, ct), SecondFactorChallenge, ct);
        await ShouldBeStepUpRequiredAsync(await RevokeAllAsync(agedClient, aged.AccessToken, ct), RecentChallenge, ct);
        await ShouldBeStepUpRequiredAsync(await RevokeAllAsync(factorClient, byPassword, ct), SecondFactorChallenge, ct);
        (await RevokeAllAsync(freshClient, fresh.AccessToken, ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
    }

    private static async Task ShouldBeStepUpRequiredAsync(HttpResponseMessage response, string challenge, CancellationToken ct)
    {
        response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized, await response.Content.ReadAsStringAsync(ct));
        (await ProblemAsync(response, ct)).Code.ShouldBe("Auth.StepUpRequired");
        response.Headers.WwwAuthenticate.ShouldHaveSingleItem().ToString().ShouldBe(challenge);
    }

    private static async Task ShouldBeUnauthenticatedAsync(HttpResponseMessage response, CancellationToken ct)
    {
        response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized, await response.Content.ReadAsStringAsync(ct));
        (await ProblemAsync(response, ct)).Code.ShouldBe("Auth.Unauthenticated");
        response.Headers.WwwAuthenticate.ShouldHaveSingleItem().ToString().ShouldBe(InvalidTokenChallenge);
    }

    /// <summary>A sign-in whose <c>auth_time</c> is eleven minutes old: the host's clock moved back before it, then reset.</summary>
    private async Task<TokenResponse> SignedInElevenMinutesAgoAsync(HttpClient client, string email, CancellationToken ct)
    {
        factory.Clock.Advance(TimeSpan.FromMinutes(-11));
        try
        {
            return await LoginAsync(client, email, ct);
        }
        finally
        {
            factory.Clock.Reset();
        }
    }

    /// <summary>
    /// An access token minted by the host's own provider for a registered account, at the account's epoch as it stands,
    /// signed in now with <paramref name="methods"/>: what a sign-in with a second factor will carry.
    /// </summary>
    private async Task<string> MintAsync(Guid userId, AuthenticationMethods methods)
    {
        using IServiceScope scope = factory.Services.CreateScope();
        ApplicationUser account = await scope.ServiceProvider.GetRequiredService<AppDbContext>().Set<ApplicationUser>()
            .AsNoTracking().SingleAsync(u => u.Id == userId, TestContext.Current.CancellationToken);
        var user = new AuthenticatedUser(
            userId,
            account.Email!,
            [], SecondFactorRequired: false, HasSecondFactor: false
#if (UseMultitenancy)
            , account.TenantId
#endif
            );
        return scope.ServiceProvider.GetRequiredService<ITokenProvider>()
            .CreateAccessToken(user, new SessionOrigin(account.SessionEpoch, factory.Clock.GetUtcNow(), methods), false);
    }

    /// <summary>
    /// An access token for a registered account, signed with the host's key, issuer and audience, that carries no
    /// session claim: valid on purpose, since the host's own provider cannot mint one without them.
    /// </summary>
    private async Task<string> MintWithoutSessionAsync(Guid userId)
    {
        using IServiceScope scope = factory.Services.CreateScope();
        ApplicationUser account = await scope.ServiceProvider.GetRequiredService<AppDbContext>().Set<ApplicationUser>()
            .AsNoTracking().SingleAsync(u => u.Id == userId, TestContext.Current.CancellationToken);
        AuthTokenOptions options = scope.ServiceProvider.GetRequiredService<AuthTokenOptions>();
        return new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Subject = new ClaimsIdentity(
            [
                new Claim(JwtRegisteredClaimNames.Sub, userId.ToString()),
                new Claim(ClaimTypes.NameIdentifier, userId.ToString()),
                new Claim(JwtRegisteredClaimNames.Email, account.Email!),
                new Claim(ClaimTypes.Name, account.Email!),
                new Claim(JwtRegisteredClaimNames.Jti, Guid.CreateVersion7().ToString()),
#if (UseMultitenancy)
                new Claim(ITenantContext.ClaimType, account.TenantId),
#endif
            ]),
            Issuer = options.Issuer,
            Audience = options.Audience,
            Expires = TimeProvider.System.GetUtcNow().AddMinutes(5).UtcDateTime,
            SigningCredentials = new SigningCredentials(
                new SymmetricSecurityKey(Encoding.UTF8.GetBytes(ApiFactory.SigningKey)), SecurityAlgorithms.HmacSha256),
        });
    }

    private async Task TurnOnTheSecondFactorAsync(string email)
    {
        using IServiceScope scope = factory.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        IdentitySeed.EnsureSucceeded(
            await users.SetTwoFactorEnabledAsync((await users.FindByEmailAsync(email)).ShouldNotBeNull(), true),
            "Turning the second factor on");
    }

    private async Task<int> AccessFailedCountAsync(string email)
    {
        using IServiceScope scope = factory.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        return await users.GetAccessFailedCountAsync((await users.FindByEmailAsync(email)).ShouldNotBeNull());
    }

    private static string NewEmail() => $"step-up-{Guid.NewGuid():N}@inprocess.test";

    private static async Task<string> RegisterAsync(HttpClient client, CancellationToken ct)
        => (await RegisterWithIdAsync(client, ct)).Email;

    private static async Task<(string Email, Guid UserId)> RegisterWithIdAsync(HttpClient client, CancellationToken ct)
    {
        string email = NewEmail();
        HttpResponseMessage registered = await client.PostAsJsonAsync("/api/v1/auth/register", new RegisterRequest(email, Password), ct);
        registered.StatusCode.ShouldBe(HttpStatusCode.OK);
        return (email, (await registered.Content.ReadFromJsonAsync<RegisterResponse>(ct)).ShouldNotBeNull().UserId);
    }

    private static async Task<TokenResponse> LoginAsync(HttpClient client, string email, CancellationToken ct)
    {
        HttpResponseMessage response = await client.PostAsJsonAsync("/api/v1/auth/login", new LoginRequest(email, Password), ct);
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        return (await response.Content.ReadFromJsonAsync<TokenResponse>(ct)).ShouldNotBeNull();
    }

    private static async Task<TokenResponse> RefreshAsync(HttpClient client, string refreshToken, CancellationToken ct)
    {
        HttpResponseMessage response = await client.PostAsJsonAsync("/api/v1/auth/refresh", new RefreshRequest(refreshToken), ct);
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        return (await response.Content.ReadFromJsonAsync<TokenResponse>(ct)).ShouldNotBeNull();
    }

    private static Task<HttpResponseMessage> RevokeAllAsync(HttpClient client, string accessToken, CancellationToken ct)
        => SendAsync(client, HttpMethod.Post, "/api/v1/auth/revoke-all", accessToken, ct);

    private static Task<HttpResponseMessage> ChangePasswordAsync(
        HttpClient client, string accessToken, string current, string next, CancellationToken ct)
        => SendAsync(client, HttpMethod.Post, "/api/v1/auth/change-password", accessToken, ct, new ChangePasswordRequest(current, next));

    private static Task<HttpResponseMessage> ReauthenticateAsync(HttpClient client, string accessToken, string password, CancellationToken ct)
        => SendAsync(client, HttpMethod.Post, "/api/v1/auth/reauthenticate", accessToken, ct, new ReauthenticateRequest(password));

    private static async Task<StepUpStatusResponse> StepUpStatusAsync(HttpClient client, string accessToken, CancellationToken ct)
    {
        HttpResponseMessage response = await SendAsync(client, HttpMethod.Get, "/api/v1/auth/step-up", accessToken, ct);
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(ct));
        return (await response.Content.ReadFromJsonAsync<StepUpStatusResponse>(ct)).ShouldNotBeNull();
    }

    private static async Task<HttpResponseMessage> SendAsync(
        HttpClient client, HttpMethod method, string path, string accessToken, CancellationToken ct, object? body = null)
    {
        using var request = new HttpRequestMessage(method, path) { Content = body is null ? null : JsonContent.Create(body) };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        return await client.SendAsync(request, ct);
    }

    private static async Task<ProblemResponse> ProblemAsync(HttpResponseMessage response, CancellationToken ct)
    {
        response.ShouldBeProblemJson();
        return (await response.Content.ReadFromJsonAsync<ProblemResponse>(ct)).ShouldNotBeNull();
    }
}
