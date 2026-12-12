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

    /// <summary>
    /// A sign-in's, a re-authentication's and a password change's: a wrong password and a wrong second factor count
    /// toward the same lockout.
    /// </summary>
    public static readonly Error AccountLockedOut =
        Error.Forbidden("Auth.AccountLockedOut", "The account is temporarily locked after too many failed sign-in attempts. Try again later.");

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

    /// <summary>
    /// The first answer of a two-step sign-in: the password was right and the account has an authenticator, so the same
    /// request is sent again with a code or a recovery code. Nothing was counted. A 401: the caller is anonymous.
    /// </summary>
    public static readonly Error SecondFactorRequired =
        Error.Unauthorized("Auth.SecondFactorRequired", "A code from your authenticator app is required.");

    /// <summary>
    /// The code or recovery code of a sign-in was not accepted (wrong, a step already used, or an attempt that arrived
    /// while another attempt on the account was being counted, which is answered the same way unchecked). Counted
    /// toward the lockout.
    /// </summary>
    public static readonly Error SecondFactorIncorrect =
        Error.Unauthorized("Auth.SecondFactorIncorrect", "That code is not right.");

    /// <summary><see cref="SecondFactorRequired"/> behind a valid bearer (a re-authentication), at the field <c>twoFactorCode</c>.</summary>
    public static readonly Error TwoFactorCodeRequired =
        Error.Validation("Auth.TwoFactorCodeRequired", "A code from your authenticator app is required.");

    /// <summary>
    /// A code not accepted behind a valid bearer, at the member sent: a re-authentication's (counted, as at sign-in), or
    /// the confirmation's code against the pending key (not counted: the key is the caller's own, not yet a factor).
    /// </summary>
    public static readonly Error TwoFactorCodeIncorrect =
        Error.Validation("Auth.TwoFactorCodeIncorrect", "That code is not right.");

    /// <summary>The account has a confirmed authenticator already: a setup or a confirmation has nothing to do.</summary>
    public static readonly Error TwoFactorAlreadyEnabled =
        Error.Conflict("Auth.TwoFactorAlreadyEnabled", "Two-factor authentication is already on.");

    /// <summary>
    /// No pending key to confirm, or the pending key was replaced by another setup while this confirmation was under
    /// way: the code was computed from a key that is no longer the one stored.
    /// </summary>
    public static readonly Error TwoFactorNotSetUp =
        Error.Conflict("Auth.TwoFactorNotSetUp", "Start the setup again.");

    /// <summary>The account has no authenticator: there are no recovery codes to replace and nothing to switch off.</summary>
    public static readonly Error TwoFactorNotEnabled =
        Error.Conflict("Auth.TwoFactorNotEnabled", "Two-factor authentication is not on.");

    /// <summary>
    /// The authenticator's secret is stored under a key the server no longer has (a protection key removed while a secret
    /// still depended on it): a fault on our side, 500, and counted as nothing. A recovery code still signs in.
    /// </summary>
    public static readonly Error SecondFactorUnreadable =
        Error.Failure("Auth.SecondFactorUnreadable", "The authenticator could not be read. Sign in with a recovery code, then set the authenticator up again.");
}
