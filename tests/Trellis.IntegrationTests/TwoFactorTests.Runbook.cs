using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Trellis.Application.Abstractions;
using Trellis.Application.Features.Auth;
using Trellis.Persistence;
using Trellis.Persistence.Identity;
using Xunit;

namespace Trellis.IntegrationTests;

/// <summary>
/// The one fact of <see cref="TwoFactorTests"/> that writes the engine's SQL: it runs the operator's reset of a user's
/// second factor as <c>docs/deployment.md</c> prints it ("Resetting a user's second factor", spec 9.7.2 with 9.10 F3):
/// statement 1, the read, before the transaction, in the form of the solution's model; then the transaction with the id
/// filled in. It sits in a file of its own so that the engine rule's allowlist (<c>DatabaseEngineTests</c>) exempts
/// these lines and not the whole class.
/// </summary>
public sealed partial class TwoFactorTests
{
    // T10 (9.7.2, SEC3)
    [Fact]
    public async Task The_runbooks_reset_leaves_an_account_that_signs_in_with_its_password_alone()
    {
        Enrolled account = await EnrolAsync("t10");
        await StoreTokenAsync(account.UserId, "t10-chain");
        int epoch = (await AccountAsync(account.UserId)).SessionEpoch;

        // A request that read the account before the reset, and saves it after.
        using IServiceScope stale = CreateScope();
        var staleUsers = stale.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        ApplicationUser staleUser = (await staleUsers.FindByIdAsync(account.UserId.ToString())).ShouldNotBeNull();
        staleUser.TwoFactorEnabled.ShouldBeTrue();

        using (IServiceScope scope = CreateScope())
        {
            DatabaseFacade engine = scope.ServiceProvider.GetRequiredService<AppDbContext>().Database;

            // 1. The account, read before anything changes: exactly one row, and it is the person you verified.
#if (UseMultitenancy)
            List<ResetAccountRow> rows = await engine.SqlQuery<ResetAccountRow>($"""
                SELECT "Id", "Email", "TenantId", "TwoFactorEnabled", "SessionEpoch"
                FROM "AspNetUsers" WHERE "NormalizedEmail" = upper({account.Email})
                """).ToListAsync(Ct);
#else
            List<ResetAccountRow> rows = await engine.SqlQuery<ResetAccountRow>($"""
                SELECT "Id", "Email", "TwoFactorEnabled", "SessionEpoch"
                FROM "AspNetUsers" WHERE "NormalizedEmail" = upper({account.Email})
                """).ToListAsync(Ct);
#endif
            ResetAccountRow row = rows.ShouldHaveSingleItem();
            row.Id.ShouldBe(account.UserId);
            row.TwoFactorEnabled.ShouldBeTrue();
            row.SessionEpoch.ShouldBe(epoch);

            Guid id = row.Id;
            await engine.ExecuteSqlAsync($"""
                BEGIN;

                -- 2. The account row first. It ends every session (the epoch), switches two-factor sign-in off and
                --    gives the row a new version, so a request that read the account before this statement cannot
                --    save over it and switch the flag back on.
                UPDATE "AspNetUsers"
                SET "SessionEpoch" = "SessionEpoch" + 1, "TwoFactorEnabled" = FALSE, "ConcurrencyStamp" = gen_random_uuid()::text
                WHERE "Id" = {id};

                -- 3. The authenticator and its recovery codes.
                DELETE FROM "TotpAuthenticators" WHERE "UserId" = {id};
                DELETE FROM "RecoveryCodes" WHERE "UserId" = {id};

                COMMIT;
                """, Ct);
        }

        // The stale request's save is refused, and the flag stays off.
        (await staleUsers.AccessFailedAsync(staleUser)).Succeeded.ShouldBeFalse("the reset gave the row a new version");
        (await AccountAsync(account.UserId)).TwoFactorEnabled.ShouldBeFalse();

        using (IServiceScope scope = CreateScope())
        {
            SessionFacts facts = (await scope.ServiceProvider.GetRequiredService<IIdentityService>()
                .GetSessionFactsAsync(account.UserId, Ct)).ShouldNotBeNull();
            facts.HasSecondFactor.ShouldBeFalse();
            facts.SessionEpoch.ShouldBe(epoch + 1);
        }

        (await ConsumeAsync("t10-chain")).Error.ShouldBe(AuthErrors.InvalidRefreshToken, "the epoch moved: every chain of the user is dead");
        Count(1113).ShouldBe(1);
        (await AuthenticatorRowAsync(account.UserId)).ShouldBeNull();
        (await RecoveryCodeRowsAsync(account.UserId)).ShouldBe(0);

        (await SignInAsync(account.Email, Password)).ShouldBeSuccess().Methods.ShouldBe(AuthenticationMethods.Password, "no second step is asked");
        (await AccountAsync(account.UserId)).TwoFactorEnabled.ShouldBeFalse();
    }

    /// <summary>The columns statement 1 reads, as the operator sees them.</summary>
    private sealed record ResetAccountRow(
        Guid Id,
        string Email,
#if (UseMultitenancy)
        string TenantId,
#endif
        bool TwoFactorEnabled,
        int SessionEpoch);
}
