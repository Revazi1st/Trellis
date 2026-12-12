using System.ComponentModel.DataAnnotations;

namespace Trellis.Persistence.Identity;

/// <summary>
/// The authenticator's settings, bound from <c>Authentication:SecondFactor</c> by
/// <see cref="DependencyInjection.AddSecondFactor"/> and validated at boot by the host that calls it (the API). The
/// services that read them take <c>IOptions&lt;SecondFactorOptions&gt;</c> and read <c>.Value</c> when they are called,
/// never in a constructor: a host that does not bind the section (the migration job, an integration test) still builds
/// them, holds the defaults (no key, no required role) and is refused only if it protects or reads a secret
/// (spec 9.6.4). No POCO is projected for this type, for the same reason.
/// </summary>
public sealed class SecondFactorOptions
{
    public const string SectionName = "Authentication:SecondFactor";

    /// <summary>
    /// What an authenticator app shows beside the account: the <c>otpauth</c> address's issuer, in its label and its
    /// parameter. The template engine renames the default with the project.
    /// </summary>
    [Required(AllowEmptyStrings = false, ErrorMessage = "Authentication:SecondFactor:Issuer is required.")]
    [MaxLength(64, ErrorMessage = "Authentication:SecondFactor:Issuer must be at most 64 characters.")]
    [RegularExpression("^[^:]+$", ErrorMessage = "Authentication:SecondFactor:Issuer must not contain a colon.")]
    public string Issuer { get; init; } = "Trellis";

    /// <summary>
    /// The keys that protect every authenticator secret at rest (AES-256-GCM under a key derived from each). The first
    /// protects; each is tried to read, and a secret read under a later one is written back under the first by the
    /// statement that accepts its next code. At least one, each 32 characters or more (the second rule is
    /// <see cref="DependencyInjection.AddSecondFactor"/>'s).
    /// </summary>
    [Required(ErrorMessage = "Authentication:SecondFactor:ProtectionKeys needs at least one key.")]
    [MinLength(1, ErrorMessage = "Authentication:SecondFactor:ProtectionKeys needs at least one key.")]
    public IReadOnlyList<string> ProtectionKeys { get; init; } = [];

    /// <summary>
    /// Roles whose users get no permission until their session signed in with a second factor (ADR-0034's amendment on
    /// the authenticator). Compared ordinally; every name must be a role of the catalogue (<c>Roles.Permissions</c>).
    /// </summary>
    public IReadOnlyList<string> RequiredForRoles { get; init; } = [];
}
