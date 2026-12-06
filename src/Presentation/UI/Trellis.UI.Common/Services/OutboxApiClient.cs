using System.Globalization;
using Trellis.Api.Contracts.Common;
using Trellis.Api.Contracts.Outbox;

namespace Trellis.UI.Common.Services;

/// <summary>
/// The outbox client: the bearer-carrying chain, every call through <see cref="ApiCall"/>, so an unreachable API
/// is a result and a refusal is described by <see cref="ApiResponses"/>. The re-drive carries a fresh
/// Idempotency-Key, as every write of the invoice client does: a repeat of one request replays the stored 204
/// instead of re-driving again.
/// </summary>
internal sealed class OutboxApiClient(HttpClient httpClient, TimeProvider time) : IOutboxApiClient
{
    private readonly ApiCall _call = new(time);

    public Task<ApiResult<OutboxSummaryDto>> GetSummaryAsync(CancellationToken cancellationToken = default)
        => _call.ReadAsync<OutboxSummaryDto>(ct => httpClient.GetAsync("api/v1/outbox", ct), cancellationToken);

    public Task<ApiResult<PagedResponse<DeadLetterDto>>> ListDeadLettersAsync(int page = 1, CancellationToken cancellationToken = default)
    {
        string uri = string.Create(
            CultureInfo.InvariantCulture, $"api/v1/outbox/dead-letters?page={page}&pageSize={PagingLimits.DefaultPageSize}");
        return _call.ReadAsync<PagedResponse<DeadLetterDto>>(ct => httpClient.GetAsync(uri, ct), cancellationToken);
    }

    public Task<ApiResult<bool>> RedriveAsync(Guid id, CancellationToken cancellationToken = default)
        => _call.SendAsync(ct => PostWithIdempotencyAsync($"api/v1/outbox/dead-letters/{id}/redrive", ct), cancellationToken);

    private async Task<HttpResponseMessage> PostWithIdempotencyAsync(string uri, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, uri);
        request.Headers.Add(ApiHeaders.IdempotencyKey, Guid.CreateVersion7().ToString());
        return await httpClient.SendAsync(request, cancellationToken);
    }
}
