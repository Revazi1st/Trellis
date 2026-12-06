using Microsoft.EntityFrameworkCore;

namespace Trellis.Persistence.Outbox;

/// <summary>
/// Development sample data: one dead letter, so the outbox operations (and, with the UI, its page) have a row
/// to show. The migration job calls it in Development only, beside the demo invoices; nothing else does. The row
/// is what the processor itself writes for a message whose type no event carries any more (the
/// <c>unknown_type</c> dead letter): dead at once, no attempt spent. Re-driving it dead-letters it again within a
/// poll, because no event carries <see cref="RetiredEventType"/>. The retention janitor removes it with the
/// other dead letters.
/// </summary>
public static class OutboxSampleData
{
    /// <summary>The wire name no domain event carries: the processor can never read the row.</summary>
    public const string RetiredEventType = "samples.retired-event.v1";

    /// <summary>
    /// Adds the sample dead letter and saves it, unless the sample is already there, dead or re-driven and not yet
    /// polled (for the ambient tenant, with multi-tenancy, whose id the row is stamped with).
    /// </summary>
    public static async Task EnsureDeadLetterAsync(AppDbContext context, DateTimeOffset now, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);

        IQueryable<OutboxMessage> rows = context.Set<OutboxMessage>();
#if (UseMultitenancy)
        rows = rows.Where(m => m.TenantId == context.CurrentTenantId);
#endif
        if (await rows.AnyAsync(static m => m.Type == RetiredEventType, cancellationToken))
        {
            return;
        }

        context.Set<OutboxMessage>().Add(new OutboxMessage
        {
            Id = Guid.CreateVersion7(now),
            Type = RetiredEventType,
            Content = "{}",
            Status = OutboxMessageStatus.DeadLettered,
            OccurredAtUtc = now,
            NextAttemptAtUtc = now,
            Attempts = 0,
            Error = OutboxErrors.UnknownEventType(RetiredEventType).Description,
#if (UseMultitenancy)
            TenantId = context.CurrentTenantId,
#endif
        });
        await context.SaveChangesAsync(cancellationToken);
    }
}
