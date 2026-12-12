using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using Microsoft.EntityFrameworkCore;
using Trellis.Application.Abstractions;
using Trellis.Application.Features.Auth;
using Trellis.Persistence.Idempotency;
using Trellis.Persistence.Identity;
using Trellis.SharedKernel.Results;

namespace Trellis.Persistence;

/// <summary>
/// The unique constraints whose violation is an expected outcome, each with the <see cref="Error"/> it
/// stands for (ADR-0018, amendment of 2026-10-11). A constraint is listed by the name its configuration
/// pins, never matched by pattern: a unique violation nobody registered here is a fault the model did not
/// foresee and still throws — a 500 with an Error log, not a guessed 409.
/// <para>
/// Registering one is a deliberate act: pin the name in the entity's configuration, add the row below,
/// and race it in a test (<c>RegistrationRaceTests</c>, <c>IdempotencyStoreTests</c>).
/// </para>
/// <para>
/// <c>UniqueConstraintTests</c> guards the map itself at the commit boundary: a registered constraint comes
/// back as its <see cref="Result"/>, and an unregistered one beside it (Identity's <c>RoleNameIndex</c>)
/// still throws, so a map widened to "any unique violation is a Conflict" fails it. It also walks the
/// model: every unique index and key is registered here or named there as a fault on purpose, with the
/// reason no two requests can race to it, and every name below is one the model still holds.
/// </para>
/// </summary>
internal static class UniqueConstraintErrors
{
    private static readonly FrozenDictionary<string, Error> ByConstraintName = new Dictionary<string, Error>(StringComparer.Ordinal)
    {
        // Two first requests with one Idempotency-Key raced to the commit; the winner's reservation stands.
        [IdempotencyKeyConfiguration.PrimaryKeyName] = IdempotencyErrors.Duplicate,

        // Two registrations of one e-mail both passed Identity's lookups; its unique user name (the e-mail) decides.
        [ApplicationUserConfiguration.UserNameIndexName] = AuthErrors.EmailAlreadyInUse,

        // Two first setups of one user's authenticator both found no row to replace; the one that inserted first stands.
        [TotpAuthenticatorConfiguration.PrimaryKeyName] = AuthErrors.TwoFactorAlreadyEnabled,
    }.ToFrozenDictionary(StringComparer.Ordinal);

    /// <summary>The constraint names the map registers, which <c>UniqueConstraintTests</c> holds to the model.</summary>
    public static ImmutableArray<string> RegisteredNames => ByConstraintName.Keys;

    /// <summary>
    /// The error a registered unique constraint's violation stands for. False for every other failure,
    /// which the caller lets propagate.
    /// </summary>
    public static bool TryMap(DbUpdateException exception, [NotNullWhen(true)] out Error? error)
    {
        if (PostgresDialect.TryGetViolatedUniqueConstraint(exception, out string? constraintName))
        {
            return ByConstraintName.TryGetValue(constraintName, out error);
        }

        error = null;
        return false;
    }
}
