namespace Trellis.UI.Web.Authentication;

/// <summary>
/// The web session's log events (docs/deployment.md, Telemetry reference: 14xx). None takes a string: no
/// session id, ticket, token, origin or address is ever written, and nothing a caller typed can reach a
/// line (WebSessionTests holds that). All four are Information: a refused origin is a header any caller
/// can send, so it is no alarm on its own.
/// </summary>
internal static partial class SessionLog
{
    [LoggerMessage(EventId = 1401, EventName = "WebSessionStarted", Level = LogLevel.Information, Message = "Web session started")]
    public static partial void Started(ILogger logger);

    [LoggerMessage(EventId = 1402, EventName = "WebSessionEnded", Level = LogLevel.Information, Message = "Web session ended: {Reason}")]
    public static partial void Ended(ILogger logger, SessionEndReason reason);

    [LoggerMessage(EventId = 1403, EventName = "WebSessionStartRefused", Level = LogLevel.Information, Message = "Web session start refused: {Reason}")]
    public static partial void StartRefused(ILogger logger, SessionStartRefusal reason);

    [LoggerMessage(EventId = 1404, EventName = "ForeignOriginRefused", Level = LogLevel.Information, Message = "Request refused: it names an origin that is not this host's")]
    public static partial void ForeignOriginRefused(ILogger logger);
}

internal enum SessionStartRefusal
{
    Antiforgery,
    Ticket,
}
