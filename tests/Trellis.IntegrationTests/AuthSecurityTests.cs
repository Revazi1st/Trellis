using System.Data.Common;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Shouldly;
using Trellis.Application.Abstractions;
using Trellis.Application.Authorization;
using Trellis.Application.Features.Auth;
using Trellis.Persistence;
using Trellis.Persistence.Identity;
using Trellis.SharedKernel.Domain;
using Trellis.SharedKernel.Results;
using Xunit;

namespace Trellis.IntegrationTests;

/// <summary>
/// Account lockout, refresh-token rotation and the session cut-off against the real Identity + Persistence stack:
/// the per-account brute-force lockout, the stolen-token replay and the account's session epoch are security
/// behavior that only shows up with a real database. A token a sign-in stores carries the epoch read from the
/// account at that moment (<see cref="SignInAsync"/>), a successor the origin its rotation answered
/// (<see cref="StoreSuccessorAsync"/>): no fact passes an epoch it did not read.
/// </summary>
public sealed partial class AuthSecurityTests(DatabaseFixture database) : IntegrationTestBase(database)
{
    private const string Password = "Sup3r-secret!";

    private readonly StoreLog _storeLog = new();
    private readonly CancelWhenTheCutOffMoves _cutOffMoved = new();

    /// <summary>
    /// The store's security events (1107, 1108, 1113, 1114) reach this log; every other category stays silent. The
    /// interceptor is inert until a fact arms it.
    /// </summary>
    protected override void ConfigureServices(IServiceCollection services)
    {
        services.AddSingleton<ILogger<RefreshTokenStore>>(_storeLog);
        services.ConfigureDbContext<AppDbContext>(options => options.AddInterceptors(_cutOffMoved));
    }

    private async Task CommitAsync(CancellationToken ct)
        => (await Services.GetRequiredService<IUnitOfWork>().CommitAsync(ct)).ShouldBeSuccess();

    /// <summary>Respawn wipes AspNetRoles between tests; registration needs the Member role to exist.</summary>
    private async Task<Guid> RegisterUserAsync(string email, CancellationToken ct)
    {
        var roleManager = Services.GetRequiredService<RoleManager<IdentityRole<Guid>>>();
        if (await roleManager.FindByNameAsync(Roles.Member) is null)
        {
            IdentitySeed.EnsureSucceeded(
                await roleManager.CreateAsync(new IdentityRole<Guid>(Roles.Member) { Id = Guid.CreateVersion7() }),
                $"Creating role '{Roles.Member}'");
        }

        Result<Guid> registered = await Services.GetRequiredService<IIdentityService>().RegisterAsync(email, Password, ct);
        registered.ShouldBeSuccess();
        return registered.Value;
    }

    [Fact]
    public async Task Repeated_failed_logins_lock_the_account_and_correct_password_is_rejected_while_locked()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var identity = Services.GetRequiredService<IIdentityService>();
        await RegisterUserAsync("lockout@test.dev", ct);

        // MaxFailedAccessAttempts is 5; the fifth failure trips the lockout.
        for (int attempt = 1; attempt <= 4; attempt++)
        {
            Result<VerifiedUser> failed = await identity.ValidateCredentialsAsync("lockout@test.dev", "wrong-password", null, ct);
            failed.Error.ShouldBe(AuthErrors.InvalidCredentials);
        }

        Result<VerifiedUser> locking = await identity.ValidateCredentialsAsync("lockout@test.dev", "wrong-password", null, ct);
        locking.Error.ShouldBe(AuthErrors.AccountLockedOut);

        Result<VerifiedUser> lockedOut = await identity.ValidateCredentialsAsync("lockout@test.dev", Password, null, ct);
        lockedOut.Error.ShouldBe(AuthErrors.AccountLockedOut);
    }

    [Fact]
    public async Task Successful_login_resets_the_failed_attempt_counter()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var identity = Services.GetRequiredService<IIdentityService>();
        await RegisterUserAsync("reset@test.dev", ct);

        for (int attempt = 1; attempt <= 4; attempt++)
        {
            (await identity.ValidateCredentialsAsync("reset@test.dev", "wrong-password", null, ct)).IsFailure.ShouldBeTrue();
        }

        (await identity.ValidateCredentialsAsync("reset@test.dev", Password, null, ct)).ShouldBeSuccess();

        // The counter restarted: four more failures stay "invalid credentials", not "locked".
        for (int attempt = 1; attempt <= 4; attempt++)
        {
            Result<VerifiedUser> failed = await identity.ValidateCredentialsAsync("reset@test.dev", "wrong-password", null, ct);
            failed.Error.ShouldBe(AuthErrors.InvalidCredentials);
        }
    }

    /// <summary>
    /// A sign-in answers the session epoch of the row that held the password, so the chain it begins is alive: here
    /// after two cut-offs, the account's epoch as it stands, and a password chain.
    /// </summary>
    [Fact]
    public async Task Sign_in_answers_the_epoch_of_the_row_that_held_the_password()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var store = Services.GetRequiredService<IRefreshTokenStore>();
        Guid userId = await RegisterUserAsync("signed-in-epoch@test.dev", ct);
        _ = await store.RevokeAllAsync(userId, ct);   // two cut-offs, so the epoch is no default
        SessionCutOff last = await store.RevokeAllAsync(userId, ct);

        using IServiceScope signingIn = CreateScope();
        VerifiedUser verified = (await signingIn.ServiceProvider.GetRequiredService<IIdentityService>()
            .ValidateCredentialsAsync("signed-in-epoch@test.dev", Password, null, ct)).ShouldBeSuccess();

        verified.User.Id.ShouldBe(userId);
        verified.SessionEpoch.ShouldBe(await EpochOfAsync(userId, ct));
        verified.SessionEpoch.ShouldBe(last.Epoch);
        verified.Methods.ShouldBe(AuthenticationMethods.Password);
    }

    /// <summary>
    /// A re-authentication is a sign-in of the caller's own account: a wrong password is counted and answered as the
    /// password change answers one (the bearer was good), a right one resets the count and answers the user at the
    /// account's epoch with a password chain, and the fifth wrong one locks the account, which then refuses the right
    /// one too. An account that does not exist is the sign-in's answer.
    /// </summary>
    [Fact]
    public async Task Reauthentication_counts_a_wrong_password_and_a_right_one_resets_the_count()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Guid userId = await RegisterUserAsync("reauthenticated@test.dev", ct);
        SessionCutOff cutOff = await Services.GetRequiredService<IRefreshTokenStore>().RevokeAllAsync(userId, ct);   // so the epoch is no default

        // A scope of its own, as a request has: the registration's scope still tracks the account as it was created.
        using IServiceScope reauthenticating = CreateScope();
        var identity = reauthenticating.ServiceProvider.GetRequiredService<IIdentityService>();
        for (int attempt = 1; attempt <= 4; attempt++)
        {
            (await identity.ReauthenticateAsync(userId, "wrong-password", null, ct)).Error.ShouldBe(AuthErrors.CurrentPasswordIncorrect, $"attempt {attempt}");
        }

        (await AccessFailedCountAsync(userId)).ShouldBe(4, "each wrong password counts toward lockout");

        VerifiedUser verified = (await identity.ReauthenticateAsync(userId, Password, null, ct)).ShouldBeSuccess();
        verified.User.Id.ShouldBe(userId);
        verified.SessionEpoch.ShouldBe(cutOff.Epoch);
        verified.SessionEpoch.ShouldBe(await EpochOfAsync(userId, ct));
        verified.Methods.ShouldBe(AuthenticationMethods.Password);
        (await AccessFailedCountAsync(userId)).ShouldBe(0, "a right password resets the count");

        for (int attempt = 1; attempt <= 4; attempt++)
        {
            (await identity.ReauthenticateAsync(userId, "wrong-password", null, ct)).Error.ShouldBe(AuthErrors.CurrentPasswordIncorrect, $"attempt {attempt} after the reset");
        }

        (await identity.ReauthenticateAsync(userId, "wrong-password", null, ct)).Error.ShouldBe(AuthErrors.AccountLockedOut);
        (await identity.ReauthenticateAsync(userId, Password, null, ct)).Error.ShouldBe(AuthErrors.AccountLockedOut, "a 403 never confirms a password");
        (await identity.ReauthenticateAsync(Guid.CreateVersion7(), Password, null, ct)).Error.ShouldBe(AuthErrors.InvalidCredentials);
    }

    /// <summary>
    /// What step-up reads of the account, as it stands: the epoch its last cut-off moved it to, and whether a second
    /// factor is on. No account, no facts.
    /// </summary>
    [Fact]
    public async Task Session_facts_say_the_epoch_and_whether_a_second_factor_exists()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var identity = Services.GetRequiredService<IIdentityService>();
        var store = Services.GetRequiredService<IRefreshTokenStore>();
        Guid userId = await RegisterUserAsync("session-facts@test.dev", ct);

        (await identity.GetSessionFactsAsync(userId, ct)).ShouldBe(new SessionFacts(await EpochOfAsync(userId, ct), HasSecondFactor: false));

        _ = await store.RevokeAllAsync(userId, ct);   // two cut-offs, so the epoch is no default
        SessionCutOff last = await store.RevokeAllAsync(userId, ct);
        using (IServiceScope enrolling = CreateScope())
        {
            var users = enrolling.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            IdentitySeed.EnsureSucceeded(
                await users.SetTwoFactorEnabledAsync((await users.FindByIdAsync(userId.ToString())).ShouldNotBeNull(), true),
                "Turning the second factor on");
        }

        (await identity.GetSessionFactsAsync(userId, ct)).ShouldBe(new SessionFacts(last.Epoch, HasSecondFactor: true));
        (await identity.GetSessionFactsAsync(Guid.CreateVersion7(), ct)).ShouldBeNull();
    }

    [Fact]
    public async Task Consuming_a_refresh_token_twice_fails_and_revokes_the_users_other_sessions()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var store = Services.GetRequiredService<IRefreshTokenStore>();
        Guid userId = await RegisterUserAsync("replay@test.dev", ct);

        await SignInAsync(store, userId, "hash-session-1", ct);
        await SignInAsync(store, userId, "hash-session-2", ct);
        await CommitAsync(ct);   // the store only tracks; in the app the command's unit of work commits

        (await store.ConsumeAsync("hash-session-1", ct)).ShouldBeSuccess().UserId.ShouldBe(userId);

        // Replaying the consumed token is the stolen-token signal: it fails AND kills session 2.
        (await store.ConsumeAsync("hash-session-1", ct)).IsFailure.ShouldBeTrue();
        (await store.ConsumeAsync("hash-session-2", ct)).IsFailure.ShouldBeTrue();
    }

    /// <summary>
    /// A token the replay revoked is no second replay; the rotated token itself stays one, every time it is presented,
    /// and it ends its own epoch once: presented again after the cut-off it moved, it ends nothing that began since.
    /// </summary>
    [Fact]
    public async Task A_token_carries_one_marker_and_a_token_a_replay_revoked_is_no_second_replay()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var store = Services.GetRequiredService<IRefreshTokenStore>();
        Guid userId = await RegisterUserAsync("replay-family@test.dev", ct);

        await SignInAsync(store, userId, "hash-s1", ct);
        await SignInAsync(store, userId, "hash-s2", ct);
        await CommitAsync(ct);

        // s1 is rotated, then presented again: the replay, which revokes s2.
        (await store.ConsumeAsync("hash-s1", ct)).ShouldBeSuccess().UserId.ShouldBe(userId);
        (await store.ConsumeAsync("hash-s1", ct)).Error.ShouldBe(AuthErrors.InvalidRefreshToken);

        // A token stored after the replay outlives s2 turning up: s2 is refused, and revokes nothing. s3 rotates to s4.
        await SignInAsync(store, userId, "hash-s3", ct);
        await CommitAsync(ct);
        (await store.ConsumeAsync("hash-s2", ct)).Error.ShouldBe(AuthErrors.InvalidRefreshToken);
        ConsumedRefreshToken s3 = (await store.ConsumeAsync("hash-s3", ct)).ShouldBeSuccess();
        s3.UserId.ShouldBe(userId);
        await StoreSuccessorAsync(store, s3, "hash-s4", ct);
        await CommitAsync(ct);

        // s1 presented a third time is a replay still, and ends nothing: s4's chain began after the cut-off s1's
        // first presentation moved, so s4 rotates.
        (await store.ConsumeAsync("hash-s1", ct)).Error.ShouldBe(AuthErrors.InvalidRefreshToken);
        (await store.ConsumeAsync("hash-s4", ct)).ShouldBeSuccess().UserId.ShouldBe(userId);

        // Two replays (s1 twice), then one revoked token presented (s2).
        // By number and name, so the reference table cannot swap the two unseen.
        _storeLog.Entries.Count(static e => e.EventId is { Id: 1107, Name: "RefreshTokenReplayDetected" } && e.Level == LogLevel.Warning)
            .ShouldBe(2);
        _storeLog.Entries.Count(static e => e.EventId is { Id: 1108, Name: "RevokedRefreshTokenPresented" } && e.Level == LogLevel.Information)
            .ShouldBe(1);

        // One marker per row: a rotation writes the consumed one, a revocation the revoked one, never both.
        var markers = await MarkersAsync(["hash-s1", "hash-s2", "hash-s3", "hash-s4"], ct);
        markers["hash-s1"].Consumed.ShouldNotBeNull();
        markers["hash-s1"].Revoked.ShouldBeNull();
        markers["hash-s2"].Consumed.ShouldBeNull();
        markers["hash-s2"].Revoked.ShouldNotBeNull();
        markers["hash-s3"].Consumed.ShouldNotBeNull();
        markers["hash-s3"].Revoked.ShouldBeNull();
        markers["hash-s4"].Consumed.ShouldNotBeNull();
        markers["hash-s4"].Revoked.ShouldBeNull();
    }

    [Fact]
    public async Task A_stored_refresh_token_is_saved_by_the_unit_of_work_not_by_the_store()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var store = Services.GetRequiredService<IRefreshTokenStore>();
        Guid userId = await RegisterUserAsync("uow@test.dev", ct);

        await SignInAsync(store, userId, "hash-uncommitted", ct);

        // Ports never commit: until the command's unit of work does, no other scope can see the token…
        using (IServiceScope before = CreateScope())
        {
            (await before.ServiceProvider.GetRequiredService<IRefreshTokenStore>().ConsumeAsync("hash-uncommitted", ct))
                .IsFailure.ShouldBeTrue();
        }

        // …and once it has, the token is live.
        await CommitAsync(ct);
        using IServiceScope after = CreateScope();
        (await after.ServiceProvider.GetRequiredService<IRefreshTokenStore>().ConsumeAsync("hash-uncommitted", ct))
            .ShouldBeSuccess().UserId.ShouldBe(userId);
    }

    [Fact]
    public async Task Revoke_is_idempotent_and_does_not_trip_replay_detection()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var store = Services.GetRequiredService<IRefreshTokenStore>();
        Guid userId = await RegisterUserAsync("logout@test.dev", ct);

        await SignInAsync(store, userId, "hash-logout", ct);
        await SignInAsync(store, userId, "hash-other", ct);
        await CommitAsync(ct);

        await store.RevokeAsync("hash-logout", ct);
        Time.Advance(TimeSpan.FromMinutes(1));
        await store.RevokeAsync("hash-logout", ct);   // double logout, a minute later — no error, no side effects

        // The second logout rewrote nothing: the token keeps the instant it was first revoked.
        (await MarkersAsync(["hash-logout"], ct))["hash-logout"].Revoked.ShouldBe(Now);

        // The logged-out token is refused, and is no replay: the user's other session goes on.
        (await store.ConsumeAsync("hash-logout", ct)).Error.ShouldBe(AuthErrors.InvalidRefreshToken);
        (await store.ConsumeAsync("hash-other", ct)).ShouldBeSuccess().UserId.ShouldBe(userId);
    }

    [Fact]
    public async Task A_revoked_token_presented_again_is_refused_and_revokes_nothing_else()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var store = Services.GetRequiredService<IRefreshTokenStore>();
        Guid userId = await RegisterUserAsync("revoked@test.dev", ct);

        await SignInAsync(store, userId, "hash-revoked", ct);
        await SignInAsync(store, userId, "hash-alive", ct);
        await CommitAsync(ct);

        await store.RevokeAsync("hash-revoked", ct);

        // A token its owner gave up is refused like an expired one, so the user's other token still rotates.
        (await store.ConsumeAsync("hash-revoked", ct)).Error.ShouldBe(AuthErrors.InvalidRefreshToken);
        (await store.ConsumeAsync("hash-alive", ct)).ShouldBeSuccess().UserId.ShouldBe(userId);
    }

    [Fact]
    public async Task A_pair_stored_after_a_revoke_all_survives_the_revoked_tokens_being_presented()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var store = Services.GetRequiredService<IRefreshTokenStore>();
        Guid userId = await RegisterUserAsync("revoke-all@test.dev", ct);

        await SignInAsync(store, userId, "hash-a", ct);
        await SignInAsync(store, userId, "hash-b", ct);
        await CommitAsync(ct);

        (await store.RevokeAllAsync(userId, ct)).RevokedCount.ShouldBe(2);

        // A second sign-out everywhere, a minute later, finds nothing live and rewrites nothing.
        Time.Advance(TimeSpan.FromMinutes(1));
        (await store.RevokeAllAsync(userId, ct)).RevokedCount.ShouldBe(0);
        (await MarkersAsync(["hash-a"], ct))["hash-a"].Revoked.ShouldBe(Now);

        // The token a sign-in stores after the sign-out everywhere, at the epoch then current…
        await SignInAsync(store, userId, "hash-c", ct);
        await CommitAsync(ct);

        // …outlives both old ones turning up: each is refused, and neither is taken for a replay.
        (await store.ConsumeAsync("hash-a", ct)).Error.ShouldBe(AuthErrors.InvalidRefreshToken);
        (await store.ConsumeAsync("hash-b", ct)).Error.ShouldBe(AuthErrors.InvalidRefreshToken);
        (await store.ConsumeAsync("hash-c", ct)).ShouldBeSuccess().UserId.ShouldBe(userId);
    }

    [Fact]
    public async Task A_revocation_and_a_replays_revocation_leave_another_users_tokens_as_they_were()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var store = Services.GetRequiredService<IRefreshTokenStore>();
        Guid a = await RegisterUserAsync("revoking@test.dev", ct);
        Guid b = await RegisterUserAsync("bystander@test.dev", ct);

        await SignInAsync(store, a, "hash-a-rotated", ct);
        await SignInAsync(store, a, "hash-a-live", ct);
        await SignInAsync(store, b, "hash-b-rotated", ct);
        await SignInAsync(store, b, "hash-b-live", ct);
        await SignInAsync(store, b, "hash-b-spare", ct);
        await CommitAsync(ct);
        (await store.ConsumeAsync("hash-a-rotated", ct)).ShouldBeSuccess().UserId.ShouldBe(a);
        (await store.ConsumeAsync("hash-b-rotated", ct)).ShouldBeSuccess().UserId.ShouldBe(b);
        int bEpoch = await EpochOfAsync(b, ct);

        // a signs out everywhere, then a's rotated token turns up: a replay of a's, with nothing of a's left live.
        (await store.RevokeAllAsync(a, ct)).RevokedCount.ShouldBe(1);
        (await store.ConsumeAsync("hash-a-rotated", ct)).Error.ShouldBe(AuthErrors.InvalidRefreshToken);

        // Neither moved b's cut-off…
        (await EpochOfAsync(b, ct)).ShouldBe(bEpoch);

        // …or touched b's tokens: b's live token still rotates, and b's rotated token is still a replay, which ends b's other one.
        (await store.ConsumeAsync("hash-b-spare", ct)).ShouldBeSuccess().UserId.ShouldBe(b);
        (await store.ConsumeAsync("hash-b-rotated", ct)).Error.ShouldBe(AuthErrors.InvalidRefreshToken);
        (await store.ConsumeAsync("hash-b-live", ct)).Error.ShouldBe(AuthErrors.InvalidRefreshToken);
    }

    [Fact]
    public async Task An_expired_token_never_rotated_is_refused_and_is_neither_a_replay_nor_a_revoked_token()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var store = Services.GetRequiredService<IRefreshTokenStore>();
        Guid userId = await RegisterUserAsync("expired@test.dev", ct);

        await store.StoreAsync(userId, "hash-expired", Now.AddSeconds(-1), await SignInOriginAsync(userId, ct), ct);
        await SignInAsync(store, userId, "hash-alive", ct);
        await CommitAsync(ct);

        // A browser back after the token's lifetime: refused, and it revokes nothing and writes no event.
        (await store.ConsumeAsync("hash-expired", ct)).Error.ShouldBe(AuthErrors.InvalidRefreshToken);
        (await store.ConsumeAsync("hash-alive", ct)).ShouldBeSuccess().UserId.ShouldBe(userId);
        _storeLog.Entries.ShouldBeEmpty();
    }

    /// <summary>
    /// A sign-out everywhere moves the account's cut-off and leaves a rotated token as it is, so a copy of it turning up
    /// later is a replay still (event 1107, the stolen-token signal) and ends nothing: its chain began before the cut-off,
    /// and the next sign-in's began after it. The gap <c>docs/threat-model.md</c> named (<i>A rotated token stays a replay
    /// trigger after a sign-out everywhere</i>) closed with the in-flight one, and never by marking rotated tokens
    /// revoked (<see cref="A_rotated_token_whose_replay_found_nothing_live_is_a_replay_again_once_its_successor_is_saved"/>
    /// shows why).
    /// </summary>
    [Fact]
    public async Task A_token_rotated_before_a_sign_out_everywhere_is_a_replay_that_ends_nothing_afterwards()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var store = Services.GetRequiredService<IRefreshTokenStore>();
        Guid userId = await RegisterUserAsync("rotated@test.dev", ct);

        await SignInAsync(store, userId, "hash-t1", ct);
        await CommitAsync(ct);

        // A refresh rotates t1 to t2.
        ConsumedRefreshToken t1 = (await store.ConsumeAsync("hash-t1", ct)).ShouldBeSuccess();
        t1.UserId.ShouldBe(userId);
        await StoreSuccessorAsync(store, t1, "hash-t2", ct);
        await CommitAsync(ct);

        // Sign out everywhere, then sign in again.
        (await store.RevokeAllAsync(userId, ct)).RevokedCount.ShouldBe(1);
        await SignInAsync(store, userId, "hash-n1", ct);
        await CommitAsync(ct);

        // An old copy of t1 turning up is refused, and is a replay still, which ends nothing: the new sign-in rotates.
        (await store.ConsumeAsync("hash-t1", ct)).Error.ShouldBe(AuthErrors.InvalidRefreshToken);
        (await store.ConsumeAsync("hash-n1", ct)).ShouldBeSuccess().UserId.ShouldBe(userId);

        // Counted by event, since the sign-out everywhere writes its own line (1114).
        StoreLogEntry replay = _storeLog.Entries.Where(static e => e.EventId is { Id: 1107, Name: "RefreshTokenReplayDetected" }).ShouldHaveSingleItem();
        replay.Level.ShouldBe(LogLevel.Warning);
        replay.Message.ShouldContain("revoked 0 outstanding", Case.Sensitive);
        replay.Message.ShouldContain("False", Case.Sensitive);
        _storeLog.Entries.Where(static e => e.EventId is { Id: 1114, Name: "SessionsEnded" }).ShouldHaveSingleItem();
    }

    /// <summary>
    /// Logout is anonymous: whoever holds a token may revoke it. A token that was already rotated is not live, so a
    /// logout leaves it as it is (one marker per row: the row is read back), and it stays a replay. Were it marked revoked, whoever holds one copy of it could log
    /// it out, and the other copy, presented later, would no longer expose the chain it was rotated into.
    /// </summary>
    [Fact]
    public async Task A_logout_with_a_token_already_rotated_leaves_it_a_replay()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var store = Services.GetRequiredService<IRefreshTokenStore>();
        Guid userId = await RegisterUserAsync("rotated-logout@test.dev", ct);

        await SignInAsync(store, userId, "hash-rotated", ct);
        await SignInAsync(store, userId, "hash-live", ct);
        await CommitAsync(ct);

        (await store.ConsumeAsync("hash-rotated", ct)).ShouldBeSuccess().UserId.ShouldBe(userId);
        await store.RevokeAsync("hash-rotated", ct);

        (DateTimeOffset? Consumed, DateTimeOffset? Revoked) rotated = (await MarkersAsync(["hash-rotated"], ct))["hash-rotated"];
        rotated.Consumed.ShouldNotBeNull("the token was rotated");
        rotated.Revoked.ShouldBeNull("a logout never marks a rotated token revoked: a row carries one marker at most");

        // Presented again, the rotated token is the stolen-token signal still, and the live one dies with it.
        (await store.ConsumeAsync("hash-rotated", ct)).Error.ShouldBe(AuthErrors.InvalidRefreshToken);
        (await store.ConsumeAsync("hash-live", ct)).Error.ShouldBe(AuthErrors.InvalidRefreshToken);
    }

    /// <summary>
    /// The gap <c>docs/threat-model.md</c> named (<i>A refresh in flight escapes a revocation</i>), closed: a rotation
    /// marks the old token at once and its successor is saved when the refresh commits, so a revocation that runs
    /// between the two cannot see the successor. It does not need to: the revocation moves the account's cut-off
    /// first, and the successor carries the epoch its chain began under, so it is dead when it lands.
    /// </summary>
    [Fact]
    public async Task A_rotation_in_flight_when_a_revocation_runs_does_not_outlive_it()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var store = Services.GetRequiredService<IRefreshTokenStore>();
        Guid userId = await RegisterUserAsync("in-flight@test.dev", ct);

        await SignInAsync(store, userId, "hash-t1", ct);
        await CommitAsync(ct);
        int epoch = await EpochOfAsync(userId, ct);

        // The refresh: t1 is consumed at once, and t2 waits for the command's commit…
        ConsumedRefreshToken t1 = (await store.ConsumeAsync("hash-t1", ct)).ShouldBeSuccess();
        t1.UserId.ShouldBe(userId);
        await StoreSuccessorAsync(store, t1, "hash-t2", ct);

        // …while a sign-out everywhere runs in another request: it finds nothing live to mark, and moves the cut-off…
        using (IServiceScope revoking = CreateScope())
        {
            SessionCutOff cutOff = await revoking.ServiceProvider.GetRequiredService<IRefreshTokenStore>().RevokeAllAsync(userId, ct);
            cutOff.RevokedCount.ShouldBe(0);
            cutOff.Epoch.ShouldBe(epoch + 1);
        }

        // …so the successor, committed afterwards, is refused: its chain began before the cut-off.
        await CommitAsync(ct);
        (await store.ConsumeAsync("hash-t2", ct)).Error.ShouldBe(AuthErrors.InvalidRefreshToken);
        EndedSessionEvents().ShouldBe(1);
    }

    /// <summary>
    /// The attack this store must keep failing, a fact that stays green: whoever holds a stolen live refresh token sends
    /// it twice at once. One request rotates it, and its successor is saved only when that request commits; the other is
    /// the replay, which finds nothing live to revoke. The owner's copy of the token, presented once the successor is
    /// saved, must be a replay again and end that chain. A revocation that also marked the rotated token revoked would
    /// make that copy a plain refusal and let the stolen chain go on unseen, which is why a rotated token stays a replay.
    /// The chain is dead before the owner's copy turns up too
    /// (<see cref="A_stolen_token_sent_twice_ends_its_chain_before_the_owners_copy_turns_up"/>): the replay moved the
    /// cut-off, and the successor carries the epoch its chain began under.
    /// </summary>
    [Fact]
    public async Task A_rotated_token_whose_replay_found_nothing_live_is_a_replay_again_once_its_successor_is_saved()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var store = Services.GetRequiredService<IRefreshTokenStore>();
        Guid userId = await RegisterUserAsync("stolen-twice@test.dev", ct);

        await SignInAsync(store, userId, "hash-t1", ct);
        await CommitAsync(ct);

        // One request rotates t1, and its successor t2 waits for that request's commit…
        ConsumedRefreshToken t1 = (await store.ConsumeAsync("hash-t1", ct)).ShouldBeSuccess();
        t1.UserId.ShouldBe(userId);
        await StoreSuccessorAsync(store, t1, "hash-t2", ct);

        // …while the same token, sent beside it, is the replay, with nothing live to revoke.
        using (IServiceScope beside = CreateScope())
        {
            (await beside.ServiceProvider.GetRequiredService<IRefreshTokenStore>().ConsumeAsync("hash-t1", ct))
                .Error.ShouldBe(AuthErrors.InvalidRefreshToken);
        }

        await CommitAsync(ct);

        // The owner's copy of t1, presented once t2 is saved, is a replay again, and t2 dies with it.
        using (IServiceScope owner = CreateScope())
        {
            (await owner.ServiceProvider.GetRequiredService<IRefreshTokenStore>().ConsumeAsync("hash-t1", ct))
                .Error.ShouldBe(AuthErrors.InvalidRefreshToken);
        }

        (await store.ConsumeAsync("hash-t2", ct)).Error.ShouldBe(AuthErrors.InvalidRefreshToken);

        StoreLogEntry[] replays = [.. _storeLog.Entries.Where(static e => e.EventId is { Id: 1107, Name: "RefreshTokenReplayDetected" })];
        replays.Length.ShouldBe(2);
        replays[0].Message.ShouldContain("revoked 0 outstanding", Case.Sensitive);
        replays[1].Message.ShouldContain("revoked 1 outstanding", Case.Sensitive);
    }

    /// <summary>
    /// The double send of a stolen live token, without the owner: one request rotates it, and the other, landing before
    /// that request stores its successor, is the replay, which finds nothing live and moves the account's cut-off. The
    /// successor is stored with the origin the rotation answered, never with the account's epoch as it is by then, so it
    /// is dead when it lands: the thief's next refresh is refused (event 1113) before any copy of the owner's turns up.
    /// </summary>
    [Fact]
    public async Task A_stolen_token_sent_twice_ends_its_chain_before_the_owners_copy_turns_up()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var store = Services.GetRequiredService<IRefreshTokenStore>();
        Guid userId = await RegisterUserAsync("stolen-chain@test.dev", ct);

        await SignInAsync(store, userId, "hash-t1", ct);
        await CommitAsync(ct);

        // One request rotates t1…
        ConsumedRefreshToken t1 = (await store.ConsumeAsync("hash-t1", ct)).ShouldBeSuccess();
        t1.UserId.ShouldBe(userId);

        // …and the same token, sent beside it, is the replay, with nothing live to revoke…
        using (IServiceScope beside = CreateScope())
        {
            (await beside.ServiceProvider.GetRequiredService<IRefreshTokenStore>().ConsumeAsync("hash-t1", ct))
                .Error.ShouldBe(AuthErrors.InvalidRefreshToken);
        }

        // …before the first request stores and commits its successor.
        await StoreSuccessorAsync(store, t1, "hash-t2", ct);
        await CommitAsync(ct);

        // The thief's next refresh: t2's chain began before the cut-off the replay moved.
        using (IServiceScope thief = CreateScope())
        {
            (await thief.ServiceProvider.GetRequiredService<IRefreshTokenStore>().ConsumeAsync("hash-t2", ct))
                .Error.ShouldBe(AuthErrors.InvalidRefreshToken);
        }

        EndedSessionEvents().ShouldBe(1);
        StoreLogEntry replay = _storeLog.Entries.Where(static e => e.EventId is { Id: 1107, Name: "RefreshTokenReplayDetected" }).ShouldHaveSingleItem();
        replay.Message.ShouldContain("revoked 0 outstanding", Case.Sensitive);
        replay.Message.ShouldContain("True", Case.Sensitive);
    }

    /// <summary>
    /// The holder of a stolen chain presents the token it rotated before, itself, while its own next refresh is in
    /// flight: the replay moves the cut-off, so the successor that refresh saves afterwards is refused before the owner's
    /// copy is presented, and the owner's copy is then a replay again (a second event 1107), which marks that successor.
    /// </summary>
    [Fact]
    public async Task The_holder_cannot_spend_the_replay_while_its_own_refresh_is_in_flight()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var store = Services.GetRequiredService<IRefreshTokenStore>();
        Guid userId = await RegisterUserAsync("spends-the-replay@test.dev", ct);

        await SignInAsync(store, userId, "hash-t1", ct);
        await CommitAsync(ct);

        // The thief rotates the stolen t1 to t2.
        ConsumedRefreshToken t1 = (await store.ConsumeAsync("hash-t1", ct)).ShouldBeSuccess();
        t1.UserId.ShouldBe(userId);
        await StoreSuccessorAsync(store, t1, "hash-t2", ct);
        await CommitAsync(ct);

        // The thief's next refresh: t2 consumed at once, t3 tracked and not committed…
        ConsumedRefreshToken t2 = (await store.ConsumeAsync("hash-t2", ct)).ShouldBeSuccess();
        await StoreSuccessorAsync(store, t2, "hash-t3", ct);

        // …while the thief presents t1 itself in another request.
        using (IServiceScope replaying = CreateScope())
        {
            (await replaying.ServiceProvider.GetRequiredService<IRefreshTokenStore>().ConsumeAsync("hash-t1", ct))
                .Error.ShouldBe(AuthErrors.InvalidRefreshToken);
        }

        await CommitAsync(ct);

        // t3 is refused before the owner's copy turns up.
        using (IServiceScope thief = CreateScope())
        {
            (await thief.ServiceProvider.GetRequiredService<IRefreshTokenStore>().ConsumeAsync("hash-t3", ct))
                .Error.ShouldBe(AuthErrors.InvalidRefreshToken);
        }

        EndedSessionEvents().ShouldBe(1);

        // The owner's copy of t1 is a replay again, and marks t3.
        using (IServiceScope owner = CreateScope())
        {
            (await owner.ServiceProvider.GetRequiredService<IRefreshTokenStore>().ConsumeAsync("hash-t1", ct))
                .Error.ShouldBe(AuthErrors.InvalidRefreshToken);
        }

        StoreLogEntry[] replays = [.. _storeLog.Entries.Where(static e => e.EventId is { Id: 1107, Name: "RefreshTokenReplayDetected" })];
        replays.Length.ShouldBe(2);
        replays[0].Message.ShouldContain("revoked 0 outstanding", Case.Sensitive);
        replays[0].Message.ShouldContain("True", Case.Sensitive);
        replays[1].Message.ShouldContain("revoked 1 outstanding", Case.Sensitive);
        replays[1].Message.ShouldContain("False", Case.Sensitive);
        (await MarkersAsync(["hash-t3"], ct))["hash-t3"].Revoked.ShouldNotBeNull();
    }

    /// <summary>
    /// A rotated token presented twice signs its user out once: the first presentation moves the cut-off, the second
    /// finds the account already past the token's epoch, so it is event 1107 again and ends nothing, and a chain
    /// signed in between goes on.
    /// </summary>
    [Fact]
    public async Task A_replay_ends_its_epoch_once()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var store = Services.GetRequiredService<IRefreshTokenStore>();
        Guid userId = await RegisterUserAsync("replay-once@test.dev", ct);

        await SignInAsync(store, userId, "hash-t1", ct);
        await CommitAsync(ct);
        ConsumedRefreshToken t1 = (await store.ConsumeAsync("hash-t1", ct)).ShouldBeSuccess();
        await StoreSuccessorAsync(store, t1, "hash-t2", ct);
        await CommitAsync(ct);
        int epoch = await EpochOfAsync(userId, ct);

        // The first presentation of the rotated token: the replay, which ends t2.
        (await store.ConsumeAsync("hash-t1", ct)).Error.ShouldBe(AuthErrors.InvalidRefreshToken);
        (await store.ConsumeAsync("hash-t2", ct)).Error.ShouldBe(AuthErrors.InvalidRefreshToken);
        (await EpochOfAsync(userId, ct)).ShouldBe(epoch + 1);

        // The user signs in again; the rotated token turns up a second time and ends nothing.
        await SignInAsync(store, userId, "hash-n1", ct);
        await CommitAsync(ct);
        (await store.ConsumeAsync("hash-t1", ct)).Error.ShouldBe(AuthErrors.InvalidRefreshToken);
        (await EpochOfAsync(userId, ct)).ShouldBe(epoch + 1, "a replay ends its own epoch once");
        (await store.ConsumeAsync("hash-n1", ct)).ShouldBeSuccess().UserId.ShouldBe(userId);

        _storeLog.Entries.Count(static e => e.EventId is { Id: 1107, Name: "RefreshTokenReplayDetected" }).ShouldBe(2);
    }

    /// <summary>
    /// A sign-in in flight when the cut-off moves (it read the account, its epoch with its password hash, before a
    /// sign-out everywhere or a password change committed) stores its token at the epoch it read: the token is refused
    /// at its first refresh, event 1113.
    /// </summary>
    [Fact]
    public async Task A_chain_saved_with_an_epoch_the_account_has_left_is_refused()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var store = Services.GetRequiredService<IRefreshTokenStore>();
        Guid userId = await RegisterUserAsync("left-behind@test.dev", ct);

        // The sign-in stores its token at the epoch it read, and has not committed…
        await SignInAsync(store, userId, "hash-n1", ct);

        // …when a sign-out everywhere runs in another request…
        using (IServiceScope revoking = CreateScope())
        {
            (await revoking.ServiceProvider.GetRequiredService<IRefreshTokenStore>().RevokeAllAsync(userId, ct)).RevokedCount.ShouldBe(0);
        }

        // …so the token, committed afterwards, is refused.
        await CommitAsync(ct);
        (await store.ConsumeAsync("hash-n1", ct)).Error.ShouldBe(AuthErrors.InvalidRefreshToken);
        EndedSessionEvents().ShouldBe(1);
    }

    /// <summary>
    /// Identity saves the whole user row as its scope loaded it. A scope that loaded the account before a cut-off and
    /// counts a wrong password afterwards saves that row, with a concurrency stamp the cut-off never changed: the epoch
    /// must not go back with it, or the sessions the user had just ended would be alive again.
    /// </summary>
    [Fact]
    public async Task A_stale_account_row_saved_by_Identity_never_lowers_the_cut_off()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Guid userId = await RegisterUserAsync("stale-row@test.dev", ct);

        using IServiceScope stale = CreateScope();
        var users = stale.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        ApplicationUser loaded = (await users.FindByIdAsync(userId.ToString())).ShouldNotBeNull();

        SessionCutOff cutOff;
        using (IServiceScope revoking = CreateScope())
        {
            cutOff = await revoking.ServiceProvider.GetRequiredService<IRefreshTokenStore>().RevokeAllAsync(userId, ct);
        }

        IdentitySeed.EnsureSucceeded(await users.AccessFailedAsync(loaded), "Counting a wrong password on the row loaded before the cut-off");

        (await EpochOfAsync(userId, ct)).ShouldBe(cutOff.Epoch);
    }

    /// <summary>
    /// A rotation answers the origin its token was stored with, read from the token's row: the epoch, the instant (whole
    /// seconds) and the methods, none of them from the account or the clock.
    /// </summary>
    [Fact]
    public async Task A_rotation_answers_the_origin_its_token_was_stored_with()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var store = Services.GetRequiredService<IRefreshTokenStore>();
        Guid userId = await RegisterUserAsync("origin@test.dev", ct);

        var origin = new SessionOrigin(
            await EpochOfAsync(userId, ct),
            Now.AddMinutes(-42),
            AuthenticationMethods.Password | AuthenticationMethods.OneTimePassword | AuthenticationMethods.MultipleFactors);
        await store.StoreAsync(userId, "hash-origin", Now.AddDays(7), origin, ct);
        await CommitAsync(ct);
        Time.Advance(TimeSpan.FromMinutes(5));

        ConsumedRefreshToken consumed = (await store.ConsumeAsync("hash-origin", ct)).ShouldBeSuccess();

        consumed.UserId.ShouldBe(userId);
        consumed.Origin.ShouldBe(origin);
    }

    /// <summary>
    /// A cut-off whose caller goes away once the move has returned is still recorded (the 2a review's COD1): the
    /// caller's token is cancelled the moment the statement that moves the epoch completes, and the marking, the epoch
    /// read back and the event still run. Once for a sign-out everywhere (event 1114), once for a replay (event 1107,
    /// ended every session: True).
    /// </summary>
    [Fact]
    public async Task A_cut_off_whose_caller_goes_away_is_still_recorded()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var store = Services.GetRequiredService<IRefreshTokenStore>();

        // A sign-out everywhere whose caller goes away after the move.
        Guid signingOut = await RegisterUserAsync("goes-away-revoking@test.dev", ct);
        await SignInAsync(store, signingOut, "hash-a-rotated", ct);
        await SignInAsync(store, signingOut, "hash-a-live", ct);
        await CommitAsync(ct);
        (await store.ConsumeAsync("hash-a-rotated", ct)).ShouldBeSuccess().UserId.ShouldBe(signingOut);

        SessionCutOff? cutOff = null;
        Exception? thrownBySignOut;
        using (var caller = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            _cutOffMoved.Arm(caller);
            thrownBySignOut = await Record.ExceptionAsync(async () => cutOff = await store.RevokeAllAsync(signingOut, caller.Token));
            _cutOffMoved.Fired.ShouldBeTrue("the caller's token was cancelled when the move completed");
        }

        _storeLog.Entries.Count(e => e.EventId is { Id: 1114, Name: "SessionsEnded" } && e.Message.Contains(signingOut.ToString(), StringComparison.OrdinalIgnoreCase))
            .ShouldBe(1, "the sign-out everywhere is recorded");
        var signedOut = await MarkersAsync(["hash-a-rotated", "hash-a-live"], ct);
        signedOut["hash-a-live"].Revoked.ShouldNotBeNull("the live token is marked");
        signedOut["hash-a-rotated"].Revoked.ShouldBeNull("a rotated token stays a replay");
        thrownBySignOut.ShouldBeNull();
        cutOff.ShouldNotBeNull().RevokedCount.ShouldBe(1);

        // A replay whose caller goes away after the move.
        Guid replayed = await RegisterUserAsync("goes-away-replayed@test.dev", ct);
        await SignInAsync(store, replayed, "hash-b-rotated", ct);
        await SignInAsync(store, replayed, "hash-b-live", ct);
        await CommitAsync(ct);
        (await store.ConsumeAsync("hash-b-rotated", ct)).ShouldBeSuccess().UserId.ShouldBe(replayed);

        Exception? thrownByReplay;
        using (var caller = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            _cutOffMoved.Arm(caller);
            thrownByReplay = await Record.ExceptionAsync(async () =>
                (await store.ConsumeAsync("hash-b-rotated", caller.Token)).Error.ShouldBe(AuthErrors.InvalidRefreshToken));
            _cutOffMoved.Fired.ShouldBeTrue("the caller's token was cancelled when the move completed");
        }

        StoreLogEntry replay = _storeLog.Entries
            .Where(e => e.EventId is { Id: 1107, Name: "RefreshTokenReplayDetected" } && e.Message.Contains(replayed.ToString(), StringComparison.OrdinalIgnoreCase))
            .ShouldHaveSingleItem("the replay is recorded");
        replay.Message.ShouldContain("revoked 1 outstanding", Case.Sensitive);
        replay.Message.ShouldContain("True", Case.Sensitive);
        (await MarkersAsync(["hash-b-live"], ct))["hash-b-live"].Revoked.ShouldNotBeNull("the live token is marked");
        thrownByReplay.ShouldBeNull();
    }

    /// <summary>Event 1113, by number, name and level: a token of an ended session presented.</summary>
    private int EndedSessionEvents()
        => _storeLog.Entries.Count(static e => e.EventId is { Id: 1113, Name: "RefreshTokenOfAnEndedSessionPresented" }
            && e.Level == LogLevel.Warning
            && e.Message.Contains("A refresh token of an ended session was presented for user", StringComparison.Ordinal));

    /// <summary>The account's session epoch as the database holds it, by projection (never a tracked entity).</summary>
    private async Task<int> EpochOfAsync(Guid userId, CancellationToken ct)
    {
        using IServiceScope scope = CreateScope();
        return await scope.ServiceProvider.GetRequiredService<AppDbContext>().Set<ApplicationUser>()
            .Where(u => u.Id == userId).Select(static u => u.SessionEpoch).SingleAsync(ct);
    }

    /// <summary>The account's wrong-password count as the database holds it, read in a scope of its own.</summary>
    private async Task<int> AccessFailedCountAsync(Guid userId)
    {
        using IServiceScope scope = CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        return await users.GetAccessFailedCountAsync((await users.FindByIdAsync(userId.ToString())).ShouldNotBeNull());
    }

    /// <summary>What a password sign-in at this moment begins its chain with: the account's epoch as read now.</summary>
    private async Task<SessionOrigin> SignInOriginAsync(Guid userId, CancellationToken ct)
        => new(await EpochOfAsync(userId, ct), Now, AuthenticationMethods.Password);

    /// <summary>A sign-in's token, tracked in this scope (committed by <see cref="CommitAsync"/>), at the account's epoch as read now.</summary>
    private async Task SignInAsync(IRefreshTokenStore store, Guid userId, string tokenHash, CancellationToken ct)
        => await store.StoreAsync(userId, tokenHash, Now.AddDays(7), await SignInOriginAsync(userId, ct), ct);

    /// <summary>A rotation's successor, tracked in this scope, with the origin the rotation answered.</summary>
    private static Task StoreSuccessorAsync(IRefreshTokenStore store, ConsumedRefreshToken consumed, string tokenHash, CancellationToken ct)
        => store.StoreAsync(consumed.UserId, tokenHash, Now.AddDays(7), consumed.Origin, ct);

    /// <summary>The markers as the database holds them, read past this scope's change tracker (it still holds the rows as stored).</summary>
    private async Task<Dictionary<string, (DateTimeOffset? Consumed, DateTimeOffset? Revoked)>> MarkersAsync(string[] hashes, CancellationToken ct)
        => await Services.GetRequiredService<AppDbContext>().Set<RefreshToken>().AsNoTracking()
            .Where(t => hashes.Contains(t.TokenHash))
            .ToDictionaryAsync(static t => t.TokenHash, static t => (Consumed: t.ConsumedAtUtc, Revoked: t.RevokedAtUtc), StringComparer.Ordinal, ct);

    private sealed record StoreLogEntry(LogLevel Level, EventId EventId, string Message);

    private sealed class StoreLog : ILogger<RefreshTokenStore>
    {
        public List<StoreLogEntry> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull
            => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Entries.Add(new StoreLogEntry(logLevel, eventId, formatter(state, exception)));
    }

    /// <summary>
    /// Once armed, cancels the caller's token the moment the statement that moves an account's session epoch has
    /// completed, the way a client that drops its connection right then would: what the store does after the move then
    /// runs with a cancelled caller. Disarms itself when it fires.
    /// </summary>
    private sealed partial class CancelWhenTheCutOffMoves : DbCommandInterceptor
    {
        private CancellationTokenSource? _caller;
        private int _fired;

        public bool Fired => Volatile.Read(ref _fired) == 1;

        public void Arm(CancellationTokenSource caller)
        {
            Volatile.Write(ref _fired, 0);
            Volatile.Write(ref _caller, caller);
        }

        public override ValueTask<int> NonQueryExecutedAsync(
            DbCommand command, CommandExecutedEventData eventData, int result, CancellationToken cancellationToken = default)
        {
            if (TheMove().IsMatch(command.CommandText) && Interlocked.Exchange(ref _caller, null) is { } caller)
            {
                Volatile.Write(ref _fired, 1);
                caller.Cancel();
            }

            return base.NonQueryExecutedAsync(command, eventData, result, cancellationToken);
        }

        [GeneratedRegex(@"\bSET\s+\W?SessionEpoch\b", RegexOptions.None, matchTimeoutMilliseconds: 1000)]
        private static partial Regex TheMove();
    }
}
