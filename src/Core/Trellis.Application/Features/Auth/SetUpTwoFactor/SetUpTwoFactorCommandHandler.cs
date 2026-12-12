using Trellis.Application.Abstractions;
using Trellis.SharedKernel.Messaging;
using Trellis.SharedKernel.Results;

namespace Trellis.Application.Features.Auth.SetUpTwoFactor;

/// <summary>
/// The pending row is written by the port and saved by the command's unit of work; two first setups racing for it lose
/// at its primary key, which the commit answers as <see cref="AuthErrors.TwoFactorAlreadyEnabled"/>.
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
