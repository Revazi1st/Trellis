using Trellis.Api.Contracts.Outbox;
using Trellis.Application.Abstractions;
using Trellis.Application.Features.Outbox.GetOutboxSummary;

namespace Trellis.Api.Features.Outbox;

internal static class ContractMappings
{
    public static OutboxSummaryDto ToDto(this OutboxSummary summary)
        => new(summary.Pending, summary.OldestPendingOccurredAtUtc, summary.DeadLettered, summary.AsOfUtc);

    public static DeadLetterDto ToDto(this DeadLetter deadLetter)
        => new(deadLetter.Id, deadLetter.Type, deadLetter.OccurredAtUtc, deadLetter.Attempts, deadLetter.Error, deadLetter.ErrorTruncated);
}
