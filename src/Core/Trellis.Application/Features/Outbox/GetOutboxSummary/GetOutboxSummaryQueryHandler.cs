using Trellis.Application.Abstractions;
using Trellis.SharedKernel.Messaging;
using Trellis.SharedKernel.Results;

namespace Trellis.Application.Features.Outbox.GetOutboxSummary;

internal sealed class GetOutboxSummaryQueryHandler(IOutboxOperations outbox, TimeProvider timeProvider)
    : IQueryHandler<GetOutboxSummaryQuery, OutboxSummary>
{
    public async Task<Result<OutboxSummary>> Handle(GetOutboxSummaryQuery query, CancellationToken cancellationToken)
    {
        OutboxBacklog backlog = await outbox.GetBacklogAsync(cancellationToken);

        return new OutboxSummary(backlog.Pending, backlog.OldestPendingOccurredAtUtc, backlog.DeadLettered, timeProvider.GetUtcNow());
    }
}
