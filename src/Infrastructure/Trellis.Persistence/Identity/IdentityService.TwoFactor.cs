using System.Security.Cryptography;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Trellis.Application.Abstractions;
using Trellis.Application.Features.Auth;
using Trellis.Persistence.Identity.SecondFactor;
using Trellis.SharedKernel.Domain;
using Trellis.SharedKernel.Results;

namespace Trellis.Persistence.Identity;

/// <summary>
/// The authenticator's own requests (ADR-0034's amendment on the authenticator; spec 9.6.1 item 2, 9.6.2, 9.10 S1 to
/// S3). The two that create something a later sign-in accepts (<see cref="ConfirmTwoFactorAsync"/>,
/// <see cref="RegenerateRecoveryCodesAsync"/>) verify the account's password first, through the one member that
/// verifies a password, and only then look at the request's state and proof. Every change runs in the execution
/// strategy and one transaction whose first statement saves the account row through <c>UserManager</c> on the entity
/// the password was verified against, so an account changed since (a password change, an operator's reset) rolls the
/// block back as <see cref="UnitOfWorkErrors.ConcurrencyConflict"/>. A retried attempt reloads the row and decides by
/// its stamp: the one kept (nothing stood, a first attempt again), or one this call's own save wrote (the marker: its
/// commit stood and nothing was saved over it), whose change stands and whose writes it does again, never the checks.
/// Any other stamp is a change made in between, and a conflict.
/// </summary>
internal sealed partial class IdentityService
{
    private const int SeedBytes = 20;

    public async Task<Result<TwoFactorStatus>> GetTwoFactorStatusAsync(Guid userId, CancellationToken cancellationToken)
    {
        ApplicationUser? user = await userManager.FindByIdAsync(userId.ToString());
        if (user is null)
        {
            return Result.Failure<TwoFactorStatus>(AuthErrors.InvalidCredentials);
        }

        int left = user.TwoFactorEnabled ? await secondFactor.RecoveryCodes.CountAsync(userId, cancellationToken) : 0;
        return new TwoFactorStatus(user.TwoFactorEnabled, left, RequiresSecondFactor(await userManager.GetRolesAsync(user)));
    }

    /// <summary>
    /// A fresh key, pending: one statement replaces the key of a pending row (and its last step, back to 0), never a
    /// confirmed one; with no row to replace a new one is added for the command's unit of work to save, and two first
    /// setups racing lose at <c>PK_TotpAuthenticators</c> as <see cref="AuthErrors.TwoFactorAlreadyEnabled"/>.
    /// </summary>
    public async Task<Result<TwoFactorSetup>> SetUpTwoFactorAsync(Guid userId, CancellationToken cancellationToken)
    {
        ApplicationUser? user = await userManager.FindByIdAsync(userId.ToString());
        if (user is null)
        {
            return Result.Failure<TwoFactorSetup>(AuthErrors.InvalidCredentials);
        }

        if (user.TwoFactorEnabled)
        {
            return Result.Failure<TwoFactorSetup>(AuthErrors.TwoFactorAlreadyEnabled);
        }

        byte[] seed = RandomNumberGenerator.GetBytes(SeedBytes);
        string envelope = secondFactor.Protector.Protect(userId, seed);
        DateTimeOffset now = secondFactor.Clock.GetUtcNow();

        int replaced = await context.Set<TotpAuthenticator>()
            .Where(a => a.UserId == userId && a.ConfirmedAtUtc == null)
            .ExecuteUpdateAsync(
                setters => setters
                    .SetProperty(a => a.ProtectedSecret, envelope)
                    .SetProperty(a => a.LastAcceptedStep, 0L)
                    .SetProperty(a => a.CreatedAtUtc, now),
                cancellationToken);
        if (replaced == 0)
        {
            context.Set<TotpAuthenticator>().Add(new TotpAuthenticator { UserId = userId, ProtectedSecret = envelope, CreatedAtUtc = now });
        }

        string key = Base32.Encode(seed);
        return new TwoFactorSetup(key, AuthenticatorUri(secondFactor.Options.Value.Issuer, user.Email!, key));
    }

    public async Task<Result<TwoFactorEnrolment>> ConfirmTwoFactorAsync(
        Guid userId, string code, string password, CancellationToken cancellationToken)
    {
        ApplicationUser? user = await userManager.FindByIdAsync(userId.ToString());
        if (user is null)
        {
            return Result.Failure<TwoFactorEnrolment>(AuthErrors.InvalidCredentials);
        }

        // The password first, in every account state (P1); the stamp it leaves is what the block's writes depend on.
        Result passwordChecked = await VerifyPasswordAsync(user, password, AuthErrors.CurrentPasswordIncorrect);
        if (passwordChecked.IsFailure)
        {
            return Result.Failure<TwoFactorEnrolment>(passwordChecked.Error);
        }

        string verifiedStamp = user.ConcurrencyStamp!;
        if (user.TwoFactorEnabled)
        {
            return Result.Failure<TwoFactorEnrolment>(AuthErrors.TwoFactorAlreadyEnabled);
        }

        // The pending key as read now; the confirming statement names its envelope (INT2). Reading and comparing write
        // nothing, and a wrong code here is the caller's own pending key mistyped: not counted.
        StoredAuthenticator? pending = await secondFactor.Verifier.OpenAsync(userId, pending: true, cancellationToken);
        if (pending is not { Readable: true })
        {
            return Result.Failure<TwoFactorEnrolment>(AuthErrors.TwoFactorNotSetUp);
        }

        if (secondFactor.Verifier.Match(pending, code) is not { } step)
        {
            return Result.Failure<TwoFactorEnrolment>(AuthErrors.TwoFactorCodeIncorrect);
        }

        return await InStrategyAsync(
            (attempt, token) => ConfirmOnceAsync(user, verifiedStamp, pending, step, attempt, token),
            cancellationToken);
    }

    private async Task<Result<TwoFactorEnrolment>> ConfirmOnceAsync(
        ApplicationUser verified, string verifiedStamp, StoredAuthenticator pending, long step, Attempt attempt,
        CancellationToken cancellationToken)
    {
        Result<AttemptAccount> current = await AccountForAttemptAsync(verified, verifiedStamp, attempt);
        if (current.IsFailure)
        {
            return Result.Failure<TwoFactorEnrolment>(current.Error);
        }

        (ApplicationUser user, bool ownCommitStood) = current.Value;
        await using IDbContextTransaction transaction = await context.Database.BeginTransactionAsync(cancellationToken);

        // The account row first (S2, S3): saved under the stamp the password check left.
        Result saved = SavedOrConflict(await userManager.SetTwoFactorEnabledAsync(user, true), "Turning two-factor authentication on");
        if (saved.IsFailure)
        {
            return await RolledBackAsync<TwoFactorEnrolment>(transaction, saved.Error);
        }

        // A retry of this call's own commit finds the key confirmed with the envelope it read: the change stands and
        // is not checked again. Otherwise the confirming statement, keyed on that envelope.
        bool confirmed = ownCommitStood && await ConfirmedWithAsync(pending, cancellationToken)
            || await secondFactor.Verifier.ConfirmAsync(pending, step, cancellationToken);
        if (!confirmed)
        {
            Error refused = await ConfirmedWithAnyKeyAsync(user.Id, cancellationToken)
                ? AuthErrors.TwoFactorAlreadyEnabled
                : AuthErrors.TwoFactorNotSetUp;
            return await RolledBackAsync<TwoFactorEnrolment>(transaction, refused);
        }

        // The first set's text went with a lost answer, so a retry replaces them again.
        IReadOnlyList<string> codes = await secondFactor.RecoveryCodes.ReplaceAsync(user.Id, cancellationToken);
        SessionCutOff cutOff = await refreshTokens.RevokeAllInTransactionAsync(user.Id, cancellationToken);
        attempt.Commit.Reach(user.ConcurrencyStamp!);
        await transaction.CommitAsync(cancellationToken);

        SecurityEventLog.TwoFactorEnabled(logger, user.Id);
        SecurityEventLog.SessionsEnded(logger, user.Id, cutOff.Epoch, cutOff.RevokedCount);

        // A sign-in by the password and the code, both verified in this request, at the epoch the cut-off answered.
        var signedIn = new VerifiedUser(
            await BuildAuthenticatedUserAsync(user),
            cutOff.Epoch,
            AuthenticationMethods.Password | AuthenticationMethods.OneTimePassword | AuthenticationMethods.MultipleFactors);
        return new TwoFactorEnrolment(signedIn, codes);
    }

    public async Task<Result<IReadOnlyList<string>>> RegenerateRecoveryCodesAsync(
        Guid userId, string password, CancellationToken cancellationToken)
    {
        ApplicationUser? user = await userManager.FindByIdAsync(userId.ToString());
        if (user is null)
        {
            return Result.Failure<IReadOnlyList<string>>(AuthErrors.InvalidCredentials);
        }

        Result passwordChecked = await VerifyPasswordAsync(user, password, AuthErrors.CurrentPasswordIncorrect);
        if (passwordChecked.IsFailure)
        {
            return Result.Failure<IReadOnlyList<string>>(passwordChecked.Error);
        }

        string verifiedStamp = user.ConcurrencyStamp!;
        if (!user.TwoFactorEnabled)
        {
            return Result.Failure<IReadOnlyList<string>>(AuthErrors.TwoFactorNotEnabled);
        }

        return await InStrategyAsync(
            (attempt, token) => RegenerateOnceAsync(user, verifiedStamp, attempt, token),
            cancellationToken);
    }

    private async Task<Result<IReadOnlyList<string>>> RegenerateOnceAsync(
        ApplicationUser verified, string verifiedStamp, Attempt attempt, CancellationToken cancellationToken)
    {
        Result<AttemptAccount> current = await AccountForAttemptAsync(verified, verifiedStamp, attempt);
        if (current.IsFailure)
        {
            return Result.Failure<IReadOnlyList<string>>(current.Error);
        }

        ApplicationUser user = current.Value.User;
        await using IDbContextTransaction transaction = await context.Database.BeginTransactionAsync(cancellationToken);

        // The account row first (S2): a new set of codes writes it too, so it stands on the row the password was
        // verified against.
        Result saved = SavedOrConflict(await userManager.UpdateAsync(user), "Replacing the recovery codes");
        if (saved.IsFailure)
        {
            return await RolledBackAsync<IReadOnlyList<string>>(transaction, saved.Error);
        }

        if (!user.TwoFactorEnabled)
        {
            return await RolledBackAsync<IReadOnlyList<string>>(transaction, AuthErrors.TwoFactorNotEnabled);
        }

        IReadOnlyList<string> codes = await secondFactor.RecoveryCodes.ReplaceAsync(user.Id, cancellationToken);
        attempt.Commit.Reach(user.ConcurrencyStamp!);
        await transaction.CommitAsync(cancellationToken);

        SecurityEventLog.RecoveryCodesRegenerated(logger, user.Id);
        return Result.Success(codes);
    }

    public async Task<Result> DisableTwoFactorAsync(Guid userId, CancellationToken cancellationToken)
    {
        ApplicationUser? user = await userManager.FindByIdAsync(userId.ToString());
        if (user is null)
        {
            return Result.Failure(AuthErrors.InvalidCredentials);
        }

        if (!user.TwoFactorEnabled)
        {
            return Result.Failure(AuthErrors.TwoFactorNotEnabled);
        }

        string loadedStamp = user.ConcurrencyStamp!;
        return await InStrategyAsync(
            (attempt, token) => DisableOnceAsync(user, loadedStamp, attempt, token),
            cancellationToken);
    }

    private async Task<Result> DisableOnceAsync(ApplicationUser loaded, string loadedStamp, Attempt attempt, CancellationToken cancellationToken)
    {
        Result<AttemptAccount> current = await AccountForAttemptAsync(loaded, loadedStamp, attempt);
        if (current.IsFailure)
        {
            return Result.Failure(current.Error);
        }

        ApplicationUser user = current.Value.User;
        await using IDbContextTransaction transaction = await context.Database.BeginTransactionAsync(cancellationToken);

        // The account row first (S3), then the factor's rows; a retry of this call's own commit finds nothing left to
        // remove and moves the cut-off again.
        Result saved = SavedOrConflict(await userManager.SetTwoFactorEnabledAsync(user, false), "Turning two-factor authentication off");
        if (saved.IsFailure)
        {
            return await RolledBackAsync(transaction, saved.Error);
        }

        await context.Set<TotpAuthenticator>().Where(a => a.UserId == user.Id).ExecuteDeleteAsync(cancellationToken);
        await secondFactor.RecoveryCodes.DeleteAllAsync(user.Id, cancellationToken);
        SessionCutOff cutOff = await refreshTokens.RevokeAllInTransactionAsync(user.Id, cancellationToken);
        attempt.Commit.Reach(user.ConcurrencyStamp!);
        await transaction.CommitAsync(cancellationToken);

        SecurityEventLog.TwoFactorDisabled(logger, user.Id);
        SecurityEventLog.SessionsEnded(logger, user.Id, cutOff.Epoch, cutOff.RevokedCount);
        return Result.Success();
    }

    /// <summary>
    /// Runs one change in the execution strategy (which refuses a user-initiated transaction otherwise), with a clean
    /// change tracker on a retried attempt and a marker its attempts share.
    /// </summary>
    private async Task<TResult> InStrategyAsync<TResult>(
        Func<Attempt, CancellationToken, Task<TResult>> once, CancellationToken cancellationToken)
    {
        IExecutionStrategy strategy = context.Database.CreateExecutionStrategy();
        int attempts = 0;
        var commit = new CommitMarker();

        return await strategy.ExecuteAsync(
            async attemptToken =>
            {
                bool retried = attempts++ > 0;
                if (retried)
                {
                    context.ChangeTracker.Clear();
                }

                return await once(new Attempt(retried, commit), attemptToken);
            },
            cancellationToken);
    }

    /// <summary>
    /// The account row an attempt writes: on the first attempt the entity the check verified; on a retry the row
    /// reloaded, decided by evidence, as <see cref="ChangePasswordOnceAsync"/> decides: the stamp the check left means
    /// nothing stood (a first attempt again), a stamp this call's own save wrote means its commit stood and nothing was
    /// saved over it. Any other stamp, a password change or an operator's reset in between, is a conflict, whether or
    /// not an earlier attempt reached its commit.
    /// </summary>
    private async Task<Result<AttemptAccount>> AccountForAttemptAsync(ApplicationUser verified, string verifiedStamp, Attempt attempt)
    {
        if (!attempt.Retried)
        {
            return new AttemptAccount(verified, OwnCommitStood: false);
        }

        ApplicationUser? reloaded = await userManager.FindByIdAsync(verified.Id.ToString());
        if (reloaded is null)
        {
            return Result.Failure<AttemptAccount>(UnitOfWorkErrors.ConcurrencyConflict);
        }

        if (string.Equals(reloaded.ConcurrencyStamp, verifiedStamp, StringComparison.Ordinal))
        {
            return new AttemptAccount(reloaded, OwnCommitStood: false);
        }

        return attempt.Commit.Wrote(reloaded.ConcurrencyStamp)
            ? new AttemptAccount(reloaded, OwnCommitStood: true)
            : Result.Failure<AttemptAccount>(UnitOfWorkErrors.ConcurrencyConflict);
    }

    /// <summary>
    /// A save of the account row: a row changed since it was read is <see cref="UnitOfWorkErrors.ConcurrencyConflict"/>;
    /// any other refusal is a fault (the account's own validators, the store), never an expected outcome.
    /// </summary>
    private static Result SavedOrConflict(IdentityResult result, string operation)
    {
        if (result.Succeeded)
        {
            return Result.Success();
        }

        if (result.Errors.Any(static error => error.Code is nameof(IdentityErrorDescriber.ConcurrencyFailure)))
        {
            return Result.Failure(UnitOfWorkErrors.ConcurrencyConflict);
        }

        IdentitySeed.EnsureSucceeded(result, operation);
        return Result.Success();
    }

    private async Task<Result<T>> RolledBackAsync<T>(IDbContextTransaction transaction, Error error)
    {
        _ = await RolledBackAsync(transaction, error); // its answer is this error, returned typed below
        return Result.Failure<T>(error);
    }

    /// <summary>
    /// The block's writes go (<c>CancellationToken.None</c>: an abandoned rollback would leave them to the connection's
    /// fate), and so does the tracked row whose save was refused or rolled back.
    /// </summary>
    private async Task<Result> RolledBackAsync(IDbContextTransaction transaction, Error error)
    {
        await transaction.RollbackAsync(CancellationToken.None);
        context.ChangeTracker.Clear();
        return Result.Failure(error);
    }

    private Task<bool> ConfirmedWithAsync(StoredAuthenticator pending, CancellationToken cancellationToken)
        => context.Set<TotpAuthenticator>()
            .AnyAsync(a => a.UserId == pending.UserId && a.ConfirmedAtUtc != null && a.ProtectedSecret == pending.Envelope, cancellationToken);

    private Task<bool> ConfirmedWithAnyKeyAsync(Guid userId, CancellationToken cancellationToken)
        => context.Set<TotpAuthenticator>().AnyAsync(a => a.UserId == userId && a.ConfirmedAtUtc != null, cancellationToken);

    /// <summary>
    /// Key-Uri-Format: the issuer in the label and as a parameter, both URL-encoded, the account the e-mail, the key in
    /// base32 without padding, six digits (SHA-1 and 30 seconds are the defaults every app assumes).
    /// </summary>
    internal static string AuthenticatorUri(string issuer, string email, string key)
    {
        string encodedIssuer = Uri.EscapeDataString(issuer);
        return $"otpauth://totp/{encodedIssuer}:{Uri.EscapeDataString(email)}?secret={key}&issuer={encodedIssuer}&digits=6";
    }

    /// <summary>One attempt of a change: whether the strategy retried it, and the marker its attempts share.</summary>
    private sealed record Attempt(bool Retried, CommitMarker Commit);

    /// <summary>The account row an attempt writes, and whether it is this call's own earlier commit, standing.</summary>
    private sealed record AttemptAccount(ApplicationUser User, bool OwnCommitStood);
}
