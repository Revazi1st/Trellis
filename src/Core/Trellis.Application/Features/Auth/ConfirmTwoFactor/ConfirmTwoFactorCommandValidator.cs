using FluentValidation;

namespace Trellis.Application.Features.Auth.ConfirmTwoFactor;

/// <summary>Shape only: the code and the password are present and bounded; whether either is right is the port's.</summary>
internal sealed class ConfirmTwoFactorCommandValidator : AbstractValidator<ConfirmTwoFactorCommand>
{
    public ConfirmTwoFactorCommandValidator()
    {
        RuleFor(static c => c.Code).NotEmpty().MaximumLength(AuthInputLimits.TwoFactorCodeMaxLength);
        RuleFor(static c => c.Password).NotEmpty().MaximumLength(AuthInputLimits.PasswordMaxLength);
    }
}
