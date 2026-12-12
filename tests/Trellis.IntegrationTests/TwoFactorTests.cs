using System.Security.Cryptography;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Trellis.Application.Abstractions;
using Trellis.Persistence;
using Trellis.Persistence.Identity;
using Trellis.Persistence.Identity.SecondFactor;
using Trellis.TestSupport.Totp;
using Xunit;

namespace Trellis.IntegrationTests;

/// <summary>
/// The authenticator and the recovery codes against the real Identity stack and database (ADR-0034's amendment on the
/// authenticator; spec 3.2 and 9.6.8). The protection key is built at run time and bound as the API binds it, through
/// <c>AddSecondFactor</c>; codes come from the test-side authenticator over this class's clock.
/// </summary>
public sealed partial class TwoFactorTests(DatabaseFixture database) : IntegrationTestBase(database)
{
    private const string Password = "Tw0-factor-tests!";

    private static readonly string ProtectionKey = string.Concat("integration-two-factor-", new string('p', 16));

    private readonly HeldReads _held = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    protected override void ConfigureServices(IServiceCollection services)
    {
        IConfiguration configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                ["Authentication:SecondFactor:ProtectionKeys:0"] = ProtectionKey,
            })
            .Build();
        services.AddSecondFactor(configuration);
        services.ConfigureDbContext<AppDbContext>(options => options.AddInterceptors(_held));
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
        using IServiceScope check = CreateScope();
        (await check.ServiceProvider.GetRequiredService<RecoveryCodeStore>().CountAsync(userId, Ct)).ShouldBe(RecoveryCodes.Count - 1);
    }

    private async Task<TotpOutcome> VerifyInOwnScopeAsync(Guid userId, string code)
    {
        await Task.Yield();
        using IServiceScope scope = CreateScope();
        return await scope.ServiceProvider.GetRequiredService<TotpVerifier>().VerifyAsync(userId, code, Ct);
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
        Guid userId = await RegisterAsync(name);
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

    private async Task<Guid> RegisterAsync(string name)
    {
        await IdentitySeed.EnsureRolesAndPermissionsAsync(Services.GetRequiredService<RoleManager<IdentityRole<Guid>>>());
        using IServiceScope scope = CreateScope();
        return (await scope.ServiceProvider.GetRequiredService<IIdentityService>()
            .RegisterAsync($"{name}@two-factor.test", Password, Ct)).ShouldBeSuccess();
    }

    private async Task<long> LastAcceptedStepAsync(Guid userId)
    {
        using IServiceScope scope = CreateScope();
        return await scope.ServiceProvider.GetRequiredService<AppDbContext>().Set<TotpAuthenticator>()
            .Where(a => a.UserId == userId).Select(a => a.LastAcceptedStep).SingleAsync(Ct);
    }
}
