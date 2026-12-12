using Trellis.Application.Abstractions;
using Trellis.Application.Options;
using Trellis.SharedKernel.Messaging;
using Trellis.SharedKernel.Results;

namespace Trellis.Application.Features.Auth.GetStepUpStatus;

/// <summary>
/// Reports what the endpoint filter would decide, through the same policy, so the two cannot disagree. The endpoint
/// carries the filter's first check (a session from before the account's cut-off is answered there, as under step-up);
/// it still answers a caller without one, an account that does not exist or a session that is not current with
/// <see cref="AuthErrors.InvalidCredentials"/>, which the filter makes unreachable but for a cut-off that commits
/// between its read of the account and this one.
/// </summary>
internal sealed class GetStepUpStatusQueryHandler(
    ICurrentUser currentUser,
    IIdentityService identityService,
    TimeProvider timeProvider,
    AuthTokenOptions options) : IQueryHandler<GetStepUpStatusQuery, StepUpStatusResult>
{
    /// <summary>The way to step up on an account without a second factor: the password again.</summary>
    private static readonly IReadOnlyList<string> PasswordOnly = ["password"];

    /// <summary>The way to step up on an account with an authenticator: the password and a code (or a recovery code).</summary>
    private static readonly IReadOnlyList<string> PasswordAndCode = ["totp"];

    public async Task<Result<StepUpStatusResult>> Handle(GetStepUpStatusQuery query, CancellationToken cancellationToken)
    {
        if (currentUser is not { UserId: { } userId, Session: { } session }
            || await identityService.GetSessionFactsAsync(userId, cancellationToken) is not { } account)
        {
            return Result.Failure<StepUpStatusResult>(AuthErrors.InvalidCredentials);
        }

        StepUpStatus status = StepUpPolicy.Evaluate(
            session, account, timeProvider.GetUtcNow(), TimeSpan.FromMinutes(options.StepUpMinutes));

        IReadOnlyList<string> factors = account.HasSecondFactor ? PasswordAndCode : PasswordOnly;
        return status.Current
            ? new StepUpStatusResult(status, options.StepUpMinutes * 60, factors)
            : Result.Failure<StepUpStatusResult>(AuthErrors.InvalidCredentials);
    }
}
