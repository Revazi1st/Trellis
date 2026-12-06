namespace Trellis.Application.Abstractions;

/// <summary>Mints signed access tokens and opaque refresh tokens. Pure token concerns — implemented in Infrastructure.</summary>
public interface ITokenProvider
{
    /// <summary>
    /// An access token for the user that also says when, how and under which session epoch its chain signed in: the
    /// origin the caller passes, which a refresh takes from the token it consumed.
    /// </summary>
    string CreateAccessToken(AuthenticatedUser user, SessionOrigin origin);

    /// <summary>A high-entropy opaque refresh token; only its hash is persisted.</summary>
    string CreateRefreshToken();

    string HashRefreshToken(string refreshToken);
}
