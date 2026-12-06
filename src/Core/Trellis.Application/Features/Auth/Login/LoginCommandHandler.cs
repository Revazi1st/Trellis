using Trellis.Application.Abstractions;
using Trellis.Application.Options;
using Trellis.SharedKernel.Messaging;
using Trellis.SharedKernel.Results;

namespace Trellis.Application.Features.Auth.Login;

internal sealed class LoginCommandHandler(
    IIdentityService identityService,
    ITokenProvider tokenProvider,
    IRefreshTokenStore refreshTokenStore,
    TimeProvider timeProvider,
    AuthTokenOptions options) : ICommandHandler<LoginCommand, AuthTokens>
{
    public async Task<Result<AuthTokens>> Handle(LoginCommand command, CancellationToken cancellationToken)
    {
        Result<VerifiedUser> verified = await identityService.ValidateCredentialsAsync(
            command.Email, command.Password, cancellationToken);

        if (verified.IsFailure)
        {
            return Result.Failure<AuthTokens>(verified.Error);
        }

        // A new chain: the epoch read with the password, now, and how the user signed in.
        var origin = new SessionOrigin(verified.Value.SessionEpoch, timeProvider.GetUtcNow(), verified.Value.Methods);
        return await TokenIssuer.IssueAsync(
            verified.Value.User, origin, tokenProvider, refreshTokenStore, timeProvider, options, cancellationToken);
    }
}
