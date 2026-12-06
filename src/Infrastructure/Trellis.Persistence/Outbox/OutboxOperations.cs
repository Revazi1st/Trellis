using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Trellis.Application.Abstractions;
using Trellis.SharedKernel.Specifications;

namespace Trellis.Persistence.Outbox;

/// <summary>
/// The outbox as an operator sees it (docs/features/outbox.md). Every statement starts from <see cref="Visible"/>;
/// what it reads is projected into the port's records, so a payload never leaves this class. A re-drive is a
/// tracked change the unit of work commits: this class never saves.
/// </summary>
internal sealed class OutboxOperations(AppDbContext context, ILogger<OutboxOperations> logger) : IOutboxOperations
{
    public async Task<OutboxBacklog> GetBacklogAsync(CancellationToken cancellationToken)
    {
        // One grouped statement over the rows not yet processed: a group per status, its count and its oldest.
        var groups = await Visible().AsNoTracking()
            .Where(static m => m.Status != OutboxMessageStatus.Processed)
            .GroupBy(static m => m.Status)
            .Select(static g => new { Status = g.Key, Count = g.LongCount(), Oldest = g.Min(static m => (DateTimeOffset?)m.OccurredAtUtc) })
            .ToListAsync(cancellationToken);

        var pending = groups.SingleOrDefault(static g => g.Status == OutboxMessageStatus.Pending);
        var dead = groups.SingleOrDefault(static g => g.Status == OutboxMessageStatus.DeadLettered);
        return new OutboxBacklog(pending?.Count ?? 0, pending?.Oldest, dead?.Count ?? 0);
    }

    public async Task<PagedList<DeadLetter>> ListDeadLettersAsync(int page, int pageSize, CancellationToken cancellationToken)
    {
        // The query's validator bounds page and pageSize; these are the programmer-error guards behind it:
        // an unchecked (page - 1) * pageSize wraps negative for a huge page and the database rejects a negative
        // OFFSET with an error that reads like a fault.
        ArgumentOutOfRangeException.ThrowIfLessThan(page, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(pageSize, 1);
        int skip = checked((page - 1) * pageSize);

        IQueryable<OutboxMessage> dead = Visible().AsNoTracking().Where(static m => m.Status == OutboxMessageStatus.DeadLettered);

        int totalCount = await dead.CountAsync(cancellationToken);

        // The error is cut in the database: an uncapped text column never crosses the wire whole.
        List<DeadLetter> items = await dead
            .OrderBy(static m => m.OccurredAtUtc).ThenBy(static m => m.Id)
            .Skip(skip)
            .Take(pageSize)
            .Select(static m => new DeadLetter(
                m.Id,
                m.Type,
                m.OccurredAtUtc,
                m.Attempts,
                m.Error == null ? null : m.Error.Substring(0, DeadLetter.ErrorPreviewLength),
                m.Error != null && m.Error.Length > DeadLetter.ErrorPreviewLength))
            .ToListAsync(cancellationToken);

        return new PagedList<DeadLetter>(items, page, pageSize, totalCount);
    }

    public async Task<bool> RedriveAsync(Guid messageId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        OutboxMessage? message = await Visible()
            .FirstOrDefaultAsync(m => m.Id == messageId && m.Status == OutboxMessageStatus.DeadLettered, cancellationToken);
        if (message is null)
        {
            return false;
        }

        // The runbook's single-row statement, as a tracked change: the four columns it sets and nothing else.
        // CompletedHandlers is kept, so a handler already credited is not run again. NextAttemptAtUtc is the
        // row's concurrency token, so the save is conditional on the value read here: of two re-drives, one commits.
        message.Status = OutboxMessageStatus.Pending;
        message.Attempts = 0;
        message.Error = null;
        message.NextAttemptAtUtc = now;

        OutboxLog.RedriveRequested(logger, message.Id, message.Type);
        return true;
    }

    /// <summary>
    /// The rows the caller may see. The "Tenant" query filter covers aggregate roots only, and an outbox row is not
    /// one: with multi-tenancy the condition is written here, on every statement.
    /// </summary>
    private IQueryable<OutboxMessage> Visible()
    {
        IQueryable<OutboxMessage> rows = context.Set<OutboxMessage>();
#if (UseMultitenancy)
        rows = rows.Where(m => m.TenantId == context.CurrentTenantId);
#endif
        return rows;
    }
}
