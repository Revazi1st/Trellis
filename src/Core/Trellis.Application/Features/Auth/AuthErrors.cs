using Trellis.SharedKernel.Results;

namespace Trellis.Application.Features.Auth;

public static class AuthErrors
{
    public static readonly Error InvalidCredentials =
        Error.Unauthorized("Auth.InvalidCredentials", "The email or password is incorrect.");

    public static readonly Error InvalidRefreshToken =
        Error.Unauthorized("Auth.InvalidRefreshToken", "The refresh token is invalid or has expired.");

    public static readonly Error EmailAlreadyInUse =
        Error.Conflict("Auth.EmailAlreadyInUse", "An account with this email already exists.");

    /// <summary>A sign-in's and a password change's: both count a wrong password toward the same lockout.</summary>
    public static readonly Error AccountLockedOut =
        Error.Forbidden("Auth.AccountLockedOut", "The account is temporarily locked after too many wrong passwords. Try again later.");

    public static readonly Error RegistrationClosed =
        Error.Forbidden("Auth.RegistrationClosed", "Self-registration is closed. Ask an administrator to create your account.");

    /// <summary>A 400, not a 401: the caller's token is good, the password typed into the form is not (ADR-0007's amendment on password change).</summary>
    public static readonly Error CurrentPasswordIncorrect =
        Error.Validation("Auth.CurrentPasswordIncorrect", "The current password is incorrect.");

    /// <summary>
    /// The new password breaks a password rule. Persistence answers this code with the rules that failed
    /// as its description (<c>with { Description = … }</c>); this sentence is the one for a rule it has
    /// no sentence for.
    /// </summary>
    public static readonly Error PasswordRejected =
        Error.Validation("Auth.PasswordRejected", "The new password cannot be used.");

    /// <summary>
    /// Step-up's refusal: the caller's session is current, but its sign-in is not recent enough, or not made with the
    /// account's second factor, for a change to the account itself. Written by the endpoint filter alone, with RFC
    /// 9470's challenge beside it (<c>insufficient_user_authentication</c>); a refresh would not help, since a refresh
    /// does not renew a sign-in, so the client signs in again (<c>POST /auth/reauthenticate</c>).
    /// </summary>
    public static readonly Error StepUpRequired =
        Error.Unauthorized("Auth.StepUpRequired", "Confirm that it is you: sign in again to continue.");

    /// <summary>Identity refused the update for a reason the caller cannot fix: a fault on our side, 500.</summary>
    public static readonly Error PasswordChangeFailed =
        Error.Failure("Auth.PasswordChangeFailed", "The password could not be changed. Try again later.");
}
