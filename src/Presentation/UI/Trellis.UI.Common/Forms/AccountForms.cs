using System.ComponentModel.DataAnnotations;
using Trellis.Api.Contracts.Auth;

namespace Trellis.UI.Common.Forms;

// The account forms' models. Their DataAnnotations mirror the API's validators (ChangePasswordCommandValidator,
// and the re-authentication's, the confirmation's and the new codes' for the forms below it) so the common
// mistakes are caught before a round trip; the API stays the authority, and what it still rejects (a wrong
// password, a wrong code, a password rule) comes back through ServerValidation, under the input whose property
// the API's field names. The lengths are Application's AuthInputLimits, restated because UI.Common references
// only the contracts; ChangePasswordFormTests (ApiTests/Ui) fails when a limit and its restatement part.

/// <summary>The change-password form (<c>POST /auth/change-password</c>).</summary>
public sealed class ChangePasswordForm
{
    [Required]
    [MaxLength(128)]
    [Display(Name = "Current password")]
    public string CurrentPassword { get; set; } = string.Empty;

    [Required]
    [MinLength(8, ErrorMessage = "The new password needs at least {1} characters.")]
    [MaxLength(128)]
    [Display(Name = "New password")]
    public string NewPassword { get; set; } = string.Empty;

    /// <summary>Typed twice because nothing recovers a mistyped password: compared here, never sent.</summary>
    [Required]
    [Compare(nameof(NewPassword), ErrorMessage = "The two new passwords do not match.")]
    [Display(Name = "Confirm new password")]
    public string ConfirmNewPassword { get; set; } = string.Empty;

    public ChangePasswordRequest ToRequest() => new(CurrentPassword, NewPassword);
}

/// <summary>
/// The step-up prompt (<c>POST /auth/reauthenticate</c>): the password, and, when the account has an authenticator,
/// its code or one recovery code. The property names are the request's members, so the API's field errors land here.
/// </summary>
public sealed class StepUpForm : IValidatableObject
{
    [Required]
    [MaxLength(128)]
    [Display(Name = "Password")]
    public string Password { get; set; } = string.Empty;

    [Display(Name = "Authenticator code")]
    public string TwoFactorCode { get; set; } = string.Empty;

    [Display(Name = "Recovery code")]
    public string RecoveryCode { get; set; } = string.Empty;

    /// <summary>The account has an authenticator (the step-up status names <c>totp</c>): a code or a recovery code goes with the password.</summary>
    public bool AskForSecondFactor { get; set; }

    /// <summary>The user chose to send a recovery code in place of the authenticator's code.</summary>
    public bool UseRecoveryCode { get; set; }

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
        => AskForSecondFactor
            ? SecondFactorProof.Validate(UseRecoveryCode, TwoFactorCode, nameof(TwoFactorCode), RecoveryCode, nameof(RecoveryCode))
            : [];

    /// <summary>The request: the password, and exactly one of the code and the recovery code when the account has an authenticator.</summary>
    public ReauthenticateRequest ToRequest()
    {
        if (!AskForSecondFactor)
        {
            return new ReauthenticateRequest(Password);
        }

        return UseRecoveryCode
            ? new ReauthenticateRequest(Password, RecoveryCode: RecoveryCode)
            : new ReauthenticateRequest(Password, TwoFactorCode: TwoFactorCode);
    }
}

/// <summary>
/// "Turn on" (<c>POST /auth/two-factor/confirm</c>): a code of the pending key and the account's password, which a
/// request that gives the account a factor carries in its own body.
/// </summary>
public sealed class TwoFactorCodeForm
{
    [Required(ErrorMessage = "Enter the code from your authenticator app.")]
    [Display(Name = "Code from the app")]
    public string Code { get; set; } = string.Empty;

    [Required]
    [MaxLength(128)]
    [Display(Name = "Password")]
    public string Password { get; set; } = string.Empty;

    public ConfirmTwoFactorRequest ToRequest() => new(Code, Password);
}

/// <summary>"New recovery codes" (<c>POST /auth/two-factor/recovery-codes</c>): the account's password.</summary>
public sealed class NewRecoveryCodesForm
{
    [Required]
    [MaxLength(128)]
    [Display(Name = "Password")]
    public string Password { get; set; } = string.Empty;

    public RegenerateRecoveryCodesRequest ToRequest() => new(Password);
}

/// <summary>
/// The second factor's proof as the sign-in's second step and the step-up prompt both ask for it: whichever of the
/// authenticator's code and a recovery code the user chose must be there, said under that field.
/// </summary>
internal static class SecondFactorProof
{
    public static IEnumerable<ValidationResult> Validate(bool useRecoveryCode, string code, string codeMember, string recoveryCode, string recoveryCodeMember)
    {
        if (useRecoveryCode && string.IsNullOrWhiteSpace(recoveryCode))
        {
            return [new ValidationResult("Enter a recovery code.", [recoveryCodeMember])];
        }

        if (!useRecoveryCode && string.IsNullOrWhiteSpace(code))
        {
            return [new ValidationResult("Enter the code from your authenticator app.", [codeMember])];
        }

        return [];
    }
}
