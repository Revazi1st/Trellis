using Trellis.UI.Common.Services;

namespace Trellis.UI.Web.Authentication;

/// <summary>
/// A circuit's view of its browser's session: the <see cref="ITokenStore"/> of one scope, attached to the
/// <see cref="WebSession"/> the connection's cookie named (SessionAuthenticationStateProvider attaches
/// it). Every circuit of one session reads and writes the same pair and takes the same lock; a scope
/// with no session holds nothing. A pair never starts a session here: that takes the form post
/// (ISessionHost.StartSessionAsync). What runs under the lock acts on the session whose gate it entered,
/// even when a reconnect re-attaches the scope meanwhile: a rotation stores into that session, and a
/// refusal or a sign-out ends that one.
/// </summary>
internal sealed class SessionTokenStore(WebSessionStore sessions) : ITokenStore, IDisposable
{
    private readonly Lock _sync = new();

    /// <summary>The session the caller's flow holds the lock of, from LockAsync until it leaves the lock.</summary>
    private readonly AsyncLocal<Bound?> _bound = new();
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
    /// Stores a rotated pair in the session (under the lock, the session whose gate the rotation entered). A pair
    /// that arrives after the session ended is dropped (a rotation that finished after a sign-out or an expiry);
    /// a scope that never had a session throws, because a pair never starts one here.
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

        if (Held() is { } bound)
        {
            session = bound.Session;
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

    /// <summary>
    /// Ends the session for every circuit: this scope lets go first, so only the others are told. Under the
    /// lock it ends the session whose gate the caller entered, and lets go of it only if it still holds it.
    /// </summary>
    public ValueTask ClearAsync()
    {
        if (Held() is { } bound)
        {
            if (bound.Session is { } locked)
            {
                _ = Detach(locked); // null when a reconnect re-attached the scope: the session ends all the same
                sessions.End(locked, SessionEndReason.Closed);
            }

            return ValueTask.CompletedTask;
        }

        if (Detach() is { } session)
        {
            sessions.End(session, SessionEndReason.Closed);
        }

        return ValueTask.CompletedTask;
    }

    /// <summary>
    /// Enters the gate of the session attached now and binds the caller's flow to that session until it leaves:
    /// the reads, SetTokensAsync and ClearAsync made under the lock act on it, wherever a reconnect re-attaches
    /// the scope meanwhile. The binding lives in the async flow of the method that awaits this call, so a caller
    /// awaits LockAsync itself: an async helper that awaits it and hands the lock back loses the binding when it
    /// returns, and what runs under the lock then acts on whatever the scope holds at each call. The binding counts
    /// only while the lock is held: not while the caller waits at the gate, and not in a flow forked under the lock
    /// once the lock is left.
    /// </summary>
    public ValueTask<IDisposable> LockAsync(CancellationToken cancellationToken = default)
    {
        // Not an async method, on purpose: a value an async method gives an AsyncLocal is gone when it returns,
        // and the caller's flow must keep this one until it leaves the lock.
        WebSession? session = Current();
        var bound = new Bound(this, session);
        _bound.Value = bound;
        return session is null ? ValueTask.FromResult<IDisposable>(bound.Enter(null)) : EnterAsync(session, bound, cancellationToken);
    }

    /// <summary>
    /// Stops hearing of the end of the session this scope holds, and keeps it: what it reads and stores still
    /// acts on that session, and nothing is announced when it ends. For a circuit about to leave: its document
    /// is posting the form that starts its next session (WebSessionHost), or it is closing (<see cref="Dispose"/>).
    /// </summary>
    public void StopListening()
    {
        lock (_sync)
        {
            _session?.Ended -= OnEnded;
        }
    }

    /// <summary>
    /// A closing scope stops listening and ends nothing. It keeps its session: a rotation still in flight must
    /// store the pair it was issued, or the next refresh presents a consumed token and the API revokes every
    /// token of the user.
    /// </summary>
    public void Dispose() => StopListening();

    private WebSession? Current()
    {
        lock (_sync)
        {
            return _session;
        }
    }

    /// <summary>Waits at the session's gate; touches no AsyncLocal, since what an async method sets there is gone when it returns.</summary>
    private static async ValueTask<IDisposable> EnterAsync(WebSession session, Bound bound, CancellationToken cancellationToken)
    {
        return bound.Enter(await session.Gate.EnterAsync(cancellationToken));
    }

    private Bound? Held() => _bound.Value is { Held: true } bound ? bound : null;

    private TokenPair? Pair()
    {
        WebSession? session = Held() is { } bound ? bound.Session : Current();
        return session is null ? null : sessions.Read(session);
    }

    /// <summary>
    /// Lets go of the session the scope holds and returns it; given <paramref name="only"/>, lets go only when that
    /// is the session the scope holds (a reconnect may have re-attached it since), and returns null otherwise.
    /// </summary>
    private WebSession? Detach(WebSession? only = null)
    {
        lock (_sync)
        {
            WebSession? session = _session;
            if (session is null || (only is not null && !ReferenceEquals(session, only)))
            {
                return null;
            }

            session.Ended -= OnEnded;
            _session = null;
            return session;
        }
    }

    // The end tells a snapshot of its listeners: a scope re-attached meanwhile hears of a session it no longer holds.
    private void OnEnded(object? sender, EventArgs e)
    {
        if (sender is WebSession ended && Detach(ended) is not null)
        {
            SessionEnded?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>A flow's hold on the lock: the session it entered (none when the scope held none), and the gate's exit.</summary>
    private sealed class Bound(SessionTokenStore store, WebSession? session) : IDisposable
    {
        public WebSession? Session { get; } = session;

        private volatile bool _held;

        public IDisposable? Exit { get; set; }

        public bool Held => _held;

        public Bound Enter(IDisposable? exit)
        {
            Exit = exit;
            _held = true;
            return this;
        }

        public void Dispose()
        {
            _held = false;
            if (ReferenceEquals(store._bound.Value, this))
            {
                store._bound.Value = null;
            }

            Exit?.Dispose();
        }
    }
}
