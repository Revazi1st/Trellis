using Trellis.Application.Abstractions;
using Trellis.Application.Options;
using Trellis.SharedKernel.Results;

namespace Trellis.Application.Features.Auth;

/// <summary>
/// The one place a pair is minted: an access token and a refresh token whose hash joins the command's unit of work
/// (committed with it). What the pair says of its sign-in is the origin the caller passes, which a refresh takes from
/// the token it consumed. Shared by sign-in, re-authentication, refresh and password change.
/// </summary>
internal static class TokenIssuer
{
    public static async Task<Result<AuthTokens>> IssueAsync(
        AuthenticatedUser user,
        SessionOrigin origin,
        ITokenProvider tokenProvider,
        IRefreshTokenStore refreshTokenStore,
        TimeProvider timeProvider,
        AuthTokenOptions options,
        CancellationToken cancellationToken)
    {
        string accessToken = tokenProvider.CreateAccessToken(user, origin);
        string refreshToken = tokenProvider.CreateRefreshToken();

        DateTimeOffset expiresAt = timeProvider.GetUtcNow().AddDays(options.RefreshTokenDays);
        await refreshTokenStore.StoreAsync(
            user.Id, tokenProvider.HashRefreshToken(refreshToken), expiresAt, origin, cancellationToken);

        return new AuthTokens(accessToken, refreshToken, options.AccessTokenMinutes * 60);
    }
}
