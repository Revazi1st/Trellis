using Microsoft.AspNetCore.Identity;
using Trellis.Application.Features.Auth;
using Trellis.SharedKernel.Domain;
using Trellis.SharedKernel.Results;

namespace Trellis.Persistence.Identity;

/// <summary>
/// Turns the <see cref="IdentityResult"/> of a refused password change into the use case's error. A
/// wrong current password and a stale account row are their own answers; a refusal of the update itself
/// (the account's validators, the store, or no error at all) is a fault of ours; a result with none of the
/// update's own refusals is <see cref="AuthErrors.PasswordRejected"/>, with one fixed sentence per rule, the
/// sentences a registration answers, and the code's own sentence for a rule a validator the project
/// registered adds. Identity's descriptions are never passed on.
/// </summary>
internal static class PasswordChangeErrors
{
    public static Error From(IdentityResult result, PasswordOptions password)
    {
        ArgumentNullException.ThrowIfNull(result);
        ArgumentNullException.ThrowIfNull(password);

        if (result.Errors.Any(static error => error.Code is nameof(IdentityErrorDescriber.PasswordMismatch)))
        {
            return AuthErrors.CurrentPasswordIncorrect;
        }

        if (result.Errors.Any(static error => error.Code is nameof(IdentityErrorDescriber.ConcurrencyFailure)))
        {
            return UnitOfWorkErrors.ConcurrencyConflict;
        }

        // Refusals of the update itself (the account's validators, the store): nothing the caller can fix.
        if (!result.Errors.Any() || result.Errors.Any(static error => error.Code is nameof(IdentityErrorDescriber.DefaultError)
                or nameof(IdentityErrorDescriber.InvalidUserName) or nameof(IdentityErrorDescriber.InvalidEmail)
                or nameof(IdentityErrorDescriber.DuplicateUserName) or nameof(IdentityErrorDescriber.DuplicateEmail)))
        {
            return AuthErrors.PasswordChangeFailed;
        }

        // Every other code is a password rule: Identity's six have a sentence, a validator the project
        // registered gets the code's own sentence, never the description it wrote.
        string[] sentences = [.. result.Errors
            .Select(error => IdentityErrorSentences.ForPasswordRule(error.Code, password) ?? AuthErrors.PasswordRejected.Description)
            .Distinct(StringComparer.Ordinal)];
        return AuthErrors.PasswordRejected with { Description = string.Join(" ", sentences) };
    }
}
