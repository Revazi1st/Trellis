using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging;
using Trellis.Application.Abstractions;
using Trellis.Application.Authorization;
using Trellis.Application.Features.Auth;
using Trellis.SharedKernel.Results;

namespace Trellis.Persistence.Identity;

/// <summary>ASP.NET Core Identity-backed implementation of the application's identity port.</summary>
internal sealed class IdentityService(
    AppDbContext context,
    UserManager<ApplicationUser> userManager,
    RoleManager<IdentityRole<Guid>> roleManager,
    IRefreshTokenStore refreshTokens,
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
    /// cannot look up (<see cref="CanBeLookedUp"/>) is an unknown account: no account can hold one.
    /// </summary>
    public async Task<Result<AuthenticatedUser>> ValidateCredentialsAsync(string email, string password, CancellationToken cancellationToken)
    {
        ApplicationUser? user = CanBeLookedUp(email) ? await userManager.FindByEmailAsync(email) : null;

        if (user is null)
        {
            DummyPasswordHash.Verify(userManager.PasswordHasher, password);
            SecurityEventLog.LoginFailedUnknownAccount(logger, email);
            return Result.Failure<AuthenticatedUser>(AuthErrors.InvalidCredentials);
        }

        if (await userManager.IsLockedOutAsync(user))
        {
            SecurityEventLog.LoginRejectedLockedOut(logger, user.Id);
            return Result.Failure<AuthenticatedUser>(AuthErrors.AccountLockedOut);
        }

        if (!await userManager.CheckPasswordAsync(user, password))
        {
            // Counts toward lockout; Identity locks the account at the configured threshold. A count that
            // could not be saved (a concurrent sign-in updated the account first) is a failed sign-in the
            // lockout never saw, so it is a security event, not silence; the caller still gets its 401.
            IdentityResult counted = await userManager.AccessFailedAsync(user);
            if (!counted.Succeeded)
            {
                SecurityEventLog.FailedSignInNotCounted(logger, user.Id, CodesOf(counted));
            }

            if (await userManager.IsLockedOutAsync(user))
            {
                SecurityEventLog.AccountLockedOut(logger, user.Id);
                return Result.Failure<AuthenticatedUser>(AuthErrors.AccountLockedOut);
            }

            SecurityEventLog.LoginFailed(logger, user.Id);
            return Result.Failure<AuthenticatedUser>(AuthErrors.InvalidCredentials);
        }

        // The sign-in stands either way; a count left in place only brings a later lockout closer.
        IdentityResult reset = await userManager.ResetAccessFailedCountAsync(user);
        if (!reset.Succeeded)
        {
            SecurityEventLog.FailedSignInCountNotReset(logger, user.Id, CodesOf(reset));
        }

        return await BuildAuthenticatedUserAsync(user);
    }

    public async Task<Result<AuthenticatedUser>> GetUserAsync(Guid userId, CancellationToken cancellationToken)
    {
        ApplicationUser? user = await userManager.FindByIdAsync(userId.ToString());

        return user is null
            ? Result.Failure<AuthenticatedUser>(AuthErrors.InvalidCredentials)
            : await BuildAuthenticatedUserAsync(user);
    }

    /// <summary>
    /// Verifies as <see cref="ValidateCredentialsAsync"/> does (lockout first, a wrong password counted),
    /// then changes the password and revokes every live refresh token of the user in one transaction.
    /// UserManager saves a changed password at once, so on its own a fault before the revocation would
    /// leave the new password in force and every other session alive; inside one transaction the two
    /// stand or fall together. It runs inside the execution strategy because the retrying strategy
    /// refuses a user-initiated transaction otherwise; a retried attempt starts from a clean change
    /// tracker and loads the user again.
    /// <para>
    /// A retried attempt can find the change already made: an earlier attempt reached its commit (so Identity
    /// verified the current password there), the commit stood and its acknowledgement was lost. The current
    /// password then no longer matches, because the new one is in force. That attempt counts nothing,
    /// revokes again and answers success, so the caller is never told "incorrect" about a change that
    /// stands, and never spends a lockout strike on it. A retry after a fault before any commit is a first
    /// attempt again: a wrong current password is refused and counted.
    /// </para>
    /// </summary>
    public async Task<Result<AuthenticatedUser>> ChangePasswordAsync(
        Guid userId, string currentPassword, string newPassword, CancellationToken cancellationToken)
    {
        IExecutionStrategy strategy = context.Database.CreateExecutionStrategy();
        int attempt = 0;
        var commit = new CommitMarker();

        return await strategy.ExecuteAsync(
            async attemptToken =>
            {
                bool retried = attempt++ > 0;
                if (retried)
                {
                    context.ChangeTracker.Clear();
                }

                return await ChangePasswordOnceAsync(
                    userId, currentPassword, newPassword, retried && commit.Reached, commit, attemptToken);
            },
            cancellationToken);
    }

    private async Task<Result<AuthenticatedUser>> ChangePasswordOnceAsync(
        Guid userId, string currentPassword, string newPassword, bool retriedAfterACommit, CommitMarker commit,
        CancellationToken cancellationToken)
    {
        ApplicationUser? user = await userManager.FindByIdAsync(userId.ToString());
        if (user is null)
        {
            return Result.Failure<AuthenticatedUser>(AuthErrors.InvalidCredentials);
        }

        // Before anything is verified, as at sign-in: a 403 never confirms a password.
        if (await userManager.IsLockedOutAsync(user))
        {
            SecurityEventLog.PasswordChangeRejectedLockedOut(logger, user.Id);
            return Result.Failure<AuthenticatedUser>(AuthErrors.AccountLockedOut);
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
                // the revocation runs again, for whatever was stored since, and the caller gets its pair.
                return await RevokeAndCommitAsync(user, transaction, commit, cancellationToken);
            }

            // Nothing was saved. The transaction ends here, so that a counted failure below is saved on its own.
            await transaction.RollbackAsync(CancellationToken.None);
            return Result.Failure<AuthenticatedUser>(await RefuseChangeAsync(user, changed));
        }

        // The change stands either way; a count left in place only brings a later lockout closer.
        IdentityResult reset = await userManager.ResetAccessFailedCountAsync(user);
        if (!reset.Succeeded)
        {
            SecurityEventLog.FailedSignInCountNotReset(logger, user.Id, CodesOf(reset));
        }

        return await RevokeAndCommitAsync(user, transaction, commit, cancellationToken);
    }

    /// <summary>
    /// Every live refresh token of the user, the caller's own included (the handler issues the one that follows),
    /// revoked in the transaction that holds the new password, which this commits.
    /// </summary>
    private async Task<Result<AuthenticatedUser>> RevokeAndCommitAsync(
        ApplicationUser user, IDbContextTransaction transaction, CommitMarker commit, CancellationToken cancellationToken)
    {
        int revoked = await refreshTokens.RevokeAllAsync(user.Id, cancellationToken);
        commit.Reached = true;
        await transaction.CommitAsync(cancellationToken);

        SecurityEventLog.PasswordChanged(logger, user.Id, revoked);
        return await BuildAuthenticatedUserAsync(user);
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

    /// <summary>Effective permissions = the union of the "permission" claims across all the user's roles.</summary>
    private async Task<AuthenticatedUser> BuildAuthenticatedUserAsync(ApplicationUser user)
    {
        var permissions = new HashSet<string>(StringComparer.Ordinal);

        foreach (string roleName in await userManager.GetRolesAsync(user))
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
            [.. permissions]
#if (UseMultitenancy)
            , user.TenantId
#endif
            );
    }

    /// <summary>
    /// Set by an attempt of one password change on the line before its commit, and read by the attempts the
    /// execution strategy retries after it: only a retry after a commit was begun can be that commit's own change.
    /// </summary>
    private sealed class CommitMarker
    {
        public bool Reached { get; set; }
    }
}
