extern alias apihost;

using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Shouldly;
using Trellis.Api.Contracts.Auth;
using Trellis.Api.Contracts.Common;
using Trellis.Application.Options;
using Trellis.Persistence.Identity;
using Trellis.ServiceDefaults;
#if (IncludeUI)
using Trellis.UI.Common.Auth;
#endif
using Xunit;

namespace Trellis.ApiTests.InProcess;

/// <summary>
/// The session lifecycle over real HTTP: registration policy, rotation, replay, logout, revoke-all,
/// password change, lockout and refresh-token expiry, against real Identity and PostgreSQL.
/// <para>
/// Every test registers its own user and uses its own clients, and each client is its own rate-limit
/// partition (<see cref="ApiFactory"/>), so no test spends another's <c>auth</c> budget. The fixture
/// swaps in three observers: an adjustable clock (expiry), a counting password hasher (the
/// timing-oracle fix) and a capturing logger (security events).
/// </para>
/// </summary>
public sealed class AuthFlowTests(AuthFlowTests.Factory factory) : IClassFixture<AuthFlowTests.Factory>
{
    private const string Password = "Fl0w-test-pass!";
    private const string WrongGuess = "Wr0ng-guess-1234";
    private const string NewPassword = "Fl0w-new-pass!";

    [Fact]
    public async Task Register_WhenRegistrationIsOpen_CreatesAnAccountThatCanSignIn()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        HttpClient client = factory.CreateClient();
        string email = NewEmail();

        HttpResponseMessage registered = await client.PostAsJsonAsync("/api/v1/auth/register", new RegisterRequest(email, Password), ct);

        registered.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await registered.Content.ReadFromJsonAsync<RegisterResponse>(ct))!.UserId.ShouldNotBe(Guid.Empty);
        (await client.PostAsJsonAsync("/api/v1/auth/login", new LoginRequest(email, Password), ct))
            .StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Register_WhenRegistrationIsClosed_Answers403ProblemAndCreatesNothing()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        HttpClient closed = factory
            .WithWebHostBuilder(static builder => builder.UseSetting("Registration:Mode", "Closed"))
            .CreateClient();
        string email = NewEmail();

        HttpResponseMessage response = await closed.PostAsJsonAsync("/api/v1/auth/register", new RegisterRequest(email, Password), ct);

        response.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await ProblemCodeAsync(response, ct)).ShouldBe("Auth.RegistrationClosed");

        // Nothing was created: the address is not an account on either host.
        (await factory.CreateClient().PostAsJsonAsync("/api/v1/auth/login", new LoginRequest(email, Password), ct))
            .StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    /// <summary>
    /// The registration validator's e-mail rule asks for an <c>@</c> inside the text and nothing more, so U+FFFE,
    /// which .NET's Unicode normalisation refuses, reaches Identity's duplicate lookup. Registration answers it as
    /// it answers any e-mail Identity cannot take for an account (an apostrophe or a non-ASCII letter among them):
    /// a 400 with the same sentence, not a 500.
    /// </summary>
    [Fact]
    public async Task Register_EmailTheLookupCannotNormalise_IsRejectedNotA500()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string email = $"flow-{Guid.NewGuid():N}@inprocess{FromCodePoints("U+FFFE")}.test";

        HttpResponseMessage response = await factory.CreateClient()
            .PostAsJsonAsync("/api/v1/auth/register", new RegisterRequest(email, Password), ct);

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await ProblemCodeAsync(response, ct)).ShouldBe("Auth.RegistrationRejected");
        using JsonDocument problem = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        problem.RootElement.GetProperty("detail").GetString().ShouldBe("The email address cannot be used for an account.");
    }

    [Fact]
    public async Task Register_WithTheShippedProductionConfiguration_IsClosed()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string database = factory.Services.GetRequiredService<IConfiguration>().GetConnectionString(ServiceNames.Database)!;

        // Deliberately not an ApiFactory: every fixture states Registration:Mode=Open, and a host setting
        // cannot be unset (a null value reaches the app as an empty string). This host is Production,
        // so it reads the committed appsettings.json and nothing else, given only the three values the
        // repository leaves to each environment: a database, a signing key and a second-factor protection key.
        await using var unconfigured = new WebApplicationFactory<apihost::Program>();
        WebApplicationFactory<apihost::Program> shipped = unconfigured.WithWebHostBuilder(builder => builder
            .UseEnvironment(Environments.Production)
            .UseSetting($"ConnectionStrings:{ServiceNames.Database}", database)
            .UseSetting("Authentication:SigningKey", ApiFactory.SigningKey)
            .UseSetting("Authentication:SecondFactor:ProtectionKeys:0", ApiFactory.SecondFactorKey));

        // The committed value, not merely the enum's default: deleting the line from appsettings.json fails here.
        string? configuredMode = shipped.Services.GetRequiredService<IConfiguration>()["Registration:Mode"];
        RegistrationMode resolvedMode = shipped.Services.GetRequiredService<IOptions<RegistrationOptions>>().Value.Mode;
        configuredMode.ShouldBe(nameof(RegistrationMode.Closed));
        resolvedMode.ShouldBe(RegistrationMode.Closed);

        HttpResponseMessage response = await shipped.CreateClient()
            .PostAsJsonAsync("/api/v1/auth/register", new RegisterRequest(NewEmail(), Password), ct);

        response.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await ProblemCodeAsync(response, ct)).ShouldBe("Auth.RegistrationClosed");
    }

    [Theory]
    [InlineData("Sometimes")]   // not a mode at all: the binder cannot convert it
    [InlineData("7")]           // converts to an undefined enum value: validation rejects it
    public async Task Startup_WithAnUnknownRegistrationMode_FailsAtBoot(string mode)
    {
        // The registration policy is validated at boot like the signing key, not at the first sign-up.
        Exception thrown = await BootFailure.OfAsync(
            () => factory.WithWebHostBuilder(builder => builder.UseSetting("Registration:Mode", mode)));

        string messages = string.Join(" | ", BootFailure.Unwrap(thrown).Select(static exception => exception.Message));
        messages.ShouldContain("Registration:Mode", Case.Sensitive);
    }

    [Fact]
    public async Task Refresh_ReplayOfAConsumedToken_Is401AndRevokesTheWholeFamily()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        HttpClient client = factory.CreateClient();
        string email = await RegisterAsync(client, ct);

        TokenResponse first = await LoginAsync(client, email, ct);
        TokenResponse second = await RefreshAsync(client, first.RefreshToken, ct);
        second.RefreshToken.ShouldNotBe(first.RefreshToken, StringComparer.Ordinal);

        // Presenting the consumed token again is the stolen-token signal...
        HttpResponseMessage replay = await client.PostAsJsonAsync("/api/v1/auth/refresh", new RefreshRequest(first.RefreshToken), ct);
        replay.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await ProblemCodeAsync(replay, ct)).ShouldBe("Auth.InvalidRefreshToken");

        // ...so the token minted from it dies too, even though nobody used it yet.
        HttpResponseMessage descendant = await client.PostAsJsonAsync("/api/v1/auth/refresh", new RefreshRequest(second.RefreshToken), ct);
        descendant.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await ProblemCodeAsync(descendant, ct)).ShouldBe("Auth.InvalidRefreshToken");
    }

    [Fact]
    public async Task Logout_IsIdempotentAndTheTokenStopsWorking()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        HttpClient client = factory.CreateClient();
        string email = await RegisterAsync(client, ct);
        TokenResponse session = await LoginAsync(client, email, ct);

        (await client.PostAsJsonAsync("/api/v1/auth/logout", new LogoutRequest(session.RefreshToken), ct))
            .StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await client.PostAsJsonAsync("/api/v1/auth/logout", new LogoutRequest(session.RefreshToken), ct))
            .StatusCode.ShouldBe(HttpStatusCode.NoContent);

        (await client.PostAsJsonAsync("/api/v1/auth/refresh", new RefreshRequest(session.RefreshToken), ct))
            .StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task RevokeAll_InvalidatesTheCallersOtherSessions()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        HttpClient laptop = factory.CreateClient();
        HttpClient phone = factory.CreateClient();
        string email = await RegisterAsync(laptop, ct);

        TokenResponse laptopSession = await LoginAsync(laptop, email, ct);
        TokenResponse phoneSession = await LoginAsync(phone, email, ct);

        using var revokeAll = new HttpRequestMessage(HttpMethod.Post, "/api/v1/auth/revoke-all");
        revokeAll.Headers.Authorization = new AuthenticationHeaderValue("Bearer", laptopSession.AccessToken);
        (await laptop.SendAsync(revokeAll, ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);

        (await phone.PostAsJsonAsync("/api/v1/auth/refresh", new RefreshRequest(phoneSession.RefreshToken), ct))
            .StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await laptop.PostAsJsonAsync("/api/v1/auth/refresh", new RefreshRequest(laptopSession.RefreshToken), ct))
            .StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task RevokeAll_ThenAnOldTokenIsPresented_TheSessionStartedAfterwardsSurvives()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        HttpClient laptop = factory.CreateClient();
        HttpClient phone = factory.CreateClient();
        string email = await RegisterAsync(laptop, ct);

        TokenResponse laptopSession = await LoginAsync(laptop, email, ct);
        TokenResponse phoneSession = await LoginAsync(phone, email, ct);
        await RevokeAllAsync(laptop, laptopSession.AccessToken, ct);
        TokenResponse fresh = await LoginAsync(laptop, email, ct);

        // The phone's next refresh meets its revoked token: refused, and not taken for a replay…
        HttpResponseMessage phoneRefresh = await phone.PostAsJsonAsync("/api/v1/auth/refresh", new RefreshRequest(phoneSession.RefreshToken), ct);
        phoneRefresh.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await ProblemCodeAsync(phoneRefresh, ct)).ShouldBe("Auth.InvalidRefreshToken");

        // …so the session the laptop started after the sign-out everywhere goes on.
        (await RefreshAsync(laptop, fresh.RefreshToken, ct)).RefreshToken.ShouldNotBe(fresh.RefreshToken, StringComparer.Ordinal);
    }

    /// <summary>
    /// The gap <c>docs/threat-model.md</c> named (<i>A rotated token stays a replay trigger after a sign-out
    /// everywhere</i>), closed, over HTTP: a copy of a token rotated before the sign-out everywhere is still the
    /// stolen-token signal (event 1107), and ends nothing, since the session the laptop started afterwards began after
    /// the cut-off.
    /// </summary>
    [Fact]
    public async Task RevokeAll_ThenATokenRotatedBeforeItIsPresented_IsAReplayThatEndsNothing()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        HttpClient laptop = factory.CreateClient();
        HttpClient phone = factory.CreateClient();
        (string email, Guid userId) = await RegisterWithIdAsync(laptop, ct);

        // The phone rotates its first token; a copy of it is what turns up later.
        TokenResponse phoneFirst = await LoginAsync(phone, email, ct);
        await RefreshAsync(phone, phoneFirst.RefreshToken, ct);   // only the rotation matters here
        TokenResponse laptopSession = await LoginAsync(laptop, email, ct);
        await RevokeAllAsync(laptop, laptopSession.AccessToken, ct);
        TokenResponse fresh = await LoginAsync(laptop, email, ct);

        HttpResponseMessage old = await phone.PostAsJsonAsync("/api/v1/auth/refresh", new RefreshRequest(phoneFirst.RefreshToken), ct);
        old.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await ProblemCodeAsync(old, ct)).ShouldBe("Auth.InvalidRefreshToken");

        // The rotated token is a replay still, and the pair the laptop signed in with since goes on.
        (await RefreshAsync(laptop, fresh.RefreshToken, ct)).RefreshToken.ShouldNotBe(fresh.RefreshToken, StringComparer.Ordinal);

        // One replay (the phone's old copy), which ended nothing; no revoked token was presented.
        IReadOnlyList<CapturedLog> events = factory.Logs.ForUser(userId);
        CapturedLog replay = events.Where(static e => e.EventName == "RefreshTokenReplayDetected").ShouldHaveSingleItem();
        replay.Level.ShouldBe(LogLevel.Warning);
        replay.Message.ShouldContain("revoked 0 outstanding", Case.Sensitive);
        replay.Message.ShouldContain("ended every session: False", Case.Insensitive);
        events.ShouldNotContain(static e => e.EventName == "RevokedRefreshTokenPresented");
    }

    /// <summary>
    /// The attack the cut-off holds, over HTTP, twenty trials with a fresh user each: whoever stole a live refresh token
    /// sends it twice at once. Exactly one request rotates it and the other is the replay, which moves the cut-off. In
    /// even trials the thief's next refresh comes before the owner presents the token, in odd trials after it; either
    /// way the chain is never kept, and the owner's copy is a replay ("replay detected") every time. A trial "raced" when
    /// the thief's own replay ran before the rotation saved its successor (it revoked nothing): the interleaving that
    /// kept the chain before the cut-off existed. The count is said, in the output and in every failure; a run in which no
    /// trial raced proves nothing, so it fails, saying the count.
    /// </summary>
    [Fact]
    public async Task Refresh_AStolenLiveTokenSentTwice_NeverKeepsItsChain()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        const int Trials = 20;
        int raced = 0, kept = 0, ownerCopyNotAReplay = 0;

        for (int trial = 0; trial < Trials; trial++)
        {
            HttpClient owner = factory.CreateClient();
            HttpClient thiefA = factory.CreateClient();
            HttpClient thiefB = factory.CreateClient();
            (string email, Guid userId) = await RegisterWithIdAsync(owner, ct);
            TokenResponse t1 = await LoginAsync(owner, email, ct);   // the owner holds t1; the thief copied it

            HttpResponseMessage[] answers = await Task.WhenAll(
                thiefA.PostAsJsonAsync("/api/v1/auth/refresh", new RefreshRequest(t1.RefreshToken), ct),
                thiefB.PostAsJsonAsync("/api/v1/auth/refresh", new RefreshRequest(t1.RefreshToken), ct));
            answers.Count(static answer => answer.StatusCode == HttpStatusCode.OK)
                .ShouldBe(1, $"trial {trial}: of two presentations of one token exactly one rotates it");
            HttpClient winner = answers[0].StatusCode == HttpStatusCode.OK ? thiefA : thiefB;
            TokenResponse t2 = (await answers.Single(static answer => answer.StatusCode == HttpStatusCode.OK)
                .Content.ReadFromJsonAsync<TokenResponse>(ct)).ShouldNotBeNull();
            if (ReplaysOf(userId).Any(static e => e.Message.Contains("revoked 0 outstanding", StringComparison.Ordinal)))
            {
                raced++;
            }

            bool thiefFirst = trial % 2 == 0;
            if (thiefFirst && await RefreshesAsync(winner, t2.RefreshToken, ct))
            {
                kept++;
            }

            int before = ReplaysOf(userId).Count;
            (await owner.PostAsJsonAsync("/api/v1/auth/refresh", new RefreshRequest(t1.RefreshToken), ct))
                .StatusCode.ShouldBe(HttpStatusCode.Unauthorized, $"trial {trial}: the owner's copy is a rotated token");
            if (ReplaysOf(userId).Count == before)
            {
                ownerCopyNotAReplay++;
            }

            if (!thiefFirst && await RefreshesAsync(winner, t2.RefreshToken, ct))
            {
                kept++;
            }
        }

        string counts = $"{Trials} trials, {raced} raced (the thief's own replay ran before the successor was saved), "
            + $"{kept} kept the chain, {ownerCopyNotAReplay} with an owner's copy that was no replay";
        TestContext.Current.TestOutputHelper?.WriteLine(counts);
        kept.ShouldBe(0, counts);
        ownerCopyNotAReplay.ShouldBe(0, counts);
        raced.ShouldBeGreaterThan(0, $"a run in which no trial raced proves nothing: {counts}");
    }

    /// <summary>
    /// The other form of the attack, twenty trials with a fresh user each: the thief rotated the stolen token, and sends
    /// its next refresh and a sign-out everywhere (with the access token that rotation answered) at once. Whenever the
    /// refresh won, the token it answered is refused; the owner's copy of the first token is a replay in every trial;
    /// the chain is never kept. A run in which the refresh never won the race proves nothing, so it fails, saying the
    /// count.
    /// </summary>
    [Fact]
    public async Task RevokeAll_RacedWithARefresh_NeverKeepsTheChain()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        const int Trials = 20;
        int refreshWon = 0, kept = 0, ownerCopyNotAReplay = 0;

        for (int trial = 0; trial < Trials; trial++)
        {
            HttpClient owner = factory.CreateClient();
            HttpClient thiefA = factory.CreateClient();
            HttpClient thiefB = factory.CreateClient();
            (string email, Guid userId) = await RegisterWithIdAsync(owner, ct);
            TokenResponse t1 = await LoginAsync(owner, email, ct);
            TokenResponse t2 = await RefreshAsync(thiefA, t1.RefreshToken, ct);

            using var revokeAll = new HttpRequestMessage(HttpMethod.Post, "/api/v1/auth/revoke-all");
            revokeAll.Headers.Authorization = new AuthenticationHeaderValue("Bearer", t2.AccessToken);
            Task<HttpResponseMessage> rotating = thiefA.PostAsJsonAsync("/api/v1/auth/refresh", new RefreshRequest(t2.RefreshToken), ct);
            Task<HttpResponseMessage> revoking = thiefB.SendAsync(revokeAll, ct);
            await Task.WhenAll(rotating, revoking);
            (await revoking).StatusCode.ShouldBe(HttpStatusCode.NoContent, $"trial {trial}: the sign-out everywhere");

            HttpResponseMessage rotated = await rotating;
            if (rotated.StatusCode == HttpStatusCode.OK)
            {
                refreshWon++;
                TokenResponse t3 = (await rotated.Content.ReadFromJsonAsync<TokenResponse>(ct)).ShouldNotBeNull();
                if (await RefreshesAsync(thiefA, t3.RefreshToken, ct))
                {
                    kept++;
                }
            }
            else
            {
                rotated.StatusCode.ShouldBe(HttpStatusCode.Unauthorized, $"trial {trial}: a refresh that lost the race");
            }

            int before = ReplaysOf(userId).Count;
            (await owner.PostAsJsonAsync("/api/v1/auth/refresh", new RefreshRequest(t1.RefreshToken), ct))
                .StatusCode.ShouldBe(HttpStatusCode.Unauthorized, $"trial {trial}: the owner's copy is a rotated token");
            if (ReplaysOf(userId).Count == before)
            {
                ownerCopyNotAReplay++;
            }
        }

        string counts = $"{Trials} trials, the refresh won the race in {refreshWon}, {kept} kept the chain, "
            + $"{ownerCopyNotAReplay} with an owner's copy that was no replay";
        TestContext.Current.TestOutputHelper?.WriteLine(counts);
        kept.ShouldBe(0, counts);
        ownerCopyNotAReplay.ShouldBe(0, counts);
        refreshWon.ShouldBeGreaterThan(0, $"a run in which the refresh never won the race proves nothing: {counts}");
    }

    [Fact]
    public async Task Logout_ThenTheLoggedOutTokenIsPresented_TheOtherSessionSurvives()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        HttpClient laptop = factory.CreateClient();
        HttpClient phone = factory.CreateClient();
        string email = await RegisterAsync(laptop, ct);

        TokenResponse laptopSession = await LoginAsync(laptop, email, ct);
        TokenResponse phoneSession = await LoginAsync(phone, email, ct);
        (await phone.PostAsJsonAsync("/api/v1/auth/logout", new LogoutRequest(phoneSession.RefreshToken), ct))
            .StatusCode.ShouldBe(HttpStatusCode.NoContent);

        HttpResponseMessage loggedOut = await phone.PostAsJsonAsync("/api/v1/auth/refresh", new RefreshRequest(phoneSession.RefreshToken), ct);
        loggedOut.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await ProblemCodeAsync(loggedOut, ct)).ShouldBe("Auth.InvalidRefreshToken");

        (await RefreshAsync(laptop, laptopSession.RefreshToken, ct)).RefreshToken.ShouldNotBe(laptopSession.RefreshToken, StringComparer.Ordinal);
    }

    [Fact]
    public async Task SecurityEvents_AReplayIs1107AndARevokedTokenPresentedIs1108()
    {
        // Fragments, not whole lines: under --use-serilog a captured message is Serilog's rendering.
        CancellationToken ct = TestContext.Current.CancellationToken;
        HttpClient client = factory.CreateClient();
        (string email, Guid userId) = await RegisterWithIdAsync(client, ct);

        // A rotated token presented again: the replay, which revokes the one live token, its successor.
        TokenResponse first = await LoginAsync(client, email, ct);
        TokenResponse second = await RefreshAsync(client, first.RefreshToken, ct);
        (await client.PostAsJsonAsync("/api/v1/auth/refresh", new RefreshRequest(first.RefreshToken), ct))
            .StatusCode.ShouldBe(HttpStatusCode.Unauthorized);

        // A logged-out token presented again.
        TokenResponse third = await LoginAsync(client, email, ct);
        (await client.PostAsJsonAsync("/api/v1/auth/logout", new LogoutRequest(third.RefreshToken), ct))
            .StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await client.PostAsJsonAsync("/api/v1/auth/refresh", new RefreshRequest(third.RefreshToken), ct))
            .StatusCode.ShouldBe(HttpStatusCode.Unauthorized);

        IReadOnlyList<CapturedLog> events = factory.Logs.ForUser(userId);
        CapturedLog replay = events.Where(static e => e.EventName == "RefreshTokenReplayDetected").ShouldHaveSingleItem();
        replay.Level.ShouldBe(LogLevel.Warning);
        replay.Message.ShouldContain("revoked 1 outstanding", Case.Sensitive);
        events.Where(static e => e.EventName == "RevokedRefreshTokenPresented").ShouldHaveSingleItem()
            .Level.ShouldBe(LogLevel.Information);

        // A token nobody issued writes neither event.
        string unknown = $"unknown-{Guid.NewGuid():N}";
        int before = factory.Logs.All.Count;
        (await client.PostAsJsonAsync("/api/v1/auth/refresh", new RefreshRequest(unknown), ct))
            .StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        factory.Logs.All.Skip(before)
            .Count(static e => e.EventName is "RefreshTokenReplayDetected" or "RevokedRefreshTokenPresented")
            .ShouldBe(0);

        // No line carries a refresh token (counted, so a failure prints no token either).
        string[] tokens = [first.RefreshToken, second.RefreshToken, third.RefreshToken, unknown];
        factory.Logs.All.Count(e => tokens.Any(token => e.Message.Contains(token, StringComparison.Ordinal))).ShouldBe(0);
    }

    [Fact]
    public async Task Login_FiveWrongPasswords_LockTheAccountAndTheRightPasswordStays403()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        HttpClient client = factory.CreateClient();
        string email = await RegisterAsync(client, ct);

        // MaxFailedAccessAttempts is 5: four plain failures...
        for (int attempt = 1; attempt <= 4; attempt++)
        {
            HttpResponseMessage failed = await client.PostAsJsonAsync("/api/v1/auth/login", new LoginRequest(email, WrongGuess), ct);
            failed.StatusCode.ShouldBe(HttpStatusCode.Unauthorized, $"attempt {attempt}");
            (await ProblemCodeAsync(failed, ct)).ShouldBe("Auth.InvalidCredentials");
        }

        // ...the fifth trips the lockout...
        HttpResponseMessage locking = await client.PostAsJsonAsync("/api/v1/auth/login", new LoginRequest(email, WrongGuess), ct);
        locking.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await ProblemCodeAsync(locking, ct)).ShouldBe("Auth.AccountLockedOut");

        // ...and while locked even the right password is refused, so a 403 never confirms a password.
        HttpResponseMessage locked = await client.PostAsJsonAsync("/api/v1/auth/login", new LoginRequest(email, Password), ct);
        locked.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await ProblemCodeAsync(locked, ct)).ShouldBe("Auth.AccountLockedOut");
    }

    [Fact]
    public async Task Login_UnknownEmail_SpendsThePasswordHashAWrongPasswordSpends()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        HttpClient client = factory.CreateClient();
        string email = await RegisterAsync(client, ct);
        string unknown = $"ghost-{Guid.NewGuid():N}@inprocess.test";

        int before = factory.Hasher.Verifications;
        HttpResponseMessage noSuchAccount = await client.PostAsJsonAsync("/api/v1/auth/login", new LoginRequest(unknown, Password), ct);
        int forUnknown = factory.Hasher.Verifications - before;

        before = factory.Hasher.Verifications;
        HttpResponseMessage wrongPassword = await client.PostAsJsonAsync("/api/v1/auth/login", new LoginRequest(email, WrongGuess), ct);
        int forWrongPassword = factory.Hasher.Verifications - before;

        // Indistinguishable answers, and the same hash work behind each (no timing oracle).
        noSuchAccount.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        wrongPassword.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await ProblemCodeAsync(noSuchAccount, ct)).ShouldBe(await ProblemCodeAsync(wrongPassword, ct));
        forUnknown.ShouldBe(1);
        forWrongPassword.ShouldBe(1);
    }

    [Fact]
    public async Task SecurityEvents_NameTheAccountAtTheDocumentedLevelsAndNeverCarryAPassword()
    {
        // Runs under --use-serilog too: Serilog hands every event on to the registered ILoggerProviders
        // (writeToProviders), this capturing one included, in its own rendering: hence fragments, not whole lines.
        CancellationToken ct = TestContext.Current.CancellationToken;
        HttpClient client = factory.CreateClient();
        string email = NewEmail();
        HttpResponseMessage registered = await client.PostAsJsonAsync("/api/v1/auth/register", new RegisterRequest(email, Password), ct);
        Guid userId = (await registered.Content.ReadFromJsonAsync<RegisterResponse>(ct))!.UserId;
        string unknown = $"ghost-{Guid.NewGuid():N}@inprocess.test";

        // Five wrong passwords (the fifth locks), the right one while locked, and an unknown address.
        for (int attempt = 1; attempt <= 5; attempt++)
        {
            await client.PostAsJsonAsync("/api/v1/auth/login", new LoginRequest(email, WrongGuess), ct);
        }

        await client.PostAsJsonAsync("/api/v1/auth/login", new LoginRequest(email, Password), ct);
        await client.PostAsJsonAsync("/api/v1/auth/login", new LoginRequest(unknown, Password), ct);

        IReadOnlyList<CapturedLog> events = factory.Logs.ForUser(userId);
        events.Count(static e => e.EventName == "LoginFailed" && e.Level == LogLevel.Information).ShouldBe(4);
        events.Count(static e => e.EventName == "AccountLockedOut" && e.Level == LogLevel.Warning).ShouldBe(1);
        events.Count(static e => e.EventName == "LoginRejectedLockedOut" && e.Level == LogLevel.Information).ShouldBe(1);

        // The unknown address appears masked, never as typed; no password appears anywhere.
        factory.Logs.All.ShouldContain(static e => e.EventName == "LoginFailedUnknownAccount" && e.Message.Contains("g***@inprocess.test"));
        factory.Logs.All.ShouldNotContain(e => e.Message.Contains(unknown));
        factory.Logs.All.ShouldNotContain(static e => e.Message.Contains(WrongGuess) || e.Message.Contains(Password));
    }

    /// <summary>
    /// Sign-in takes the e-mail as typed (its validator checks emptiness and length only), so an anonymous
    /// caller can put a line break or another control character in it, and the mask keeps everything from the
    /// last <c>@</c> on and the local part's first text element. Left as typed, a break would end the 1102 line
    /// early and what follows would read as a line of its own (CWE-117), and an escape sequence would move a
    /// terminal's cursor. Each row is one line break a log reader may end a line at (the ones
    /// <see cref="string.ReplaceLineEndings(string)"/> knows) or one control character it leaves alone (a vertical
    /// tab or a file separator, which some readers split at, an escape a terminal acts on), named by its code
    /// points, which the test types where <c>{chars}</c> stands: a red row says which one failed, and no raw
    /// separator reaches the run's output. <c>{domain}</c> is a fresh domain per row, which the mask keeps, so
    /// the row finds its own line among the fixture's.
    /// </summary>
    [Theory]
    [InlineData("U+000A", "ghost@{domain}{chars}info: Forged[1101] Sign-in succeeded", "g***@{domain} info: Forged[1101] Sign-in succeeded")]
    [InlineData("U+000D", "ghost@{domain}{chars}Forged", "g***@{domain} Forged")]
    [InlineData("U+000D U+000A", "ghost@{domain}{chars}Forged", "g***@{domain} Forged")]
    [InlineData("U+0085", "ghost@{domain}{chars}Forged", "g***@{domain} Forged")]
    [InlineData("U+2028", "ghost@{domain}{chars}Forged", "g***@{domain} Forged")]
    [InlineData("U+2029", "ghost@{domain}{chars}Forged", "g***@{domain} Forged")]
    [InlineData("U+000C", "ghost@{domain}{chars}Forged", "g***@{domain} Forged")]
    [InlineData("U+000B", "ghost@{domain}{chars}Forged", "g***@{domain} Forged")]
    [InlineData("U+001B", "ghost@{domain}{chars}[1A{chars}[2KForged", "g***@{domain} [1A [2KForged")]   // cursor up, erase the line
    [InlineData("U+001C", "ghost@{domain}{chars}Forged", "g***@{domain} Forged")]
    [InlineData("U+007F", "ghost@{domain}{chars}Forged", "g***@{domain} Forged")]
    [InlineData("U+009B", "ghost@{domain}{chars}1A{chars}2KForged", "g***@{domain} 1A 2KForged")]   // CSI: the one-character form of ESC [
    [InlineData("U+000A", "{chars}ghost@{domain}", " ***@{domain}")]          // the local part's first text element is the line break
    [InlineData("U+000D U+000A", "{chars}ghost@{domain}", " ***@{domain}")]   // CR LF is one text element, so the mask keeps both
    [InlineData("U+000B", "{chars}ghost@{domain}", " ***@{domain}")]
    public async Task SecurityEvents_UnknownEmailWithALineBreakOrControlCharacter_StaysOnTheOneLineWithItsMaskedAddress(string codePoints, string typed, string masked)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string domain = $"{Guid.NewGuid():N}.inprocess.test";
        string email = typed
            .Replace("{domain}", domain, StringComparison.Ordinal)
            .Replace("{chars}", FromCodePoints(codePoints), StringComparison.Ordinal);
        string maskedAddress = masked.Replace("{domain}", domain, StringComparison.Ordinal);

        HttpResponseMessage response = await factory.CreateClient()
            .PostAsJsonAsync("/api/v1/auth/login", new LoginRequest(email, Password), ct);

        // The answer every unknown account gets: the request reached the credential check.
        response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await ProblemCodeAsync(response, ct)).ShouldBe("Auth.InvalidCredentials");

        CapturedLog line = factory.Logs.All
            .Where(e => e.EventName == "LoginFailedUnknownAccount" && e.Message.Contains(domain, StringComparison.Ordinal))
            .ShouldHaveSingleItem();
        line.Message.Count(IsBreakOrControl).ShouldBe(0, $"{codePoints} typed, line: {Printable(line.Message)}");
        // Both forms, compiled in every configuration: under --use-serilog the line is Serilog's rendering, the address in double quotes.
        line.Message.ShouldBeOneOf(
            $"Sign-in failed for {maskedAddress}: no such account",
            $"Sign-in failed for \"{maskedAddress}\": no such account");
    }

    /// <summary>
    /// Identity finds an account by its e-mail's normalised form, and .NET's Unicode normalisation refuses U+FFFE,
    /// a noncharacter the JSON reader lets through, with an <see cref="ArgumentException"/>. Sign-in checks no
    /// e-mail format, so an anonymous caller can type it: the answer is an unknown account's, after the same
    /// password-hash work and with its 1102 event, never a 500. The domain carries a fresh marker, which the mask
    /// keeps, so the test finds its own line, exactly one for the one sign-in; it reads a fragment of it, never the
    /// whole line.
    /// </summary>
    [Fact]
    public async Task Login_EmailTheLookupCannotNormalise_IsAnUnknownAccountNotA500()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string marker = Guid.NewGuid().ToString("N");
        string email = $"ghost@{marker}{FromCodePoints("U+FFFE")}.inprocess.test";

        int before = factory.Hasher.Verifications;
        HttpResponseMessage response = await factory.CreateClient()
            .PostAsJsonAsync("/api/v1/auth/login", new LoginRequest(email, Password), ct);
        int verifications = factory.Hasher.Verifications - before;

        response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await ProblemCodeAsync(response, ct)).ShouldBe("Auth.InvalidCredentials");
        verifications.ShouldBe(1);
        factory.Logs.All
            .Where(e => e.EventName == "LoginFailedUnknownAccount" && e.Message.Contains(marker, StringComparison.Ordinal))
            .ShouldHaveSingleItem();
    }

    [Fact]
    public async Task Refresh_ExpiredToken_IsRejected()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        HttpClient client = factory.CreateClient();
        string email = await RegisterAsync(client, ct);
        TokenResponse early = await LoginAsync(client, email, ct);
        TokenResponse late = await LoginAsync(client, email, ct);

        try
        {
            // RefreshTokenDays is 7. A minute before expiry the token still rotates...
            factory.Clock.Advance(TimeSpan.FromDays(7) - TimeSpan.FromMinutes(1));
            (await client.PostAsJsonAsync("/api/v1/auth/refresh", new RefreshRequest(early.RefreshToken), ct))
                .StatusCode.ShouldBe(HttpStatusCode.OK);

            // ...a minute after, its twin is dead.
            factory.Clock.Advance(TimeSpan.FromMinutes(2));
            HttpResponseMessage expired = await client.PostAsJsonAsync("/api/v1/auth/refresh", new RefreshRequest(late.RefreshToken), ct);
            expired.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
            (await ProblemCodeAsync(expired, ct)).ShouldBe("Auth.InvalidRefreshToken");
        }
        finally
        {
            factory.Clock.Reset();
        }
    }

    [Theory]
    [InlineData("/api/v1/auth/refresh")]
    [InlineData("/api/v1/auth/logout")]
    [InlineData("/api/v1/auth/login")]
    public async Task AuthEndpoints_BodyWithoutItsFields_Answers400(string route)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;

        // A missing field binds as null; before the validators existed it reached the token hash
        // or Identity and came back as a 500.
        using var empty = new StringContent("{}", Encoding.UTF8, "application/json");
        HttpResponseMessage response = await factory.CreateClient().PostAsync(route, empty, ct);

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        response.ShouldBeProblemJson();
    }

    [Fact]
    public async Task Login_OversizedPassword_Is400NotAHashOrALockoutStrike()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        HttpClient client = factory.CreateClient();
        string email = await RegisterAsync(client, ct);
        int before = factory.Hasher.Verifications;

        HttpResponseMessage response = await client.PostAsJsonAsync(
            "/api/v1/auth/login", new LoginRequest(email, new string('p', 129)), ct);

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        factory.Hasher.Verifications.ShouldBe(before);
    }

    /// <summary>
    /// Two right passwords for one account with a wrong one on its count (two devices, or a double submit), the first
    /// held inside its verification while the second signs in and resets the count: the first one's reset then loses
    /// to the second one's update, which is event 1106, and its sign-in stands all the same. Both are answered their
    /// pair, and both chains rotate. A refused reset that stayed in the change tracker would fail the sign-in's unit of
    /// work instead, a 409 for a right password.
    /// </summary>
    [Theory]
    [InlineData("login")]
    [InlineData("reauthenticate")]
    public async Task SignIn_RightPasswordWhoseCountResetLosesToAnother_StandsAndLogs1106(string route)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        HttpClient first = factory.CreateClient();
        HttpClient second = factory.CreateClient();
        (string email, Guid userId) = await RegisterWithIdAsync(first, ct);
        TokenResponse session = await LoginAsync(first, email, ct);
        (await second.PostAsJsonAsync("/api/v1/auth/login", new LoginRequest(email, WrongGuess), ct))
            .StatusCode.ShouldBe(HttpStatusCode.Unauthorized, "a wrong password on the count");

        HeldVerification held = factory.Hasher.HoldNextVerification(ct);
        Task<HttpResponseMessage> holding = SignInByAsync(route, first, email, session.AccessToken, ct);
        HttpResponseMessage resetting;
        try
        {
            await WaitUntilHeldAsync(held, holding, ct);
            resetting = await SignInByAsync(route, second, email, session.AccessToken, ct);
        }
        finally
        {
            held.Release();
        }

        HttpResponseMessage heldAnswer = await holding;
        resetting.StatusCode.ShouldBe(HttpStatusCode.OK, await resetting.Content.ReadAsStringAsync(ct));
        heldAnswer.StatusCode.ShouldBe(HttpStatusCode.OK, await heldAnswer.Content.ReadAsStringAsync(ct));

        CapturedLog notReset = factory.Logs.ForUser(userId).Where(static e => e.EventName == "FailedSignInCountNotReset").ShouldHaveSingleItem();
        notReset.Level.ShouldBe(LogLevel.Warning);
        TokenResponse heldPair = (await heldAnswer.Content.ReadFromJsonAsync<TokenResponse>(ct)).ShouldNotBeNull();
        TokenResponse resetPair = (await resetting.Content.ReadFromJsonAsync<TokenResponse>(ct)).ShouldNotBeNull();
        (await RefreshesAsync(first, heldPair.RefreshToken, ct)).ShouldBeTrue("the sign-in whose reset lost stands");
        (await RefreshesAsync(second, resetPair.RefreshToken, ct)).ShouldBeTrue();
    }

    [Fact]
    public async Task ChangePassword_WithTheCurrentPassword_AnswersANewPairAndTheOldPasswordStopsWorking()
    {
        // A registered account is a Member: no permission is asked (EndpointMetadataTests.AuthenticatedOnly), and without a second
        // factor a session of the account's current epoch is all step-up asks of it (EndpointMetadataTests.StepUpEndpoints).
        CancellationToken ct = TestContext.Current.CancellationToken;
        HttpClient client = factory.CreateClient();
        string email = await RegisterAsync(client, ct);
        TokenResponse session = await LoginAsync(client, email, ct);

        HttpResponseMessage changed = await ChangePasswordAsync(client, session.AccessToken, Password, NewPassword, ct);

        changed.StatusCode.ShouldBe(HttpStatusCode.OK, await changed.Content.ReadAsStringAsync(ct));
        changed.Headers.CacheControl.ShouldNotBeNull().NoStore.ShouldBeTrue();
        TokenResponse pair = (await changed.Content.ReadFromJsonAsync<TokenResponse>(ct)).ShouldNotBeNull();
        pair.AccessToken.ShouldNotBeNullOrWhiteSpace();
        pair.RefreshToken.ShouldNotBe(session.RefreshToken, StringComparer.Ordinal);

        (await client.PostAsJsonAsync("/api/v1/auth/login", new LoginRequest(email, Password), ct))
            .StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await client.PostAsJsonAsync("/api/v1/auth/login", new LoginRequest(email, NewPassword), ct))
            .StatusCode.ShouldBe(HttpStatusCode.OK);
        (await RefreshAsync(client, pair.RefreshToken, ct)).RefreshToken.ShouldNotBe(pair.RefreshToken, StringComparer.Ordinal);
    }

    [Fact]
    public async Task ChangePassword_EndsEveryOtherSessionAndItsOwnOldRefreshToken_AndTheirPresentationLeavesTheNewPairAlone()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        HttpClient laptop = factory.CreateClient();
        HttpClient phone = factory.CreateClient();
        string email = await RegisterAsync(laptop, ct);
        TokenResponse laptopSession = await LoginAsync(laptop, email, ct);
        TokenResponse phoneSession = await LoginAsync(phone, email, ct);

        TokenResponse pair = await ChangedAsync(laptop, laptopSession.AccessToken, ct);

        // Every live refresh token the user held is revoked, the laptop's own included: refused, and no replay…
        HttpResponseMessage phoneRefresh = await phone.PostAsJsonAsync("/api/v1/auth/refresh", new RefreshRequest(phoneSession.RefreshToken), ct);
        phoneRefresh.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await ProblemCodeAsync(phoneRefresh, ct)).ShouldBe("Auth.InvalidRefreshToken");
        HttpResponseMessage laptopOld = await laptop.PostAsJsonAsync("/api/v1/auth/refresh", new RefreshRequest(laptopSession.RefreshToken), ct);
        laptopOld.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await ProblemCodeAsync(laptopOld, ct)).ShouldBe("Auth.InvalidRefreshToken");

        // …so the pair the change answered goes on.
        (await RefreshAsync(laptop, pair.RefreshToken, ct)).RefreshToken.ShouldNotBe(pair.RefreshToken, StringComparer.Ordinal);
    }

    /// <summary>
    /// The gap <c>docs/threat-model.md</c> named (<i>A rotated token stays a replay trigger after a sign-out everywhere
    /// or a password change</i>), closed for a password change: a token rotated before it is no live token, so the change
    /// leaves it as it is, and a copy of it turning up afterwards is still the stolen-token signal (event 1107), which
    /// ends nothing: the pair the change answered was issued at the cut-off the change moved.
    /// </summary>
    [Fact]
    public async Task ChangePassword_ThenATokenRotatedBeforeItIsPresented_IsAReplayThatEndsNothing()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        HttpClient laptop = factory.CreateClient();
        HttpClient phone = factory.CreateClient();
        (string email, Guid userId) = await RegisterWithIdAsync(laptop, ct);

        // The phone rotates its first token; a copy of it is what turns up later.
        TokenResponse phoneFirst = await LoginAsync(phone, email, ct);
        await RefreshAsync(phone, phoneFirst.RefreshToken, ct);   // only the rotation matters here
        TokenResponse laptopSession = await LoginAsync(laptop, email, ct);
        TokenResponse pair = await ChangedAsync(laptop, laptopSession.AccessToken, ct);

        HttpResponseMessage old = await phone.PostAsJsonAsync("/api/v1/auth/refresh", new RefreshRequest(phoneFirst.RefreshToken), ct);
        old.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await ProblemCodeAsync(old, ct)).ShouldBe("Auth.InvalidRefreshToken");

        // The rotated token is a replay still, and the pair the change answered goes on.
        (await RefreshAsync(laptop, pair.RefreshToken, ct)).RefreshToken.ShouldNotBe(pair.RefreshToken, StringComparer.Ordinal);

        CapturedLog replay = factory.Logs.ForUser(userId).Where(static e => e.EventName == "RefreshTokenReplayDetected").ShouldHaveSingleItem();
        replay.Level.ShouldBe(LogLevel.Warning);
        replay.Message.ShouldContain("revoked 0 outstanding", Case.Sensitive);
        replay.Message.ShouldContain("ended every session: False", Case.Insensitive);
    }

    /// <summary>
    /// A sign-in with the old password in flight when the change commits: it read the account (the old hash, the old
    /// epoch) and is held inside its verification while the change runs to its end. It is answered its pair, the
    /// password having been right when it was read, but that pair begins its chain at the epoch the change ended: the
    /// refresh token is refused at once and the access token is refused at step-up. The old password signs
    /// in no more, and the pair the change answered goes on. With a wrong password on the count the sign-in's reset
    /// loses to the change's update (event 1106); the epoch it answers is still the one read with the hash, never the
    /// account read again, which would hand the old password a live chain.
    /// </summary>
    [Theory]
    [InlineData("login", false)]
    [InlineData("login", true)]
    [InlineData("reauthenticate", true)]
    public async Task ChangePassword_ASignInWithTheOldPasswordInFlight_GetsAChainThatNeverRotates(string route, bool withACountToReset)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        HttpClient owner = factory.CreateClient();
        HttpClient thief = factory.CreateClient();
        HttpClient later = factory.CreateClient();
        (string email, Guid userId) = await RegisterWithIdAsync(owner, ct);
        TokenResponse ownersSession = await LoginAsync(owner, email, ct);
        TokenResponse thiefsSession = await LoginAsync(thief, email, ct);
        if (withACountToReset)
        {
            (await thief.PostAsJsonAsync("/api/v1/auth/login", new LoginRequest(email, WrongGuess), ct))
                .StatusCode.ShouldBe(HttpStatusCode.Unauthorized, "a wrong password on the count");
        }

        HeldVerification held = factory.Hasher.HoldNextVerification(ct);
        Task<HttpResponseMessage> signingIn = SignInByAsync(route, thief, email, thiefsSession.AccessToken, ct);
        TokenResponse pair;
        try
        {
            await WaitUntilHeldAsync(held, signingIn, ct);
            pair = await ChangedAsync(owner, ownersSession.AccessToken, ct);
        }
        finally
        {
            held.Release();
        }

        HttpResponseMessage signIn = await signingIn;
        signIn.StatusCode.ShouldBe(HttpStatusCode.OK, await signIn.Content.ReadAsStringAsync(ct));
        TokenResponse got = (await signIn.Content.ReadFromJsonAsync<TokenResponse>(ct)).ShouldNotBeNull();
        (await RefreshesAsync(thief, got.RefreshToken, ct)).ShouldBeFalse("the chain begun with the old password is of the ended epoch");
        using (var stepUp = new HttpRequestMessage(HttpMethod.Get, "/api/v1/auth/step-up"))
        {
            stepUp.Headers.Authorization = new AuthenticationHeaderValue("Bearer", got.AccessToken);
            (await thief.SendAsync(stepUp, ct)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized, "its access token is of the ended epoch too");
        }

        (await RefreshesAsync(thief, thiefsSession.RefreshToken, ct)).ShouldBeFalse();
        (await later.PostAsJsonAsync("/api/v1/auth/login", new LoginRequest(email, Password), ct))
            .StatusCode.ShouldBe(HttpStatusCode.Unauthorized, "the old password signs in no more");
        (await RefreshesAsync(owner, pair.RefreshToken, ct)).ShouldBeTrue("the pair the change answered goes on");
        factory.Logs.ForUser(userId).Count(static e => e.EventName == "FailedSignInCountNotReset").ShouldBe(withACountToReset ? 1 : 0);
    }

    /// <summary>
    /// A 400, not a 401: the bearer was good, so the answer must not tell a client to refresh and resend. The wrong
    /// passwords are sent one after the other, so each one counts; a burst sent at the same instant is bounded by the
    /// per-user rate limit (<c>AuthRateLimitTests</c>).
    /// </summary>
    [Fact]
    public async Task ChangePassword_WrongCurrentPassword_Is400AtItsFieldAndTheFifthLocksTheAccount()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        HttpClient client = factory.CreateClient();
        string email = await RegisterAsync(client, ct);
        TokenResponse session = await LoginAsync(client, email, ct);

        for (int attempt = 1; attempt <= 4; attempt++)
        {
            HttpResponseMessage wrong = await ChangePasswordAsync(client, session.AccessToken, WrongGuess, NewPassword, ct);
            wrong.StatusCode.ShouldBe(HttpStatusCode.BadRequest, $"attempt {attempt}");
            ProblemResponse problem = await ProblemAsync(wrong, ct);
            problem.Code.ShouldBe("Auth.CurrentPasswordIncorrect");
            problem.Errors.ShouldNotBeNull().ShouldHaveSingleItem().Field.ShouldBe("currentPassword");
            wrong.Headers.WwwAuthenticate.ShouldBeEmpty();
        }

        HttpResponseMessage locking = await ChangePasswordAsync(client, session.AccessToken, WrongGuess, NewPassword, ct);
        locking.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await ProblemCodeAsync(locking, ct)).ShouldBe("Auth.AccountLockedOut");

        // While locked the right current password is refused too: a 403 never confirms a password.
        HttpResponseMessage locked = await ChangePasswordAsync(client, session.AccessToken, Password, NewPassword, ct);
        locked.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await ProblemCodeAsync(locked, ct)).ShouldBe("Auth.AccountLockedOut");
    }

    [Theory]
    [InlineData("alllowercase-1!", "Auth.PasswordRejected", "Auth.PasswordRejected", "The password must contain an upper-case letter.")]
    [InlineData("Sh0rt-1", "Validation.General", "Validation.MinimumLength", null)]
    public async Task ChangePassword_NewPasswordTheRulesRefuse_Is400AtNewPasswordSayingWhich(
        string newPassword, string code, string fieldCode, string? sentence)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        HttpClient client = factory.CreateClient();
        string email = await RegisterAsync(client, ct);
        TokenResponse session = await LoginAsync(client, email, ct);

        HttpResponseMessage refused = await ChangePasswordAsync(client, session.AccessToken, Password, newPassword, ct);

        refused.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        ProblemResponse problem = await ProblemAsync(refused, ct);
        problem.Code.ShouldBe(code);
        FieldError error = problem.Errors.ShouldNotBeNull().ShouldHaveSingleItem();
        error.Field.ShouldBe("newPassword");
        error.Code.ShouldBe(fieldCode);
        if (sentence is not null)
        {
            error.Description.ShouldBe(sentence);
        }
    }

    [Fact]
    public async Task ChangePassword_BodyWithoutItsFields_Answers400NamingBoth()
    {
        // A fact of its own: AuthEndpoints_BodyWithoutItsFields_Answers400 sends no bearer, and this endpoint needs one.
        CancellationToken ct = TestContext.Current.CancellationToken;
        HttpClient client = factory.CreateClient();
        string email = await RegisterAsync(client, ct);
        TokenResponse session = await LoginAsync(client, email, ct);
        int before = factory.Hasher.Verifications;

        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/auth/change-password")
        {
            Content = new StringContent("{}", Encoding.UTF8, "application/json"),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", session.AccessToken);
        HttpResponseMessage response = await client.SendAsync(request, ct);

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        ProblemResponse problem = await ProblemAsync(response, ct);
        problem.Code.ShouldBe("Validation.General");
        problem.Errors.ShouldNotBeNull().Select(static e => e.Field).ShouldBe(["currentPassword", "newPassword"], ignoreOrder: true);

        // Refused before the handler: no password was checked, so nothing counted toward lockout.
        factory.Hasher.Verifications.ShouldBe(before);
        using IServiceScope scope = factory.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        (await users.GetAccessFailedCountAsync((await users.FindByEmailAsync(email)).ShouldNotBeNull())).ShouldBe(0);
    }

    [Fact]
    public async Task ChangePassword_SecurityEvents_NameTheAccountAndNeverCarryAPassword()
    {
        // Name, level and a fragment, never a whole line: under --use-serilog a captured message is Serilog's rendering.
        CancellationToken ct = TestContext.Current.CancellationToken;
        HttpClient client = factory.CreateClient();
        (string email, Guid userId) = await RegisterWithIdAsync(client, ct);
        TokenResponse session = await LoginAsync(client, email, ct);

        // Five wrong current passwords (the fifth locks), then the right one while locked.
        for (int attempt = 1; attempt <= 5; attempt++)
        {
            _ = await ChangePasswordAsync(client, session.AccessToken, WrongGuess, NewPassword, ct);   // the events are the subject
        }

        _ = await ChangePasswordAsync(client, session.AccessToken, Password, NewPassword, ct);   // refused while locked

        IReadOnlyList<CapturedLog> events = factory.Logs.ForUser(userId);
        events.Count(static e => e.EventName == "PasswordChangeWrongCurrentPassword" && e.Level == LogLevel.Information).ShouldBe(4);
        events.Count(static e => e.EventName == "AccountLockedOut" && e.Level == LogLevel.Warning).ShouldBe(1);
        events.Count(static e => e.EventName == "PasswordChangeRejectedLockedOut" && e.Level == LogLevel.Information).ShouldBe(1);
        events.ShouldNotContain(static e => e.EventName == "PasswordChanged");

        // On another account, a change that revokes the one refresh token its sign-in issued.
        HttpClient other = factory.CreateClient();
        (string otherEmail, Guid otherId) = await RegisterWithIdAsync(other, ct);
        TokenResponse otherSession = await LoginAsync(other, otherEmail, ct);
        _ = await ChangedAsync(other, otherSession.AccessToken, ct);   // the event is the subject
        CapturedLog changed = factory.Logs.ForUser(otherId).Where(static e => e.EventName == "PasswordChanged").ShouldHaveSingleItem();
        changed.Level.ShouldBe(LogLevel.Information);
        changed.Message.ShouldContain("revoked 1 refresh tokens", Case.Sensitive);

        // No line of any category carries a password, current, wrong or new (counted, so a failure prints none).
        string[] passwords = [Password, WrongGuess, NewPassword];
        factory.Logs.All.Count(e => passwords.Any(password => e.Message.Contains(password, StringComparison.Ordinal))).ShouldBe(0);
    }

    /// <summary>
    /// Pins the gap <c>docs/threat-model.md</c> names (<i>Access tokens cannot be revoked before expiry</i>), narrowed:
    /// outside step-up nothing checks an access token against the account, so one issued before the change works until
    /// it expires. The call is a read the registered member may make, outside step-up; the endpoints under step-up
    /// refuse the same token (<c>StepUpTests.An_access_token_from_before_a_cut_off_is_refused_under_step_up_and_nowhere_else</c>).
    /// Whoever makes old access tokens die everywhere changes this fact and that sentence together.
    /// </summary>
    [Fact]
    public async Task ChangePassword_AnAccessTokenIssuedBeforeIt_IsStillAcceptedOutsideStepUp()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        HttpClient client = factory.CreateClient();
        string email = await RegisterAsync(client, ct);
        TokenResponse session = await LoginAsync(client, email, ct);

        _ = await ChangedAsync(client, session.AccessToken, ct);   // only the change matters here

        using var read = new HttpRequestMessage(HttpMethod.Get, "/api/v1/invoices");
        read.Headers.Authorization = new AuthenticationHeaderValue("Bearer", session.AccessToken);
        (await client.SendAsync(read, ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
    }
#if (IncludeUI)

    /// <summary>
    /// The web host bounds one user's sessions by the subject it reads from the access token
    /// (<c>AccessTokenSubject</c>, the <c>sub</c> claim); the API reads its own other claim. A token the API issues
    /// must name its user there, or every session on the web host would count as one user's.
    /// </summary>
    [Fact]
    public async Task SignIn_IssuesAnAccessTokenWhoseSubjectIsTheUser_AsTheWebHostReadsIt()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        HttpClient client = factory.CreateClient();
        (string email, Guid userId) = await RegisterWithIdAsync(client, ct);

        TokenResponse session = await LoginAsync(client, email, ct);

        AccessTokenSubject.Read(session.AccessToken).ShouldBe(userId.ToString(), "the access token the API issued names its user as its sub claim");
    }
#endif

    private static string NewEmail() => $"flow-{Guid.NewGuid():N}@inprocess.test";

    private static async Task<string> RegisterAsync(HttpClient client, CancellationToken ct)
    {
        string email = NewEmail();
        (await client.PostAsJsonAsync("/api/v1/auth/register", new RegisterRequest(email, Password), ct))
            .EnsureSuccessStatusCode();
        return email;
    }

    private static async Task<(string Email, Guid UserId)> RegisterWithIdAsync(HttpClient client, CancellationToken ct)
    {
        string email = NewEmail();
        HttpResponseMessage registered = await client.PostAsJsonAsync("/api/v1/auth/register", new RegisterRequest(email, Password), ct);
        registered.StatusCode.ShouldBe(HttpStatusCode.OK);
        return (email, (await registered.Content.ReadFromJsonAsync<RegisterResponse>(ct))!.UserId);
    }

    private static async Task<TokenResponse> LoginAsync(HttpClient client, string email, CancellationToken ct)
    {
        HttpResponseMessage response = await client.PostAsJsonAsync("/api/v1/auth/login", new LoginRequest(email, Password), ct);
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        return (await response.Content.ReadFromJsonAsync<TokenResponse>(ct))!;
    }

    private static async Task<TokenResponse> RefreshAsync(HttpClient client, string refreshToken, CancellationToken ct)
    {
        HttpResponseMessage response = await client.PostAsJsonAsync("/api/v1/auth/refresh", new RefreshRequest(refreshToken), ct);
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        return (await response.Content.ReadFromJsonAsync<TokenResponse>(ct))!;
    }

    /// <summary>Whether the refresh token still rotates: a 200, or (anything else) a refusal.</summary>
    private static async Task<bool> RefreshesAsync(HttpClient client, string refreshToken, CancellationToken ct)
        => (await client.PostAsJsonAsync("/api/v1/auth/refresh", new RefreshRequest(refreshToken), ct)).StatusCode == HttpStatusCode.OK;

    /// <summary>
    /// A right password (<see cref="Password"/>) sent as a sign-in (<c>login</c>) or, with the caller's bearer, as a
    /// re-authentication (<c>reauthenticate</c>); the answer, whatever it is.
    /// </summary>
    private static async Task<HttpResponseMessage> SignInByAsync(
        string route, HttpClient client, string email, string accessToken, CancellationToken ct)
    {
        if (route == "login")
        {
            return await client.PostAsJsonAsync("/api/v1/auth/login", new LoginRequest(email, Password), ct);
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/auth/reauthenticate")
        {
            Content = JsonContent.Create(new ReauthenticateRequest(Password)),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        return await client.SendAsync(request, ct);
    }

    /// <summary>Waits until the request is held inside its verification; a request that ended first fails the test.</summary>
    private static async Task WaitUntilHeldAsync(HeldVerification held, Task<HttpResponseMessage> request, CancellationToken ct)
        => (await Task.WhenAny(held.Entered, request).WaitAsync(ct))
            .ShouldBeSameAs(held.Entered, "the request must reach its verification before the test lets the others run");

    /// <summary>The user's replay events (1107) so far, by name.</summary>
    private IReadOnlyList<CapturedLog> ReplaysOf(Guid userId)
        => [.. factory.Logs.ForUser(userId).Where(static e => e.EventName == "RefreshTokenReplayDetected")];

    private static async Task RevokeAllAsync(HttpClient client, string accessToken, CancellationToken ct)
    {
        using var revokeAll = new HttpRequestMessage(HttpMethod.Post, "/api/v1/auth/revoke-all");
        revokeAll.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        (await client.SendAsync(revokeAll, ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
    }

    /// <summary>Sends a password change with the caller's bearer and hands back the answer, whatever it is.</summary>
    private static async Task<HttpResponseMessage> ChangePasswordAsync(
        HttpClient client, string accessToken, string current, string next, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/auth/change-password")
        {
            Content = JsonContent.Create(new ChangePasswordRequest(current, next)),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        return await client.SendAsync(request, ct);
    }

    /// <summary>A change from <see cref="Password"/> to <see cref="NewPassword"/> that must succeed; the pair it answered.</summary>
    private static async Task<TokenResponse> ChangedAsync(HttpClient client, string accessToken, CancellationToken ct)
    {
        HttpResponseMessage response = await ChangePasswordAsync(client, accessToken, Password, NewPassword, ct);
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(ct));
        return (await response.Content.ReadFromJsonAsync<TokenResponse>(ct)).ShouldNotBeNull();
    }

    private static async Task<ProblemResponse> ProblemAsync(HttpResponseMessage response, CancellationToken ct)
    {
        response.ShouldBeProblemJson();
        return (await response.Content.ReadFromJsonAsync<ProblemResponse>(ct)).ShouldNotBeNull();
    }

    /// <summary>The problem's error code: the <c>code</c> member when present, else the title that carries it today.</summary>
    private static async Task<string?> ProblemCodeAsync(HttpResponseMessage response, CancellationToken ct)
    {
        response.ShouldBeProblemJson();
        using JsonDocument problem = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        return problem.RootElement.TryGetProperty("code", out JsonElement code)
            ? code.GetString()
            : problem.RootElement.GetProperty("title").GetString();
    }

    /// <summary>The text a row names by its code points: <c>U+000D U+000A</c> is CR LF.</summary>
    private static string FromCodePoints(string codePoints)
        => string.Concat(codePoints.Split(' ').Select(static codePoint =>
            char.ConvertFromUtf32(int.Parse(codePoint.AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture))));

    /// <summary>The text with each control character and each line or paragraph separator written as its escape (<c>\u000A</c>).</summary>
    private static string Printable(string text)
    {
        var printable = new StringBuilder(text.Length);
        foreach (char c in text)
        {
            if (IsBreakOrControl(c))
            {
                printable.Append(CultureInfo.InvariantCulture, $"\\u{(int)c:X4}");
            }
            else
            {
                printable.Append(c);
            }
        }

        return printable.ToString();
    }

    /// <summary>A control character (C0, DEL, C1) or U+2028/U+2029: what a log reader may end a line at or a terminal act on.</summary>
    private static bool IsBreakOrControl(char c) => char.IsControl(c) || c is '\u2028' or '\u2029';

    /// <summary><see cref="ApiFactory"/> with registration explicitly open and the three observers swapped in.</summary>
    public sealed class Factory : ApiFactory
    {
        public AdjustableClock Clock { get; } = new();

        public CountingPasswordHasher Hasher { get; } = new();

        public CapturingLoggerProvider Logs { get; } = new();

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);

            // Stated here rather than inherited from appsettings.Development.json: these tests are
            // about the registration policy, so they do not lean on the environment's default.
            builder.UseSetting("Registration:Mode", "Open");
            builder.ConfigureTestServices(services =>
            {
                services.AddSingleton<TimeProvider>(Clock);
                services.AddSingleton<IPasswordHasher<ApplicationUser>>(Hasher);
                services.AddSingleton<ILoggerProvider>(Logs);
            });
        }
    }

    /// <summary>System time plus an offset a test can move either way and reset (back, before a sign-in, to age it: StepUpTests).</summary>
    public sealed class AdjustableClock : TimeProvider
    {
        private long _offsetTicks;

        public void Advance(TimeSpan by) => Interlocked.Add(ref _offsetTicks, by.Ticks);

        public void Reset() => Interlocked.Exchange(ref _offsetTicks, 0);

        public override DateTimeOffset GetUtcNow() => base.GetUtcNow().AddTicks(Interlocked.Read(ref _offsetTicks));
    }

    /// <summary>The real hasher, counting verifications, and holding the next one when a test asks it to.</summary>
    public sealed class CountingPasswordHasher : IPasswordHasher<ApplicationUser>
    {
        private readonly PasswordHasher<ApplicationUser> _inner = new();
        private int _verifications;
        private HeldVerification? _held;

        public int Verifications => Volatile.Read(ref _verifications);

        /// <summary>
        /// Holds the next verification, whichever request makes it, until the handle is released: the request has read
        /// the account (its hash and its epoch) and waits there, while the test lets other requests run to the end.
        /// </summary>
        public HeldVerification HoldNextVerification(CancellationToken cancellationToken)
        {
            var held = new HeldVerification(cancellationToken);
            Volatile.Write(ref _held, held);
            return held;
        }

        public string HashPassword(ApplicationUser user, string password) => _inner.HashPassword(user, password);

        public PasswordVerificationResult VerifyHashedPassword(ApplicationUser user, string hashedPassword, string providedPassword)
        {
            Interlocked.Increment(ref _verifications);
            Interlocked.Exchange(ref _held, null)?.WaitForRelease();
            return _inner.VerifyHashedPassword(user, hashedPassword, providedPassword);
        }
    }

    /// <summary>
    /// One verification held by <see cref="CountingPasswordHasher.HoldNextVerification"/>; a test releases it in a
    /// <c>finally</c>, so a failure never leaves a request waiting.
    /// </summary>
    public sealed class HeldVerification(CancellationToken cancellationToken)
    {
        private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>Completes once the held request is waiting inside its verification.</summary>
        public Task Entered => _entered.Task;

        public void Release() => _released.TrySetResult();

        internal void WaitForRelease()
        {
            _entered.TrySetResult();
            _released.Task.Wait(cancellationToken);
        }
    }

    public sealed record CapturedLog(string Category, LogLevel Level, string? EventName, string Message);

    /// <summary>
    /// Keeps every log line the host writes, so tests can assert on security events. Under <c>--use-serilog</c>
    /// a line arrives as Serilog renders it, a string property in double quotes (<c>Sign-in failed for "g***@x.test"</c>),
    /// so a test asserts a fragment or accepts both forms, never the whole line as the default formatter writes it.
    /// </summary>
    public sealed class CapturingLoggerProvider : ILoggerProvider
    {
        private readonly ConcurrentQueue<CapturedLog> _entries = new();

        public IReadOnlyList<CapturedLog> All => [.. _entries];

        public IReadOnlyList<CapturedLog> ForUser(Guid userId)
            => [.. _entries.Where(entry => entry.Message.Contains(userId.ToString(), StringComparison.OrdinalIgnoreCase))];

        public ILogger CreateLogger(string categoryName) => new CapturingLogger(categoryName, _entries);

        public void Dispose()
        {
            // Nothing to release; the entries outlive the host on purpose.
        }

        private sealed class CapturingLogger(string category, ConcurrentQueue<CapturedLog> entries) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => logLevel != LogLevel.None;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
                => entries.Enqueue(new CapturedLog(category, logLevel, eventId.Name, formatter(state, exception)));
        }
    }
}
