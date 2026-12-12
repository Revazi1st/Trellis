using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging;
using Trellis.Application.Abstractions;
using Trellis.Application.Authorization;
using Trellis.Application.Features.Auth;
using Trellis.Persistence.Identity.SecondFactor;
using Trellis.SharedKernel.Results;

namespace Trellis.Persistence.Identity;

/// <summary>
/// ASP.NET Core Identity-backed implementation of the application's identity port. The second factor (ADR-0034's
/// amendment on the authenticator) is this repository's own code: <see cref="TotpVerifier"/> and
/// <see cref="RecoveryCodeStore"/>; Identity keeps the flag (<c>TwoFactorEnabled</c>) and the lockout.
/// <para>
/// The options are read when a member needs them, never here: a host that binds no <c>Authentication:SecondFactor</c>
/// section (the migration job) still constructs this service (spec 9.6.4).
/// </para>
/// </summary>
internal sealed partial class IdentityService(
    AppDbContext context,
    UserManager<ApplicationUser> userManager,
    RoleManager<IdentityRole<Guid>> roleManager,
    IRefreshTokenStore refreshTokens,
    SecondFactorCollaborators secondFactor,
    ILogger<IdentityService> logger) : IIdentityService
{
    /// <summary>The account was created but could not be given its role; both were rolled back. A fault on our side: 500.</summary>
    private static readonly Error RoleAssignmentFailed = Error.Failure(
        "Auth.RegistrationFailed",
        "The account could not be set up, so nothing was created. Try again later.");

    /// <summary>
    /// Creates the account and gives it the Member role as one unit. UserManager saves after each call,
    /// so on its own a failed role assignment would leave an account that signs in with no permissions
    /// and whose e-mail can never register again; inside one transaction a failure — a reported
    /// <see cref="IdentityResult"/> or an exception — rolls the account back with it. The transaction
    /// runs inside the execution strategy because the retrying strategy refuses a user-initiated one
    /// otherwise; a retried attempt starts from a clean change tracker.
    /// <para>
    /// Two registrations of one e-mail can both pass the lookup below and Identity's own uniqueness check;
    /// the second INSERT then loses at the unique user-name index, which <see cref="UniqueConstraintErrors"/>
    /// turns into the same 409 <see cref="AuthErrors.EmailAlreadyInUse"/> a sequential duplicate gets.
    /// </para>
    /// <para>
    /// An e-mail Identity cannot look up (<see cref="CanBeLookedUp"/>) is refused before the lookup with the
    /// 400 Identity's own refusal of an e-mail gets (<see cref="RegistrationErrors.EmailRejected"/>).
    /// </para>
    /// </summary>
    public async Task<Result<Guid>> RegisterAsync(string email, string password, CancellationToken cancellationToken)
    {
        if (!CanBeLookedUp(email))
        {
            return Result.Failure<Guid>(RegistrationErrors.EmailRejected);
        }

        if (await userManager.FindByEmailAsync(email) is not null)
        {
            return Result.Failure<Guid>(AuthErrors.EmailAlreadyInUse);
        }

        IExecutionStrategy strategy = context.Database.CreateExecutionStrategy();
        int attempt = 0;

        return await strategy.ExecuteAsync(
            async attemptToken =>
            {
                if (attempt++ > 0)
                {
                    context.ChangeTracker.Clear();
                }

                return await CreateMemberAsync(email, password, attemptToken);
            },
            cancellationToken);
    }

    private async Task<Result<Guid>> CreateMemberAsync(string email, string password, CancellationToken cancellationToken)
    {
        await using IDbContextTransaction transaction = await context.Database.BeginTransactionAsync(cancellationToken);

        var user = new ApplicationUser
        {
            UserName = email,
            Email = email,
#if (UseMultitenancy)
            // Self-registration provisions a fresh tenant; the registrant is its first user. Joining
            // an existing tenant is an invitation flow this template does not ship (ADR-0022).
            TenantId = Guid.CreateVersion7().ToString(),
#endif
        };
        IdentityResult created;
        try
        {
            created = await userManager.CreateAsync(user, password);
        }
        catch (DbUpdateException exception) when (UniqueConstraintErrors.TryMap(exception, out Error? expected))
        {
            // A concurrent registration committed this e-mail between our checks and this INSERT. The
            // aborted transaction goes, and so does the tracked user, so nothing later in this scope
            // mistakes it for a persisted one.
            await transaction.RollbackAsync(CancellationToken.None);
            context.ChangeTracker.Clear();
            return Result.Failure<Guid>(expected);
        }

        if (!created.Succeeded)
        {
            return Result.Failure<Guid>(RegistrationErrors.From(created, userManager.Options.Password));
        }

        IdentityResult assigned = await userManager.AddToRoleAsync(user, Roles.Member);

        if (!assigned.Succeeded)
        {
            // The account goes with the role (CancellationToken.None: an abandoned rollback would leave the
            // row to the connection's fate). The tracked rows go too, so nothing later in this scope
            // mistakes them for persisted ones.
            await transaction.RollbackAsync(CancellationToken.None);
            context.ChangeTracker.Clear();
            logger.LogWarning(
                "Registration rolled back: assigning the {Role} role failed ({Errors})",
                Roles.Member,
                CodesOf(assigned));
            return Result.Failure<Guid>(RoleAssignmentFailed);
        }

        await transaction.CommitAsync(cancellationToken);
        return user.Id;
    }

    /// <summary>
    /// An unknown e-mail and a wrong password both answer <see cref="AuthErrors.InvalidCredentials"/>
    /// after the same password-hash work. A locked account answers <see cref="AuthErrors.AccountLockedOut"/>
    /// whatever password is supplied: the lockout check runs before the password check, so a 403 never
    /// confirms a password (docs/threat-model.md accepts that it confirms the account exists). An e-mail Identity
    /// cannot look up (<see cref="CanBeLookedUp"/>) is an unknown account: no account can hold one. The session epoch it
    /// answers is the one of the row that held the password hash, read in the same lookup: a sign-in that verified the
    /// password just before a cut-off committed begins its chain at the epoch the cut-off ended.
    /// </summary>
    public async Task<Result<VerifiedUser>> ValidateCredentialsAsync(
        string email, string password, SecondFactorProof? proof, CancellationToken cancellationToken)
    {
        ApplicationUser? user = CanBeLookedUp(email) ? await userManager.FindByEmailAsync(email) : null;

        if (user is null)
        {
            DummyPasswordHash.Verify(userManager.PasswordHasher, password);
            SecurityEventLog.LoginFailedUnknownAccount(logger, email);
            return Result.Failure<VerifiedUser>(AuthErrors.InvalidCredentials);
        }

        return await VerifySignInAsync(user, password, proof, AuthErrors.InvalidCredentials, cancellationToken);
    }

    /// <summary>
    /// A sign-in of the caller's own account, for step-up: the account the bearer names, found by its id (no dummy hash
    /// for a missing one: the bearer already says the account exists, so there is no timing to hide), verified exactly
    /// as <see cref="ValidateCredentialsAsync"/> verifies, with the same events. A wrong password is answered as the
    /// password change answers one (<see cref="AuthErrors.CurrentPasswordIncorrect"/>): the caller's token was good, so
    /// the answer must not tell a client to refresh and resend.
    /// </summary>
    public async Task<Result<VerifiedUser>> ReauthenticateAsync(
        Guid userId, string password, SecondFactorProof? proof, CancellationToken cancellationToken)
    {
        ApplicationUser? user = await userManager.FindByIdAsync(userId.ToString());

        return user is null
            ? Result.Failure<VerifiedUser>(AuthErrors.InvalidCredentials)
            : await VerifySignInAsync(user, password, proof, AuthErrors.CurrentPasswordIncorrect, cancellationToken);
    }

    /// <summary>
    /// The password, as every request that carries one verifies it (spec 9.10, S1): the lockout first, then the password
    /// (a wrong one counted, and answered <paramref name="wrongPassword"/> unless it locked the account), then the count
    /// reset, only when the account has no second factor: on one that has, the second factor gives the count back,
    /// never the password alone (9.6.3). It asks for no proof in any account state and answers no user: a sign-in goes
    /// on through <see cref="VerifySignInAsync"/>, a request that creates a factor builds its user after its commit.
    /// </summary>
    private async Task<Result> VerifyPasswordAsync(ApplicationUser user, string password, Error wrongPassword)
    {
        if (await userManager.IsLockedOutAsync(user))
        {
            SecurityEventLog.LoginRejectedLockedOut(logger, user.Id);
            return Result.Failure(AuthErrors.AccountLockedOut);
        }

        if (!await userManager.CheckPasswordAsync(user, password))
        {
            // Counts toward lockout; Identity locks the account at the configured threshold. A count that
            // could not be saved (a concurrent sign-in updated the account first) is a failed sign-in the
            // lockout never saw, so it is a security event, not silence; the caller still gets its refusal.
            IdentityResult counted = await userManager.AccessFailedAsync(user);
            if (!counted.Succeeded)
            {
                SecurityEventLog.FailedSignInNotCounted(logger, user.Id, CodesOf(counted));
            }

            if (await userManager.IsLockedOutAsync(user))
            {
                SecurityEventLog.AccountLockedOut(logger, user.Id);
                return Result.Failure(AuthErrors.AccountLockedOut);
            }

            SecurityEventLog.LoginFailed(logger, user.Id);
            return Result.Failure(wrongPassword);
        }

        if (!user.TwoFactorEnabled)
        {
            await ResetFailedCountAsync(user);
        }

        return Result.Success();
    }

    /// <summary>
    /// A sign-in once the account is found: <see cref="VerifyPasswordAsync"/>, then, on an account with a second
    /// factor, the proof in 9.6.3's order: none is <see cref="AuthErrors.SecondFactorRequired"/> (nothing counted,
    /// nothing reset, no event); a code's seed is opened first (<see cref="AuthErrors.SecondFactorUnreadable"/>, not
    /// counted); the attempt is counted, and checked only if the count was saved; a right one gives the count back (and
    /// lifts a lock its own count set). Answers the user at the epoch of <paramref name="user"/>, the row the password
    /// hash was read from.
    /// </summary>
    private async Task<Result<VerifiedUser>> VerifySignInAsync(
        ApplicationUser user, string password, SecondFactorProof? proof, Error wrongPassword, CancellationToken cancellationToken)
    {
        Result passwordChecked = await VerifyPasswordAsync(user, password, wrongPassword);
        if (passwordChecked.IsFailure)
        {
            return Result.Failure<VerifiedUser>(passwordChecked.Error);
        }

        if (!user.TwoFactorEnabled)
        {
            // The entity the lookup returned: the epoch read with the hash, never read again.
            return new VerifiedUser(await BuildAuthenticatedUserAsync(user), user.SessionEpoch, AuthenticationMethods.Password);
        }

        if (proof is null)
        {
            return Result.Failure<VerifiedUser>(AuthErrors.SecondFactorRequired);
        }

        Result<bool> checkedProof = await CountThenCheckAsync(user, proof, cancellationToken);
        if (checkedProof.IsFailure)
        {
            return Result.Failure<VerifiedUser>(checkedProof.Error);
        }

        return new VerifiedUser(
            await BuildAuthenticatedUserAsync(user),
            user.SessionEpoch,
            AuthenticationMethods.Password | AuthenticationMethods.OneTimePassword | AuthenticationMethods.MultipleFactors);
    }

    /// <summary>
    /// Steps 4 to 6 of 9.6.3 for an account with a confirmed authenticator and a right password. An attempt is counted
    /// before it is checked, and checked only if Identity saved the count: of attempts that read the same version of
    /// the account at once, one is checked, so a burst buys one check for one strike.
    /// </summary>
    private async Task<Result<bool>> CountThenCheckAsync(ApplicationUser user, SecondFactorProof proof, CancellationToken cancellationToken)
    {
        StoredAuthenticator? authenticator = null;
        if (proof.Code is not null)
        {
            authenticator = await secondFactor.Verifier.OpenAsync(user.Id, pending: false, cancellationToken);
            if (authenticator is not { Readable: true })
            {
                // No configured key opens the seed (or the row went with an operator's reset under this request): a
                // fault of ours, not a guess, so nothing is counted. A recovery code still signs in.
                return Result.Failure<bool>(AuthErrors.SecondFactorUnreadable);
            }
        }

        IdentityResult counted = await userManager.AccessFailedAsync(user);
        if (!counted.Succeeded)
        {
            // Another attempt on the account moved the row first: this one is not checked, and is answered as a wrong
            // code is. The tracked row Identity refused to save goes, so nothing later saves it again.
            context.Entry(user).State = EntityState.Detached;
            SecurityEventLog.SecondFactorFailed(logger, user.Id, @checked: false);
            return Result.Failure<bool>(AuthErrors.SecondFactorIncorrect);
        }

        bool lockedByThisAttempt = await userManager.IsLockedOutAsync(user);
        TotpOutcome outcome = authenticator is not null
            ? await secondFactor.Verifier.CheckAsync(authenticator, proof.Code!, cancellationToken)
            : await RedeemAsync(user.Id, proof.RecoveryCode!, cancellationToken);

        if (outcome == TotpOutcome.Accepted)
        {
            await GiveTheStrikeBackAsync(user, lockedByThisAttempt);
            if (authenticator is null)
            {
                int left = await secondFactor.RecoveryCodes.CountAsync(user.Id, cancellationToken);
                SecurityEventLog.RecoveryCodeRedeemed(logger, user.Id, left);
            }

            return true;
        }

        if (lockedByThisAttempt)
        {
            SecurityEventLog.AccountLockedOut(logger, user.Id);
            return Result.Failure<bool>(AuthErrors.AccountLockedOut);
        }

        if (outcome == TotpOutcome.Replayed)
        {
            SecurityEventLog.TwoFactorCodeReplayed(logger, user.Id);
        }
        else
        {
            SecurityEventLog.SecondFactorFailed(logger, user.Id, @checked: true);
        }

        return Result.Failure<bool>(AuthErrors.SecondFactorIncorrect);
    }

    private async Task<TotpOutcome> RedeemAsync(Guid userId, string recoveryCode, CancellationToken cancellationToken)
        => await secondFactor.RecoveryCodes.RedeemAsync(userId, recoveryCode, cancellationToken) ? TotpOutcome.Accepted : TotpOutcome.Incorrect;

    /// <summary>
    /// After a right second factor: the count back to zero, and the lock lifted when this request's own count set it.
    /// The sign-in stands either way; a failed save is event 1106, and the row Identity refused to save leaves the
    /// tracker (nothing later in the request saves it again, or reads it).
    /// </summary>
    private async Task GiveTheStrikeBackAsync(ApplicationUser user, bool lockedByThisAttempt)
    {
        if (!await ResetFailedCountAsync(user) || !lockedByThisAttempt)
        {
            return;
        }

        IdentityResult lifted = await userManager.SetLockoutEndDateAsync(user, null);
        if (!lifted.Succeeded)
        {
            SecurityEventLog.FailedSignInCountNotReset(logger, user.Id, CodesOf(lifted));
            context.Entry(user).State = EntityState.Detached;
        }
    }

    /// <summary>
    /// The count reset after a correct sign-in. Identity leaves the row whose save it refused (a concurrent update of the
    /// account came first) tracked as modified, which the request's unit of work would save again and fail on, so it is
    /// taken out of the tracker, not read again, and the sign-in commits only its token. False when it was refused.
    /// </summary>
    private async Task<bool> ResetFailedCountAsync(ApplicationUser user)
    {
        IdentityResult reset = await userManager.ResetAccessFailedCountAsync(user);
        if (reset.Succeeded)
        {
            return true;
        }

        SecurityEventLog.FailedSignInCountNotReset(logger, user.Id, CodesOf(reset));
        context.Entry(user).State = EntityState.Detached;
        return false;
    }

    public async Task<Result<AuthenticatedUser>> GetUserAsync(Guid userId, CancellationToken cancellationToken)
    {
        ApplicationUser? user = await userManager.FindByIdAsync(userId.ToString());

        return user is null
            ? Result.Failure<AuthenticatedUser>(AuthErrors.InvalidCredentials)
            : await BuildAuthenticatedUserAsync(user);
    }

    /// <summary>
    /// One projection of the account row as the database holds it (never a tracked entity, which holds the epoch as
    /// it was loaded): its session epoch, and whether a second factor is on (Identity's <c>TwoFactorEnabled</c>).
    /// </summary>
    public async Task<SessionFacts?> GetSessionFactsAsync(Guid userId, CancellationToken cancellationToken)
        => await context.Set<ApplicationUser>()
            .Where(u => u.Id == userId)
            .Select(static u => new SessionFacts(u.SessionEpoch, u.TwoFactorEnabled))
            .FirstOrDefaultAsync(cancellationToken);

    /// <summary>
    /// Verifies as <see cref="ValidateCredentialsAsync"/> does (lockout first, a wrong password counted),
    /// then changes the password and moves the account's session cut-off in one transaction. UserManager
    /// saves a changed password at once, so on its own a fault before the cut-off would leave the new
    /// password in force and every other session alive; inside one transaction the two stand or fall
    /// together. It runs inside the execution strategy because the retrying strategy
    /// refuses a user-initiated transaction otherwise; a retried attempt starts from a clean change
    /// tracker and loads the user again.
    /// <para>
    /// A retried attempt can find the change already made: an earlier attempt reached its commit (so Identity
    /// verified the current password there), the commit stood and its acknowledgement was lost. The current
    /// password then no longer matches, because the new one is in force. That attempt counts nothing,
    /// moves the cut-off again (so a token stored between the two commits is dead too) and answers success
    /// at the epoch that second cut-off answered, so the caller is never told "incorrect" about a change
    /// that stands, and never spends a lockout strike on it. A retry after a fault before any commit is a first
    /// attempt again: a wrong current password is refused and counted.
    /// </para>
    /// </summary>
    public async Task<Result<VerifiedUser>> ChangePasswordAsync(
        Guid userId, string currentPassword, string newPassword, CancellationToken cancellationToken)
        => await InStrategyAsync(
            (attempt, token) => ChangePasswordOnceAsync(
                userId, currentPassword, newPassword, attempt.Retried && attempt.Commit.Reached, attempt.Commit, token),
            cancellationToken);

    private async Task<Result<VerifiedUser>> ChangePasswordOnceAsync(
        Guid userId, string currentPassword, string newPassword, bool retriedAfterACommit, CommitMarker commit,
        CancellationToken cancellationToken)
    {
        ApplicationUser? user = await userManager.FindByIdAsync(userId.ToString());
        if (user is null)
        {
            return Result.Failure<VerifiedUser>(AuthErrors.InvalidCredentials);
        }

        // Before anything is verified, as at sign-in: a 403 never confirms a password.
        if (await userManager.IsLockedOutAsync(user))
        {
            SecurityEventLog.PasswordChangeRejectedLockedOut(logger, user.Id);
            return Result.Failure<VerifiedUser>(AuthErrors.AccountLockedOut);
        }

        await using IDbContextTransaction transaction = await context.Database.BeginTransactionAsync(cancellationToken);

        // One hash verification, the cost of a sign-in. Identity checks the new password against its rules
        // only once the current one matched, and saves only when both passed.
        IdentityResult changed = await userManager.ChangePasswordAsync(user, currentPassword, newPassword);
        if (!changed.Succeeded)
        {
            if (retriedAfterACommit && await AnEarlierAttemptChangedItAsync(user, changed, newPassword))
            {
                // The earlier attempt committed and its answer was lost: the change stands. Nothing is counted;
                // the cut-off moves again, for whatever was stored since, and the caller gets its pair.
                return await RevokeAndCommitAsync(user, transaction, commit, cancellationToken);
            }

            // Nothing was saved. The transaction ends here, so that a counted failure below is saved on its own.
            await transaction.RollbackAsync(CancellationToken.None);
            return Result.Failure<VerifiedUser>(await RefuseChangeAsync(user, changed));
        }

        // The change stands either way; a count left in place only brings a later lockout closer. On an account with a
        // second factor the password alone gives nothing back, a changed one included: the factor does (9.6.3, S1).
        if (!user.TwoFactorEnabled)
        {
            IdentityResult reset = await userManager.ResetAccessFailedCountAsync(user);
            if (!reset.Succeeded)
            {
                SecurityEventLog.FailedSignInCountNotReset(logger, user.Id, CodesOf(reset));
            }
        }

        return await RevokeAndCommitAsync(user, transaction, commit, cancellationToken);
    }

    /// <summary>
    /// The account's session cut-off, which ends every session of the user, the caller's own included (the handler
    /// issues the pair that follows, at the epoch this answers), moved in the transaction that holds the new password,
    /// which this commits. The cut-off is recorded here, after the commit: a change rolled back records none.
    /// </summary>
    private async Task<Result<VerifiedUser>> RevokeAndCommitAsync(
        ApplicationUser user, IDbContextTransaction transaction, CommitMarker commit, CancellationToken cancellationToken)
    {
        SessionCutOff cutOff = await refreshTokens.RevokeAllInTransactionAsync(user.Id, cancellationToken);
        commit.Reached = true;
        await transaction.CommitAsync(cancellationToken);

        SecurityEventLog.PasswordChanged(logger, user.Id, cutOff.RevokedCount);
        SecurityEventLog.SessionsEnded(logger, user.Id, cutOff.Epoch, cutOff.RevokedCount);

        // A sign-in by the password just verified, and by nothing else, at the epoch the cut-off answered.
        return new VerifiedUser(await BuildAuthenticatedUserAsync(user), cutOff.Epoch, AuthenticationMethods.Password);
    }

    /// <summary>
    /// Whether a retried attempt's refusal is the earlier attempt's own change: the current password no longer
    /// matches because the new one is in force. Only the caller who sent the new password can be answered so.
    /// </summary>
    private async Task<bool> AnEarlierAttemptChangedItAsync(ApplicationUser user, IdentityResult refused, string newPassword)
        => refused.Errors.Any(static error => error.Code is nameof(IdentityErrorDescriber.PasswordMismatch))
           && await userManager.CheckPasswordAsync(user, newPassword);

    /// <summary>The answer to a change Identity refused; a wrong current password is counted toward lockout first.</summary>
    private async Task<Error> RefuseChangeAsync(ApplicationUser user, IdentityResult refused)
    {
        Error error = PasswordChangeErrors.From(refused, userManager.Options.Password);

        if (ReferenceEquals(error, AuthErrors.CurrentPasswordIncorrect))
        {
            // As at sign-in: counted, and a count that could not be saved is a security event, not silence.
            IdentityResult counted = await userManager.AccessFailedAsync(user);
            if (!counted.Succeeded)
            {
                SecurityEventLog.FailedSignInNotCounted(logger, user.Id, CodesOf(counted));
            }

            if (await userManager.IsLockedOutAsync(user))
            {
                SecurityEventLog.AccountLockedOut(logger, user.Id);
                return AuthErrors.AccountLockedOut;
            }

            SecurityEventLog.PasswordChangeWrongCurrentPassword(logger, user.Id);
            return error;
        }

        // Identity may have changed the tracked user before it refused (a stale row is found at the save):
        // drop it, so nothing later in this scope saves a password that was not accepted.
        context.ChangeTracker.Clear();
        if (ReferenceEquals(error, AuthErrors.PasswordChangeFailed))
        {
            SecurityEventLog.PasswordChangeNotSaved(logger, user.Id, CodesOf(refused));
        }

        return error;
    }

    /// <summary>
    /// Whether Identity can look the e-mail up at all. It finds an account by the e-mail's normalised form, and its
    /// normaliser (<see cref="UpperInvariantLookupNormalizer"/>, <see cref="string.Normalize()"/> underneath) throws
    /// an <see cref="ArgumentException"/> for text .NET calls invalid Unicode: a lone surrogate, which the JSON reader
    /// already refuses, and U+FFFE, which it lets through and neither validator looks for. Out of a lookup that
    /// exception would be a 500 an anonymous caller could ask for at will. The same text cannot be stored either
    /// (creating an account normalises it the same way), so no account holds such an e-mail.
    /// <para>
    /// The framework has no way to ask without the exception (<see cref="string.IsNormalized()"/> throws the same one),
    /// and the set of refused characters is the platform's, so the question is put to the normaliser the lookup uses,
    /// and its refusal is caught at that one call. That is not a fault swallowed: the call has one input, the caller's
    /// text, and does no I/O, so all it can refuse is that text.
    /// </para>
    /// </summary>
    private bool CanBeLookedUp(string email)
    {
        try
        {
            _ = userManager.NormalizeEmail(email);
            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    /// <summary>Identity's error codes only: its descriptions can repeat what the user typed.</summary>
    private static string CodesOf(IdentityResult result) => string.Join(", ", result.Errors.Select(static error => error.Code));

    /// <summary>
    /// Effective permissions = the union of the "permission" claims across all the user's roles; and the two facts the one
    /// mint decides <c>RequiredForRoles</c> with, read when the request arrives (the setting is read here, not at boot).
    /// </summary>
    private async Task<AuthenticatedUser> BuildAuthenticatedUserAsync(ApplicationUser user)
    {
        var permissions = new HashSet<string>(StringComparer.Ordinal);
        IList<string> roles = await userManager.GetRolesAsync(user);

        foreach (string roleName in roles)
        {
            if (await roleManager.FindByNameAsync(roleName) is { } role)
            {
                IEnumerable<string> rolePermissions = (await roleManager.GetClaimsAsync(role))
                    .Where(static claim => string.Equals(claim.Type, AuthClaims.Permission, StringComparison.Ordinal))
                    .Select(static claim => claim.Value);

                foreach (string permission in rolePermissions)
                {
                    permissions.Add(permission);
                }
            }
        }

        return new AuthenticatedUser(
            user.Id,
            user.Email!,
            [.. permissions],
            SecondFactorRequired: RequiresSecondFactor(roles),
            HasSecondFactor: user.TwoFactorEnabled
#if (UseMultitenancy)
            , user.TenantId
#endif
            );
    }

    /// <summary>Whether a role of the user is listed in <c>Authentication:SecondFactor:RequiredForRoles</c>, compared ordinally.</summary>
    private bool RequiresSecondFactor(IEnumerable<string> roles)
    {
        IReadOnlyList<string> required = secondFactor.Options.Value.RequiredForRoles;
        return required.Count > 0 && roles.Any(role => required.Contains(role, StringComparer.Ordinal));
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

    /// <summary>One attempt of a change: whether the strategy retried it, and the marker its attempts share.</summary>
    private sealed record Attempt(bool Retried, CommitMarker Commit);

    /// <summary>
    /// Set by an attempt of one change on the line before its commit, and read by the attempts the execution strategy
    /// retries after it: only a retry after a commit was begun can be that commit's own change. Reaching a commit
    /// proves nothing stood, so a factor change also keeps the account stamp each such attempt's save wrote: a reloaded
    /// row carrying one of them is this call's own commit, standing, with nothing saved over it since.
    /// </summary>
    private sealed class CommitMarker
    {
        private readonly HashSet<string> _accountStamps = new(StringComparer.Ordinal);

        public bool Reached { get; set; }

        /// <summary>The commit is reached by a block whose save of the account row wrote <paramref name="accountStamp"/>.</summary>
        public void Reach(string accountStamp)
        {
            _accountStamps.Add(accountStamp);
            Reached = true;
        }

        /// <summary>Whether a commit this call reached would have left the account row with this stamp.</summary>
        public bool Wrote(string? accountStamp) => accountStamp is not null && _accountStamps.Contains(accountStamp);
    }
}
