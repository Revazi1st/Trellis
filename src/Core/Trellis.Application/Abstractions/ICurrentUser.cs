namespace Trellis.Application.Abstractions;

/// <summary>The authenticated caller, if any. Implemented by Api.Common (HttpContext) and used by persistence auditing.</summary>
public interface ICurrentUser
{
    Guid? UserId { get; }

    string? UserName { get; }

    /// <summary>
    /// What the caller's access token says of its sign-in: the session epoch its chain began under, when and how. Null
    /// when it says nothing (no token, or a token without a session epoch, such as one issued before the epoch existed).
    /// </summary>
    CurrentSession? Session { get; }
}
