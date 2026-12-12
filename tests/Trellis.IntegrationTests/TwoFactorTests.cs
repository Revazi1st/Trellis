using System.Collections.Concurrent;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Shouldly;
using Trellis.Application.Abstractions;
using Trellis.Persistence;
using Trellis.Persistence.Identity;
using Trellis.Persistence.Identity.SecondFactor;
using Trellis.SharedKernel.Domain;
using Trellis.SharedKernel.Results;
using Trellis.TestSupport.Totp;
using Xunit;

namespace Trellis.IntegrationTests;

/// <summary>
/// The authenticator and the recovery codes against the real Identity stack and database (ADR-0034's amendment on the
/// authenticator; spec 3.2, 9.6.8 and 9.10). Two protection keys are bound as the API binds them, through
/// <c>AddSecondFactor</c>, both built at run time: the first protects, the second only reads. Codes come from the
/// test-side authenticator over this class's clock, which a fact moves a step forward before each code it needs, so
/// every code is the current step's. Each request runs in a scope of its own, as a request does. The facts that act
/// on the verifier or the store themselves, not on the service, are in this file; the service's are in the others.
/// </summary>
public sealed partial class TwoFactorTests(DatabaseFixture database) : IntegrationTestBase(database)
{
    private const string Password = "Tw0-factor-tests!";
    private const string NewPassword = "N3w-two-factor!";
    private const string WrongPassword = "not-the-password!";

    /// <summary>Lockout's threshold (<c>AddPersistence</c>): the fifth failed attempt in a row locks the account.</summary>
    private const int MaxFailedAccessAttempts = 5;

    private static readonly string FirstKey = string.Concat("integration-two-factor-first-", new string('p', 16));
    private static readonly string OlderKey = string.Concat("integration-two-factor-older-", new string('q', 16));

    private readonly HeldReads _held = new();
    private readonly HeldTransactionStart _heldTransaction = new();
    private readonly LostCommitAcknowledgement _lostAcknowledgement = new();
    private readonly CommitThatDoesNotStand _commitDoesNotStand = new();
    private readonly EventLog _events = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    protected override void ConfigureServices(IServiceCollection services)
    {
        services.AddSecondFactor(SecondFactorConfiguration(FirstKey, OlderKey));
        services.ConfigureDbContext<AppDbContext>(options => options.AddInterceptors(_held, _heldTransaction, _lostAcknowledgement, _commitDoesNotStand));
        services.AddSingleton<ILogger<IdentityService>>(_events);
        services.AddSingleton<ILogger<RefreshTokenStore>>(_events);
    }

    // T3 (9.6.8): at the verifier, where the step is accepted. Through the service the strike decides first (9.6.3).
    [Fact]
    public async Task Two_submissions_of_one_code_at_once_accept_one()
    {
        (Guid userId, string key) = await EnrolledDirectlyAsync("t3");
        string code = TestTotp.CodeAt(key, TestTotp.StepOf(Time.GetUtcNow()));
        _held.Arm(nameof(TotpAuthenticator) + "s", parties: 2);

        TotpOutcome[] outcomes = await Task.WhenAll(VerifyInOwnScopeAsync(userId, code), VerifyInOwnScopeAsync(userId, code));

        _held.Arrived.ShouldBe(2);
        outcomes.Count(static o => o == TotpOutcome.Accepted).ShouldBe(1);
        outcomes.Count(static o => o == TotpOutcome.Replayed).ShouldBe(1);
        (await LastAcceptedStepAsync(userId)).ShouldBe(TestTotp.StepOf(Time.GetUtcNow()));
    }

    // T5 (9.6.8): at the redemption's own member.
    [Fact]
    public async Task Two_redemptions_at_once_redeem_one()
    {
        (Guid userId, _) = await EnrolledDirectlyAsync("t5");
        IReadOnlyList<string> codes;
        using (IServiceScope scope = CreateScope())
        {
            codes = await scope.ServiceProvider.GetRequiredService<RecoveryCodeStore>().ReplaceAsync(userId, Ct);
        }

        _held.Arm(nameof(RecoveryCode) + "s", parties: 2);

        bool[] redeemed = await Task.WhenAll(RedeemInOwnScopeAsync(userId, codes[0]), RedeemInOwnScopeAsync(userId, codes[0]));

        redeemed.Count(static r => r).ShouldBe(1);
        (await RecoveryCodeRowsAsync(userId)).ShouldBe(RecoveryCodes.Count - 1);
    }

    private async Task<TotpOutcome> VerifyInOwnScopeAsync(Guid userId, string code)
    {
        await Task.Yield();
        using IServiceScope scope = CreateScope();
        var verifier = scope.ServiceProvider.GetRequiredService<TotpVerifier>();
        StoredAuthenticator authenticator = (await verifier.OpenAsync(userId, pending: false, Ct)).ShouldNotBeNull();
        return await verifier.CheckAsync(authenticator, code, Ct);
    }

    private async Task<bool> RedeemInOwnScopeAsync(Guid userId, string code)
    {
        await Task.Yield();
        using IServiceScope scope = CreateScope();
        return await scope.ServiceProvider.GetRequiredService<RecoveryCodeStore>().RedeemAsync(userId, code, Ct);
    }

    /// <summary>
    /// A registered account with a confirmed authenticator written straight to its row, for the facts that act on the
    /// verifier or the store rather than on the service. Answers the key in base32, as setup would.
    /// </summary>
    private async Task<(Guid UserId, string Key)> EnrolledDirectlyAsync(string name)
    {
        (_, Guid userId) = await RegisterAsync(name);
        byte[] seed = RandomNumberGenerator.GetBytes(20);
        using IServiceScope scope = CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        context.Set<TotpAuthenticator>().Add(new TotpAuthenticator
        {
            UserId = userId,
            ProtectedSecret = scope.ServiceProvider.GetRequiredService<SecondFactorProtector>().Protect(userId, seed),
            ConfirmedAtUtc = Time.GetUtcNow(),
            CreatedAtUtc = Time.GetUtcNow(),
        });
        await context.SaveChangesAsync(Ct);
        return (userId, Base32.Encode(seed));
    }

    // ---- The service, as a request reaches it -------------------------------------------------------------------

    /// <summary>An account enrolled through the service: setup, then a confirmation with the current step's code.</summary>
    private async Task<Enrolled> EnrolAsync(string name)
    {
        (string email, Guid userId) = await RegisterAsync(name);
        TwoFactorSetup setup = await SetUpAsync(userId);
        var app = new TestTotp(setup.SharedKey, Time);
        TwoFactorEnrolment enrolment = (await ConfirmAsync(userId, app.NextCode(), Password)).ShouldBeSuccess();
        return new Enrolled(email, userId, setup.SharedKey, app, enrolment.RecoveryCodes);
    }

    private async Task<(string Email, Guid UserId)> RegisterAsync(string name)
    {
        await IdentitySeed.EnsureRolesAndPermissionsAsync(Services.GetRequiredService<RoleManager<IdentityRole<Guid>>>());
        string email = $"{name}@two-factor.test";
        using IServiceScope scope = CreateScope();
        Guid userId = (await scope.ServiceProvider.GetRequiredService<IIdentityService>().RegisterAsync(email, Password, Ct)).ShouldBeSuccess();
        return (email, userId);
    }

    /// <summary>Setup as its command runs it: the port, then the command's unit of work, which saves a first pending row.</summary>
    private async Task<TwoFactorSetup> SetUpAsync(Guid userId)
    {
        using IServiceScope scope = CreateScope();
        TwoFactorSetup setup = (await scope.ServiceProvider.GetRequiredService<IIdentityService>().SetUpTwoFactorAsync(userId, Ct)).ShouldBeSuccess();
        (await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync(Ct)).ShouldBeSuccess();
        return setup;
    }

    private async Task<Result<TwoFactorEnrolment>> ConfirmAsync(Guid userId, string code, string password)
    {
        using IServiceScope scope = CreateScope();
        return await scope.ServiceProvider.GetRequiredService<IIdentityService>().ConfirmTwoFactorAsync(userId, code, password, Ct);
    }

    private async Task<Result<VerifiedUser>> SignInAsync(string email, string password, SecondFactorProof? proof = null)
    {
        using IServiceScope scope = CreateScope();
        return await scope.ServiceProvider.GetRequiredService<IIdentityService>().ValidateCredentialsAsync(email, password, proof, Ct);
    }

    /// <summary>The next step's code: the clock moves a step on first, so the code is the current step's and above every one used.</summary>
    private string NextCode(Enrolled account)
    {
        Time.Advance(TimeSpan.FromSeconds(30));
        return account.App.NextCode();
    }

    /// <summary>
    /// Codes of the account's key that are none of the three good ones at this instant, all different, for wrong attempts.
    /// </summary>
    private string[] WrongCodes(string key, int count)
    {
        long current = TestTotp.StepOf(Time.GetUtcNow());
        HashSet<string> taken = new(StringComparer.Ordinal)
        {
            TestTotp.CodeAt(key, current - 1), TestTotp.CodeAt(key, current), TestTotp.CodeAt(key, current + 1),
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

    private static SecondFactorProof Code(string code) => new(code, null);

    private static SecondFactorProof Recovery(string code) => new(null, code);

    // ---- What the database holds ---------------------------------------------------------------------------------

    private async Task<ApplicationUser> AccountAsync(Guid userId)
    {
        using IServiceScope scope = CreateScope();
        return await scope.ServiceProvider.GetRequiredService<AppDbContext>().Set<ApplicationUser>()
            .AsNoTracking().SingleAsync(u => u.Id == userId, Ct);
    }

    private async Task<bool> IsLockedOutAsync(Guid userId)
    {
        using IServiceScope scope = CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        return await users.IsLockedOutAsync((await users.FindByIdAsync(userId.ToString())).ShouldNotBeNull());
    }

    private async Task<TotpAuthenticator?> AuthenticatorRowAsync(Guid userId)
    {
        using IServiceScope scope = CreateScope();
        return await scope.ServiceProvider.GetRequiredService<AppDbContext>().Set<TotpAuthenticator>()
            .AsNoTracking().SingleOrDefaultAsync(a => a.UserId == userId, Ct);
    }

    private async Task<int> RecoveryCodeRowsAsync(Guid userId)
    {
        using IServiceScope scope = CreateScope();
        return await scope.ServiceProvider.GetRequiredService<AppDbContext>().Set<RecoveryCode>().CountAsync(c => c.UserId == userId, Ct);
    }

    private async Task<long> LastAcceptedStepAsync(Guid userId)
        => (await AuthenticatorRowAsync(userId)).ShouldNotBeNull().LastAcceptedStep;

    /// <summary>A refresh token stored for the user at the account's epoch now, as a sign-in stores one.</summary>
    private async Task StoreTokenAsync(Guid userId, string tokenHash)
    {
        int epoch = (await AccountAsync(userId)).SessionEpoch;
        using IServiceScope scope = CreateScope();
        await scope.ServiceProvider.GetRequiredService<IRefreshTokenStore>().StoreAsync(
            userId, tokenHash, Time.GetUtcNow().AddDays(7), new SessionOrigin(epoch, Time.GetUtcNow(), AuthenticationMethods.Password), Ct);
        (await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync(Ct)).ShouldBeSuccess();
    }

    private async Task<Result<ConsumedRefreshToken>> ConsumeAsync(string tokenHash)
    {
        using IServiceScope scope = CreateScope();
        return await scope.ServiceProvider.GetRequiredService<IRefreshTokenStore>().ConsumeAsync(tokenHash, Ct);
    }

    private static IConfiguration SecondFactorConfiguration(params string[] keys)
        => new ConfigurationBuilder()
            .AddInMemoryCollection(keys.Select(static (key, i) =>
                new KeyValuePair<string, string?>($"Authentication:SecondFactor:ProtectionKeys:{i}", key)))
            .Build();

    private static SecondFactorProtector ProtectorOf(params string[] keys)
        => new(Options.Create(new SecondFactorOptions { ProtectionKeys = keys }));

    private int Count(int eventId) => _events.Entries.Count(entry => entry.EventId.Id == eventId);

    private int Count(int eventId, string fragment)
        => _events.Entries.Count(entry => entry.EventId.Id == eventId && entry.Message.Contains(fragment, StringComparison.Ordinal));

    /// <summary>An enrolled account: its key, the app that shows its codes, and the recovery codes its confirmation answered.</summary>
    private sealed record Enrolled(string Email, Guid UserId, string Key, TestTotp App, IReadOnlyList<string> RecoveryCodes);

    private sealed record EventLogEntry(LogLevel Level, EventId EventId, string Message);

    /// <summary>The security events the service and the store write, in the order written.</summary>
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
}
