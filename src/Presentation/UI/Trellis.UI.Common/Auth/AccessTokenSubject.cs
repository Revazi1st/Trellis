namespace Trellis.UI.Common.Auth;

/// <summary>
/// The subject an access token names (its <c>sub</c> claim), read without validating the token, as
/// <c>JwtClaims</c> reads everything: the API is the authority. For a host that needs to tell one user's
/// sessions from another's (UI.Web bounds how many each may hold); never for deciding what a user may do.
/// </summary>
public static class AccessTokenSubject
{
    /// <summary>The token's subject; null when the token is not a JWT or names none.</summary>
    public static string? Read(string accessToken)
    {
        ArgumentNullException.ThrowIfNull(accessToken);
        string? subject = JwtClaims.Read(accessToken).FirstOrDefault(static claim => claim.Type == "sub")?.Value;
        return string.IsNullOrEmpty(subject) ? null : subject;
    }
}
