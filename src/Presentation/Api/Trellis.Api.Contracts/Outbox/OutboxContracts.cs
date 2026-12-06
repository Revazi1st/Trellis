namespace Trellis.Api.Contracts.Outbox;

/// <summary>The outbox's backlog as the caller may see it, and the API's clock when it was read.</summary>
public sealed record OutboxSummaryDto(long Pending, DateTimeOffset? OldestPendingOccurredAtUtc, long DeadLettered, DateTimeOffset AsOfUtc);

/// <summary>A dead-lettered message: never its payload; its last error, cut at 2,000 characters when <c>errorTruncated</c> is true.</summary>
public sealed record DeadLetterDto(Guid Id, string Type, DateTimeOffset OccurredAtUtc, int Attempts, string? Error, bool ErrorTruncated);
