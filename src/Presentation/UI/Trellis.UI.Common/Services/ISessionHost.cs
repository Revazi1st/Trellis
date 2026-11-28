namespace Trellis.UI.Common.Services;

/// <summary>
/// Platform seam for the two moments a session begins and ends. A page calls it; the host decides what
/// "keep this pair" and "go there" mean. The default (<c>InProcessSessionHost</c>, registered by
/// <c>AddSharedUi</c> unless the host has registered its own) stores the pair in the host's
/// <see cref="ITokenStore"/> and navigates inside the application: all a host needs whose pages and
/// tokens live in one process. UI.Web has its own, because a browser keeps a session across a reload
/// only in a cookie, and only an HTTP response can write one (ADR-0015).
/// </summary>
public interface ISessionHost
{
    /// <summary>
    /// The API issued this pair for a user who has just proved who they are: make it this user's session
    /// and take them to <paramref name="returnUrl"/>, an address inside the application that the caller
    /// has already put through <c>LoginRedirect.LocalReturnUrl</c>, or to
    /// <c>LoginRedirect.StartPage</c> when it is null. The user may land on a freshly loaded page, so
    /// nothing the caller does after this call is certain to run.
    /// </summary>
    Task StartSessionAsync(string accessToken, string refreshToken, string? returnUrl, CancellationToken cancellationToken = default);

    /// <summary>Ends the session (forgotten at once, revoked at the API best-effort) and takes the user to sign-in.</summary>
    Task EndSessionAsync(CancellationToken cancellationToken = default);
}
