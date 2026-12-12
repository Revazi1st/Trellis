using Trellis.Application.Abstractions;
using Trellis.SharedKernel.Messaging;
using Trellis.SharedKernel.Results;

namespace Trellis.Application.Features.Auth.GetTwoFactorStatus;

internal sealed class GetTwoFactorStatusQueryHandler(
    ICurrentUser currentUser,
    IIdentityService identityService) : IQueryHandler<GetTwoFactorStatusQuery, TwoFactorStatus>
{
    public async Task<Result<TwoFactorStatus>> Handle(GetTwoFactorStatusQuery query, CancellationToken cancellationToken)
        => currentUser.UserId is { } userId
            ? await identityService.GetTwoFactorStatusAsync(userId, cancellationToken)
            : Result.Failure<TwoFactorStatus>(AuthErrors.InvalidCredentials);
}
