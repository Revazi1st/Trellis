using Trellis.Application.Abstractions;
using Trellis.SharedKernel.Messaging;
using Trellis.SharedKernel.Results;

namespace Trellis.Application.Features.Auth.SetUpTwoFactor;

/// <summary>
/// A first setup's pending row is added by the port and saved by the command's unit of work; two first setups racing
/// for it lose at its primary key, which the commit answers as <see cref="AuthErrors.TwoFactorAlreadyEnabled"/>. A later
/// setup replaces the pending key in one statement of the port's that commits on its own, and the unit of work then
/// has nothing to save.
/// </summary>
internal sealed class SetUpTwoFactorCommandHandler(
    ICurrentUser currentUser,
    IIdentityService identityService) : ICommandHandler<SetUpTwoFactorCommand, TwoFactorSetup>
{
    public async Task<Result<TwoFactorSetup>> Handle(SetUpTwoFactorCommand command, CancellationToken cancellationToken)
        => currentUser.UserId is { } userId
            ? await identityService.SetUpTwoFactorAsync(userId, cancellationToken)
            : Result.Failure<TwoFactorSetup>(AuthErrors.InvalidCredentials);
}
