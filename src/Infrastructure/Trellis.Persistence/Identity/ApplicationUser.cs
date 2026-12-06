using Microsoft.AspNetCore.Identity;

namespace Trellis.Persistence.Identity;

/// <summary>The ASP.NET Core Identity user, keyed by GUID to match the rest of the model.</summary>
public sealed class ApplicationUser : IdentityUser<Guid>
{
    /// <summary>
    /// The account's session cut-off, a counter: every chain of refresh tokens carries the epoch it began under and is
    /// alive only while that epoch is this one. A sign-out everywhere, a password change and a detected replay move it
    /// (<see cref="RefreshTokenStore"/>'s two conditional statements), which ends every chain that began before. No
    /// entity update writes it (<see cref="ApplicationUserConfiguration"/>), so a stale save of the row Identity loaded
    /// before a cut-off cannot put the old epoch back.
    /// </summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Major Code Smell", "S1144:Unused private types or members should be removed",
        Justification = "EF Core sets the epoch through this setter when it loads the user; nothing else may.")]
    public int SessionEpoch { get; private set; }

#if (UseMultitenancy)
    /// <summary>
    /// The one tenant this user belongs to (ADR-0022). Minted into every access token as the
    /// "tenant" claim; the API never accepts a tenant from anywhere else. Identity itself is
    /// global — this is an attribute of the user, not a filter on the user table.
    /// </summary>
    public string TenantId { get; set; } = null!;
#endif
}
