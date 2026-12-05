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

        // One unit in the port: the new hash, the new security stamp and the revocation of every live
        // refresh token of the user commit together or not at all. The handler knows which member it passed, so
        // it is the one that names the field.
        Result<AuthenticatedUser> changed = (await identityService.ChangePasswordAsync(
                userId, command.CurrentPassword, command.NewPassword, cancellationToken))
            .AtField(nameof(command.CurrentPassword), AuthErrors.CurrentPasswordIncorrect)
            .AtField(nameof(command.NewPassword), AuthErrors.PasswordRejected);

        if (changed.IsFailure)
        {
            return Result.Failure<AuthTokens>(changed.Error);
        }

        // The pair that keeps this caller signed in. Issued after the revocation, so it is not among the
        // tokens the change revoked; saved by the command's unit of work, like a sign-in's.
        return await TokenIssuer.IssueAsync(
            changed.Value, tokenProvider, refreshTokenStore, timeProvider, options, cancellationToken);
    }
}
