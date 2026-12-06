using Trellis.Application.Abstractions;
using Trellis.Application.Options;
using Trellis.SharedKernel.Messaging;
using Trellis.SharedKernel.Results;

namespace Trellis.Application.Features.Auth.Reauthenticate;

/// <summary>
/// The way to satisfy step-up: the caller's own password, verified as a sign-in verifies it, for a pair that begins a
/// new chain signed in now. Not under step-up itself, and it does not test the token's epoch: a password is a full
/// proof. The chain the caller held is not ended here; a client that replaces its session logs the old one out.
/// </summary>
internal sealed class ReauthenticateCommandHandler(
    ICurrentUser currentUser,
    IIdentityService identityService,
    ITokenProvider tokenProvider,
    IRefreshTokenStore refreshTokenStore,
    TimeProvider timeProvider,
    AuthTokenOptions options) : ICommandHandler<ReauthenticateCommand, AuthTokens>
{
    public async Task<Result<AuthTokens>> Handle(ReauthenticateCommand command, CancellationToken cancellationToken)
    {
        if (currentUser.UserId is not { } userId)
        {
            return Result.Failure<AuthTokens>(AuthErrors.InvalidCredentials);
        }

        // The handler knows which member it passed, so it is the one that names the field.
        Result<VerifiedUser> verified = (await identityService.ReauthenticateAsync(userId, command.Password, cancellationToken))
            .AtField(nameof(command.Password), AuthErrors.CurrentPasswordIncorrect);

        if (verified.IsFailure)
        {
            return Result.Failure<AuthTokens>(verified.Error);
        }

        // A new chain, as a sign-in begins one: the epoch read with the password, now, and how the user signed in.
        var origin = new SessionOrigin(verified.Value.SessionEpoch, timeProvider.GetUtcNow(), verified.Value.Methods);
        return await TokenIssuer.IssueAsync(
            verified.Value.User, origin, tokenProvider, refreshTokenStore, timeProvider, options, cancellationToken);
    }
}
