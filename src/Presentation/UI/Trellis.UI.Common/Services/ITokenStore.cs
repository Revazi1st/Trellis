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
    /// Enters the one place where a caller may rotate this store's pair or forget it (a refresh, a sign-out),
    /// and returns what leaves it (dispose it). One holder at a time among everything that shares the pair: a
    /// refresh token is single-use, and the API answers a second presentation by revoking every token of the
    /// user, so two holders of one pair must never present it at the same moment. A store whose pair is shared
    /// returns the shared gate (<see cref="TokenGate"/>); a store with nothing to guard returns at once. A host
    /// that drops the pair by itself when its session runs out does so without it. A store may bind what the
    /// caller does under the lock to the flow that entered it (UI.Web binds it to the session whose gate it
    /// entered), so a caller awaits this method itself and calls the store inside the lock: an async helper
    /// that awaits it and hands the lock back loses that binding when it returns. The binding counts only while
    /// the lock is held: not while the caller waits at the gate, and not in a flow forked under the lock once the
    /// lock is left.
    /// </summary>
    ValueTask<IDisposable> LockAsync(CancellationToken cancellationToken = default);
}
