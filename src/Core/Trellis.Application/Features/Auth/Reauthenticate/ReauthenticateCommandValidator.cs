using FluentValidation;

namespace Trellis.Application.Features.Auth.Reauthenticate;

/// <summary>Shape only, bounded as at sign-in: a wrong password is one answer, and no rule says what a password looks like.</summary>
internal sealed class ReauthenticateCommandValidator : AbstractValidator<ReauthenticateCommand>
{
    public ReauthenticateCommandValidator()
        => RuleFor(static c => c.Password).NotEmpty().MaximumLength(AuthInputLimits.PasswordMaxLength);
}
