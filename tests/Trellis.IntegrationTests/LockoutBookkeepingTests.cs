using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using Trellis.Application.Abstractions;
using Trellis.Application.Features.Auth;
using Trellis.Persistence;
using Trellis.Persistence.Identity;
using Trellis.Persistence.Identity.SecondFactor;
using Trellis.SharedKernel.Domain;
using Trellis.SharedKernel.Results;
using Xunit;

namespace Trellis.IntegrationTests;

/// <summary>
/// The lockout counter's two writes report failure as an <see cref="IdentityResult"/>, and neither is
/// discarded: a wrong password Identity could not count is security event 1105, a count it could not reset
/// after a right one is 1106 — both at Warning, neither changing what the caller is told. Sign-in and a
/// password change write them alike. A password change Identity refuses to save is 1112, at Warning too.
/// </summary>
public sealed class LockoutBookkeepingTests(DatabaseFixture database) : IntegrationTestBase(database)
{
    private const string Email = "bookkeeping@lockout.test";
    private const string Password = "L0ckout-books!";
    private const string NewPassword = "N3w-lockout-books!";

    [Fact]
    public async Task A_failed_sign_in_identity_cannot_count_is_still_a_401_and_logs_event_1105()
    {
        await RegisterAsync();
        var log = new CapturingLogger();

        Result<VerifiedUser> signedIn = await SignInAsync(log, "wrong-password");

        signedIn.Error.ShouldBe(AuthErrors.InvalidCredentials);
        CapturedEntry entry = log.Entries.Where(static e => e.EventId.Id == 1105).ShouldHaveSingleItem();
        entry.Level.ShouldBe(LogLevel.Warning);
        entry.Message.ShouldContain(nameof(IdentityErrorDescriber.ConcurrencyFailure));
        entry.Message.ShouldNotContain(Email);
    }

    [Fact]
    public async Task A_count_identity_cannot_reset_leaves_the_sign_in_standing_and_logs_event_1106()
    {
        await RegisterAsync();
        var log = new CapturingLogger();

        Result<VerifiedUser> signedIn = await SignInAsync(log, Password);

        signedIn.ShouldBeSuccess();
        CapturedEntry entry = log.Entries.Where(static e => e.EventId.Id == 1106).ShouldHaveSingleItem();
        entry.Level.ShouldBe(LogLevel.Warning);
        entry.Message.ShouldContain(nameof(IdentityErrorDescriber.ConcurrencyFailure));
    }

    [Fact]
    public async Task A_wrong_current_password_identity_cannot_count_is_still_a_400_and_logs_event_1105()
    {
        await RegisterAsync();
        var log = new CapturingLogger();

        Result<VerifiedUser> changed = await ChangePasswordAsync(log, "wrong-password");

        changed.Error.ShouldBe(AuthErrors.CurrentPasswordIncorrect);
        changed.Error.ShouldNotBeNull().Type.ShouldBe(ErrorType.Validation);
        CapturedEntry entry = log.Entries.Where(static e => e.EventId.Id == 1105).ShouldHaveSingleItem();
        entry.Level.ShouldBe(LogLevel.Warning);
        entry.Message.ShouldContain(nameof(IdentityErrorDescriber.ConcurrencyFailure));
    }

    [Fact]
    public async Task A_count_identity_cannot_reset_leaves_the_change_standing_and_logs_event_1106()
    {
        Guid userId = await RegisterAsync();
        await StoreSignedInTokenAsync(userId, "hash-bookkeeping");
        var log = new CapturingLogger();

        Result<VerifiedUser> changed = await ChangePasswordAsync(log, Password);

        changed.ShouldBeSuccess().User.Id.ShouldBe(userId);
        CapturedEntry entry = log.Entries.Where(static e => e.EventId.Id == 1106).ShouldHaveSingleItem();
        entry.Level.ShouldBe(LogLevel.Warning);
        entry.Message.ShouldContain(nameof(IdentityErrorDescriber.ConcurrencyFailure));

        // The change stands: the new password signs in, and the user's token was revoked with it.
        using IServiceScope scope = CreateScope();
        (await scope.ServiceProvider.GetRequiredService<IIdentityService>()
            .ValidateCredentialsAsync(Email, NewPassword, null, TestContext.Current.CancellationToken)).ShouldBeSuccess();
        (await scope.ServiceProvider.GetRequiredService<IRefreshTokenStore>()
            .ConsumeAsync("hash-bookkeeping", TestContext.Current.CancellationToken)).Error.ShouldBe(AuthErrors.InvalidRefreshToken);
    }

    [Fact]
    public async Task A_change_identity_refuses_to_save_is_a_500_that_changes_nothing_and_logs_event_1112_with_codes_only()
    {
        Guid userId = await RegisterAsync();
        await StoreSignedInTokenAsync(userId, "hash-unsaved");
        var log = new CapturingLogger();

        Result<VerifiedUser> changed;
        using (IServiceScope scope = CreateScope())
        {
            changed = await new IdentityService(
                    scope.ServiceProvider.GetRequiredService<AppDbContext>(),
                    UpdateRefusingUserManager.From(scope.ServiceProvider),
                    scope.ServiceProvider.GetRequiredService<RoleManager<IdentityRole<Guid>>>(),
                    scope.ServiceProvider.GetRequiredService<IRefreshTokenStore>(),
                    scope.ServiceProvider.GetRequiredService<SecondFactorCollaborators>(),
                    log)
                .ChangePasswordAsync(userId, Password, NewPassword, TestContext.Current.CancellationToken);
        }

        changed.Error.ShouldBeSameAs(AuthErrors.PasswordChangeFailed);
        CapturedEntry entry = log.Entries.Where(static e => e.EventId.Id == 1112).ShouldHaveSingleItem();
        entry.Level.ShouldBe(LogLevel.Warning);
        entry.Message.ShouldContain(nameof(IdentityErrorDescriber.InvalidUserName));
        entry.Message.ShouldNotContain(UpdateRefusingUserManager.Description);

        // Nothing changed: the old password signs in, and the user's token is live.
        using IServiceScope after = CreateScope();
        (await after.ServiceProvider.GetRequiredService<IIdentityService>()
            .ValidateCredentialsAsync(Email, Password, null, TestContext.Current.CancellationToken)).ShouldBeSuccess();
        (await after.ServiceProvider.GetRequiredService<IRefreshTokenStore>()
            .ConsumeAsync("hash-unsaved", TestContext.Current.CancellationToken)).ShouldBeSuccess().UserId.ShouldBe(userId);
    }

    private async Task<Guid> RegisterAsync()
    {
        await IdentitySeed.EnsureRolesAndPermissionsAsync(Services.GetRequiredService<RoleManager<IdentityRole<Guid>>>());
        return (await Services.GetRequiredService<IIdentityService>().RegisterAsync(Email, Password, TestContext.Current.CancellationToken))
            .ShouldBeSuccess();
    }

    /// <summary>A sign-in's token, stored and committed at the account's session epoch as read now.</summary>
    private async Task StoreSignedInTokenAsync(Guid userId, string tokenHash)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        int epoch = await Services.GetRequiredService<AppDbContext>().Set<ApplicationUser>()
            .Where(u => u.Id == userId).Select(static u => u.SessionEpoch).SingleAsync(ct);
        await Services.GetRequiredService<IRefreshTokenStore>()
            .StoreAsync(userId, tokenHash, Now.AddDays(7), new SessionOrigin(epoch, Now, AuthenticationMethods.Password), ct);
        (await Services.GetRequiredService<IUnitOfWork>().CommitAsync(ct)).ShouldBeSuccess();
    }

    private async Task<Result<VerifiedUser>> SignInAsync(ILogger<IdentityService> logger, string password)
    {
        using IServiceScope scope = CreateScope();
        return await CountRefusingService(scope.ServiceProvider, logger)
            .ValidateCredentialsAsync(Email, password, null, TestContext.Current.CancellationToken);
    }

    private async Task<Result<VerifiedUser>> ChangePasswordAsync(ILogger<IdentityService> logger, string currentPassword)
    {
        using IServiceScope scope = CreateScope();
        Guid userId = (await scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>().FindByEmailAsync(Email)).ShouldNotBeNull().Id;
        return await CountRefusingService(scope.ServiceProvider, logger)
            .ChangePasswordAsync(userId, currentPassword, NewPassword, TestContext.Current.CancellationToken);
    }

    private static IdentityService CountRefusingService(IServiceProvider services, ILogger<IdentityService> logger)
        => new(
            services.GetRequiredService<AppDbContext>(),
            CountRefusingUserManager.From(services),
            services.GetRequiredService<RoleManager<IdentityRole<Guid>>>(),
            services.GetRequiredService<IRefreshTokenStore>(),
            services.GetRequiredService<SecondFactorCollaborators>(),
            logger);

    private sealed record CapturedEntry(LogLevel Level, EventId EventId, string Message);

    private sealed class CapturingLogger : ILogger<IdentityService>
    {
        public List<CapturedEntry> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull
            => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Entries.Add(new CapturedEntry(logLevel, eventId, formatter(state, exception)));
    }

    /// <summary>The real UserManager except that both lockout-counter writes report a concurrency failure, as a lost update would.</summary>
    private sealed class CountRefusingUserManager(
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
        public static CountRefusingUserManager From(IServiceProvider services)
            => new(
                services.GetRequiredService<IUserStore<ApplicationUser>>(),
                services.GetRequiredService<IOptions<IdentityOptions>>(),
                services.GetRequiredService<IPasswordHasher<ApplicationUser>>(),
                services.GetServices<IUserValidator<ApplicationUser>>(),
                services.GetServices<IPasswordValidator<ApplicationUser>>(),
                services.GetRequiredService<ILookupNormalizer>(),
                services.GetRequiredService<IdentityErrorDescriber>(),
                services);

        public override Task<IdentityResult> AccessFailedAsync(ApplicationUser user) => Refused();

        public override Task<IdentityResult> ResetAccessFailedCountAsync(ApplicationUser user) => Refused();

        private Task<IdentityResult> Refused() => Task.FromResult(IdentityResult.Failed(ErrorDescriber.ConcurrencyFailure()));
    }

    /// <summary>
    /// The real UserManager except that a password change is refused by the update itself (one of the account's own
    /// validators), with a description of Identity's that no log line may carry.
    /// </summary>
    private sealed class UpdateRefusingUserManager(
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
        public const string Description = "identity-says-the-user-name-is-invalid";

        public static UpdateRefusingUserManager From(IServiceProvider services)
            => new(
                services.GetRequiredService<IUserStore<ApplicationUser>>(),
                services.GetRequiredService<IOptions<IdentityOptions>>(),
                services.GetRequiredService<IPasswordHasher<ApplicationUser>>(),
                services.GetServices<IUserValidator<ApplicationUser>>(),
                services.GetServices<IPasswordValidator<ApplicationUser>>(),
                services.GetRequiredService<ILookupNormalizer>(),
                services.GetRequiredService<IdentityErrorDescriber>(),
                services);

        public override Task<IdentityResult> ChangePasswordAsync(ApplicationUser user, string currentPassword, string newPassword)
            => Task.FromResult(IdentityResult.Failed(new IdentityError { Code = nameof(IdentityErrorDescriber.InvalidUserName), Description = Description }));
    }
}
