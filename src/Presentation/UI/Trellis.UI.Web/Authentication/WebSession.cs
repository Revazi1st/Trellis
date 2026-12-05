using Trellis.UI.Common.Services;

namespace Trellis.UI.Web.Authentication;

/// <summary>The API's token pair, as a session keeps it.</summary>
internal sealed record TokenPair(string AccessToken, string RefreshToken)
{
    /// <summary>Never the tokens: a record prints its members, and a pair must reach no log line or test output.</summary>
    public override string ToString() => nameof(TokenPair);
}

internal enum SessionEndReason
{
    /// <summary>Signed out, or the API refused its refresh token (the API's own events tell which).</summary>
    Closed,

    /// <summary>The browser started another session.</summary>
    Replaced,

    /// <summary>Its user started more sessions than the host keeps for one user; this was the least recently used.</summary>
    Displaced,
    Idle,
    Expired,
}

/// <summary>
/// One browser's session: the API's token pair, whose it is (for counting), when it started and was last
/// used, the gate every circuit of this session rotates the pair through, and an event for its end. Kept by
/// <see cref="WebSessionStore"/>; read and written by each circuit's <see cref="SessionTokenStore"/>.
/// </summary>
internal sealed class WebSession(string id, string? subject, TokenPair tokens, DateTimeOffset startedAt)
{
    private TokenPair? _tokens = tokens;
    private long _lastUsedTicks = startedAt.UtcTicks;

    public string Id { get; } = id;

    /// <summary>
    /// The subject the session's access token named when it started, for counting a user's sessions
    /// (WebSessionStore); null when it named none, and the sessions without one are counted together. Never
    /// read to decide who the user is: that is the access token's.
    /// </summary>
    public string? Subject { get; } = subject;

    public DateTimeOffset StartedAt { get; } = startedAt;

    public TokenGate Gate { get; } = new();

    /// <summary>Raised once, when the session ends, on the thread that ended it.</summary>
    public event EventHandler? Ended;

    /// <summary>The pair; null once the session has ended.</summary>
    public TokenPair? Tokens => Volatile.Read(ref _tokens);

    public DateTimeOffset LastUsedAt => new(Volatile.Read(ref _lastUsedTicks), TimeSpan.Zero);

    public void Touch(DateTimeOffset now) => Volatile.Write(ref _lastUsedTicks, now.UtcTicks);

    /// <summary>Stores a rotated pair. Ignored once the session has ended: a rotation that finishes after the end stores nothing.</summary>
    public void Replace(TokenPair tokens)
    {
        TokenPair? current;
        do
        {
            current = Volatile.Read(ref _tokens);
            if (current is null)
            {
                return;
            }
        }
        while (!ReferenceEquals(Interlocked.CompareExchange(ref _tokens, tokens, current), current));
    }

    /// <summary>
    /// Forgets the pair and tells every circuit that listens; true the first time only. Each listener is told
    /// on its own: one that throws is logged and neither keeps the others from hearing of the end nor stops
    /// the sign-out that ended the session before it revokes the refresh token.
    /// </summary>
    public bool End(ILogger logger)
    {
        if (Interlocked.Exchange(ref _tokens, null) is null)
        {
            return false;
        }

        EventHandler? ended = Ended;
        foreach (EventHandler listener in ended?.GetInvocationList().Cast<EventHandler>() ?? [])
        {
            try
            {
                listener(this, EventArgs.Empty);
            }
            catch (Exception exception)
            {
                logger.LogWarning(exception, "A circuit failed to take the end of its web session; the others were told");
            }
        }

        return true;
    }
}
