using System.Net.Http.Json;
using Trellis.Api.Contracts.Auth;

namespace Trellis.UI.Common.Services;

/// <summary>
/// The account client: the bearer-carrying chain, and plain requests with no Idempotency-Key, because the answers
/// are token pairs, keys and recovery codes the API must never store for a replay. Every call goes through
/// <see cref="ApiCall"/>, so an unreachable API is a result, not an exception, and a refusal keeps the API's field errors.
/// </summary>
internal sealed class AccountApiClient(HttpClient httpClient, TimeProvider time) : IAccountApiClient
{
    private readonly ApiCall _call = new(time);

    public Task<ApiResult<TokenResponse>> ChangePasswordAsync(ChangePasswordRequest request, CancellationToken cancellationToken = default)
        => _call.ReadAsync<TokenResponse>(
            ct => httpClient.PostAsJsonAsync("api/v1/auth/change-password", request, ct), cancellationToken);

    public Task<ApiResult<StepUpStatusResponse>> GetStepUpAsync(CancellationToken cancellationToken = default)
        => _call.ReadAsync<StepUpStatusResponse>(ct => httpClient.GetAsync("api/v1/auth/step-up", ct), cancellationToken);

    public Task<ApiResult<TokenResponse>> ReauthenticateAsync(ReauthenticateRequest request, CancellationToken cancellationToken = default)
        => _call.ReadAsync<TokenResponse>(
            ct => httpClient.PostAsJsonAsync("api/v1/auth/reauthenticate", request, ct), cancellationToken);

    public Task<ApiResult<bool>> RevokeSessionsAsync(CancellationToken cancellationToken = default)
        => _call.SendAsync(ct => httpClient.PostAsync("api/v1/auth/revoke-all", content: null, ct), cancellationToken);

    public Task<ApiResult<TwoFactorStatusResponse>> GetTwoFactorAsync(CancellationToken cancellationToken = default)
        => _call.ReadAsync<TwoFactorStatusResponse>(ct => httpClient.GetAsync("api/v1/auth/two-factor", ct), cancellationToken);

    public Task<ApiResult<TwoFactorSetupResponse>> SetUpTwoFactorAsync(CancellationToken cancellationToken = default)
        => _call.ReadAsync<TwoFactorSetupResponse>(
            ct => httpClient.PostAsync("api/v1/auth/two-factor/setup", content: null, ct), cancellationToken);

    public Task<ApiResult<TwoFactorEnabledResponse>> ConfirmTwoFactorAsync(ConfirmTwoFactorRequest request, CancellationToken cancellationToken = default)
        => _call.ReadAsync<TwoFactorEnabledResponse>(
            ct => httpClient.PostAsJsonAsync("api/v1/auth/two-factor/confirm", request, ct), cancellationToken);

    public Task<ApiResult<RecoveryCodesResponse>> RegenerateRecoveryCodesAsync(RegenerateRecoveryCodesRequest request, CancellationToken cancellationToken = default)
        => _call.ReadAsync<RecoveryCodesResponse>(
            ct => httpClient.PostAsJsonAsync("api/v1/auth/two-factor/recovery-codes", request, ct), cancellationToken);

    public Task<ApiResult<bool>> DisableTwoFactorAsync(CancellationToken cancellationToken = default)
        => _call.SendAsync(ct => httpClient.PostAsync("api/v1/auth/two-factor/disable", content: null, ct), cancellationToken);
}
