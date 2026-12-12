using FluentValidation;

namespace Trellis.Application.Features.Auth.RegenerateRecoveryCodes;

/// <summary>Shape only, bounded as at sign-in.</summary>
internal sealed class RegenerateRecoveryCodesCommandValidator : AbstractValidator<RegenerateRecoveryCodesCommand>
{
    public RegenerateRecoveryCodesCommandValidator()
        => RuleFor(static c => c.Password).NotEmpty().MaximumLength(AuthInputLimits.PasswordMaxLength);
}
