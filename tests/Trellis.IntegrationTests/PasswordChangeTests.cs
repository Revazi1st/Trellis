using System.Collections.Concurrent;
using System.Data.Common;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using Trellis.Application.Abstractions;
using Trellis.Application.Authorization;
using Trellis.Application.Features.Auth;
using Trellis.Persistence;
using Trellis.Persistence.Identity;
using Trellis.Persistence.Identity.SecondFactor;
using Trellis.SharedKernel.Domain;
using Trellis.SharedKernel.Results;
using Xunit;

namespace Trellis.IntegrationTests;

/// <summary>
/// <see cref="IIdentityService.ChangePasswordAsync"/> against the real Identity stack: the current password is
/// verified as at sign-in (lockout first, a wrong one counted, a right one resetting the count), the new one
/// passes Identity's rules or changes nothing, and the new password and the revocation of the user's refresh
/// tokens commit as one transaction or not at all. Each change runs in a scope of its own, as a request does.
/// </summary>
public sealed class PasswordChangeTests(DatabaseFixture database) : IntegrationTestBase(database)
{
    private const string Password = "Ch4nge-me-later!";
    private const string NewPassword = "N3w-and-better!";
    private const string WrongPassword = "not-the-password!";
    private const string ThirdPassword = "Th1rd-and-final!";

    /// <summary>Lockout's threshold (<c>AddPersistence</c>): the fifth wrong password in a row locks the account.</summary>
    private const int MaxFailedAccessAttempts = 5;

    private readonly LostCommitAcknowledgement _lostAcknowledgement = new();
    private readonly FailingTransactionStart _failingStart = new();
    private readonly RefusedCommit _refusedCommit = new();
    private readonly EventLog _events = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>
    /// The interceptors inert until a test arms one: then the next commit stands and its caller is told it timed out, the
    /// next transaction fails to start, before anything was written, or the next commit is refused, so the transaction
    /// rolls back. The security events of the change and of the store reach one log.
    /// </summary>
    protected override void ConfigureServices(IServiceCollection services)
    {
        services.ConfigureDbContext<AppDbContext>(options => options.AddInterceptors(_lostAcknowledgement, _failingStart, _refusedCommit));
        services.AddSingleton<ILogger<IdentityService>>(_events);
        services.AddSingleton<ILogger<RefreshTokenStore>>(_events);
    }

    [Fact]
    public async Task A_changed_password_signs_in_and_the_old_one_does_not()
    {
        (string email, Guid userId) = await RegisterUserAsync("changed");

        (await ChangeAsync(userId, Password, NewPassword)).ShouldBeSuccess().User.Id.ShouldBe(userId);

        (await SignInAsync(email, NewPassword)).ShouldBeSuccess().User.Id.ShouldBe(userId);
        (await SignInAsync(email, Password)).Error.ShouldBe(AuthErrors.InvalidCredentials);
    }

    [Fact]
    public async Task Changing_the_password_revokes_every_refresh_token_of_the_user_and_of_nobody_else()
    {
        (_, Guid userId) = await RegisterUserAsync("revoking");
        (_, Guid otherId) = await RegisterUserAsync("bystander");
        await StoreAsync(userId, "hash-laptop");
        await StoreAsync(userId, "hash-phone");
        await StoreAsync(otherId, "hash-other");

        (await ChangeAsync(userId, Password, NewPassword)).ShouldBeSuccess();

        // The pair the change hands its caller is stored after it, as the handler's unit of work does.
        await StoreAsync(userId, "hash-after");

        // Both of the user's tokens are dead, and presenting them is no replay: the pair stored afterwards rotates.
        (await ConsumeAsync("hash-laptop")).Error.ShouldBe(AuthErrors.InvalidRefreshToken);
        (await ConsumeAsync("hash-phone")).Error.ShouldBe(AuthErrors.InvalidRefreshToken);
        (await ConsumeAsync("hash-after")).ShouldBeSuccess().UserId.ShouldBe(userId);

        // Another user's session is not touched.
        (await ConsumeAsync("hash-other")).ShouldBeSuccess().UserId.ShouldBe(otherId);
    }

    /// <summary>
    /// The wrong passwords are sent one after the other, so each is counted: five in sequence lock the account.
    /// Sent at the same instant, several can be counted as one (each count Identity could not save is event 1105),
    /// and the per-user rate limit is what bounds such a burst (<c>AuthRateLimitTests</c>).
    /// </summary>
    [Fact]
    public async Task A_wrong_current_password_counts_toward_lockout_and_a_locked_account_is_refused_whatever_is_supplied()
    {
        (string email, Guid userId) = await RegisterUserAsync("lockout");
        await StoreAsync(userId, "hash-kept");

        for (int attempt = 1; attempt < MaxFailedAccessAttempts; attempt++)
        {
            (await ChangeAsync(userId, WrongPassword, NewPassword)).Error.ShouldBe(AuthErrors.CurrentPasswordIncorrect, $"attempt {attempt}");
        }

        (await ChangeAsync(userId, WrongPassword, NewPassword)).Error.ShouldBe(AuthErrors.AccountLockedOut);

        // Locked: the right current password is refused before it is checked, and changes nothing.
        (await ChangeAsync(userId, Password, NewPassword)).Error.ShouldBe(AuthErrors.AccountLockedOut);

        // Once the lockout has passed (ended here by hand), the old password is the one that signs in.
        await EndLockoutAsync(userId);
        (await SignInAsync(email, Password)).ShouldBeSuccess();
        (await SignInAsync(email, NewPassword)).Error.ShouldBe(AuthErrors.InvalidCredentials);

        // Neither the refusals nor the lockout touched the user's sessions.
        (await ConsumeAsync("hash-kept")).ShouldBeSuccess().UserId.ShouldBe(userId);
    }

    [Fact]
    public async Task A_successful_change_resets_the_failed_count()
    {
        (_, Guid userId) = await RegisterUserAsync("reset");

        for (int attempt = 1; attempt < MaxFailedAccessAttempts; attempt++)
        {
            (await ChangeAsync(userId, WrongPassword, NewPassword)).Error.ShouldBe(AuthErrors.CurrentPasswordIncorrect);
        }

        (await ChangeAsync(userId, Password, NewPassword)).ShouldBeSuccess();

        // The count restarted: four more wrong passwords stay "incorrect", not a lockout.
        for (int attempt = 1; attempt < MaxFailedAccessAttempts; attempt++)
        {
            (await ChangeAsync(userId, WrongPassword, Password)).Error.ShouldBe(AuthErrors.CurrentPasswordIncorrect, $"attempt {attempt}");
        }
    }

    [Fact]
    public async Task A_new_password_the_rules_refuse_changes_nothing_and_counts_nothing()
    {
        (string email, Guid userId) = await RegisterUserAsync("rules");

        // Lower case and a symbol, eight characters and more, but neither a digit nor an upper-case letter.
        Error refused = (await ChangeAsync(userId, Password, "no-digit-no-upper!")).Error.ShouldNotBeNull();

        refused.Code.ShouldBe(AuthErrors.PasswordRejected.Code);
        refused.Type.ShouldBe(ErrorType.Validation);
        refused.Description.ShouldBe("The password must contain a digit. The password must contain an upper-case letter.");

        // A refused new password is no wrong password: five of them in a row lock nothing.
        for (int attempt = 2; attempt <= MaxFailedAccessAttempts; attempt++)
        {
            (await ChangeAsync(userId, Password, "no-digit-no-upper!")).Error.ShouldNotBeNull().Code.ShouldBe(AuthErrors.PasswordRejected.Code, $"attempt {attempt}");
        }

        (await SignInAsync(email, Password)).ShouldBeSuccess();
    }

    [Fact]
    public async Task A_revocation_that_fails_takes_the_new_password_with_it()
    {
        (string email, Guid userId) = await RegisterUserAsync("atomic");
        await StoreAsync(userId, "hash-live");

        using (IServiceScope scope = CreateScope())
        {
            IServiceProvider services = scope.ServiceProvider;
            var identityService = new IdentityService(
                services.GetRequiredService<AppDbContext>(),
                services.GetRequiredService<UserManager<ApplicationUser>>(),
                services.GetRequiredService<RoleManager<IdentityRole<Guid>>>(),
                new RevokingThenFailingStore(services.GetRequiredService<IRefreshTokenStore>()),
                services.GetRequiredService<SecondFactorCollaborators>(),
                NullLogger<IdentityService>.Instance);

            await Should.ThrowAsync<InvalidOperationException>(() => identityService.ChangePasswordAsync(userId, Password, NewPassword, Ct));
        }

        // The password Identity saved and the revocation that ran went back together.
        (await SignInAsync(email, Password)).ShouldBeSuccess();
        (await SignInAsync(email, NewPassword)).Error.ShouldBe(AuthErrors.InvalidCredentials);
        (await ConsumeAsync("hash-live")).ShouldBeSuccess().UserId.ShouldBe(userId);
    }

    /// <summary>
    /// The cut-off runs inside the change's transaction, so it is the change that records it, after its commit: event
    /// 1114 beside 1109, with the epoch the change moved to. A change rolled back after its cut-off ran records none, and
    /// leaves the epoch where it was.
    /// </summary>
    [Fact]
    public async Task A_change_records_its_cut_off_after_its_commit_and_one_rolled_back_records_none()
    {
        (_, Guid userId) = await RegisterUserAsync("recorded");
        await StoreAsync(userId, "hash-live");
        int epoch = await EpochOfAsync(userId);

        using (IServiceScope scope = CreateScope())
        {
            IServiceProvider services = scope.ServiceProvider;
            var identityService = new IdentityService(
                services.GetRequiredService<AppDbContext>(),
                services.GetRequiredService<UserManager<ApplicationUser>>(),
                services.GetRequiredService<RoleManager<IdentityRole<Guid>>>(),
                new RevokingThenFailingStore(services.GetRequiredService<IRefreshTokenStore>()),
                services.GetRequiredService<SecondFactorCollaborators>(),
                _events);

            await Should.ThrowAsync<InvalidOperationException>(() => identityService.ChangePasswordAsync(userId, Password, NewPassword, Ct));
        }

        _events.Entries.ShouldNotContain(static e => e.EventId.Id == 1114, "a cut-off that was rolled back is no cut-off");
        (await EpochOfAsync(userId)).ShouldBe(epoch);

        (await ChangeAsync(userId, Password, NewPassword)).ShouldBeSuccess().SessionEpoch.ShouldBe(epoch + 1);

        EventLogEntry ended = _events.Entries.Where(static e => e.EventId is { Id: 1114, Name: "SessionsEnded" }).ShouldHaveSingleItem();
        ended.Level.ShouldBe(LogLevel.Information);
        ended.Message.ShouldContain("Sessions ended for user", Case.Sensitive);
        ended.Message.ShouldContain($"session epoch {epoch + 1}", Case.Sensitive);
        ended.Message.ShouldContain("revoked 1 refresh tokens", Case.Sensitive);
        _events.Entries.Where(static e => e.EventId is { Id: 1109, Name: "PasswordChanged" }).ShouldHaveSingleItem();
    }

    /// <summary>
    /// The rollback that comes after the cut-off has returned to the change, at the commit itself: the commit is refused,
    /// so the transaction rolls back. The change records neither its cut-off (1114) nor itself (1109), and leaves the
    /// epoch, the live token and the old password as they were.
    /// </summary>
    [Fact]
    public async Task A_change_whose_commit_is_refused_after_its_cut_off_records_none()
    {
        (string email, Guid userId) = await RegisterUserAsync("refused-commit");
        await StoreAsync(userId, "hash-live");
        int epoch = await EpochOfAsync(userId);

        _refusedCommit.Arm();
        await Should.ThrowAsync<InvalidOperationException>(() => ChangeAsync(userId, Password, NewPassword));

        _refusedCommit.Fired.ShouldBeTrue("the change reached its commit, after its cut-off ran");
        _events.Entries.ShouldNotContain(static e => e.EventId.Id == 1114, "a cut-off that was rolled back is no cut-off");
        _events.Entries.ShouldNotContain(static e => e.EventId.Id == 1109, "a change that was rolled back is no change");
        (await EpochOfAsync(userId)).ShouldBe(epoch);
        (await ConsumeAsync("hash-live")).ShouldBeSuccess().UserId.ShouldBe(userId);
        (await SignInAsync(email, Password)).ShouldBeSuccess();
    }

    [Fact]
    public async Task A_change_that_loses_to_a_concurrent_update_of_the_account_is_a_conflict_and_changes_nothing()
    {
        (string email, Guid userId) = await RegisterUserAsync("stale");

        Result<VerifiedUser> changed;
        using (IServiceScope scope = CreateScope())
        {
            IServiceProvider services = scope.ServiceProvider;
            var context = services.GetRequiredService<AppDbContext>();
            var identityService = new IdentityService(
                context,
                StaleAccountUserManager.From(services, CreateScope),
                services.GetRequiredService<RoleManager<IdentityRole<Guid>>>(),
                services.GetRequiredService<IRefreshTokenStore>(),
                services.GetRequiredService<SecondFactorCollaborators>(),
                NullLogger<IdentityService>.Instance);

            changed = await identityService.ChangePasswordAsync(userId, Password, NewPassword, Ct);

            // Nothing later in this scope can save the password Identity set on the tracked user before the save lost.
            context.ChangeTracker.Entries().ShouldNotContain(static entry => entry.State != EntityState.Unchanged && entry.State != EntityState.Detached);
        }

        changed.Error.ShouldBe(UnitOfWorkErrors.ConcurrencyConflict);
        (await SignInAsync(email, Password)).ShouldBeSuccess();
    }

    /// <summary>
    /// One row per kind of Identity refusal, by its codes (<c>|</c> between two). An expected code naming one of the
    /// declared errors means that very instance; <c>Auth.PasswordRejected</c> carries the sentences in its row. Every
    /// error is given a description of Identity's that no answer may carry.
    /// </summary>
    [Theory]
    [InlineData("PasswordMismatch", "Auth.CurrentPasswordIncorrect", null)]
    [InlineData("ConcurrencyFailure", "Concurrency.Conflict", null)]
    [InlineData("PasswordTooShort", "Auth.PasswordRejected", "The password must be at least 12 characters long.")]
    [InlineData("PasswordRequiresDigit|PasswordRequiresUpper|PasswordRequiresDigit", "Auth.PasswordRejected",
        "The password must contain a digit. The password must contain an upper-case letter.")]
    [InlineData("PasswordInBlocklist", "Auth.PasswordRejected", "The new password cannot be used.")]
    [InlineData("PasswordInBlocklist|PasswordRequiresDigit", "Auth.PasswordRejected",
        "The new password cannot be used. The password must contain a digit.")]
    [InlineData("InvalidUserName", "Auth.PasswordChangeFailed", null)]
    [InlineData("DefaultError", "Auth.PasswordChangeFailed", null)]
    [InlineData("", "Auth.PasswordChangeFailed", null)]
    public void A_refused_change_maps_to_one_error_per_kind(string codes, string expectedCode, string? expectedDescription)
    {
        IdentityError[] errors = [.. codes.Split('|', StringSplitOptions.RemoveEmptyEntries)
            .Select(static code => new IdentityError { Code = code, Description = $"identity-says-{code}" })];

        Error error = PasswordChangeErrors.From(IdentityResult.Failed(errors), new PasswordOptions { RequiredLength = 12 });

        if (expectedDescription is null)
        {
            // The declared instance itself: the service tells a wrong password from the rest by reference.
            error.ShouldBeSameAs(Declared(expectedCode));
        }
        else
        {
            error.ShouldBe(AuthErrors.PasswordRejected with { Description = expectedDescription });
        }

        error.Description.ShouldNotContain("identity-says", Case.Sensitive);
    }

    /// <summary>
    /// The case the execution strategy's retry would get wrong on its own: the commit stood and its acknowledgement
    /// was lost, so the retried attempt finds the new password in force and the current one wrong. It counts nothing,
    /// revokes again and answers the success the change was, so the caller is not told a false "incorrect". The token
    /// stored between the commit and the retry is what shows the second revocation: the first one never saw it. The
    /// retried attempt moves the cut-off a second time, and the pair the change answers is issued at that epoch.
    /// </summary>
    [Fact]
    public async Task A_change_whose_commit_was_not_acknowledged_is_answered_as_the_success_it_was_and_counts_nothing()
    {
        (string email, Guid userId) = await RegisterUserAsync("retried");
        await StoreAsync(userId, "hash-before");
        int epoch = await EpochOfAsync(userId);

        _lostAcknowledgement.Arm(beforeTheFault: () => StoreAsync(userId, "hash-between"));
        Result<VerifiedUser> changed = await ChangeAsync(userId, Password, NewPassword);

        _lostAcknowledgement.Fired.ShouldBeTrue("the commit's acknowledgement was lost once, so the strategy retried");
        VerifiedUser verified = changed.ShouldBeSuccess();
        verified.User.Id.ShouldBe(userId);
        verified.SessionEpoch.ShouldBe(epoch + 2, "each attempt that reached its commit moved the cut-off");
        verified.SessionEpoch.ShouldBe(await EpochOfAsync(userId));
        (await AccessFailedCountAsync(userId)).ShouldBe(0);
        (await ConsumeAsync("hash-before")).Error.ShouldBe(AuthErrors.InvalidRefreshToken);
        (await ConsumeAsync("hash-between")).Error.ShouldBe(
            AuthErrors.InvalidRefreshToken, "the retried attempt revokes again, so a token stored after the first commit is dead too");
        (await SignInAsync(email, NewPassword)).ShouldBeSuccess();
    }

    /// <summary>
    /// The other arm of the retried attempt: a fault before anything was written (the transaction failed to start)
    /// makes the strategy retry, and the retried attempt is no lost commit. A wrong current password is refused and
    /// counted once, as on a first attempt, and the account and its sessions are as they were.
    /// </summary>
    [Fact]
    public async Task A_retried_attempt_with_a_wrong_current_password_is_still_refused_and_counted_once()
    {
        (string email, Guid userId) = await RegisterUserAsync("retried-wrong");
        await StoreAsync(userId, "hash-kept");

        _failingStart.Arm();
        Result<VerifiedUser> changed = await ChangeAsync(userId, WrongPassword, NewPassword);

        _failingStart.Fired.ShouldBeTrue("the first attempt's transaction failed to start, so the strategy retried");
        changed.Error.ShouldBe(AuthErrors.CurrentPasswordIncorrect);
        (await AccessFailedCountAsync(userId)).ShouldBe(1);
        (await ConsumeAsync("hash-kept")).ShouldBeSuccess().UserId.ShouldBe(userId);
        (await SignInAsync(email, Password)).ShouldBeSuccess();
    }

    /// <summary>
    /// What the commit marker is for: a retry that follows a fault before any commit is a first attempt again, also
    /// when the new password sent is the one in force. Taken for an earlier attempt's own change it would be answered
    /// as a success, for a caller who sent a wrong current password.
    /// </summary>
    [Fact]
    public async Task A_retry_after_a_fault_before_any_commit_is_refused_although_the_new_password_is_the_one_in_force()
    {
        (string email, Guid userId) = await RegisterUserAsync("retried-in-force");
        await StoreAsync(userId, "hash-kept");

        _failingStart.Arm();
        Result<VerifiedUser> changed = await ChangeAsync(userId, WrongPassword, Password);

        _failingStart.Fired.ShouldBeTrue("the first attempt's transaction failed to start, so the strategy retried");
        changed.IsFailure.ShouldBeTrue("no attempt of this call reached a commit, so the wrong current password is a wrong one");
        changed.Error.ShouldBe(AuthErrors.CurrentPasswordIncorrect);
        (await AccessFailedCountAsync(userId)).ShouldBe(1);
        (await ConsumeAsync("hash-kept")).ShouldBeSuccess().UserId.ShouldBe(userId);
        (await SignInAsync(email, Password)).ShouldBeSuccess();
    }

    /// <summary>
    /// What the check of the new password is for: after a lost acknowledgement the retried attempt answers the
    /// success only while the password it set is still the one in force. Here another change came between the
    /// commit and the retry, so the retried attempt's current password is simply wrong, and it is told so.
    /// </summary>
    [Fact]
    public async Task A_retry_after_a_commit_that_another_change_has_since_replaced_is_refused()
    {
        (string email, Guid userId) = await RegisterUserAsync("retried-replaced");

        _lostAcknowledgement.Arm(beforeTheFault: async () => (await ChangeAsync(userId, NewPassword, ThirdPassword)).ShouldBeSuccess());
        Result<VerifiedUser> changed = await ChangeAsync(userId, Password, NewPassword);

        _lostAcknowledgement.Fired.ShouldBeTrue("the commit's acknowledgement was lost once, so the strategy retried");
        changed.IsFailure.ShouldBeTrue("the password this call set is no longer the one in force, so its retry is no lost success");
        changed.Error.ShouldBe(AuthErrors.CurrentPasswordIncorrect);
        (await SignInAsync(email, ThirdPassword)).ShouldBeSuccess();
    }

    private static Error Declared(string code) => code switch
    {
        "Auth.CurrentPasswordIncorrect" => AuthErrors.CurrentPasswordIncorrect,
        "Concurrency.Conflict" => UnitOfWorkErrors.ConcurrencyConflict,
        "Auth.PasswordChangeFailed" => AuthErrors.PasswordChangeFailed,
        _ => throw new ArgumentOutOfRangeException(nameof(code), code, "not a declared error of a password change"),
    };

    /// <summary>Respawn wipes AspNetRoles between tests; registration needs the Member role to exist.</summary>
    private async Task<(string Email, Guid UserId)> RegisterUserAsync(string name)
    {
        var roleManager = Services.GetRequiredService<RoleManager<IdentityRole<Guid>>>();
        if (await roleManager.FindByNameAsync(Roles.Member) is null)
        {
            IdentitySeed.EnsureSucceeded(
                await roleManager.CreateAsync(new IdentityRole<Guid>(Roles.Member) { Id = Guid.CreateVersion7() }),
                $"Creating role '{Roles.Member}'");
        }

        string email = $"{name}@password-change.test";
        Guid userId = (await Services.GetRequiredService<IIdentityService>().RegisterAsync(email, Password, Ct)).ShouldBeSuccess();
        return (email, userId);
    }

    private async Task<Result<VerifiedUser>> ChangeAsync(Guid userId, string current, string next)
    {
        using IServiceScope scope = CreateScope();
        return await scope.ServiceProvider.GetRequiredService<IIdentityService>().ChangePasswordAsync(userId, current, next, Ct);
    }

    private async Task<Result<VerifiedUser>> SignInAsync(string email, string password)
    {
        using IServiceScope scope = CreateScope();
        return await scope.ServiceProvider.GetRequiredService<IIdentityService>().ValidateCredentialsAsync(email, password, null, Ct);
    }

    /// <summary>A token stored and committed, as a sign-in's unit of work leaves it: at the account's epoch as read now.</summary>
    private async Task StoreAsync(Guid userId, string tokenHash)
    {
        var origin = new SessionOrigin(await EpochOfAsync(userId), Now, AuthenticationMethods.Password);
        using IServiceScope scope = CreateScope();
        await scope.ServiceProvider.GetRequiredService<IRefreshTokenStore>().StoreAsync(userId, tokenHash, Now.AddDays(7), origin, Ct);
        (await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync(Ct)).ShouldBeSuccess();
    }

    private async Task<Result<ConsumedRefreshToken>> ConsumeAsync(string tokenHash)
    {
        using IServiceScope scope = CreateScope();
        return await scope.ServiceProvider.GetRequiredService<IRefreshTokenStore>().ConsumeAsync(tokenHash, Ct);
    }

    /// <summary>The account's session epoch as the database holds it, by projection.</summary>
    private async Task<int> EpochOfAsync(Guid userId)
    {
        using IServiceScope scope = CreateScope();
        return await scope.ServiceProvider.GetRequiredService<AppDbContext>().Set<ApplicationUser>()
            .Where(u => u.Id == userId).Select(static u => u.SessionEpoch).SingleAsync(Ct);
    }

    private async Task EndLockoutAsync(Guid userId)
    {
        using IServiceScope scope = CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        ApplicationUser user = (await users.FindByIdAsync(userId.ToString())).ShouldNotBeNull();
        IdentitySeed.EnsureSucceeded(await users.SetLockoutEndDateAsync(user, null), "Ending the lockout");
    }

    private async Task<int> AccessFailedCountAsync(Guid userId)
    {
        using IServiceScope scope = CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        return await users.GetAccessFailedCountAsync((await users.FindByIdAsync(userId.ToString())).ShouldNotBeNull());
    }

    /// <summary>The real store, except that a cut-off runs and then fails: a fault between the password and the commit.</summary>
    private sealed class RevokingThenFailingStore(IRefreshTokenStore inner) : IRefreshTokenStore
    {
        public Task StoreAsync(Guid userId, string tokenHash, DateTimeOffset expiresAtUtc, SessionOrigin origin, CancellationToken cancellationToken)
            => inner.StoreAsync(userId, tokenHash, expiresAtUtc, origin, cancellationToken);

        public Task<Result<ConsumedRefreshToken>> ConsumeAsync(string tokenHash, CancellationToken cancellationToken)
            => inner.ConsumeAsync(tokenHash, cancellationToken);

        public Task RevokeAsync(string tokenHash, CancellationToken cancellationToken)
            => inner.RevokeAsync(tokenHash, cancellationToken);

        public async Task<SessionCutOff> RevokeAllAsync(Guid userId, CancellationToken cancellationToken)
        {
            _ = await inner.RevokeAllAsync(userId, cancellationToken);   // what it answered never reaches anyone: the fault follows
            throw new InvalidOperationException("Simulated: the revocation ran and the request failed before its commit.");
        }

        public async Task<SessionCutOff> RevokeAllInTransactionAsync(Guid userId, CancellationToken cancellationToken)
        {
            _ = await inner.RevokeAllInTransactionAsync(userId, cancellationToken);   // as above
            throw new InvalidOperationException("Simulated: the revocation ran and the request failed before its commit.");
        }
    }

    private sealed record EventLogEntry(LogLevel Level, EventId EventId, string Message);

    /// <summary>The security events the change and the store write, in the order written.</summary>
    private sealed class EventLog : ILogger<IdentityService>, ILogger<RefreshTokenStore>
    {
        private readonly ConcurrentQueue<EventLogEntry> _entries = new();

        public IReadOnlyList<EventLogEntry> Entries => [.. _entries];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull
            => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => _entries.Enqueue(new EventLogEntry(logLevel, eventId, formatter(state, exception)));
    }

    /// <summary>
    /// The real UserManager, except that loading the user also counts a wrong password for it in another scope, as a
    /// sign-in at the same moment would: the row's concurrency stamp is then no longer the one this scope loaded.
    /// </summary>
    private sealed class StaleAccountUserManager(
        Func<IServiceScope> createScope,
        IUserStore<ApplicationUser> store,
        IOptions<IdentityOptions> options,
        IPasswordHasher<ApplicationUser> passwordHasher,
        IEnumerable<IUserValidator<ApplicationUser>> userValidators,
        IEnumerable<IPasswordValidator<ApplicationUser>> passwordValidators,
        ILookupNormalizer keyNormalizer,
        IdentityErrorDescriber errors,
        IServiceProvider services)
        : UserManager<ApplicationUser>(store, options, passwordHasher, userValidators, passwordValidators, keyNormalizer, errors, services, NullLogger<UserManager<ApplicationUser>>.Instance)
    {
        public static StaleAccountUserManager From(IServiceProvider services, Func<IServiceScope> createScope)
            => new(
                createScope,
                services.GetRequiredService<IUserStore<ApplicationUser>>(),
                services.GetRequiredService<IOptions<IdentityOptions>>(),
                services.GetRequiredService<IPasswordHasher<ApplicationUser>>(),
                services.GetServices<IUserValidator<ApplicationUser>>(),
                services.GetServices<IPasswordValidator<ApplicationUser>>(),
                services.GetRequiredService<ILookupNormalizer>(),
                services.GetRequiredService<IdentityErrorDescriber>(),
                services);

        public override async Task<ApplicationUser?> FindByIdAsync(string userId)
        {
            ApplicationUser? loaded = await base.FindByIdAsync(userId);

            using IServiceScope other = createScope();
            var users = other.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            ApplicationUser concurrent = (await users.FindByIdAsync(userId)).ShouldNotBeNull();
            IdentitySeed.EnsureSucceeded(await users.AccessFailedAsync(concurrent), "Counting a concurrent wrong password");

            return loaded;
        }
    }

    /// <summary>
    /// Lets the next commit stand and then throws the fault the retrying strategy takes for a transient one, the way a
    /// connection that dropped after the server committed would: the commit's acknowledgement is lost.
    /// </summary>
    private sealed class LostCommitAcknowledgement : DbTransactionInterceptor
    {
        private int _armed;
        private int _fired;
        private Func<Task>? _beforeTheFault;

        public bool Fired => Volatile.Read(ref _fired) == 1;

        /// <param name="beforeTheFault">Run once the commit stood and before its caller hears the fault: what happens in between.</param>
        public void Arm(Func<Task>? beforeTheFault = null)
        {
            _beforeTheFault = beforeTheFault;
            Volatile.Write(ref _armed, 1);
        }

        public override async Task TransactionCommittedAsync(
            DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default)
        {
            if (Interlocked.Exchange(ref _armed, 0) == 1)
            {
                Volatile.Write(ref _fired, 1);
                if (_beforeTheFault is { } inBetween)
                {
                    // Disarmed already, so a commit this makes passes through.
                    await inBetween();
                }

                throw new TimeoutException("Simulated: the commit's acknowledgement was lost.");
            }

            await base.TransactionCommittedAsync(transaction, eventData, cancellationToken);
        }
    }

    /// <summary>
    /// Refuses the next commit with a fault no strategy retries, so the transaction rolls back when it is disposed: a
    /// rollback that comes after everything before the commit has run.
    /// </summary>
    private sealed class RefusedCommit : DbTransactionInterceptor
    {
        private int _armed;
        private int _fired;

        public bool Fired => Volatile.Read(ref _fired) == 1;

        public void Arm() => Volatile.Write(ref _armed, 1);

        public override ValueTask<InterceptionResult> TransactionCommittingAsync(
            DbTransaction transaction, TransactionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
        {
            if (Interlocked.Exchange(ref _armed, 0) == 1)
            {
                Volatile.Write(ref _fired, 1);
                throw new InvalidOperationException("Simulated: the commit was refused.");
            }

            return base.TransactionCommittingAsync(transaction, eventData, result, cancellationToken);
        }
    }

    /// <summary>
    /// Fails the next transaction's start with the fault the retrying strategy takes for a transient one: the attempt
    /// ends before anything was written, so the strategy's retry is not the retry of a commit.
    /// </summary>
    private sealed class FailingTransactionStart : DbTransactionInterceptor
    {
        private int _armed;
        private int _fired;

        public bool Fired => Volatile.Read(ref _fired) == 1;

        public void Arm() => Volatile.Write(ref _armed, 1);

        public override ValueTask<InterceptionResult<DbTransaction>> TransactionStartingAsync(
            DbConnection connection, TransactionStartingEventData eventData, InterceptionResult<DbTransaction> result,
            CancellationToken cancellationToken = default)
        {
            if (Interlocked.Exchange(ref _armed, 0) == 1)
            {
                Volatile.Write(ref _fired, 1);
                throw new TimeoutException("Simulated: the transaction could not be started.");
            }

            return base.TransactionStartingAsync(connection, eventData, result, cancellationToken);
        }
    }
}
