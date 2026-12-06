using System.Collections.Concurrent;
using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Shouldly;
using Trellis.Application.Abstractions;
using Trellis.Application.Features.Outbox;
using Trellis.Application.Features.Outbox.RedriveOutboxMessage;
using Trellis.Persistence;
using Trellis.Persistence.Outbox;
using Trellis.SharedKernel.Domain;
using Trellis.SharedKernel.Messaging;
using Trellis.SharedKernel.Results;
using Trellis.SharedKernel.Specifications;
using Xunit;

namespace Trellis.IntegrationTests;

/// <summary>
/// The operator's view of the outbox through <see cref="IOutboxOperations"/> (docs/features/outbox.md): the
/// backlog, the dead letters, and the re-drive of one, which writes what the runbook's single-row statement writes
/// (<c>OutboxRetryTests.Runbook.cs</c>) as a change the unit of work commits, conditional on the row's lease.
/// </summary>
public sealed partial class OutboxRetryTests
{
    private const string DeadType = "test.dead-letter.v1";

    private readonly OperationsLog _operationsLog = new();

    [Fact]
    public async Task A_redrive_through_the_use_case_writes_what_the_runbook_writes_and_does_not_resend_the_credited_receipt()
    {
        // The runbook fact's arrange: one attempt only, so the receipt goes out and is credited at its checkpoint,
        // the flaky handler fails, and the row is dead-lettered with the credit kept.
        var options = new OutboxOptions { MaxAttempts = 1 };
        _flaky.Throw = true;
        await PayNewInvoiceAsync();
        await CreateOutboxProcessor(options).ProcessBatchAsync(Ct);
        OutboxMessage dead = await RowAsync(PaidType);
        dead.Status.ShouldBe(OutboxMessageStatus.DeadLettered);
        dead.Attempts.ShouldBe(1);
        ShouldCredit(dead, SendReceipt, RecordMetrics, BlockingName);
        ShouldNotCredit(dead, FlakyName);
        await EmailSender.Received(1).SendAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());

        // The dependency is fixed and the operator re-drives the row through the use case, where the runbook
        // fact runs its statement.
        _flaky.Throw = false;
        (await RedriveAsync(dead.Id)).ShouldBeSuccess();

        OutboxMessage redriven = await RowAsync(PaidType);
        redriven.Status.ShouldBe(OutboxMessageStatus.Pending);
        redriven.Attempts.ShouldBe(0);
        redriven.Error.ShouldBeNull();
        redriven.NextAttemptAtUtc.ShouldBe(Time.GetUtcNow());   // the application's clock, the one the processor compares with
        redriven.ProcessedAtUtc.ShouldBeNull();
        redriven.CompletedHandlers.ShouldBe(dead.CompletedHandlers);   // kept on purpose: the credited handlers stay skipped
        (redriven.Type, redriven.Content, redriven.OccurredAtUtc, redriven.TraceParent)
            .ShouldBe((dead.Type, dead.Content, dead.OccurredAtUtc, dead.TraceParent));   // not assigned

        // Due at once on the processor's clock: the clock is not moved, where the statement's now() needed it.
        (await CreateOutboxProcessor(options).ProcessBatchAsync(Ct)).ShouldBe(1);

        OutboxMessage finished = await RowAsync(PaidType);
        finished.Status.ShouldBe(OutboxMessageStatus.Processed);
        finished.Attempts.ShouldBe(0);
        finished.Error.ShouldBeNull();
        ShouldCredit(finished, SendReceipt, RecordMetrics, FlakyName, BlockingName);
        _flaky.Calls.ShouldBe(2);   // the failed try and the one the re-drive owed
        await EmailSender.Received(1).SendAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());   // not sent again
    }

    [Fact]
    public async Task A_message_that_is_not_a_dead_letter_cannot_be_redriven()
    {
        OutboxMessage pending = Row(DeadType, "{}", occurredAt: Now - TimeSpan.FromHours(2));
        OutboxMessage processed = Row(DeadType, "{}", occurredAt: Now - TimeSpan.FromHours(1), status: OutboxMessageStatus.Processed);
        processed.ProcessedAtUtc = Now - TimeSpan.FromMinutes(30);
        await InsertAsync(pending, processed);
        Guid nobodys = Guid.CreateVersion7();

        foreach (Guid id in new[] { pending.Id, processed.Id, nobodys })
        {
            (await RedriveAsync(id)).Error.ShouldBe(OutboxOperationErrors.DeadLetterNotFound(id));
        }

        ShouldBeAsWritten(await RowAsync(pending.Id), pending);
        ShouldBeAsWritten(await RowAsync(processed.Id), processed);
        (await RowsAsync()).Count.ShouldBe(2);
    }

    [Fact]
    public async Task A_second_redrive_finds_nothing_and_of_two_at_once_one_wins()
    {
        OutboxMessage once = DeadLetterRow(Now - TimeSpan.FromHours(2));
        OutboxMessage raced = DeadLetterRow(Now - TimeSpan.FromHours(1));
        await InsertAsync(once, raced);

        // Committed, the row is pending again: a repeat finds no dead letter.
        (await RedriveAsync(once.Id)).ShouldBeSuccess();
        (await RedriveAsync(once.Id)).Error.ShouldBe(OutboxOperationErrors.DeadLetterNotFound(once.Id));

        // Two re-drives that both read the dead letter before either commits: the second save affects no row.
        DateTimeOffset firstNow = Now;
        DateTimeOffset secondNow = Now + TimeSpan.FromSeconds(1);
        using IServiceScope first = CreateScope();
        using IServiceScope second = CreateScope();
        (await first.ServiceProvider.GetRequiredService<IOutboxOperations>().RedriveAsync(raced.Id, firstNow, Ct)).ShouldBeTrue();
        (await second.ServiceProvider.GetRequiredService<IOutboxOperations>().RedriveAsync(raced.Id, secondNow, Ct)).ShouldBeTrue();

        (await first.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync(Ct)).ShouldBeSuccess();
        (await second.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync(Ct)).Error.ShouldBe(UnitOfWorkErrors.ConcurrencyConflict);

        OutboxMessage stored = await RowAsync(raced.Id);
        stored.Status.ShouldBe(OutboxMessageStatus.Pending);
        stored.NextAttemptAtUtc.ShouldBe(firstNow);   // written once, by the first
    }

    [Fact]
    public async Task A_redrive_is_recorded_when_it_is_asked_for_and_a_refused_one_is_not()
    {
        OutboxMessage dead = DeadLetterRow(Now - TimeSpan.FromHours(1));
        await InsertAsync(dead);
        Guid nobodys = Guid.CreateVersion7();

        (await RedriveAsync(nobodys)).Error.ShouldBe(OutboxOperationErrors.DeadLetterNotFound(nobodys));
        _operationsLog.Lines.ShouldBeEmpty();

        (await RedriveAsync(dead.Id)).ShouldBeSuccess();

        LogLine line = _operationsLog.Lines.ShouldHaveSingleItem();
        (line.EventId.Id, line.Level).ShouldBe((1310, LogLevel.Information));
        line.Message.ShouldContain("Re-drive requested for outbox message");
        line.Message.ShouldContain(dead.Id.ToString());
        line.Message.ShouldContain(DeadType);
    }

    [Fact]
    public async Task The_backlog_counts_what_waits_and_what_died_and_dates_the_oldest()
    {
        (await BacklogAsync()).ShouldBe(new OutboxBacklog(0, null, 0));

        // The processed and the dead rows are older than both pending ones: the oldest is the pending rows' own.
        DateTimeOffset older = Now - TimeSpan.FromMinutes(2);
        OutboxMessage processed = Row(DeadType, "{}", occurredAt: Now - TimeSpan.FromHours(3), status: OutboxMessageStatus.Processed);
        processed.ProcessedAtUtc = Now - TimeSpan.FromHours(3);
        await InsertAsync(
            Row(DeadType, "{}", occurredAt: older + TimeSpan.FromMinutes(1)),
            Row(DeadType, "{}", occurredAt: older),
            processed,
            DeadLetterRow(Now - TimeSpan.FromHours(4)));

        (await BacklogAsync()).ShouldBe(new OutboxBacklog(2, older, 1));
    }

    [Fact]
    public async Task Dead_letters_come_oldest_first_in_pages_with_a_long_error_cut()
    {
        // Two raised at the same instant (the id decides between them), then two a minute apart; one pending row,
        // which is no dead letter.
        DateTimeOffset raised = Now - TimeSpan.FromHours(1);
        string longError = new('x', DeadLetter.ErrorPreviewLength + 1);
        string fullError = new('y', DeadLetter.ErrorPreviewLength);
        OutboxMessage secondById = DeadLetterRow(raised, fullError, Guid.Parse("20000000-0000-7000-8000-000000000000"));
        OutboxMessage firstById = DeadLetterRow(raised, longError, Guid.Parse("10000000-0000-7000-8000-000000000000"));
        OutboxMessage withoutError = DeadLetterRow(raised + TimeSpan.FromMinutes(1), error: null);
        OutboxMessage shortError = DeadLetterRow(raised + TimeSpan.FromMinutes(2), error: "downstream down");
        await InsertAsync(shortError, secondById, withoutError, firstById, Row(DeadType, "{}", occurredAt: raised - TimeSpan.FromHours(1)));

        PagedList<DeadLetter> page = await DeadLettersAsync(page: 1, pageSize: 2);

        page.TotalCount.ShouldBe(4);
        page.Items.Select(static d => d.Id).ShouldBe([firstById.Id, secondById.Id]);
        page.Items[0].ShouldBe(new DeadLetter(firstById.Id, DeadType, raised, 3, longError[..DeadLetter.ErrorPreviewLength], ErrorTruncated: true));
        page.Items[1].ShouldBe(new DeadLetter(secondById.Id, DeadType, raised, 3, fullError, ErrorTruncated: false));

        // The cut of a text shorter than the preview is the whole text.
        PagedList<DeadLetter> next = await DeadLettersAsync(page: 2, pageSize: 2);
        next.TotalCount.ShouldBe(4);
        next.Items.ShouldBe(
        [
            new DeadLetter(withoutError.Id, DeadType, withoutError.OccurredAtUtc, 3, Error: null, ErrorTruncated: false),
            new DeadLetter(shortError.Id, DeadType, shortError.OccurredAtUtc, 3, "downstream down", ErrorTruncated: false),
        ]);
    }

    [Fact]
    public async Task The_sample_dead_letter_is_written_once_and_dies_again_when_redriven()
    {
        for (int run = 0; run < 2; run++)
        {
            using IServiceScope seed = CreateScope();
            await OutboxSampleData.EnsureDeadLetterAsync(seed.ServiceProvider.GetRequiredService<AppDbContext>(), Time.GetUtcNow(), Ct);
        }

        OutboxMessage sample = (await RowsAsync()).ShouldHaveSingleItem();
        sample.Type.ShouldBe(OutboxSampleData.RetiredEventType);
        sample.Status.ShouldBe(OutboxMessageStatus.DeadLettered);
        sample.Attempts.ShouldBe(0);
        sample.Error.ShouldBe(OutboxErrors.UnknownEventType(OutboxSampleData.RetiredEventType).Description);

        // Re-driven, it is due at once and dies again on the first poll: no event carries its type.
        (await RedriveAsync(sample.Id)).ShouldBeSuccess();
        var log = new LogRecorder();
        (await CreateLoopProcessor(new OutboxOptions(), Time, log).ProcessBatchAsync(Ct)).ShouldBe(1);

        OutboxMessage dead = await RowAsync(sample.Id);
        dead.Status.ShouldBe(OutboxMessageStatus.DeadLettered);
        dead.Attempts.ShouldBe(0);
        dead.Error.ShouldBe(OutboxErrors.UnknownEventType(OutboxSampleData.RetiredEventType).Description);
        log.Lines.ShouldContain(static line => line.EventId.Id == 1302 && line.Level == LogLevel.Critical
            && line.Message.Contains(OutboxSampleData.RetiredEventType, StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_sample_is_not_written_again_while_its_redrive_waits_for_a_poll()
    {
        using (IServiceScope seed = CreateScope())
        {
            await OutboxSampleData.EnsureDeadLetterAsync(seed.ServiceProvider.GetRequiredService<AppDbContext>(), Time.GetUtcNow(), Ct);
        }

        OutboxMessage sample = (await RowsAsync()).ShouldHaveSingleItem();
        (await RedriveAsync(sample.Id)).ShouldBeSuccess();

        // The migration job runs again before the processor polled: the re-driven sample is pending, and it is there.
        using (IServiceScope again = CreateScope())
        {
            await OutboxSampleData.EnsureDeadLetterAsync(again.ServiceProvider.GetRequiredService<AppDbContext>(), Time.GetUtcNow(), Ct);
        }

        (await RowsAsync()).Select(static m => $"{m.Type}:{m.Status}")
            .ShouldBe([$"{OutboxSampleData.RetiredEventType}:{OutboxMessageStatus.Pending}"], "the one sample, re-driven and not yet polled; no second one");
        (await RowAsync(sample.Id)).Status.ShouldBe(OutboxMessageStatus.Pending);
    }

    [Fact]
    public void A_dead_letter_carries_no_payload()
        => typeof(DeadLetter).GetProperties(BindingFlags.Public | BindingFlags.Instance).Select(static p => p.Name)
            .ShouldBe(["Id", "Type", "OccurredAtUtc", "Attempts", "Error", "ErrorTruncated"], ignoreOrder: true);

    /// <summary>The use case through its whole pipeline, in a scope of its own: the UnitOfWork decorator commits it.</summary>
    private async Task<Result> RedriveAsync(Guid messageId)
    {
        using IServiceScope scope = CreateScope();
        return await scope.ServiceProvider.GetRequiredService<ICommandHandler<RedriveOutboxMessageCommand>>()
            .Handle(new RedriveOutboxMessageCommand(messageId), Ct);
    }

    private async Task<OutboxBacklog> BacklogAsync()
    {
        using IServiceScope scope = CreateScope();
        return await scope.ServiceProvider.GetRequiredService<IOutboxOperations>().GetBacklogAsync(Ct);
    }

    private async Task<PagedList<DeadLetter>> DeadLettersAsync(int page, int pageSize)
    {
        using IServiceScope scope = CreateScope();
        return await scope.ServiceProvider.GetRequiredService<IOutboxOperations>().ListDeadLettersAsync(page, pageSize, Ct);
    }

    /// <summary>A row as the processor leaves a dead letter: attempts spent, an error, the old lease in <c>NextAttemptAtUtc</c>.</summary>
    private static OutboxMessage DeadLetterRow(DateTimeOffset occurredAt, string? error = "downstream down", Guid? id = null)
        => new()
        {
            Id = id ?? Guid.CreateVersion7(),
            Type = DeadType,
            Content = "{}",
            Status = OutboxMessageStatus.DeadLettered,
            OccurredAtUtc = occurredAt,
            NextAttemptAtUtc = occurredAt + TimeSpan.FromMinutes(5),
            Attempts = 3,
            Error = error,
        };

    /// <summary>The operations adapter's log lines as an alert sees them: level, event id, message.</summary>
    private sealed class OperationsLog : ILogger<OutboxOperations>
    {
        private readonly ConcurrentQueue<LogLine> _lines = new();

        public IReadOnlyList<LogLine> Lines => [.. _lines];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull
            => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel != LogLevel.None;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => _lines.Enqueue(new LogLine(logLevel, eventId, formatter(state, exception), exception));
    }

    private static void ShouldBeAsWritten(OutboxMessage stored, OutboxMessage written)
        => (stored.Status, stored.Attempts, stored.Error, stored.NextAttemptAtUtc, stored.ProcessedAtUtc, stored.CompletedHandlers)
            .ShouldBe((written.Status, written.Attempts, written.Error, written.NextAttemptAtUtc, written.ProcessedAtUtc, written.CompletedHandlers));
}
