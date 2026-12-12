using Trellis.Application.Abstractions;
using Trellis.Application.Options;
using Trellis.SharedKernel.Messaging;
using Trellis.SharedKernel.Results;

namespace Trellis.Application.Features.Auth.ConfirmTwoFactor;

/// <summary>
/// The port verifies the password, then the code against the pending key, and commits the factor with the account's
/// cut-off; this issues the pair that keeps the caller signed in, at the epoch that cut-off answered, signed in now by
/// the password and the code (ADR-0034's amendment on the authenticator).
/// </summary>
internal sealed class ConfirmTwoFactorCommandHandler(
    ICurrentUser currentUser,
    IIdentityService identityService,
    ITokenProvider tokenProvider,
    IRefreshTokenStore refreshTokenStore,
    TimeProvider timeProvider,
    AuthTokenOptions options) : ICommandHandler<ConfirmTwoFactorCommand, TwoFactorEnabledResult>
{
    public async Task<Result<TwoFactorEnabledResult>> Handle(ConfirmTwoFactorCommand command, CancellationToken cancellationToken)
    {
        if (currentUser.UserId is not { } userId)
        {
            return Result.Failure<TwoFactorEnabledResult>(AuthErrors.InvalidCredentials);
        }

        // The handler knows which member it passed, so it is the one that names the field.
        Result<TwoFactorEnrolment> enrolled = (await identityService.ConfirmTwoFactorAsync(
                userId, command.Code, command.Password, cancellationToken))
            .AtField(nameof(command.Password), AuthErrors.CurrentPasswordIncorrect)
            .AtField(nameof(command.Code), AuthErrors.TwoFactorCodeIncorrect);

        if (enrolled.IsFailure)
        {
            return Result.Failure<TwoFactorEnabledResult>(enrolled.Error);
        }

        VerifiedUser verified = enrolled.Value.User;
        var origin = new SessionOrigin(verified.SessionEpoch, timeProvider.GetUtcNow(), verified.Methods);
        Result<AuthTokens> tokens = await TokenIssuer.IssueAsync(
            verified.User, origin, tokenProvider, refreshTokenStore, timeProvider, options, cancellationToken);

        return tokens.IsFailure
            ? Result.Failure<TwoFactorEnabledResult>(tokens.Error)
            : new TwoFactorEnabledResult(tokens.Value, enrolled.Value.RecoveryCodes);
    }
}
