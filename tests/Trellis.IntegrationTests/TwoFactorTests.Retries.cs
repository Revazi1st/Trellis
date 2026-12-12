using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Trellis.Application.Abstractions;
using Trellis.Application.Features.Auth;
using Trellis.Persistence.Identity;
using Trellis.Persistence.Identity.SecondFactor;
using Trellis.SharedKernel.Domain;
using Trellis.SharedKernel.Results;
using Xunit;

namespace Trellis.IntegrationTests;

/// <summary>
/// A factor change the execution strategy retries after its commit (9.6.1 item 2, 9.10 S2 and S3). Reaching the commit
/// proves nothing stood: a commit can fail without standing (<see cref="CommitThatDoesNotStand"/>) or stand with its
/// answer lost (<see cref="LostCommitAcknowledgement"/>). The retry decides by the account row it reloads: the stamp the
/// password check left (nothing stood, a first attempt again) or the stamp this call's own save wrote (its commit stood
/// and nothing changed since); any other stamp is a change made in between, here the owner's password change, and the
/// retry is <see cref="UnitOfWorkErrors.ConcurrencyConflict"/>. Each interceptor forces the interleaving once.
/// </summary>
public sealed partial class TwoFactorTests
{
    // The control: nothing in between.
    [Fact]
    public async Task A_confirmation_whose_commit_did_not_stand_is_retried_as_a_first_attempt()
    {
        (string email, Guid userId) = await RegisterAsync("retry-control");
        TwoFactorSetup setup = await SetUpAsync(userId);
        int epoch = (await AccountAsync(userId)).SessionEpoch;
        _commitDoesNotStand.Arm();

        TwoFactorEnrolment enrolment = (await ConfirmAsync(userId, CurrentCode(setup.SharedKey), Password)).ShouldBeSuccess();

        _commitDoesNotStand.Fired.ShouldBeTrue("the first commit was failed without standing, so the strategy retried");
        ApplicationUser account = await AccountAsync(userId);
        account.TwoFactorEnabled.ShouldBeTrue();
        account.SessionEpoch.ShouldBe(epoch + 1, "the first attempt's cut-off was rolled back with its commit");
        enrolment.User.SessionEpoch.ShouldBe(account.SessionEpoch);
        Count(1117).ShouldBe(1);
        (await RecoveryCodeRowsAsync(userId)).ShouldBe(RecoveryCodes.Count);
        (await SignInAsync(email, Password, Recovery(enrolment.RecoveryCodes[0]))).ShouldBeSuccess();
    }

    // 9.10 S2: the retry of a commit that did not stand is a first attempt, on the row the password was verified against.
    [Fact]
    public async Task A_confirmation_retried_after_a_commit_that_did_not_stand_does_not_survive_a_password_change()
    {
        (string email, Guid userId) = await RegisterAsync("retry-confirm");
        TwoFactorSetup setup = await SetUpAsync(userId);
        _commitDoesNotStand.Arm(() => ChangePasswordAsync(userId));

        Result<TwoFactorEnrolment> answer = await ConfirmAsync(userId, CurrentCode(setup.SharedKey), Password);

        _commitDoesNotStand.Fired.ShouldBeTrue();
        answer.Error.ShouldBe(UnitOfWorkErrors.ConcurrencyConflict);
        (await AccountAsync(userId)).TwoFactorEnabled.ShouldBeFalse();
        (await AuthenticatorRowAsync(userId)).ShouldNotBeNull().ConfirmedAtUtc.ShouldBeNull();
        (await RecoveryCodeRowsAsync(userId)).ShouldBe(0);
        Count(1117).ShouldBe(0);
        (await SignInAsync(email, NewPassword)).ShouldBeSuccess().Methods
            .ShouldBe(AuthenticationMethods.Password, "the owner is asked for no code of a key confirmed with the old password");
    }

    // 9.10 S2: the other request that creates something a later sign-in accepts.
    [Fact]
    public async Task New_recovery_codes_retried_after_a_commit_that_did_not_stand_do_not_survive_a_password_change()
    {
        Enrolled account = await EnrolAsync("retry-codes");
        _commitDoesNotStand.Arm(() => ChangePasswordAsync(account.UserId));

        Result<IReadOnlyList<string>> answer = await RegenerateAsync(account.UserId, Password);

        _commitDoesNotStand.Fired.ShouldBeTrue();
        answer.Error.ShouldBe(UnitOfWorkErrors.ConcurrencyConflict);
        Count(1119).ShouldBe(0);
        (await RecoveryCodeRowsAsync(account.UserId)).ShouldBe(RecoveryCodes.Count);
        (await SignInAsync(account.Email, NewPassword, Recovery(account.RecoveryCodes[0]))).ShouldBeSuccess("the old set still stands");
    }

    // 9.10 S3: switching off stands on the account row as it was loaded.
    [Fact]
    public async Task Switching_off_retried_after_a_commit_that_did_not_stand_does_not_land_on_a_changed_account()
    {
        Enrolled account = await EnrolAsync("retry-off");
        int ended = Count(1114);
        _commitDoesNotStand.Arm(() => ChangePasswordAsync(account.UserId));

        Result answer;
        using (IServiceScope scope = CreateScope())
        {
            answer = await scope.ServiceProvider.GetRequiredService<IIdentityService>().DisableTwoFactorAsync(account.UserId, Ct);
        }

        _commitDoesNotStand.Fired.ShouldBeTrue();
        answer.Error.ShouldBe(UnitOfWorkErrors.ConcurrencyConflict);
        (await AccountAsync(account.UserId)).TwoFactorEnabled.ShouldBeTrue();
        (await AuthenticatorRowAsync(account.UserId)).ShouldNotBeNull().ConfirmedAtUtc.ShouldNotBeNull();
        (await RecoveryCodeRowsAsync(account.UserId)).ShouldBe(RecoveryCodes.Count);
        Count(1118).ShouldBe(0);
        Count(1114).ShouldBe(ended + 1, "the password change's cut-off alone");
        (await SignInAsync(account.Email, NewPassword)).Error.ShouldBe(AuthErrors.SecondFactorRequired);
    }

    // 9.6.1 item 2 with 9.10 S2: the commit stood and its answer was lost, and the password changed before the retry.
    [Fact]
    public async Task A_confirmation_whose_commit_stood_unanswered_answers_no_pair_after_a_password_change()
    {
        (string email, Guid userId) = await RegisterAsync("retry-stood");
        TwoFactorSetup setup = await SetUpAsync(userId);
        int epoch = (await AccountAsync(userId)).SessionEpoch;
        _lostAcknowledgement.Arm(() => ChangePasswordAsync(userId));

        Result<TwoFactorEnrolment> answer = await ConfirmAsync(userId, CurrentCode(setup.SharedKey), Password);

        _lostAcknowledgement.Fired.ShouldBeTrue();
        answer.Error.ShouldBe(UnitOfWorkErrors.ConcurrencyConflict, "no pair is minted above the password change's cut-off");
        ApplicationUser account = await AccountAsync(userId);
        account.TwoFactorEnabled.ShouldBeTrue("the first commit stood");
        account.SessionEpoch.ShouldBe(epoch + 2, "the confirmation's cut-off, then the password change's; the retry moved none");

        // The factor that stands is the key its owner scanned, under the new password.
        Time.Advance(TimeSpan.FromSeconds(30));
        (await SignInAsync(email, NewPassword, Code(CurrentCode(setup.SharedKey)))).ShouldBeSuccess();
    }

    /// <summary>The account's owner changes the password, in a request (a scope) of its own.</summary>
    private async Task ChangePasswordAsync(Guid userId)
    {
        using IServiceScope scope = CreateScope();
        (await scope.ServiceProvider.GetRequiredService<IIdentityService>()
            .ChangePasswordAsync(userId, Password, NewPassword, Ct)).ShouldBeSuccess();
    }
}
