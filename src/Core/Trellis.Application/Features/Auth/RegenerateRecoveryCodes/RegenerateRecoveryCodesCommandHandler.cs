using Trellis.Application.Abstractions;
using Trellis.SharedKernel.Messaging;
using Trellis.SharedKernel.Results;

namespace Trellis.Application.Features.Auth.RegenerateRecoveryCodes;

internal sealed class RegenerateRecoveryCodesCommandHandler(
    ICurrentUser currentUser,
    IIdentityService identityService) : ICommandHandler<RegenerateRecoveryCodesCommand, IReadOnlyList<string>>
{
    public async Task<Result<IReadOnlyList<string>>> Handle(RegenerateRecoveryCodesCommand command, CancellationToken cancellationToken)
        => currentUser.UserId is { } userId
            // The handler knows which member it passed, so it is the one that names the field.
            ? (await identityService.RegenerateRecoveryCodesAsync(userId, command.Password, cancellationToken))
                .AtField(nameof(command.Password), AuthErrors.CurrentPasswordIncorrect)
            : Result.Failure<IReadOnlyList<string>>(AuthErrors.InvalidCredentials);
}
