using System.Linq.Expressions;
using FluentValidation;

namespace Trellis.Application.Features.Auth;

/// <summary>
/// The rules a request's two optional second-factor members share (sign-in and re-authentication): each bounded, and
/// not both at once, each refusal at a member that was sent, naming the other one.
/// </summary>
internal static class SecondFactorRules
{
    public const string OneSecondFactorCode = "Auth.OneSecondFactor";

    public static void BoundSecondFactor<T>(
        this AbstractValidator<T> validator,
        Expression<Func<T, string?>> twoFactorCode,
        Expression<Func<T, string?>> recoveryCode)
    {
        Func<T, string?> code = twoFactorCode.Compile();
        Func<T, string?> recovery = recoveryCode.Compile();

        validator.RuleFor(twoFactorCode)
            .MaximumLength(AuthInputLimits.TwoFactorCodeMaxLength)
            .Must((request, value) => string.IsNullOrEmpty(value) || string.IsNullOrEmpty(recovery(request)))
            .WithErrorCode(OneSecondFactorCode)
            .WithMessage("Send a code from the authenticator app or a recovery code, not both: recoveryCode is set too.");
        validator.RuleFor(recoveryCode)
            .MaximumLength(AuthInputLimits.RecoveryCodeMaxLength)
            .Must((request, value) => string.IsNullOrEmpty(value) || string.IsNullOrEmpty(code(request)))
            .WithErrorCode(OneSecondFactorCode)
            .WithMessage("Send a code from the authenticator app or a recovery code, not both: twoFactorCode is set too.");
    }
}
