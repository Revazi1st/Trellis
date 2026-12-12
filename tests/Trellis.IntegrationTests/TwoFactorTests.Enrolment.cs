using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Trellis.Application.Abstractions;
using Trellis.Application.Features.Auth;
using Trellis.Persistence;
using Trellis.Persistence.Identity;
using Trellis.Persistence.Identity.SecondFactor;
using Trellis.SharedKernel.Domain;
using Trellis.SharedKernel.Results;
using Trellis.TestSupport.Totp;
using Xunit;

namespace Trellis.IntegrationTests;

/// <summary>
/// Turning the factor on, handing out new recovery codes and turning it off (9.6.1, 9.6.2, 9.10 S2 and S3): the
/// password first, the state and the proof after it, every write in one transaction that begins with the account row the
/// password was verified against, and the cut-off recorded only once its commit stood.
/// </summary>
public sealed partial class TwoFactorTests
{
    // T6
    [Fact]
    public async Task The_factor_is_on_only_after_a_correct_code()
    {
        (string email, Guid userId) = await RegisterAsync("t6");
        TwoFactorSetup first = await SetUpAsync(userId);
        (await SignInAsync(email, Password)).ShouldBeSuccess().Methods.ShouldBe(AuthenticationMethods.Password, "setup alone turns nothing on");

        // A wrong code changes nothing and is not counted.
        (await ConfirmAsync(userId, WrongCodes(first.SharedKey, 1)[0], Password)).Error.ShouldBe(AuthErrors.TwoFactorCodeIncorrect);
        (await AccountAsync(userId)).TwoFactorEnabled.ShouldBeFalse();
        (await AccountAsync(userId)).AccessFailedCount.ShouldBe(0, "a mistyped pending key is not a guess at a factor");
        (await RecoveryCodeRowsAsync(userId)).ShouldBe(0);

        // A second setup answers another key, and a code of the first key no longer confirms.
        TwoFactorSetup second = await SetUpAsync(userId);
        second.SharedKey.ShouldNotBe(first.SharedKey, StringComparer.Ordinal);
        (await ConfirmAsync(userId, CurrentCode(first.SharedKey), Password)).Error.ShouldBe(AuthErrors.TwoFactorCodeIncorrect);
        (await AccountAsync(userId)).TwoFactorEnabled.ShouldBeFalse();

        await StoreTokenAsync(userId, "t6-chain");
        int epoch = (await AccountAsync(userId)).SessionEpoch;

        TwoFactorEnrolment enrolment = (await ConfirmAsync(userId, CurrentCode(second.SharedKey), Password)).ShouldBeSuccess();

        ApplicationUser account = await AccountAsync(userId);
        account.TwoFactorEnabled.ShouldBeTrue();
        account.SessionEpoch.ShouldBe(epoch + 1);
        enrolment.User.SessionEpoch.ShouldBe(epoch + 1);
        enrolment.RecoveryCodes.Count.ShouldBe(RecoveryCodes.Count);
        enrolment.RecoveryCodes.Distinct(StringComparer.Ordinal).Count().ShouldBe(RecoveryCodes.Count);
        (await RecoveryCodeRowsAsync(userId)).ShouldBe(RecoveryCodes.Count);
        (await ConsumeAsync("t6-chain")).Error.ShouldBe(AuthErrors.InvalidRefreshToken, "the chain that began before the factor is refused");

        using IServiceScope scope = CreateScope();
        (await scope.ServiceProvider.GetRequiredService<IIdentityService>().SetUpTwoFactorAsync(userId, Ct))
            .Error.ShouldBe(AuthErrors.TwoFactorAlreadyEnabled);
    }

    // T6b (9.6.2, SEC1)
    [Fact]
    public async Task An_authenticator_is_confirmed_only_with_the_accounts_password()
    {
        (string email, Guid userId) = await RegisterAsync("t6b");
        TwoFactorSetup setup = await SetUpAsync(userId);
        int epoch = (await AccountAsync(userId)).SessionEpoch;

        (await ConfirmAsync(userId, CurrentCode(setup.SharedKey), WrongPassword)).Error.ShouldBe(AuthErrors.CurrentPasswordIncorrect);
        Count(1101).ShouldBe(1);
        ApplicationUser account = await AccountAsync(userId);
        account.AccessFailedCount.ShouldBe(1);
        account.TwoFactorEnabled.ShouldBeFalse();
        account.SessionEpoch.ShouldBe(epoch);
        (await RecoveryCodeRowsAsync(userId)).ShouldBe(0);
        Count(1117).ShouldBe(0);
        Count(1114).ShouldBe(0);

        for (int attempt = 1; attempt < MaxFailedAccessAttempts - 1; attempt++)
        {
            (await ConfirmAsync(userId, CurrentCode(setup.SharedKey), WrongPassword)).Error.ShouldBe(AuthErrors.CurrentPasswordIncorrect, $"attempt {attempt}");
        }

        (await ConfirmAsync(userId, CurrentCode(setup.SharedKey), WrongPassword)).Error.ShouldBe(AuthErrors.AccountLockedOut);
        Count(1103).ShouldBe(1);
        (await ConfirmAsync(userId, CurrentCode(setup.SharedKey), Password)).Error.ShouldBe(AuthErrors.AccountLockedOut, "the right password while locked");
        Count(1104).ShouldBe(1);
        (await AccountAsync(userId)).TwoFactorEnabled.ShouldBeFalse();
        (await SignInAsync(email, Password)).Error.ShouldBe(AuthErrors.AccountLockedOut);

        Enrolled other = await EnrolAsync("t6b-right");
        (await AccountAsync(other.UserId)).TwoFactorEnabled.ShouldBeTrue();
        Count(1117).ShouldBe(1);
    }

    // T6c (INT2)
    [Fact]
    public async Task A_key_replaced_while_its_confirmation_is_under_way_is_not_confirmed()
    {
        (_, Guid userId) = await RegisterAsync("t6c");
        TwoFactorSetup first = await SetUpAsync(userId);
        int epoch = (await AccountAsync(userId)).SessionEpoch;
        Task held = _held.HoldNext(nameof(TotpAuthenticator) + "s");

        Task<Result<TwoFactorEnrolment>> confirming = Task.Run(() => ConfirmAsync(userId, CurrentCode(first.SharedKey), Password), Ct);
        await held.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        TwoFactorSetup replaced = await SetUpAsync(userId);
        _held.Release();

        (await confirming).Error.ShouldBe(AuthErrors.TwoFactorNotSetUp);
        ApplicationUser account = await AccountAsync(userId);
        account.TwoFactorEnabled.ShouldBeFalse();
        account.SessionEpoch.ShouldBe(epoch);
        TotpAuthenticator row = (await AuthenticatorRowAsync(userId)).ShouldNotBeNull();
        row.ConfirmedAtUtc.ShouldBeNull();
        ProtectorOf(FirstKey).TryUnprotect(userId, row.ProtectedSecret, out byte[] seed, out _).ShouldBeTrue();
        seed.ShouldBe(TestTotp.DecodeBase32(replaced.SharedKey), "the row holds the key that replaced the one the code came from");
        (await RecoveryCodeRowsAsync(userId)).ShouldBe(0);
        Count(1117).ShouldBe(0);
    }

    // T6d (9.6.1 item 2, F4)
    [Fact]
    public async Task A_confirmation_whose_commit_was_not_acknowledged_answers_ten_codes_that_work()
    {
        (string email, Guid userId) = await RegisterAsync("t6d");
        TwoFactorSetup setup = await SetUpAsync(userId);
        ApplicationUser before = await AccountAsync(userId);
        _lostAcknowledgement.Arm();

        TwoFactorEnrolment enrolment = (await ConfirmAsync(userId, CurrentCode(setup.SharedKey), Password)).ShouldBeSuccess();

        _lostAcknowledgement.Fired.ShouldBeTrue("the commit's acknowledgement was lost once, so the strategy retried");
        ApplicationUser account = await AccountAsync(userId);
        account.TwoFactorEnabled.ShouldBeTrue();
        account.SessionEpoch.ShouldBe(before.SessionEpoch + 2, "each attempt that reached its commit moved the cut-off");
        enrolment.User.SessionEpoch.ShouldBe(account.SessionEpoch);
        account.AccessFailedCount.ShouldBe(before.AccessFailedCount);
        Count(1117).ShouldBe(1);
        Count(1114).ShouldBe(1);
        Count(1115).ShouldBe(0);
        Count(1120).ShouldBe(0);

        enrolment.RecoveryCodes.Count.ShouldBe(RecoveryCodes.Count);
        (await RecoveryCodeRowsAsync(userId)).ShouldBe(RecoveryCodes.Count, "no row of the lost first set is left");
        foreach (string code in enrolment.RecoveryCodes)
        {
            (await SignInAsync(email, Password, Recovery(code))).ShouldBeSuccess();
        }

        (await RecoveryCodeRowsAsync(userId)).ShouldBe(0);
    }

    // T6e (9.10 S2)
    [Fact]
    public async Task A_confirmation_under_way_does_not_survive_a_password_change()
    {
        (_, Guid userId) = await RegisterAsync("t6e");
        TwoFactorSetup setup = await SetUpAsync(userId);
        Task held = _held.HoldNext(nameof(TotpAuthenticator) + "s");

        Task<Result<TwoFactorEnrolment>> confirming = Task.Run(() => ConfirmAsync(userId, CurrentCode(setup.SharedKey), Password), Ct);
        await held.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        using (IServiceScope scope = CreateScope())
        {
            (await scope.ServiceProvider.GetRequiredService<IIdentityService>()
                .ChangePasswordAsync(userId, Password, NewPassword, Ct)).ShouldBeSuccess();
        }

        _held.Release();

        (await confirming).Error.ShouldBe(UnitOfWorkErrors.ConcurrencyConflict);
        (await AccountAsync(userId)).TwoFactorEnabled.ShouldBeFalse();
        (await AuthenticatorRowAsync(userId)).ShouldNotBeNull().ConfirmedAtUtc.ShouldBeNull();
        (await RecoveryCodeRowsAsync(userId)).ShouldBe(0);
        Count(1117).ShouldBe(0);
    }

    // T7 (D26)
    [Fact]
    public async Task Switching_off_removes_everything_and_ends_every_session()
    {
        Enrolled account = await EnrolAsync("t7-off");
        await StoreTokenAsync(account.UserId, "t7-chain");
        int epoch = (await AccountAsync(account.UserId)).SessionEpoch;

        using (IServiceScope scope = CreateScope())
        {
            (await scope.ServiceProvider.GetRequiredService<IIdentityService>().DisableTwoFactorAsync(account.UserId, Ct)).ShouldBeSuccess();
        }

        ApplicationUser after = await AccountAsync(account.UserId);
        after.TwoFactorEnabled.ShouldBeFalse();
        after.SessionEpoch.ShouldBe(epoch + 1);
        (await AuthenticatorRowAsync(account.UserId)).ShouldBeNull();
        (await RecoveryCodeRowsAsync(account.UserId)).ShouldBe(0);
        (await ConsumeAsync("t7-chain")).Error.ShouldBe(AuthErrors.InvalidRefreshToken, "every session ends with the factor");
        Count(1118).ShouldBe(1);
        Count(1114).ShouldBe(2, "one for turning it on, one for turning it off");

        (await SignInAsync(account.Email, Password)).ShouldBeSuccess().Methods.ShouldBe(AuthenticationMethods.Password);
        using (IServiceScope scope = CreateScope())
        {
            (await scope.ServiceProvider.GetRequiredService<IIdentityService>().DisableTwoFactorAsync(account.UserId, Ct))
                .Error.ShouldBe(AuthErrors.TwoFactorNotEnabled);
        }
    }

    // T7 (D25)
    [Fact]
    public async Task A_new_set_of_codes_replaces_the_old()
    {
        Enrolled account = await EnrolAsync("t7-codes");

        IReadOnlyList<string> fresh = (await RegenerateAsync(account.UserId, Password)).ShouldBeSuccess();

        fresh.Count.ShouldBe(RecoveryCodes.Count);
        fresh.Intersect(account.RecoveryCodes, StringComparer.Ordinal).ShouldBeEmpty();
        (await RecoveryCodeRowsAsync(account.UserId)).ShouldBe(RecoveryCodes.Count);
        Count(1119).ShouldBe(1);
        (await SignInAsync(account.Email, Password, Recovery(account.RecoveryCodes[0]))).Error.ShouldBe(AuthErrors.SecondFactorIncorrect);
        (await SignInAsync(account.Email, Password, Recovery(fresh[0]))).ShouldBeSuccess();
        (await RecoveryCodeRowsAsync(account.UserId)).ShouldBe(RecoveryCodes.Count - 1);
    }

    // T7b (9.6.2, SEC1)
    [Fact]
    public async Task New_recovery_codes_are_handed_out_only_with_the_password()
    {
        Enrolled account = await EnrolAsync("t7b");

        (await RegenerateAsync(account.UserId, WrongPassword)).Error.ShouldBe(AuthErrors.CurrentPasswordIncorrect);
        (await AccountAsync(account.UserId)).AccessFailedCount.ShouldBe(1);
        Count(1119).ShouldBe(0);
        (await SignInAsync(account.Email, Password, Recovery(account.RecoveryCodes[0]))).ShouldBeSuccess("an old code still redeems");

        (await RegenerateAsync(account.UserId, WrongPassword)).Error.ShouldBe(AuthErrors.CurrentPasswordIncorrect);
        IReadOnlyList<string> fresh = (await RegenerateAsync(account.UserId, Password)).ShouldBeSuccess();

        fresh.Count.ShouldBe(RecoveryCodes.Count);
        (await AccountAsync(account.UserId)).AccessFailedCount.ShouldBe(1, "the password alone gives nothing back on an account with an authenticator");
        (await SignInAsync(account.Email, Password, Recovery(account.RecoveryCodes[1]))).Error.ShouldBe(AuthErrors.SecondFactorIncorrect);
        Count(1119).ShouldBe(1);
    }

    // T7c (9.6.1 item 1, SEC12)
    [Fact]
    public async Task A_factor_change_records_its_cut_off_after_its_commit_and_one_rolled_back_records_none()
    {
        // Turning it on.
        (_, Guid userId) = await RegisterAsync("t7c-on");
        TwoFactorSetup setup = await SetUpAsync(userId);
        int epoch = (await AccountAsync(userId)).SessionEpoch;

        using (IServiceScope scope = CreateScope())
        {
            await Should.ThrowAsync<InvalidOperationException>(() =>
                WithFailingCutOff(scope).ConfirmTwoFactorAsync(userId, CurrentCode(setup.SharedKey), Password, Ct));
        }

        ApplicationUser account = await AccountAsync(userId);
        account.TwoFactorEnabled.ShouldBeFalse();
        account.SessionEpoch.ShouldBe(epoch);
        (await AuthenticatorRowAsync(userId)).ShouldNotBeNull().ConfirmedAtUtc.ShouldBeNull();
        (await RecoveryCodeRowsAsync(userId)).ShouldBe(0);
        Count(1117).ShouldBe(0);
        Count(1114).ShouldBe(0, "a cut-off that was rolled back is no cut-off");

        // Turning it off.
        Enrolled enrolled = await EnrolAsync("t7c-off");
        int enrolledEpoch = (await AccountAsync(enrolled.UserId)).SessionEpoch;
        int endedBefore = Count(1114);

        using (IServiceScope scope = CreateScope())
        {
            await Should.ThrowAsync<InvalidOperationException>(() => WithFailingCutOff(scope).DisableTwoFactorAsync(enrolled.UserId, Ct));
        }

        ApplicationUser stillOn = await AccountAsync(enrolled.UserId);
        stillOn.TwoFactorEnabled.ShouldBeTrue();
        stillOn.SessionEpoch.ShouldBe(enrolledEpoch);
        (await AuthenticatorRowAsync(enrolled.UserId)).ShouldNotBeNull().ConfirmedAtUtc.ShouldNotBeNull();
        (await RecoveryCodeRowsAsync(enrolled.UserId)).ShouldBe(RecoveryCodes.Count);
        Count(1118).ShouldBe(0);
        Count(1114).ShouldBe(endedBefore);
    }

    // T7d (9.10 S2)
    [Fact]
    public async Task New_recovery_codes_under_way_do_not_survive_a_password_change()
    {
        Enrolled account = await EnrolAsync("t7d");
        Task held = _heldTransaction.HoldNext();

        Task<Result<IReadOnlyList<string>>> regenerating = Task.Run(() => RegenerateAsync(account.UserId, Password), Ct);
        await held.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        using (IServiceScope scope = CreateScope())
        {
            (await scope.ServiceProvider.GetRequiredService<IIdentityService>()
                .ChangePasswordAsync(account.UserId, Password, NewPassword, Ct)).ShouldBeSuccess();
        }

        _heldTransaction.Release();

        (await regenerating).Error.ShouldBe(UnitOfWorkErrors.ConcurrencyConflict);
        Count(1119).ShouldBe(0);
        (await RecoveryCodeRowsAsync(account.UserId)).ShouldBe(RecoveryCodes.Count);
        (await SignInAsync(account.Email, NewPassword, Recovery(account.RecoveryCodes[0]))).ShouldBeSuccess("the old set still stands");
    }

    private async Task<Result<IReadOnlyList<string>>> RegenerateAsync(Guid userId, string password)
    {
        using IServiceScope scope = CreateScope();
        return await scope.ServiceProvider.GetRequiredService<IIdentityService>().RegenerateRecoveryCodesAsync(userId, password, Ct);
    }

    /// <summary>The current step's code of a key, as many times as a fact asks: a confirmation that fails accepts no step.</summary>
    private string CurrentCode(string key) => TestTotp.CodeAt(key, TestTotp.StepOf(Time.GetUtcNow()));

    /// <summary>The service with a store whose in-transaction cut-off runs and then fails (<see cref="RevokingThenFailingStore"/>).</summary>
    private IdentityService WithFailingCutOff(IServiceScope scope)
    {
        IServiceProvider services = scope.ServiceProvider;
        return new IdentityService(
            services.GetRequiredService<AppDbContext>(),
            services.GetRequiredService<UserManager<ApplicationUser>>(),
            services.GetRequiredService<RoleManager<IdentityRole<Guid>>>(),
            new RevokingThenFailingStore(services.GetRequiredService<IRefreshTokenStore>()),
            services.GetRequiredService<SecondFactorCollaborators>(),
            _events);
    }
}
