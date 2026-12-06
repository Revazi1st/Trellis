using Trellis.Api.Contracts.Common;
using Trellis.Api.Contracts.Outbox;

namespace Trellis.UI.Common.Services;

/// <summary>
/// Typed client for the outbox's operations (docs/features/outbox.md): the backlog, the dead letters and the
/// re-drive of one. Every operation needs the <c>outbox:operate</c> permission.
/// </summary>
public interface IOutboxApiClient
{
    /// <summary>How many messages wait, when the oldest of them was raised, and how many were dead-lettered.</summary>
    Task<ApiResult<OutboxSummaryDto>> GetSummaryAsync(CancellationToken cancellationToken = default);

    /// <summary>A page of the dead letters, oldest first: never a payload, the last error cut at 2,000 characters.</summary>
    Task<ApiResult<PagedResponse<DeadLetterDto>>> ListDeadLettersAsync(int page = 1, CancellationToken cancellationToken = default);

    /// <summary>
    /// Gives the dead letter a fresh retry budget. A message that is no longer a dead letter is a 404, and of two
    /// re-drives of one message the second to commit is a 409.
    /// </summary>
    Task<ApiResult<bool>> RedriveAsync(Guid id, CancellationToken cancellationToken = default);
}
