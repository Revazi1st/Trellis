namespace Trellis.UI.Common.Services;

/// <summary>
/// Platform seam for the session's token pair. The host decides where the pair lives and who shares it:
/// UI.Web keeps it on the server under the browser's session cookie, so every circuit of one browser
/// session reads and writes the same pair; a device host keeps it in the platform's secure storage.
/// Components never touch it: <c>TokenAuthenticationStateProvider</c> does.
/// </summary>
public interface ITokenStore
{
    ValueTask<string?> GetAccessTokenAsync();

    ValueTask<string?> GetRefreshTokenAsync();

    ValueTask SetTokensAsync(string accessToken, string refreshToken);

    ValueTask ClearAsync();

    /// <summary>
    /// Enters the one place where this store's pair may be rotated or forgotten, and returns what leaves
    /// it (dispose it). One holder at a time among everything that shares the pair: a refresh token is
    /// single-use, and the API answers a second presentation by revoking every token of the user, so two
    /// holders of one pair must never present it at the same moment. A store whose pair is shared returns
    /// the shared gate (<see cref="TokenGate"/>); a store with nothing to guard returns at once.
    /// </summary>
    ValueTask<IDisposable> LockAsync(CancellationToken cancellationToken = default);
}
