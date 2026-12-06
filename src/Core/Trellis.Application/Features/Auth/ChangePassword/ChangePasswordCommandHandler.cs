using Trellis.Application.Abstractions;
using Trellis.Application.Options;
using Trellis.SharedKernel.Messaging;
using Trellis.SharedKernel.Results;

namespace Trellis.Application.Features.Auth.ChangePassword;

internal sealed class ChangePasswordCommandHandler(
    ICurrentUser currentUser,
    IIdentityService identityService,
    ITokenProvider tokenProvider,
    IRefreshTokenStore refreshTokenStore,
    TimeProvider timeProvider,
    AuthTokenOptions options) : ICommandHandler<ChangePasswordCommand, AuthTokens>
{
    public async Task<Result<AuthTokens>> Handle(ChangePasswordCommand command, CancellationToken cancellationToken)
    {
        if (currentUser.UserId is not { } userId)
        {
            return Result.Failure<AuthTokens>(AuthErrors.InvalidCredentials);
        }

        // One unit in the port: the new hash, the new security stamp and the account's session cut-off
        // commit together or not at all. The handler knows which member it passed, so it is the one that
        // names the field.
        Result<VerifiedUser> changed = (await identityService.ChangePasswordAsync(
                userId, command.CurrentPassword, command.NewPassword, cancellationToken))
            .AtField(nameof(command.CurrentPassword), AuthErrors.CurrentPasswordIncorrect)
            .AtField(nameof(command.NewPassword), AuthErrors.PasswordRejected);

        if (changed.IsFailure)
        {
            return Result.Failure<AuthTokens>(changed.Error);
        }

        // The pair that keeps this caller signed in: a new chain at the epoch the change's cut-off answered,
        // so it is not among the sessions the change ended, signed in now by the password just verified and
        // by nothing else, whatever the caller's session had. Saved by the command's unit of work, like a
        // sign-in's.
        var origin = new SessionOrigin(changed.Value.SessionEpoch, timeProvider.GetUtcNow(), changed.Value.Methods);
        return await TokenIssuer.IssueAsync(
            changed.Value.User, origin, tokenProvider, refreshTokenStore, timeProvider, options, cancellationToken);
    }
}
