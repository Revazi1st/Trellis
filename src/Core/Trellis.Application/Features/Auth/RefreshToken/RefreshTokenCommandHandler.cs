using Trellis.Application.Abstractions;
using Trellis.Application.Options;
using Trellis.SharedKernel.Messaging;
using Trellis.SharedKernel.Results;

namespace Trellis.Application.Features.Auth.RefreshToken;

internal sealed class RefreshTokenCommandHandler(
    IIdentityService identityService,
    ITokenProvider tokenProvider,
    IRefreshTokenStore refreshTokenStore,
    TimeProvider timeProvider,
    AuthTokenOptions options) : ICommandHandler<RefreshTokenCommand, AuthTokens>
{
    public async Task<Result<AuthTokens>> Handle(RefreshTokenCommand command, CancellationToken cancellationToken)
    {
        string tokenHash = tokenProvider.HashRefreshToken(command.RefreshToken);

        // Single-use rotation: consuming invalidates the presented token before a new pair is minted.
        // Every failure before minting (an unknown, expired, consumed or revoked token, one whose chain
        // began before the account's cut-off, a user deleted since) is the same opaque
        // Auth.InvalidRefreshToken; MapOnFailure sits before the issuing step so a failure while minting
        // keeps its own error. The new pair carries the consumed token's origin, never one built here or
        // read from the account: a successor saved after a cut-off moved is then dead when it lands.
        return await refreshTokenStore.ConsumeAsync(tokenHash, cancellationToken)
            .Bind(consumed => identityService.GetUserAsync(consumed.UserId, cancellationToken)
                .Map(user => (User: user, consumed.Origin)))
            .MapOnFailure(static _ => AuthErrors.InvalidRefreshToken)
            .Bind(session => TokenIssuer.IssueAsync(
                session.User, session.Origin, tokenProvider, refreshTokenStore, timeProvider, options, cancellationToken));
    }
}
