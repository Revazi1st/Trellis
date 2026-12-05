using System.ComponentModel.DataAnnotations;
using Trellis.Api.Contracts.Auth;

namespace Trellis.UI.Common.Forms;

// The account forms' models. Their DataAnnotations mirror the API's validator (ChangePasswordCommandValidator)
// so the common mistakes are caught before a round trip; the API stays the authority, and what it still
// rejects (a wrong current password, a password rule) comes back through ServerValidation. The lengths are
// Application's AuthInputLimits, restated because UI.Common references only the contracts;
// ChangePasswordFormTests (ApiTests/Ui) fails when a limit and its restatement part.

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
