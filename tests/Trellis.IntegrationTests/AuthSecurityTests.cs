using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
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
/// Account lockout and refresh-token rotation against the real Identity + Persistence stack:
/// the per-account brute-force lockout and the stolen-token replay revocation are security
/// behavior that only shows up with a real database.
/// </summary>
public sealed class AuthSecurityTests(DatabaseFixture database) : IntegrationTestBase(database)
{
    private const string Password = "Sup3r-secret!";

    private readonly StoreLog _storeLog = new();

    /// <summary>The store's security events (1107, 1108) reach this log; every other category stays silent.</summary>
    protected override void ConfigureServices(IServiceCollection services)
        => services.AddSingleton<ILogger<RefreshTokenStore>>(_storeLog);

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
            Result<AuthenticatedUser> failed = await identity.ValidateCredentialsAsync("lockout@test.dev", "wrong-password", ct);
            failed.Error.ShouldBe(AuthErrors.InvalidCredentials);
        }

        Result<AuthenticatedUser> locking = await identity.ValidateCredentialsAsync("lockout@test.dev", "wrong-password", ct);
        locking.Error.ShouldBe(AuthErrors.AccountLockedOut);

        Result<AuthenticatedUser> lockedOut = await identity.ValidateCredentialsAsync("lockout@test.dev", Password, ct);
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
            (await identity.ValidateCredentialsAsync("reset@test.dev", "wrong-password", ct)).IsFailure.ShouldBeTrue();
        }

        (await identity.ValidateCredentialsAsync("reset@test.dev", Password, ct)).ShouldBeSuccess();

        // The counter restarted: four more failures stay "invalid credentials", not "locked".
        for (int attempt = 1; attempt <= 4; attempt++)
        {
            Result<AuthenticatedUser> failed = await identity.ValidateCredentialsAsync("reset@test.dev", "wrong-password", ct);
            failed.Error.ShouldBe(AuthErrors.InvalidCredentials);
        }
    }

    [Fact]
    public async Task Consuming_a_refresh_token_twice_fails_and_revokes_the_users_other_sessions()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var store = Services.GetRequiredService<IRefreshTokenStore>();
        Guid userId = await RegisterUserAsync("replay@test.dev", ct);

        DateTimeOffset expires = Now.AddDays(7);
        await store.StoreAsync(userId, "hash-session-1", expires, ct);
        await store.StoreAsync(userId, "hash-session-2", expires, ct);
        await CommitAsync(ct);   // the store only tracks; in the app the command's unit of work commits

        (await store.ConsumeAsync("hash-session-1", ct)).Value.ShouldBe(userId);

        // Replaying the consumed token is the stolen-token signal: it fails AND kills session 2.
        (await store.ConsumeAsync("hash-session-1", ct)).IsFailure.ShouldBeTrue();
        (await store.ConsumeAsync("hash-session-2", ct)).IsFailure.ShouldBeTrue();
    }

    /// <summary>
    /// A token the replay revoked is no second replay; the rotated token itself stays one. Its last step pins the gap
    /// <c>docs/threat-model.md</c> names (<i>A rotated token stays a replay trigger after a sign-out everywhere</i>):
    /// whoever closes it changes that step and that bullet together.
    /// </summary>
    [Fact]
    public async Task A_token_carries_one_marker_and_a_token_a_replay_revoked_is_no_second_replay()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var store = Services.GetRequiredService<IRefreshTokenStore>();
        Guid userId = await RegisterUserAsync("replay-family@test.dev", ct);

        DateTimeOffset expires = Now.AddDays(7);
        await store.StoreAsync(userId, "hash-s1", expires, ct);
        await store.StoreAsync(userId, "hash-s2", expires, ct);
        await CommitAsync(ct);

        // s1 is rotated, then presented again: the replay, which revokes s2.
        (await store.ConsumeAsync("hash-s1", ct)).ShouldBeSuccess().ShouldBe(userId);
        (await store.ConsumeAsync("hash-s1", ct)).Error.ShouldBe(AuthErrors.InvalidRefreshToken);

        // A token stored after the replay outlives s2 turning up: s2 is refused, and revokes nothing. s3 rotates to s4.
        await store.StoreAsync(userId, "hash-s3", expires, ct);
        await CommitAsync(ct);
        (await store.ConsumeAsync("hash-s2", ct)).Error.ShouldBe(AuthErrors.InvalidRefreshToken);
        (await store.ConsumeAsync("hash-s3", ct)).ShouldBeSuccess().ShouldBe(userId);
        await store.StoreAsync(userId, "hash-s4", expires, ct);
        await CommitAsync(ct);

        // s1 presented a third time is a replay again, and ends s4: the pinned gap.
        (await store.ConsumeAsync("hash-s1", ct)).Error.ShouldBe(AuthErrors.InvalidRefreshToken);
        (await store.ConsumeAsync("hash-s4", ct)).Error.ShouldBe(AuthErrors.InvalidRefreshToken);

        // Two replays (s1 twice), then two revoked tokens presented (s2, and s4 just now).
        // By number and name, so the reference table cannot swap the two unseen.
        _storeLog.Entries.Count(static e => e.EventId is { Id: 1107, Name: "RefreshTokenReplayDetected" } && e.Level == LogLevel.Warning)
            .ShouldBe(2);
        _storeLog.Entries.Count(static e => e.EventId is { Id: 1108, Name: "RevokedRefreshTokenPresented" } && e.Level == LogLevel.Information)
            .ShouldBe(2);

        // One marker per row: a rotation writes the consumed one, a revocation the revoked one, never both.
        var markers = await MarkersAsync(["hash-s1", "hash-s2", "hash-s3", "hash-s4"], ct);
        markers["hash-s1"].Consumed.ShouldNotBeNull();
        markers["hash-s1"].Revoked.ShouldBeNull();
        markers["hash-s2"].Consumed.ShouldBeNull();
        markers["hash-s2"].Revoked.ShouldNotBeNull();
        markers["hash-s3"].Consumed.ShouldNotBeNull();
        markers["hash-s3"].Revoked.ShouldBeNull();
        markers["hash-s4"].Consumed.ShouldBeNull();
        markers["hash-s4"].Revoked.ShouldNotBeNull();
    }

    [Fact]
    public async Task A_stored_refresh_token_is_saved_by_the_unit_of_work_not_by_the_store()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var store = Services.GetRequiredService<IRefreshTokenStore>();
        Guid userId = await RegisterUserAsync("uow@test.dev", ct);

        await store.StoreAsync(userId, "hash-uncommitted", Now.AddDays(7), ct);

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
            .Value.ShouldBe(userId);
    }

    [Fact]
    public async Task Revoke_is_idempotent_and_does_not_trip_replay_detection()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var store = Services.GetRequiredService<IRefreshTokenStore>();
        Guid userId = await RegisterUserAsync("logout@test.dev", ct);

        DateTimeOffset expires = Now.AddDays(7);
        await store.StoreAsync(userId, "hash-logout", expires, ct);
        await store.StoreAsync(userId, "hash-other", expires, ct);
        await CommitAsync(ct);

        await store.RevokeAsync("hash-logout", ct);
        Time.Advance(TimeSpan.FromMinutes(1));
        await store.RevokeAsync("hash-logout", ct);   // double logout, a minute later — no error, no side effects

        // The second logout rewrote nothing: the token keeps the instant it was first revoked.
        (await MarkersAsync(["hash-logout"], ct))["hash-logout"].Revoked.ShouldBe(Now);

        // The logged-out token is refused, and is no replay: the user's other session goes on.
        (await store.ConsumeAsync("hash-logout", ct)).Error.ShouldBe(AuthErrors.InvalidRefreshToken);
        (await store.ConsumeAsync("hash-other", ct)).ShouldBeSuccess().ShouldBe(userId);
    }

    [Fact]
    public async Task A_revoked_token_presented_again_is_refused_and_revokes_nothing_else()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var store = Services.GetRequiredService<IRefreshTokenStore>();
        Guid userId = await RegisterUserAsync("revoked@test.dev", ct);

        DateTimeOffset expires = Now.AddDays(7);
        await store.StoreAsync(userId, "hash-revoked", expires, ct);
        await store.StoreAsync(userId, "hash-alive", expires, ct);
        await CommitAsync(ct);

        await store.RevokeAsync("hash-revoked", ct);

        // A token its owner gave up is refused like an expired one, so the user's other token still rotates.
        (await store.ConsumeAsync("hash-revoked", ct)).Error.ShouldBe(AuthErrors.InvalidRefreshToken);
        (await store.ConsumeAsync("hash-alive", ct)).ShouldBeSuccess().ShouldBe(userId);
    }

    [Fact]
    public async Task A_pair_stored_after_a_revoke_all_survives_the_revoked_tokens_being_presented()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var store = Services.GetRequiredService<IRefreshTokenStore>();
        Guid userId = await RegisterUserAsync("revoke-all@test.dev", ct);

        DateTimeOffset expires = Now.AddDays(7);
        await store.StoreAsync(userId, "hash-a", expires, ct);
        await store.StoreAsync(userId, "hash-b", expires, ct);
        await CommitAsync(ct);

        (await store.RevokeAllAsync(userId, ct)).ShouldBe(2);

        // A second sign-out everywhere, a minute later, finds nothing live and rewrites nothing.
        Time.Advance(TimeSpan.FromMinutes(1));
        (await store.RevokeAllAsync(userId, ct)).ShouldBe(0);
        (await MarkersAsync(["hash-a"], ct))["hash-a"].Revoked.ShouldBe(Now);

        // The token a sign-in stores after the sign-out everywhere…
        await store.StoreAsync(userId, "hash-c", expires, ct);
        await CommitAsync(ct);

        // …outlives both old ones turning up: each is refused, and neither is taken for a replay.
        (await store.ConsumeAsync("hash-a", ct)).Error.ShouldBe(AuthErrors.InvalidRefreshToken);
        (await store.ConsumeAsync("hash-b", ct)).Error.ShouldBe(AuthErrors.InvalidRefreshToken);
        (await store.ConsumeAsync("hash-c", ct)).ShouldBeSuccess().ShouldBe(userId);
    }

    [Fact]
    public async Task A_revocation_and_a_replays_revocation_leave_another_users_tokens_as_they_were()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var store = Services.GetRequiredService<IRefreshTokenStore>();
        Guid a = await RegisterUserAsync("revoking@test.dev", ct);
        Guid b = await RegisterUserAsync("bystander@test.dev", ct);

        DateTimeOffset expires = Now.AddDays(7);
        await store.StoreAsync(a, "hash-a-rotated", expires, ct);
        await store.StoreAsync(a, "hash-a-live", expires, ct);
        await store.StoreAsync(b, "hash-b-rotated", expires, ct);
        await store.StoreAsync(b, "hash-b-live", expires, ct);
        await store.StoreAsync(b, "hash-b-spare", expires, ct);
        await CommitAsync(ct);
        (await store.ConsumeAsync("hash-a-rotated", ct)).ShouldBeSuccess().ShouldBe(a);
        (await store.ConsumeAsync("hash-b-rotated", ct)).ShouldBeSuccess().ShouldBe(b);

        // a signs out everywhere, then a's rotated token turns up: a replay of a's, with nothing of a's left live.
        (await store.RevokeAllAsync(a, ct)).ShouldBe(1);
        (await store.ConsumeAsync("hash-a-rotated", ct)).Error.ShouldBe(AuthErrors.InvalidRefreshToken);

        // Neither touched b: b's live token still rotates, and b's rotated token is still a replay, which ends b's other one.
        (await store.ConsumeAsync("hash-b-spare", ct)).ShouldBeSuccess().ShouldBe(b);
        (await store.ConsumeAsync("hash-b-rotated", ct)).Error.ShouldBe(AuthErrors.InvalidRefreshToken);
        (await store.ConsumeAsync("hash-b-live", ct)).Error.ShouldBe(AuthErrors.InvalidRefreshToken);
    }

    [Fact]
    public async Task An_expired_token_never_rotated_is_refused_and_is_neither_a_replay_nor_a_revoked_token()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var store = Services.GetRequiredService<IRefreshTokenStore>();
        Guid userId = await RegisterUserAsync("expired@test.dev", ct);

        await store.StoreAsync(userId, "hash-expired", Now.AddSeconds(-1), ct);
        await store.StoreAsync(userId, "hash-alive", Now.AddDays(7), ct);
        await CommitAsync(ct);

        // A browser back after the token's lifetime: refused, and it revokes nothing and writes no event.
        (await store.ConsumeAsync("hash-expired", ct)).Error.ShouldBe(AuthErrors.InvalidRefreshToken);
        (await store.ConsumeAsync("hash-alive", ct)).ShouldBeSuccess().ShouldBe(userId);
        _storeLog.Entries.ShouldBeEmpty();
    }

    /// <summary>
    /// Pins the gap <c>docs/threat-model.md</c> names (<i>A rotated token stays a replay trigger after a sign-out
    /// everywhere</i>): a sign-out everywhere revokes the live tokens and leaves a rotated one as it is, so a copy of it
    /// turning up later is a replay and revokes the pair of the next sign-in. It closes with the in-flight gap, never by
    /// marking rotated tokens revoked (<see cref="A_rotated_token_whose_replay_found_nothing_live_is_a_replay_again_once_its_successor_is_saved"/>
    /// shows why). Whoever closes it changes this fact and that bullet together.
    /// </summary>
    [Fact]
    public async Task A_token_rotated_before_a_sign_out_everywhere_is_still_a_replay_and_revokes_the_next_sign_in()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var store = Services.GetRequiredService<IRefreshTokenStore>();
        Guid userId = await RegisterUserAsync("rotated@test.dev", ct);

        DateTimeOffset expires = Now.AddDays(7);
        await store.StoreAsync(userId, "hash-t1", expires, ct);
        await CommitAsync(ct);

        // A refresh rotates t1 to t2.
        (await store.ConsumeAsync("hash-t1", ct)).ShouldBeSuccess().ShouldBe(userId);
        await store.StoreAsync(userId, "hash-t2", expires, ct);
        await CommitAsync(ct);

        // Sign out everywhere, then sign in again.
        (await store.RevokeAllAsync(userId, ct)).ShouldBe(1);
        await store.StoreAsync(userId, "hash-n1", expires, ct);
        await CommitAsync(ct);

        // An old copy of t1 turning up is refused, and is a replay still: it revokes the new sign-in's token.
        (await store.ConsumeAsync("hash-t1", ct)).Error.ShouldBe(AuthErrors.InvalidRefreshToken);
        _storeLog.Entries.ShouldHaveSingleItem().EventId.Id.ShouldBe(1107);
        _storeLog.Entries[0].Message.ShouldContain("revoked 1 outstanding", Case.Sensitive);
        (await store.ConsumeAsync("hash-n1", ct)).Error.ShouldBe(AuthErrors.InvalidRefreshToken);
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

        DateTimeOffset expires = Now.AddDays(7);
        await store.StoreAsync(userId, "hash-rotated", expires, ct);
        await store.StoreAsync(userId, "hash-live", expires, ct);
        await CommitAsync(ct);

        (await store.ConsumeAsync("hash-rotated", ct)).ShouldBeSuccess().ShouldBe(userId);
        await store.RevokeAsync("hash-rotated", ct);

        (DateTimeOffset? Consumed, DateTimeOffset? Revoked) rotated = (await MarkersAsync(["hash-rotated"], ct))["hash-rotated"];
        rotated.Consumed.ShouldNotBeNull("the token was rotated");
        rotated.Revoked.ShouldBeNull("a logout never marks a rotated token revoked: a row carries one marker at most");

        // Presented again, the rotated token is the stolen-token signal still, and the live one dies with it.
        (await store.ConsumeAsync("hash-rotated", ct)).Error.ShouldBe(AuthErrors.InvalidRefreshToken);
        (await store.ConsumeAsync("hash-live", ct)).Error.ShouldBe(AuthErrors.InvalidRefreshToken);
    }

    /// <summary>
    /// Pins the gap <c>docs/threat-model.md</c> names (<i>A refresh in flight escapes a revocation</i>): a rotation
    /// marks the old token at once and its successor is saved when the refresh commits, so a revocation that runs
    /// between the two cannot see the successor. Whoever closes the gap changes this fact and that bullet together.
    /// </summary>
    [Fact]
    public async Task A_rotation_in_flight_when_a_revocation_runs_keeps_its_new_token()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var store = Services.GetRequiredService<IRefreshTokenStore>();
        Guid userId = await RegisterUserAsync("in-flight@test.dev", ct);

        DateTimeOffset expires = Now.AddDays(7);
        await store.StoreAsync(userId, "hash-t1", expires, ct);
        await CommitAsync(ct);

        // The refresh: t1 is consumed at once, and t2 waits for the command's commit…
        (await store.ConsumeAsync("hash-t1", ct)).ShouldBeSuccess().ShouldBe(userId);
        await store.StoreAsync(userId, "hash-t2", expires, ct);

        // …while a sign-out everywhere runs in another request and finds nothing live to revoke…
        using (IServiceScope revoking = CreateScope())
        {
            (await revoking.ServiceProvider.GetRequiredService<IRefreshTokenStore>().RevokeAllAsync(userId, ct)).ShouldBe(0);
        }

        // …so the successor, committed afterwards, still rotates.
        await CommitAsync(ct);
        (await store.ConsumeAsync("hash-t2", ct)).ShouldBeSuccess().ShouldBe(userId);
    }

    /// <summary>
    /// The attack this store must keep failing, a fact that stays green: whoever holds a stolen live refresh token sends
    /// it twice at once. One request rotates it, and its successor is saved only when that request commits; the other is
    /// the replay, which finds nothing live to revoke. The owner's copy of the token, presented once the successor is
    /// saved, must be a replay again and end that chain. A revocation that also marked the rotated token revoked would
    /// make that copy a plain refusal and let the stolen chain go on unseen, which is why a rotated token stays a replay
    /// (<c>docs/threat-model.md</c>, <i>A rotated token stays a replay trigger after a sign-out everywhere</i>).
    /// </summary>
    [Fact]
    public async Task A_rotated_token_whose_replay_found_nothing_live_is_a_replay_again_once_its_successor_is_saved()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var store = Services.GetRequiredService<IRefreshTokenStore>();
        Guid userId = await RegisterUserAsync("stolen-twice@test.dev", ct);

        DateTimeOffset expires = Now.AddDays(7);
        await store.StoreAsync(userId, "hash-t1", expires, ct);
        await CommitAsync(ct);

        // One request rotates t1, and its successor t2 waits for that request's commit…
        (await store.ConsumeAsync("hash-t1", ct)).ShouldBeSuccess().ShouldBe(userId);
        await store.StoreAsync(userId, "hash-t2", expires, ct);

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
}
