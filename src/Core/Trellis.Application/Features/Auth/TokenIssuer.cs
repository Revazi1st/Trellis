using Trellis.Application.Abstractions;
using Trellis.Application.Options;
using Trellis.SharedKernel.Results;

namespace Trellis.Application.Features.Auth;

/// <summary>
/// The one place a pair is minted: an access token and a refresh token whose hash joins the command's unit of work
/// (committed with it). What the pair says of its sign-in is the origin the caller passes, which a refresh takes from
/// the token it consumed. Shared by sign-in, re-authentication, refresh, password change and an authenticator
/// confirmed. It also decides the rule of <c>Authentication:SecondFactor:RequiredForRoles</c> at every mint: a user a
/// role of whom requires a second factor gets an access token with no permission and <c>second_factor_required</c>
/// unless the chain signed in with two factors and the account still has one (ADR-0034's amendment on the
/// authenticator). <c>ConventionTests.Only_the_token_issuer_mints_an_access_token</c> keeps every mint here.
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
        bool secondFactorPending = SecondFactorPending(user, origin);
        string accessToken = tokenProvider.CreateAccessToken(
            secondFactorPending ? user with { Permissions = [] } : user, origin, secondFactorPending);
        string refreshToken = tokenProvider.CreateRefreshToken();

        DateTimeOffset expiresAt = timeProvider.GetUtcNow().AddDays(options.RefreshTokenDays);
        await refreshTokenStore.StoreAsync(
            user.Id, tokenProvider.HashRefreshToken(refreshToken), expiresAt, origin, cancellationToken);

        return new AuthTokens(accessToken, refreshToken, options.AccessTokenMinutes * 60);
    }

    /// <summary>A role of the user requires a second factor, and the chain did not sign in with two or the account has none now.</summary>
    public static bool SecondFactorPending(AuthenticatedUser user, SessionOrigin origin)
        => user.SecondFactorRequired
           && (!origin.Methods.HasFlag(AuthenticationMethods.MultipleFactors) || !user.HasSecondFactor);
}
