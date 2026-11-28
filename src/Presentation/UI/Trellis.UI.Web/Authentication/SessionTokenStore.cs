using Trellis.UI.Common.Services;

namespace Trellis.UI.Web.Authentication;

/// <summary>
/// A circuit's view of its browser's session: the <see cref="ITokenStore"/> of one scope, attached to the
/// <see cref="WebSession"/> the connection's cookie named (SessionAuthenticationStateProvider attaches
/// it). Every circuit of one session reads and writes the same pair and takes the same lock; a scope
/// with no session holds nothing. A pair never starts a session here: that takes the form post
/// (ISessionHost.StartSessionAsync).
/// </summary>
internal sealed class SessionTokenStore(WebSessionStore sessions) : ITokenStore, IDisposable
{
    private static readonly IDisposable Nothing = new NoLock();
    private readonly Lock _sync = new();
    private WebSession? _session;
    private bool _hadSession;

    /// <summary>Raised when the session ends without this scope having ended it: another circuit signed out, or it ran out.</summary>
    public event EventHandler? SessionEnded;

    /// <summary>Attaches this scope to a session (or to none); true when that changed what it is attached to.</summary>
    public bool Attach(WebSession? session)
    {
        lock (_sync)
        {
            if (ReferenceEquals(_session, session))
            {
                return false;
            }

            _session?.Ended -= OnEnded;
            _session = session;
            if (session is not null)
            {
                session.Ended += OnEnded;
                _hadSession = true;
            }

            return true;
        }
    }

    public ValueTask<string?> GetAccessTokenAsync() => ValueTask.FromResult(Pair()?.AccessToken);

    public ValueTask<string?> GetRefreshTokenAsync() => ValueTask.FromResult(Pair()?.RefreshToken);

    /// <summary>
    /// Stores a rotated pair in the session. A pair that arrives after the session ended is dropped (a rotation
    /// that finished after a sign-out or an expiry); a scope that never had a session throws, because a pair
    /// never starts one here.
    /// </summary>
    public ValueTask SetTokensAsync(string accessToken, string refreshToken)
    {
        WebSession? session;
        bool hadSession;
        lock (_sync)
        {
            session = _session;
            hadSession = _hadSession;
        }

        if (session is not null)
        {
            session.Replace(new TokenPair(accessToken, refreshToken));
            return ValueTask.CompletedTask;
        }

        if (hadSession)
        {
            return ValueTask.CompletedTask;
        }

        throw new InvalidOperationException(
            "This scope has no web session to store a token pair in. A web session starts with ISessionHost.StartSessionAsync, never by storing a pair.");
    }

    /// <summary>Ends the session for every circuit: this scope lets go first, so only the others are told.</summary>
    public ValueTask ClearAsync()
    {
        if (Detach() is { } session)
        {
            sessions.End(session, SessionEndReason.Closed);
        }

        return ValueTask.CompletedTask;
    }

    public ValueTask<IDisposable> LockAsync(CancellationToken cancellationToken = default)
        => Current() is { } session ? session.Gate.EnterAsync(cancellationToken) : ValueTask.FromResult(Nothing);

    /// <summary>
    /// A closing scope stops listening and ends nothing. It keeps its session: a rotation still in flight must
    /// store the pair it was issued, or the next refresh presents a consumed token and the API revokes every
    /// token of the user.
    /// </summary>
    public void Dispose()
    {
        lock (_sync)
        {
            _session?.Ended -= OnEnded;
        }
    }

    private WebSession? Current()
    {
        lock (_sync)
        {
            return _session;
        }
    }

    private TokenPair? Pair() => Current() is { } session ? sessions.Read(session) : null;

    private WebSession? Detach()
    {
        lock (_sync)
        {
            WebSession? session = _session;
            _session?.Ended -= OnEnded;
            _session = null;
            return session;
        }
    }

    private void OnEnded(object? sender, EventArgs e)
    {
        if (Detach() is not null)
        {
            SessionEnded?.Invoke(this, EventArgs.Empty);
        }
    }

    private sealed class NoLock : IDisposable
    {
        public void Dispose()
        {
        }
    }
}
