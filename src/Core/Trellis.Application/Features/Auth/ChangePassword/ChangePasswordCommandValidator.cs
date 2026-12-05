using FluentValidation;

namespace Trellis.Application.Features.Auth.ChangePassword;

/// <summary>
/// Shape only. The current password is bounded as at sign-in (no rule about what a password looks like:
/// a wrong one is one answer). The new one is bounded as at registration; what else it must satisfy is
/// Identity's password rules, which the change itself runs (IIdentityService.ChangePasswordAsync).
/// </summary>
internal sealed class ChangePasswordCommandValidator : AbstractValidator<ChangePasswordCommand>
{
    public ChangePasswordCommandValidator()
    {
        RuleFor(static c => c.CurrentPassword).NotEmpty().MaximumLength(AuthInputLimits.PasswordMaxLength);
        RuleFor(static c => c.NewPassword).NotEmpty()
            .MinimumLength(AuthInputLimits.PasswordMinLength)
            .MaximumLength(AuthInputLimits.PasswordMaxLength);
    }
}
