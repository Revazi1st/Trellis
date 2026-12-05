using System.Globalization;
using Microsoft.AspNetCore.Identity;

namespace Trellis.Persistence.Identity;

/// <summary>
/// One fixed sentence per password rule Identity can refuse a password by, for every answer that names
/// one (registration, password change). Identity's own descriptions are never passed on.
/// </summary>
internal static class IdentityErrorSentences
{
    /// <summary>The sentence for one of Identity's six password rules; null for any other code.</summary>
    public static string? ForPasswordRule(string code, PasswordOptions password)
    {
        ArgumentNullException.ThrowIfNull(password);

        return code switch
        {
            nameof(IdentityErrorDescriber.PasswordTooShort) => string.Create(
                CultureInfo.InvariantCulture, $"The password must be at least {password.RequiredLength} characters long."),
            nameof(IdentityErrorDescriber.PasswordRequiresUniqueChars) => string.Create(
                CultureInfo.InvariantCulture, $"The password must contain at least {password.RequiredUniqueChars} different characters."),
            nameof(IdentityErrorDescriber.PasswordRequiresDigit) => "The password must contain a digit.",
            nameof(IdentityErrorDescriber.PasswordRequiresLower) => "The password must contain a lower-case letter.",
            nameof(IdentityErrorDescriber.PasswordRequiresUpper) => "The password must contain an upper-case letter.",
            nameof(IdentityErrorDescriber.PasswordRequiresNonAlphanumeric) => "The password must contain a character that is neither a letter nor a digit.",
            _ => null,
        };
    }
}
