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
        // An anonymous refusal is a 401 whatever it is about: the port's Auth.SecondFactorRequired and
        // Auth.SecondFactorIncorrect reach the caller as they are.
        Result<VerifiedUser> verified = await identityService.ValidateCredentialsAsync(
            command.Email, command.Password, SecondFactorProof.From(command.TwoFactorCode, command.RecoveryCode), cancellationToken);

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
