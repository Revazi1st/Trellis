using Trellis.Application.Abstractions;

namespace Trellis.Application.Authorization;

/// <summary>Custom claim types shared across the auth stack (token minting, role seeding, authorization policies).</summary>
public static class AuthClaims
{
    /// <summary>A single granted permission; a principal carries one of these per permission it holds.</summary>
    public const string Permission = "permission";

    /// <summary>When the access token's chain signed in, in seconds since the epoch (RFC 9068 2.2.1); absent when it is not known.</summary>
    public const string AuthenticationTime = "auth_time";

    /// <summary>How the access token's chain signed in: a JSON array of RFC 8176's values, also for one value.</summary>
    public const string AuthenticationMethods = "amr";

    /// <summary>The account's session epoch the access token's chain began under.</summary>
    public const string SessionEpoch = "session_epoch";

    /// <summary>
    /// <c>true</c> on an access token minted with no permission because a role of the user requires a second factor and
    /// the chain did not sign in with two (<c>Authentication:SecondFactor:RequiredForRoles</c>); absent otherwise.
    /// </summary>
    public const string SecondFactorRequired = "second_factor_required";

    private static readonly (AuthenticationMethods Method, string Name)[] MethodNames =
    [
        (Abstractions.AuthenticationMethods.Password, "pwd"),
        (Abstractions.AuthenticationMethods.OneTimePassword, "otp"),
        (Abstractions.AuthenticationMethods.SoftwareKey, "swk"),
        (Abstractions.AuthenticationMethods.MultipleFactors, "mfa"),
    ];

    /// <summary>The RFC 8176 names of the methods, in a fixed order: <c>pwd</c>, <c>otp</c>, <c>swk</c>, <c>mfa</c>.</summary>
    public static IReadOnlyList<string> NamesOf(AuthenticationMethods methods)
        => [.. MethodNames.Where(pair => methods.HasFlag(pair.Method)).Select(static pair => pair.Name)];

    /// <summary>The methods the names say; a name this code does not know is ignored.</summary>
    public static AuthenticationMethods Parse(IEnumerable<string> names)
        => names.Aggregate(
            Abstractions.AuthenticationMethods.None,
            static (methods, name) => methods | MethodNames.FirstOrDefault(pair => string.Equals(pair.Name, name, StringComparison.Ordinal)).Method);
}
