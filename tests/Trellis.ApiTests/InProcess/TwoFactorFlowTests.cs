using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.JsonWebTokens;
using Shouldly;
using Trellis.Api.Contracts.Auth;
using Trellis.Api.Contracts.Common;
using Trellis.Application.Authorization;
using Trellis.Persistence.Identity;
using Trellis.TestSupport.Totp;
using Xunit;

namespace Trellis.ApiTests.InProcess;

/// <summary>
/// The authenticator over real HTTP (ADR-0034's amendment on the authenticator; spec 3.2, 9.6.8): sign-in in two
/// requests, re-authentication naming its field, the factor's own endpoints under step-up and the password, and the
/// rule of <c>Authentication:SecondFactor:RequiredForRoles</c>, which this class's host sets to <c>Administrator</c>.
/// Codes come from the test-side authenticator over the host's clock, which no fact moves forward (spec 9.6.6, FEA8):
/// an enrolment takes the current step, and the next sign-in the step after.
/// </summary>
public sealed class TwoFactorFlowTests(TwoFactorFlowTests.Factory factory) : IClassFixture<TwoFactorFlowTests.Factory>
{
    private const string Password = "Tw0-factor-flow!";
    private const string WrongPassword = "Wr0ng-flow-guess!";
    private const string NewPassword = "N3w-flow-pass!";

    // H1
    [Fact]
    public async Task Sign_in_takes_two_requests()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Enrolled account = await EnrolAsync(ct);

        HttpResponseMessage first = await LoginAsync(account.Email, Password, ct);
        first.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await ProblemAsync(first, ct)).Code.ShouldBe("Auth.SecondFactorRequired");
        string firstBody = await first.Content.ReadAsStringAsync(ct);
        firstBody.ShouldNotContain("accessToken", Case.Insensitive);
        firstBody.ShouldNotContain("refreshToken", Case.Insensitive);

        HttpResponseMessage second = await LoginAsync(account.Email, Password, ct, twoFactorCode: account.App.NextCode());
        second.StatusCode.ShouldBe(HttpStatusCode.OK, await second.Content.ReadAsStringAsync(ct));
        TokenResponse pair = (await second.Content.ReadFromJsonAsync<TokenResponse>(ct)).ShouldNotBeNull();
        Methods(pair.AccessToken).ShouldBe(["mfa", "otp", "pwd"], ignoreOrder: true);

        HttpResponseMessage wrong = await LoginAsync(account.Email, Password, ct, twoFactorCode: WrongCodes(account.Key, 1)[0]);
        wrong.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await ProblemAsync(wrong, ct)).Code.ShouldBe("Auth.SecondFactorIncorrect");

        HttpResponseMessage both = await LoginAsync(account.Email, Password, ct, twoFactorCode: "123456", recoveryCode: account.RecoveryCodes[0]);
        both.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await ProblemAsync(both, ct)).Errors.ShouldNotBeNull().Where(static e => e.Code == "Auth.OneSecondFactor").Select(static e => e.Field)
            .ShouldBe(["twoFactorCode", "recoveryCode"], ignoreOrder: true);
    }

    // H2 (D27's right column)
    [Fact]
    public async Task Reauthentication_names_the_field()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Enrolled account = await EnrolAsync(ct);
        string session = account.Enabled.Tokens.AccessToken;

        await ShouldBeAtFieldAsync(
            await ReauthenticateAsync(session, new ReauthenticateRequest(Password), ct), "Auth.TwoFactorCodeRequired", "twoFactorCode", ct);
        await ShouldBeAtFieldAsync(
            await ReauthenticateAsync(session, new ReauthenticateRequest(Password, TwoFactorCode: WrongCodes(account.Key, 1)[0]), ct),
            "Auth.TwoFactorCodeIncorrect", "twoFactorCode", ct);
        await ShouldBeAtFieldAsync(
            await ReauthenticateAsync(session, new ReauthenticateRequest(Password, RecoveryCode: "BCDFG-HJKMN-PQRTV-WXY23-45678"), ct),
            "Auth.TwoFactorCodeIncorrect", "recoveryCode", ct);
        await ShouldBeAtFieldAsync(
            await ReauthenticateAsync(session, new ReauthenticateRequest(WrongPassword, TwoFactorCode: account.App.NextCode()), ct),
            "Auth.CurrentPasswordIncorrect", "password", ct);

        HttpResponseMessage both = await ReauthenticateAsync(session, new ReauthenticateRequest(Password, "123456", account.RecoveryCodes[0]), ct);
        both.StatusCode.ShouldBe(HttpStatusCode.BadRequest);

        HttpResponseMessage right = await ReauthenticateAsync(session, new ReauthenticateRequest(Password, RecoveryCode: account.RecoveryCodes[0]), ct);
        right.StatusCode.ShouldBe(HttpStatusCode.OK, await right.Content.ReadAsStringAsync(ct));
        Methods((await right.Content.ReadFromJsonAsync<TokenResponse>(ct)).ShouldNotBeNull().AccessToken).ShouldBe(["mfa", "otp", "pwd"], ignoreOrder: true);
    }

    // H3, with the walk of both tables (9.6.6, SEC7)
    [Fact]
    public async Task A_role_that_requires_a_factor_gets_no_permission_without_one()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string admin = await CreateAdministratorAsync("h3", ct);

        TokenResponse byPassword = await PairAsync(await LoginAsync(admin, Password, ct), ct);
        Permissions(byPassword.AccessToken).ShouldBeEmpty();
        Claim(byPassword.AccessToken, AuthClaims.SecondFactorRequired).ShouldBe("true");
        (await SendAsync(HttpMethod.Get, "/api/v1/invoices", byPassword.AccessToken, ct)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);

        HttpResponseMessage status = await SendAsync(HttpMethod.Get, "/api/v1/auth/two-factor", byPassword.AccessToken, ct);
        status.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await status.Content.ReadFromJsonAsync<TwoFactorStatusResponse>(ct)).ShouldBe(new TwoFactorStatusResponse(false, 0, true));
        (await SendAsync(HttpMethod.Get, "/api/v1/auth/step-up", byPassword.AccessToken, ct)).StatusCode.ShouldBe(HttpStatusCode.OK);

        TokenResponse refreshed = await RefreshAsync(byPassword.RefreshToken, ct);
        Permissions(refreshed.AccessToken).ShouldBeEmpty("a refresh mints by the rule again");
        Claim(refreshed.AccessToken, AuthClaims.SecondFactorRequired).ShouldBe("true");

        (TwoFactorEnabledResponse enabled, _) = await SetUpAndConfirmAsync(refreshed.AccessToken, ct);
        Permissions(enabled.Tokens.AccessToken).ShouldBe(Roles.Permissions[Roles.Administrator], ignoreOrder: true);
        Claim(enabled.Tokens.AccessToken, AuthClaims.SecondFactorRequired).ShouldBeNull();
        (await SendAsync(HttpMethod.Get, "/api/v1/invoices", enabled.Tokens.AccessToken, ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
        Permissions((await RefreshAsync(enabled.Tokens.RefreshToken, ct)).AccessToken).ShouldNotBeEmpty();

        (string member, _) = await RegisterAsync(ct);
        TokenResponse memberPair = await PairAsync(await LoginAsync(member, Password, ct), ct);
        Permissions(memberPair.AccessToken).ShouldBe(Roles.Permissions[Roles.Member], ignoreOrder: true);
        Claim(memberPair.AccessToken, AuthClaims.SecondFactorRequired).ShouldBeNull();

        // The walk: a session without permissions is refused by every endpoint with a permission and by none of the caller's own.
        string walker = await CreateAdministratorAsync("h3-walk", ct);
        string session = (await PairAsync(await LoginAsync(walker, Password, ct), ct)).AccessToken;
        foreach (string endpoint in EndpointMetadataTests.ExpectedPermissions.Keys)
        {
            (await SendEndpointAsync(endpoint, session, ct)).StatusCode.ShouldBe(HttpStatusCode.Forbidden, endpoint);
        }

        // Sign-out everywhere last: it ends the session the walk uses.
        foreach (string endpoint in EndpointMetadataTests.AuthenticatedOnly.OrderBy(static e => e == "POST auth/revoke-all"))
        {
            (await SendEndpointAsync(endpoint, session, ct)).StatusCode.ShouldNotBe(HttpStatusCode.Forbidden, endpoint);
        }
    }

    // H4 (SEC9 with a real factor)
    [Fact]
    public async Task The_factor_settings_ask_for_the_factor()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Enrolled account = await EnrolAsync(ct);

        HttpResponseMessage changed = await SendAsync(
            HttpMethod.Post, "/api/v1/auth/change-password", account.Enabled.Tokens.AccessToken, ct, new ChangePasswordRequest(Password, NewPassword));
        TokenResponse byPassword = await PairAsync(changed, ct);
        Methods(byPassword.AccessToken).ShouldBe(["pwd"]);

        foreach ((string path, object? body) in FactorPosts(NewPassword))
        {
            HttpResponseMessage refused = await SendAsync(HttpMethod.Post, path, byPassword.AccessToken, ct, body);
            refused.StatusCode.ShouldBe(HttpStatusCode.Unauthorized, path);
            (await ProblemAsync(refused, ct)).Code.ShouldBe("Auth.StepUpRequired", path);
        }

        // Past step-up, each answers as it does on an enrolled account.
        TokenResponse byCode = await PairAsync(await LoginAsync(account.Email, NewPassword, ct, twoFactorCode: account.App.NextCode()), ct);
        (string Path, object? Body)[] posts = FactorPosts(NewPassword);

        HttpResponseMessage setUp = await SendAsync(HttpMethod.Post, posts[0].Path, byCode.AccessToken, ct);
        setUp.StatusCode.ShouldBe(HttpStatusCode.Conflict, await setUp.Content.ReadAsStringAsync(ct));
        (await ProblemAsync(setUp, ct)).Code.ShouldBe("Auth.TwoFactorAlreadyEnabled");

        HttpResponseMessage confirmed = await SendAsync(HttpMethod.Post, posts[1].Path, byCode.AccessToken, ct, posts[1].Body);
        confirmed.StatusCode.ShouldBe(HttpStatusCode.Conflict, await confirmed.Content.ReadAsStringAsync(ct));
        (await ProblemAsync(confirmed, ct)).Code.ShouldBe("Auth.TwoFactorAlreadyEnabled", "the password is right, so the state answers");

        HttpResponseMessage replaced = await SendAsync(HttpMethod.Post, posts[2].Path, byCode.AccessToken, ct, posts[2].Body);
        replaced.StatusCode.ShouldBe(HttpStatusCode.OK, await replaced.Content.ReadAsStringAsync(ct));
        (await replaced.Content.ReadFromJsonAsync<RecoveryCodesResponse>(ct)).ShouldNotBeNull().RecoveryCodes.Count.ShouldBe(10);

        HttpResponseMessage disabled = await SendAsync(HttpMethod.Post, posts[3].Path, byCode.AccessToken, ct);
        disabled.StatusCode.ShouldBe(HttpStatusCode.NoContent, await disabled.Content.ReadAsStringAsync(ct));
    }

    // H5
    [Fact]
    public async Task Turning_the_factor_on_ends_the_sessions_that_began_without_it()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (string email, _) = await RegisterAsync(ct);
        TokenResponse other = await PairAsync(await LoginAsync(email, Password, ct), ct);
        TokenResponse here = await PairAsync(await LoginAsync(email, Password, ct), ct);

        await SetUpAndConfirmAsync(here.AccessToken, ct);

        (await factory.CreateClient().PostAsJsonAsync("/api/v1/auth/refresh", new RefreshRequest(other.RefreshToken), ct))
            .StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    // H6
    [Fact]
    public async Task The_setup_answers_a_key_and_an_address_an_app_can_read()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        using var host = factory.WithWebHostBuilder(static builder => builder.UseSetting("Authentication:SecondFactor:Issuer", "Acme Ops & Co"));
        string email = $"h6+{Guid.NewGuid():N}@inprocess.test";
        (await host.CreateClient().PostAsJsonAsync("/api/v1/auth/register", new RegisterRequest(email, Password), ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
        HttpResponseMessage login = await host.CreateClient().PostAsJsonAsync("/api/v1/auth/login", new LoginRequest(email, Password), ct);
        string session = (await PairAsync(login, ct)).AccessToken;

        HttpResponseMessage setUp = await SendAsync(host.CreateClient(), HttpMethod.Post, "/api/v1/auth/two-factor/setup", session, ct);
        setUp.StatusCode.ShouldBe(HttpStatusCode.OK, await setUp.Content.ReadAsStringAsync(ct));
        TwoFactorSetupResponse setup = (await setUp.Content.ReadFromJsonAsync<TwoFactorSetupResponse>(ct)).ShouldNotBeNull();

        setup.SharedKey.Length.ShouldBe(32);
        setup.SharedKey.ShouldAllBe(static c => (c >= 'A' && c <= 'Z') || (c >= '2' && c <= '7'));
        string account = email.Replace("+", "%2B", StringComparison.Ordinal).Replace("@", "%40", StringComparison.Ordinal);
        setup.AuthenticatorUri.ShouldBe(
            $"otpauth://totp/Acme%20Ops%20%26%20Co:{account}?secret={setup.SharedKey}&issuer=Acme%20Ops%20%26%20Co&digits=6");

        var app = new TestTotp(setup.SharedKey, factory.Time);
        HttpResponseMessage confirmed = await SendAsync(
            host.CreateClient(), HttpMethod.Post, "/api/v1/auth/two-factor/confirm", session, ct, new ConfirmTwoFactorRequest(app.NextCode(), Password));
        confirmed.StatusCode.ShouldBe(HttpStatusCode.OK, "an app that reads the key computes the codes the API accepts");
    }

    // H7 (W1 as a fact)
    [Fact]
    public async Task A_stolen_fresh_session_cannot_give_the_account_a_factor()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (string email, _) = await RegisterAsync(ct);
        TokenResponse owner = await PairAsync(await LoginAsync(email, Password, ct), ct);

        // The thief carries the owner's access token.
        HttpResponseMessage setUp = await SendAsync(HttpMethod.Post, "/api/v1/auth/two-factor/setup", owner.AccessToken, ct);
        setUp.StatusCode.ShouldBe(HttpStatusCode.OK);
        var app = new TestTotp((await setUp.Content.ReadFromJsonAsync<TwoFactorSetupResponse>(ct)).ShouldNotBeNull().SharedKey, factory.Time);

        HttpResponseMessage noPassword = await SendAsync(
            HttpMethod.Post, "/api/v1/auth/two-factor/confirm", owner.AccessToken, ct, new { code = app.NextCode() });
        noPassword.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await ProblemAsync(noPassword, ct)).Errors.ShouldNotBeNull().ShouldContain(static e => e.Field == "password");

        await ShouldBeAtFieldAsync(
            await SendAsync(HttpMethod.Post, "/api/v1/auth/two-factor/confirm", owner.AccessToken, ct, new ConfirmTwoFactorRequest(app.NextCode(), WrongPassword)),
            "Auth.CurrentPasswordIncorrect", "password", ct);

        HttpResponseMessage status = await SendAsync(HttpMethod.Get, "/api/v1/auth/two-factor", owner.AccessToken, ct);
        (await status.Content.ReadFromJsonAsync<TwoFactorStatusResponse>(ct)).ShouldNotBeNull().Enabled.ShouldBeFalse();
        await RefreshAsync(owner.RefreshToken, ct);
        (await LoginAsync(email, Password, ct)).StatusCode.ShouldBe(HttpStatusCode.OK, "the password alone still signs in");
    }

    // H8
    [Fact]
    public async Task The_pair_of_an_enrolment_says_both_proofs()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (string email, _) = await RegisterAsync(ct);
        TokenResponse before = await PairAsync(await LoginAsync(email, Password, ct), ct);

        (TwoFactorEnabledResponse enabled, _) = await SetUpAndConfirmAsync(before.AccessToken, ct);

        Methods(enabled.Tokens.AccessToken).ShouldBe(["mfa", "otp", "pwd"], ignoreOrder: true);
        int.Parse(Claim(enabled.Tokens.AccessToken, AuthClaims.SessionEpoch).ShouldNotBeNull(), System.Globalization.CultureInfo.InvariantCulture)
            .ShouldBe(int.Parse(Claim(before.AccessToken, AuthClaims.SessionEpoch).ShouldNotBeNull(), System.Globalization.CultureInfo.InvariantCulture) + 1);
        enabled.RecoveryCodes.Count.ShouldBe(10);

        HttpResponseMessage stepUp = await SendAsync(HttpMethod.Get, "/api/v1/auth/step-up", enabled.Tokens.AccessToken, ct);
        StepUpStatusResponse said = (await stepUp.Content.ReadFromJsonAsync<StepUpStatusResponse>(ct)).ShouldNotBeNull();
        said.RecentSignIn.ShouldBeTrue();
        said.SecondFactorIfEnrolled.ShouldBeTrue();
        said.Factors.ShouldBe(["totp"]);
    }

    // H9 (9.6.3, SEC6 with INT1)
    [Fact]
    public async Task Wrong_codes_sent_at_once_never_buy_a_check_without_a_strike()
    {
        const int Trials = 20;
        const int AtOnce = 10;
        CancellationToken ct = TestContext.Current.CancellationToken;
        int raced = 0;

        for (int trial = 0; trial < Trials; trial++)
        {
            Enrolled account = await EnrolAsync(ct);
            string[] wrong = WrongCodes(account.Key, AtOnce);
            HttpClient[] clients = [.. Enumerable.Range(0, AtOnce).Select(_ => factory.CreateClient())];

            await Task.WhenAll(clients.Select((client, i) =>
                client.PostAsJsonAsync("/api/v1/auth/login", new LoginRequest(account.Email, Password, wrong[i]), ct)));

            IReadOnlyList<AuthFlowTests.CapturedLog> events = factory.Logs.ForUser(account.UserId);
            int checkedLines = events.Count(static e => e.EventName == "SecondFactorFailed" && e.Message.Contains("checked: True", StringComparison.Ordinal));
            int lockedLines = events.Count(static e => e.EventName == "AccountLockedOut");
            int uncheckedLines = events.Count(static e => e.EventName == "SecondFactorFailed" && e.Message.Contains("checked: False", StringComparison.Ordinal));
            (checkedLines + lockedLines).ShouldBe(await StrikesAsync(account.UserId), $"trial {trial}: every check bought a strike");
            if (uncheckedLines > 0)
            {
                raced++;
            }
        }

        raced.ShouldBeGreaterThan(0, $"none of the {Trials} trials raced: {raced} held an attempt that was not checked, so the fact proved nothing");
    }

    // ---- Accounts ------------------------------------------------------------------------------------------------

    private async Task<(string Email, Guid UserId)> RegisterAsync(CancellationToken ct)
    {
        string email = $"two-factor-{Guid.NewGuid():N}@inprocess.test";
        HttpResponseMessage registered = await factory.CreateClient().PostAsJsonAsync("/api/v1/auth/register", new RegisterRequest(email, Password), ct);
        registered.StatusCode.ShouldBe(HttpStatusCode.OK);
        return (email, (await registered.Content.ReadFromJsonAsync<RegisterResponse>(ct)).ShouldNotBeNull().UserId);
    }

    /// <summary>A registered account, signed in with the password, then setup and confirm: its key, its app, the confirmation's answer.</summary>
    private async Task<Enrolled> EnrolAsync(CancellationToken ct)
    {
        (string email, Guid userId) = await RegisterAsync(ct);
        TokenResponse session = await PairAsync(await LoginAsync(email, Password, ct), ct);
        (TwoFactorEnabledResponse enabled, Enrolment enrolment) = await SetUpAndConfirmAsync(session.AccessToken, ct);
        return new Enrolled(email, userId, enrolment.Key, enrolment.App, enabled, enabled.RecoveryCodes);
    }

    private async Task<(TwoFactorEnabledResponse Enabled, Enrolment Enrolment)> SetUpAndConfirmAsync(string accessToken, CancellationToken ct)
    {
        HttpResponseMessage setUp = await SendAsync(HttpMethod.Post, "/api/v1/auth/two-factor/setup", accessToken, ct);
        setUp.StatusCode.ShouldBe(HttpStatusCode.OK, await setUp.Content.ReadAsStringAsync(ct));
        string key = (await setUp.Content.ReadFromJsonAsync<TwoFactorSetupResponse>(ct)).ShouldNotBeNull().SharedKey;
        var app = new TestTotp(key, factory.Time);

        HttpResponseMessage confirmed = await SendAsync(
            HttpMethod.Post, "/api/v1/auth/two-factor/confirm", accessToken, ct, new ConfirmTwoFactorRequest(app.NextCode(), Password));
        confirmed.StatusCode.ShouldBe(HttpStatusCode.OK, await confirmed.Content.ReadAsStringAsync(ct));
        return ((await confirmed.Content.ReadFromJsonAsync<TwoFactorEnabledResponse>(ct)).ShouldNotBeNull(), new Enrolment(key, app));
    }

    /// <summary>An account of <see cref="Roles.Administrator"/>, the role this class's host requires a factor of.</summary>
    private async Task<string> CreateAdministratorAsync(string name, CancellationToken ct)
    {
        string email = $"{name}-{Guid.NewGuid():N}@inprocess.test";
        using IServiceScope scope = factory.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var admin = new ApplicationUser
        {
            Id = Guid.CreateVersion7(),
            UserName = email,
            Email = email,
            EmailConfirmed = true,
#if (UseMultitenancy)
            TenantId = ApiFactory.TenantA,
#endif
        };
        IdentitySeed.EnsureSucceeded(await users.CreateAsync(admin, Password), $"Creating '{email}'");
        IdentitySeed.EnsureSucceeded(await users.AddToRoleAsync(admin, Roles.Administrator), $"Adding '{email}' to '{Roles.Administrator}'");
        ct.ThrowIfCancellationRequested();
        return email;
    }

    private async Task<int> StrikesAsync(Guid userId)
    {
        using IServiceScope scope = factory.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        ApplicationUser user = (await users.FindByIdAsync(userId.ToString())).ShouldNotBeNull();
        return await users.IsLockedOutAsync(user) ? 5 : user.AccessFailedCount;
    }

    /// <summary>Codes of the key that are none of the three good ones now, all different.</summary>
    private string[] WrongCodes(string key, int count)
    {
        long current = TestTotp.StepOf(factory.Time.GetUtcNow());
        HashSet<string> taken = new(StringComparer.Ordinal)
        {
            TestTotp.CodeAt(key, current - 1), TestTotp.CodeAt(key, current), TestTotp.CodeAt(key, current + 1),
            TestTotp.CodeAt(key, current + 2),
        };
        var wrong = new List<string>(count);
        long step = current + 1000;
        while (wrong.Count < count)
        {
            string code = TestTotp.CodeAt(key, step++);
            if (taken.Add(code))
            {
                wrong.Add(code);
            }
        }

        return [.. wrong];
    }

    // ---- Requests ------------------------------------------------------------------------------------------------

    private Task<HttpResponseMessage> LoginAsync(
        string email, string password, CancellationToken ct, string? twoFactorCode = null, string? recoveryCode = null)
        => factory.CreateClient().PostAsJsonAsync("/api/v1/auth/login", new LoginRequest(email, password, twoFactorCode, recoveryCode), ct);

    private Task<HttpResponseMessage> ReauthenticateAsync(string accessToken, ReauthenticateRequest request, CancellationToken ct)
        => SendAsync(HttpMethod.Post, "/api/v1/auth/reauthenticate", accessToken, ct, request);

    private async Task<TokenResponse> RefreshAsync(string refreshToken, CancellationToken ct)
        => await PairAsync(await factory.CreateClient().PostAsJsonAsync("/api/v1/auth/refresh", new RefreshRequest(refreshToken), ct), ct);

    private Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, string accessToken, CancellationToken ct, object? body = null)
        => SendAsync(factory.CreateClient(), method, path, accessToken, ct, body);

    private static async Task<HttpResponseMessage> SendAsync(
        HttpClient client, HttpMethod method, string path, string accessToken, CancellationToken ct, object? body = null)
    {
        using var request = new HttpRequestMessage(method, path) { Content = body is null ? null : JsonContent.Create(body) };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        return await client.SendAsync(request, ct);
    }

    /// <summary>A row of <c>EndpointMetadataTests</c> ("POST invoices/{id}/pay") sent as itself, any id filled in, an empty body for a write.</summary>
    private Task<HttpResponseMessage> SendEndpointAsync(string endpoint, string accessToken, CancellationToken ct)
    {
        string[] parts = endpoint.Split(' ', 2);
        string path = "/api/v1/" + parts[1].Replace("{id}", Guid.CreateVersion7().ToString(), StringComparison.Ordinal);
        bool write = !string.Equals(parts[0], "GET", StringComparison.Ordinal);
        var request = new HttpRequestMessage(new HttpMethod(parts[0]), path) { Content = write ? JsonContent.Create(new { }) : null };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        if (write)
        {
            request.Headers.Add(ApiHeaders.IdempotencyKey, Guid.NewGuid().ToString());
        }

        return factory.CreateClient().SendAsync(request, ct);
    }

    /// <summary>
    /// The four POSTs under step-up, each with a body that passes its validator: setup, confirm, recovery-codes and
    /// disable, in that order, switching off last since it ends the session.
    /// </summary>
    private static (string Path, object? Body)[] FactorPosts(string password) =>
    [
        ("/api/v1/auth/two-factor/setup", null),
        ("/api/v1/auth/two-factor/confirm", new ConfirmTwoFactorRequest("123456", password)),
        ("/api/v1/auth/two-factor/recovery-codes", new RegenerateRecoveryCodesRequest(password)),
        ("/api/v1/auth/two-factor/disable", null),
    ];

    private static async Task<TokenResponse> PairAsync(HttpResponseMessage response, CancellationToken ct)
    {
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(ct));
        return (await response.Content.ReadFromJsonAsync<TokenResponse>(ct)).ShouldNotBeNull();
    }

    private static async Task ShouldBeAtFieldAsync(HttpResponseMessage response, string code, string field, CancellationToken ct)
    {
        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest, await response.Content.ReadAsStringAsync(ct));
        ProblemResponse problem = await ProblemAsync(response, ct);
        problem.Code.ShouldBe(code);
        problem.Errors.ShouldNotBeNull().ShouldHaveSingleItem().Field.ShouldBe(field);
    }

    private static async Task<ProblemResponse> ProblemAsync(HttpResponseMessage response, CancellationToken ct)
    {
        response.ShouldBeProblemJson();
        return (await response.Content.ReadFromJsonAsync<ProblemResponse>(ct)).ShouldNotBeNull();
    }

    // ---- Tokens --------------------------------------------------------------------------------------------------

    private static string[] Methods(string accessToken) => Claims(accessToken, AuthClaims.AuthenticationMethods);

    private static string[] Permissions(string accessToken) => Claims(accessToken, AuthClaims.Permission);

    private static string[] Claims(string accessToken, string type)
        => [.. new JsonWebToken(accessToken).Claims.Where(c => c.Type == type).Select(static c => c.Value)];

    private static string? Claim(string accessToken, string type)
        => new JsonWebToken(accessToken).Claims.SingleOrDefault(c => c.Type == type)?.Value;

    private sealed record Enrolment(string Key, TestTotp App);

    private sealed record Enrolled(
        string Email, Guid UserId, string Key, TestTotp App, TwoFactorEnabledResponse Enabled, IReadOnlyList<string> RecoveryCodes);

    /// <summary>The API with <c>Administrator</c> listed in <c>RequiredForRoles</c>, and the security events captured.</summary>
    public sealed class Factory : ApiFactory
    {
        public AuthFlowTests.CapturingLoggerProvider Logs { get; } = new();

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.UseSetting("Authentication:SecondFactor:RequiredForRoles:0", Roles.Administrator);
            builder.ConfigureTestServices(services => services.AddSingleton<ILoggerProvider>(Logs));
        }
    }
}
