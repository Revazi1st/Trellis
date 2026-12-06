using Trellis.SharedKernel.Specifications;

namespace Trellis.Application.Abstractions;

/// <summary>
/// The outbox as an operator sees it. Implemented in Persistence, which owns the table; a payload never
/// crosses this port. With multi-tenancy every member answers for the caller's tenant only.
/// </summary>
public interface IOutboxOperations
{
    /// <summary>How many messages wait to be dispatched, when the oldest of them was raised, and how many were dead-lettered.</summary>
    Task<OutboxBacklog> GetBacklogAsync(CancellationToken cancellationToken);

    /// <summary>One page of the dead letters, oldest first (by <see cref="DeadLetter.OccurredAtUtc"/>, then <see cref="DeadLetter.Id"/>), with the total count.</summary>
    Task<PagedList<DeadLetter>> ListDeadLettersAsync(int page, int pageSize, CancellationToken cancellationToken);

    /// <summary>
    /// Tracks the re-drive of the dead letter with this id in the unit of work, which commits it;
    /// false when no dead letter the caller may see has the id.
    /// </summary>
    Task<bool> RedriveAsync(Guid messageId, DateTimeOffset now, CancellationToken cancellationToken);
}

/// <summary>
/// The backlog: <paramref name="Pending"/> counts every message not yet processed and not dead (those in back-off
/// and those a processor holds included), <paramref name="OldestPendingOccurredAtUtc"/> is when the oldest of them
/// was raised (null when none waits), and <paramref name="DeadLettered"/> counts the messages nothing retries.
/// </summary>
public sealed record OutboxBacklog(long Pending, DateTimeOffset? OldestPendingOccurredAtUtc, long DeadLettered);

/// <summary>
/// A dead-lettered message: its id, its event's wire name, when the event was raised, the attempts it used, and
/// its last error, cut at <see cref="ErrorPreviewLength"/> characters (<paramref name="ErrorTruncated"/> when it
/// was longer). Never its payload.
/// </summary>
public sealed record DeadLetter(Guid Id, string Type, DateTimeOffset OccurredAtUtc, int Attempts, string? Error, bool ErrorTruncated)
{
    /// <summary>How much of a dead letter's error leaves Persistence: the rest of an uncapped text stays in the table.</summary>
    public const int ErrorPreviewLength = 2000;
}
