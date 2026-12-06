namespace Trellis.Application.Features.Outbox.GetOutboxSummary;

/// <summary>
/// The backlog (<see cref="Abstractions.OutboxBacklog"/>) and <paramref name="AsOfUtc"/>, the handler's clock when
/// it was read, so a reader computes the oldest message's age from the API's clock and not its own.
/// </summary>
public sealed record OutboxSummary(long Pending, DateTimeOffset? OldestPendingOccurredAtUtc, long DeadLettered, DateTimeOffset AsOfUtc);
