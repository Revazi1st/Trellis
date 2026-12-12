using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Trellis.Application.Abstractions;
using Trellis.Application.Features.Auth;
using Trellis.Persistence;
using Trellis.Persistence.Identity;
using Trellis.Persistence.Identity.SecondFactor;
using Trellis.TestSupport.Totp;
using Xunit;

namespace Trellis.IntegrationTests;

/// <summary>
/// A sign-in on an account with an authenticator (9.6.3): the password, then the proof, counted before it is checked
/// and checked only if the count was saved; a step accepted once; a recovery code spent once; a secret no key opens.
/// </summary>
public sealed partial class TwoFactorTests
{
    private const AuthenticationMethods TwoFactors =
        AuthenticationMethods.Password | AuthenticationMethods.OneTimePassword | AuthenticationMethods.MultipleFactors;

    // T1
    [Fact]
    public async Task A_code_is_accepted_once()
    {
        Enrolled account = await EnrolAsync("t1");
        string code = NextCode(account);

        (await SignInAsync(account.Email, Password, Code(code))).ShouldBeSuccess().Methods.ShouldBe(TwoFactors);
        (await SignInAsync(account.Email, Password, Code(code))).Error.ShouldBe(AuthErrors.SecondFactorIncorrect);

        Count(1120).ShouldBe(1);
        Count(1115).ShouldBe(0, "a replay is its own event");
        (await AccountAsync(account.UserId)).AccessFailedCount.ShouldBe(1, "a replay is counted");
    }

    // T2
    [Fact]
    public async Task A_code_is_good_for_its_step_and_one_either_side()
    {
        Enrolled account = await EnrolAsync("t2");
        Time.Advance(TimeSpan.FromMinutes(5));   // ten steps past the one the confirmation accepted
        long now = TestTotp.StepOf(Time.GetUtcNow());
        string At(long step) => TestTotp.CodeAt(account.Key, step);

        (await SignInAsync(account.Email, Password, Code(At(now - 2)))).Error.ShouldBe(AuthErrors.SecondFactorIncorrect);
        (await SignInAsync(account.Email, Password, Code(At(now + 2)))).Error.ShouldBe(AuthErrors.SecondFactorIncorrect);
        (await SignInAsync(account.Email, Password, Code(At(now - 1)))).ShouldBeSuccess();
        (await SignInAsync(account.Email, Password, Code(At(now)))).ShouldBeSuccess();
        (await SignInAsync(account.Email, Password, Code(At(now - 1)))).Error.ShouldBe(AuthErrors.SecondFactorIncorrect, "after T, T-1 is a replay");
        (await SignInAsync(account.Email, Password, Code(At(now + 1)))).ShouldBeSuccess();

        Count(1115, "checked: True").ShouldBe(2);
        Count(1120).ShouldBe(1);
        (await LastAcceptedStepAsync(account.UserId)).ShouldBe(now + 1);
    }

    // T4, with S1's row for the password change (9.10)
    [Fact]
    public async Task A_wrong_code_counts_and_a_right_password_alone_clears_nothing()
    {
        // A right password and five wrong codes lock the account.
        Enrolled guessed = await EnrolAsync("t4-codes");
        string[] wrong = WrongCodes(guessed.Key, MaxFailedAccessAttempts);
        for (int attempt = 0; attempt < MaxFailedAccessAttempts - 1; attempt++)
        {
            (await SignInAsync(guessed.Email, Password, Code(wrong[attempt]))).Error.ShouldBe(AuthErrors.SecondFactorIncorrect, $"attempt {attempt}");
        }

        (await SignInAsync(guessed.Email, Password, Code(wrong[^1]))).Error.ShouldBe(AuthErrors.AccountLockedOut);
        (await IsLockedOutAsync(guessed.UserId)).ShouldBeTrue();

        // Four wrong passwords, a right password without a code (which resets nothing), one more wrong password: locked.
        Enrolled mixed = await EnrolAsync("t4-passwords");
        for (int attempt = 0; attempt < MaxFailedAccessAttempts - 1; attempt++)
        {
            (await SignInAsync(mixed.Email, WrongPassword)).Error.ShouldBe(AuthErrors.InvalidCredentials, $"attempt {attempt}");
        }

        (await SignInAsync(mixed.Email, Password)).Error.ShouldBe(AuthErrors.SecondFactorRequired);
        (await AccountAsync(mixed.UserId)).AccessFailedCount.ShouldBe(MaxFailedAccessAttempts - 1, "the password alone gives nothing back");
        (await SignInAsync(mixed.Email, WrongPassword)).Error.ShouldBe(AuthErrors.AccountLockedOut);

        // A password change on an account with an authenticator gives nothing back either.
        Enrolled changing = await EnrolAsync("t4-change");
        (await SignInAsync(changing.Email, WrongPassword)).Error.ShouldBe(AuthErrors.InvalidCredentials);
        using (IServiceScope scope = CreateScope())
        {
            (await scope.ServiceProvider.GetRequiredService<IIdentityService>()
                .ChangePasswordAsync(changing.UserId, Password, NewPassword, Ct)).ShouldBeSuccess();
        }

        (await AccountAsync(changing.UserId)).AccessFailedCount.ShouldBe(1, "a password change gives no strike back on such an account");
    }

    // T4b (9.6.3, INT1)
    [Fact]
    public async Task Codes_sent_at_once_are_checked_one_at_a_time()
    {
        const int AtOnce = 12;
        Enrolled account = await EnrolAsync("t4b");
        string[] wrong = WrongCodes(account.Key, AtOnce + MaxFailedAccessAttempts - 1);
        int baseline = _events.Entries.Count;
        _held.Arm("AspNetUsers", parties: AtOnce);

        await Task.WhenAll(wrong.Take(AtOnce).Select(async code =>
        {
            await Task.Yield();
            (await SignInAsync(account.Email, Password, Code(code))).Error.ShouldBe(AuthErrors.SecondFactorIncorrect);
        }));

        _held.Arrived.ShouldBe(AtOnce, "every attempt read the same version of the account");
        var burst = _events.Entries.Skip(baseline).ToList();
        burst.Count(e => e.EventId.Id == 1115 && e.Message.EndsWith("(checked: True)", StringComparison.Ordinal)).ShouldBe(1);
        burst.Count(e => e.EventId.Id == 1115 && e.Message.EndsWith("(checked: False)", StringComparison.Ordinal)).ShouldBe(AtOnce - 1);
        burst.Count(e => e.EventId.Id == 1105).ShouldBe(0, "an attempt that was not checked guessed nothing");
        (await AccountAsync(account.UserId)).AccessFailedCount.ShouldBe(1);

        // Four more, one after another: the fifth strike locks.
        for (int attempt = 0; attempt < MaxFailedAccessAttempts - 2; attempt++)
        {
            (await SignInAsync(account.Email, Password, Code(wrong[AtOnce + attempt]))).Error.ShouldBe(AuthErrors.SecondFactorIncorrect);
        }

        (await SignInAsync(account.Email, Password, Code(wrong[^1]))).Error.ShouldBe(AuthErrors.AccountLockedOut);
        Count(1103).ShouldBe(1);
    }

    // T4c (9.6.3)
    [Fact]
    public async Task The_fifth_attempt_is_checked_and_a_right_code_there_signs_in()
    {
        Enrolled account = await EnrolAsync("t4c-right");
        string[] wrong = WrongCodes(account.Key, MaxFailedAccessAttempts - 1);
        foreach (string code in wrong)
        {
            (await SignInAsync(account.Email, Password, Code(code))).Error.ShouldBe(AuthErrors.SecondFactorIncorrect);
        }

        (await SignInAsync(account.Email, Password, Code(NextCode(account)))).ShouldBeSuccess();
        (await AccountAsync(account.UserId)).AccessFailedCount.ShouldBe(0);
        (await IsLockedOutAsync(account.UserId)).ShouldBeFalse("the lock its own strike set is lifted");
        (await SignInAsync(account.Email, Password, Code(NextCode(account)))).ShouldBeSuccess();

        Enrolled locked = await EnrolAsync("t4c-locked");
        foreach (string code in WrongCodes(locked.Key, MaxFailedAccessAttempts - 1))
        {
            (await SignInAsync(locked.Email, Password, Code(code))).Error.ShouldBe(AuthErrors.SecondFactorIncorrect);
        }

        (await SignInAsync(locked.Email, Password, Code(WrongCodes(locked.Key, MaxFailedAccessAttempts)[^1]))).Error.ShouldBe(AuthErrors.AccountLockedOut);
        Count(1103).ShouldBe(1);
        (await SignInAsync(locked.Email, Password, Code(NextCode(locked)))).Error.ShouldBe(AuthErrors.AccountLockedOut, "a right code while locked");
    }

    // T5
    [Fact]
    public async Task A_recovery_code_works_once()
    {
        Enrolled account = await EnrolAsync("t5-once");
        string code = account.RecoveryCodes[3];
        string typed = code.Replace("-", " ", StringComparison.Ordinal).ToLowerInvariant();

        (await SignInAsync(account.Email, Password, Recovery(typed))).ShouldBeSuccess().Methods.ShouldBe(TwoFactors);
        Count(1116, $"; {RecoveryCodes.Count - 1} left").ShouldBe(1);
        (await RecoveryCodeRowsAsync(account.UserId)).ShouldBe(RecoveryCodes.Count - 1);

        (await SignInAsync(account.Email, Password, Recovery(code))).Error.ShouldBe(AuthErrors.SecondFactorIncorrect);
        Count(1115, "checked: True").ShouldBe(1);
        (await AccountAsync(account.UserId)).AccessFailedCount.ShouldBe(1, "a spent recovery code is counted");
        (await RecoveryCodeRowsAsync(account.UserId)).ShouldBe(RecoveryCodes.Count - 1);
    }

    // T8
    [Fact]
    public async Task A_secret_no_key_reads_is_a_failure_that_counts_nothing_and_a_recovery_code_still_signs_in()
    {
        Enrolled account = await EnrolAsync("t8-unreadable");
        string foreignKey = string.Concat("integration-two-factor-gone-", new string('g', 16));
        await RewriteSeedAsync(account, ProtectorOf(foreignKey));

        (await SignInAsync(account.Email, Password, Code(NextCode(account)))).Error.ShouldBe(AuthErrors.SecondFactorUnreadable);
        (await AccountAsync(account.UserId)).AccessFailedCount.ShouldBe(0);
        Count(1115).ShouldBe(0);

        (await SignInAsync(account.Email, Password, Recovery(account.RecoveryCodes[0]))).ShouldBeSuccess();
    }

    // T8
    [Fact]
    public async Task A_secret_read_under_an_older_key_is_written_back_under_the_first()
    {
        Enrolled account = await EnrolAsync("t8-rotated");
        string older = await RewriteSeedAsync(account, ProtectorOf(OlderKey));

        (await SignInAsync(account.Email, Password, Code(NextCode(account)))).ShouldBeSuccess();

        string rewritten = (await AuthenticatorRowAsync(account.UserId)).ShouldNotBeNull().ProtectedSecret;
        rewritten.ShouldNotBe(older, StringComparer.Ordinal);
        ProtectorOf(FirstKey).TryUnprotect(account.UserId, rewritten, out byte[] seed, out bool underCurrent).ShouldBeTrue();
        underCurrent.ShouldBeTrue();
        seed.ShouldBe(TestTotp.DecodeBase32(account.Key));
    }

    /// <summary>The account's seed written back under another protector's key, as a rotation or a lost key leaves it.</summary>
    private async Task<string> RewriteSeedAsync(Enrolled account, SecondFactorProtector protector)
    {
        string envelope = protector.Protect(account.UserId, TestTotp.DecodeBase32(account.Key));
        using IServiceScope scope = CreateScope();
        (await scope.ServiceProvider.GetRequiredService<AppDbContext>().Set<TotpAuthenticator>()
            .Where(a => a.UserId == account.UserId)
            .ExecuteUpdateAsync(setters => setters.SetProperty(a => a.ProtectedSecret, envelope), Ct)).ShouldBe(1);
        return envelope;
    }
}
