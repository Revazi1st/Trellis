using Trellis.SharedKernel.Messaging;

namespace Trellis.Application.Features.Outbox.GetOutboxSummary;

public sealed record GetOutboxSummaryQuery : IQuery<OutboxSummary>;
