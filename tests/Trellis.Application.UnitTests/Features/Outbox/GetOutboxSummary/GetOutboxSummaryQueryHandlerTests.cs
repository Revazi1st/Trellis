using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Shouldly;
using Trellis.Application.Abstractions;
using Trellis.Application.Features.Outbox.GetOutboxSummary;
using Xunit;

namespace Trellis.Application.UnitTests.Features.Outbox.GetOutboxSummary;

public sealed class GetOutboxSummaryQueryHandlerTests
{
    private static readonly DateTimeOffset Now = new(2026, 7, 20, 12, 0, 0, TimeSpan.Zero);

    private readonly IOutboxOperations _outbox = Substitute.For<IOutboxOperations>();
    private readonly FakeTimeProvider _time = new(Now);

    [Fact]
    public async Task The_summary_is_the_ports_backlog_as_of_the_clocks_instant()
    {
        DateTimeOffset oldest = Now - TimeSpan.FromMinutes(42);
        _outbox.GetBacklogAsync(Arg.Any<CancellationToken>()).Returns(new OutboxBacklog(7, oldest, 2));
        var handler = new GetOutboxSummaryQueryHandler(_outbox, _time);

        var result = await handler.Handle(new GetOutboxSummaryQuery(), TestContext.Current.CancellationToken);

        result.ShouldBeSuccess().ShouldBe(new OutboxSummary(7, oldest, 2, AsOfUtc: Now));
    }

    [Fact]
    public async Task An_empty_outbox_is_zeros_and_no_oldest()
    {
        _outbox.GetBacklogAsync(Arg.Any<CancellationToken>()).Returns(new OutboxBacklog(0, null, 0));
        var handler = new GetOutboxSummaryQueryHandler(_outbox, _time);

        var result = await handler.Handle(new GetOutboxSummaryQuery(), TestContext.Current.CancellationToken);

        result.ShouldBeSuccess().ShouldBe(new OutboxSummary(0, null, 0, AsOfUtc: Now));
    }
}
