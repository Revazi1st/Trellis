using FluentValidation;

namespace Trellis.Application.Features.Auth.Reauthenticate;

/// <summary>
/// Shape only, bounded as at sign-in: a wrong password is one answer, and no rule says what a password looks like. A
/// second factor is a code or a recovery code, never both.
/// </summary>
internal sealed class ReauthenticateCommandValidator : AbstractValidator<ReauthenticateCommand>
{
    public ReauthenticateCommandValidator()
    {
        RuleFor(static c => c.Password).NotEmpty().MaximumLength(AuthInputLimits.PasswordMaxLength);
        this.BoundSecondFactor(static c => c.TwoFactorCode, static c => c.RecoveryCode);
    }
}
