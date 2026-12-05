using System.Buffers.Text;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using Microsoft.Extensions.Options;
using Trellis.UI.Common.Auth;

namespace Trellis.UI.Web.Authentication;

/// <summary>
/// The web host's sessions, in this process's memory: a restart ends them all, and a second instance has
/// its own (docs/deployment.md). Also the pairs parked between a sign-in in a circuit and the form post
/// that starts its session, each under a ticket that works once and for a minute. A dropped ticket's pair,
/// like an expired session's, is not revoked: nobody holds it, and it runs out at the API by itself; so is
/// a session whose post was aborted before its cookie reached the browser, which ends at the idle limit.
/// One user holds at most <c>Session:MaxSessionsPerUser</c> of the sessions.
/// </summary>
internal sealed class WebSessionStore(TimeProvider time, IOptions<WebSessionOptions> options, ILogger<WebSessionStore> logger)
{
    /// <summary>How long a parked pair waits for its form post.</summary>
    public static readonly TimeSpan HandoffLifetime = TimeSpan.FromSeconds(60);

    private readonly ConcurrentDictionary<string, WebSession> _sessions = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, (TokenPair Tokens, DateTimeOffset ParkedAt)> _parked = new(StringComparer.Ordinal);
    private readonly TimeSpan _idleTimeout = TimeSpan.FromHours(options.Value.IdleTimeoutHours);
    private readonly TimeSpan _lifetime = TimeSpan.FromDays(options.Value.AbsoluteLifetimeDays);
    private readonly int _maxSessionsPerUser = options.Value.MaxSessionsPerUser;

    /// <summary>The sessions that have not ended (for the facts).</summary>
    public IReadOnlyList<WebSession> Live => [.. _sessions.Values];

    /// <summary>How many pairs wait for their form post (for the facts).</summary>
    public int Parked => _parked.Count;

    /// <summary>Parks a pair the API has just issued and returns the ticket that starts its session.</summary>
    public string Park(string accessToken, string refreshToken)
    {
        string ticket = NewId();
        _parked[ticket] = (new TokenPair(accessToken, refreshToken), time.GetUtcNow());
        return ticket;
    }

    /// <summary>
    /// Starts the session a ticket was parked for, under a new id; null for a ticket that is unknown, used or
    /// older than a minute. <paramref name="replaces"/> is the session the same browser holds and the caller
    /// is about to end: it does not count against the user's limit.
    /// </summary>
    public WebSession? Start(string? ticket, WebSession? replaces = null)
    {
        DateTimeOffset now = time.GetUtcNow();
        if (string.IsNullOrEmpty(ticket)
            || !_parked.TryRemove(ticket, out (TokenPair Tokens, DateTimeOffset ParkedAt) parked)
            || now - parked.ParkedAt > HandoffLifetime)
        {
            return null;
        }

        var session = new WebSession(NewId(), AccessTokenSubject.Read(parked.Tokens.AccessToken), parked.Tokens, now);
        _sessions[session.Id] = session;
        SessionLog.Started(logger);
        EndTheLeastRecentlyUsedBeyondTheLimit(session, replaces);
        return session;
    }

    /// <summary>The live session with this id; null when there is none, or it has just run out (which ends it).</summary>
    public WebSession? Find(string? sessionId)
        => !string.IsNullOrEmpty(sessionId) && _sessions.TryGetValue(sessionId, out WebSession? session) && !RanOut(session)
            ? session
            : null;

    /// <summary>The session's pair, counted as a use; null when it has ended or has just run out.</summary>
    public TokenPair? Read(WebSession session)
    {
        if (RanOut(session))
        {
            return null;
        }

        session.Touch(time.GetUtcNow());
        return session.Tokens;
    }

    /// <summary>Ends a session: gone from here, its pair forgotten, its circuits told. False when it had ended already.</summary>
    public bool End(WebSession session, SessionEndReason reason)
    {
        // An id is minted once (Start), so the key never names another session.
        _sessions.TryRemove(session.Id, out _);
        if (!session.End(logger))
        {
            return false;
        }

        SessionLog.Ended(logger, reason);
        return true;
    }

    /// <summary>Ends every session that ran out and drops every ticket nobody came for; returns how many sessions ended.</summary>
    public int Sweep()
    {
        DateTimeOffset now = time.GetUtcNow();
        foreach (KeyValuePair<string, (TokenPair Tokens, DateTimeOffset ParkedAt)> parked in _parked)
        {
            if (now - parked.Value.ParkedAt > HandoffLifetime)
            {
                _parked.TryRemove(parked);
            }
        }

        return _sessions.Values.Count(RanOut);
    }

    /// <summary>
    /// One user holds at most MaxSessionsPerUser sessions here, whatever issued their pairs (a sign-in, a
    /// password change): beyond it the least recently used ends, its circuits told and its pair dropped
    /// like an expired session's (nobody else ever held it). Sessions whose token named no subject count
    /// as one user's.
    /// </summary>
    private void EndTheLeastRecentlyUsedBeyondTheLimit(WebSession started, WebSession? replaces)
    {
        WebSession[] others = [.. _sessions.Values
            .Where(session => !ReferenceEquals(session, started)
                && !ReferenceEquals(session, replaces)
                && string.Equals(session.Subject, started.Subject, StringComparison.Ordinal))
            .OrderBy(static session => session.LastUsedAt)
            .ThenBy(static session => session.StartedAt)];

        // The started one stays with the others, so others.Length + 1 - limit of them end.
        for (int index = 0; index <= others.Length - _maxSessionsPerUser; index++)
        {
            _ = End(others[index], SessionEndReason.Displaced); // false when it had ended meanwhile: nothing more to do
        }
    }

    /// <summary>True when the session has ended, ending it first when its idle timeout or its lifetime has passed.</summary>
    private bool RanOut(WebSession session)
    {
        DateTimeOffset now = time.GetUtcNow();
        if (now - session.StartedAt > _lifetime)
        {
            End(session, SessionEndReason.Expired);
        }
        else if (now - session.LastUsedAt > _idleTimeout)
        {
            End(session, SessionEndReason.Idle);
        }

        return session.Tokens is null;
    }

    /// <summary>32 random bytes as base64url: a session id or a ticket nobody can guess.</summary>
    private static string NewId() => Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));
}
