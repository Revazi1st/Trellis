using Trellis.Application.Abstractions;
using Trellis.SharedKernel.Messaging;
using Trellis.SharedKernel.Results;

namespace Trellis.Application.Features.Auth.DisableTwoFactor;

/// <summary>Nothing was verified in this request, so nothing is minted: the caller signs in again (ADR-0034's amendment).</summary>
internal sealed class DisableTwoFactorCommandHandler(
    ICurrentUser currentUser,
    IIdentityService identityService) : ICommandHandler<DisableTwoFactorCommand>
{
    public async Task<Result> Handle(DisableTwoFactorCommand command, CancellationToken cancellationToken)
        => currentUser.UserId is { } userId
            ? await identityService.DisableTwoFactorAsync(userId, cancellationToken)
            : Result.Failure(AuthErrors.InvalidCredentials);
}
