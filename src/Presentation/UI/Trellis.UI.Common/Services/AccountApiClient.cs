using System.Net.Http.Json;
using Trellis.Api.Contracts.Auth;

namespace Trellis.UI.Common.Services;

/// <summary>
/// The account client: the bearer-carrying chain, and a plain POST with no Idempotency-Key, because the
/// answer is a token pair the API must never store for a replay. Every call goes through <see cref="ApiCall"/>,
/// so an unreachable API is a result, not an exception, and a refusal keeps the API's field errors.
/// </summary>
internal sealed class AccountApiClient(HttpClient httpClient, TimeProvider time) : IAccountApiClient
{
    private readonly ApiCall _call = new(time);

    public Task<ApiResult<TokenResponse>> ChangePasswordAsync(ChangePasswordRequest request, CancellationToken cancellationToken = default)
        => _call.ReadAsync<TokenResponse>(
            ct => httpClient.PostAsJsonAsync("api/v1/auth/change-password", request, ct), cancellationToken);
}
