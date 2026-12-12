using Trellis.Api.Contracts.Auth;

namespace Trellis.UI.Common.Services;

/// <summary>
/// Typed client for what a signed-in user does to their own account: the password, step-up, the sessions and
/// two-factor sign-in. It carries the bearer, and, like the auth client, no Idempotency-Key: the API stores a
/// keyed request's answer to replay it, and these answers are token pairs, recovery codes or a key that must
/// never be stored for a replay.
/// </summary>
public interface IAccountApiClient
{
    /// <summary>
    /// Changes the signed-in user's password (<c>POST /auth/change-password</c>). The API revokes every
    /// live refresh token of the user and answers a new pair: hand it to <c>ISessionHost.StartSessionAsync</c>.
    /// </summary>
    Task<ApiResult<TokenResponse>> ChangePasswordAsync(ChangePasswordRequest request, CancellationToken cancellationToken = default);

    /// <summary>What the caller's session satisfies of step-up, and the ways this account can step up (<c>GET /auth/step-up</c>).</summary>
    Task<ApiResult<StepUpStatusResponse>> GetStepUpAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// The password again, and a code or a recovery code when the account has an authenticator
    /// (<c>POST /auth/reauthenticate</c>): a fresh pair, signed in now. Hand it to <c>ISessionHost.StartSessionAsync</c>.
    /// </summary>
    Task<ApiResult<TokenResponse>> ReauthenticateAsync(ReauthenticateRequest request, CancellationToken cancellationToken = default);

    /// <summary>Ends every session of the user, this one included (<c>POST /auth/revoke-all</c>, 204): then end this one here.</summary>
    Task<ApiResult<bool>> RevokeSessionsAsync(CancellationToken cancellationToken = default);

    /// <summary>Whether two-factor sign-in is on, the recovery codes left, and whether the user's role requires it (<c>GET /auth/two-factor</c>).</summary>
    Task<ApiResult<TwoFactorStatusResponse>> GetTwoFactorAsync(CancellationToken cancellationToken = default);

    /// <summary>A new pending authenticator key, which replaces a pending one (<c>POST /auth/two-factor/setup</c>).</summary>
    Task<ApiResult<TwoFactorSetupResponse>> SetUpTwoFactorAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Turns two-factor sign-in on with a code of the pending key and the password (<c>POST /auth/two-factor/confirm</c>):
    /// every session ends, and the answer is a new pair and ten recovery codes, shown once.
    /// </summary>
    Task<ApiResult<TwoFactorEnabledResponse>> ConfirmTwoFactorAsync(ConfirmTwoFactorRequest request, CancellationToken cancellationToken = default);

    /// <summary>Ten new recovery codes for the password, in place of the old ones (<c>POST /auth/two-factor/recovery-codes</c>).</summary>
    Task<ApiResult<RecoveryCodesResponse>> RegenerateRecoveryCodesAsync(RegenerateRecoveryCodesRequest request, CancellationToken cancellationToken = default);

    /// <summary>Turns two-factor sign-in off and ends every session (<c>POST /auth/two-factor/disable</c>, 204): then end this one here.</summary>
    Task<ApiResult<bool>> DisableTwoFactorAsync(CancellationToken cancellationToken = default);
}
