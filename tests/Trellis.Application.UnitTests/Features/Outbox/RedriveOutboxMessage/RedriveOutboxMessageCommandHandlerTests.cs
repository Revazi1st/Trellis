using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Shouldly;
using Trellis.Application.Abstractions;
using Trellis.Application.Features.Outbox;
using Trellis.Application.Features.Outbox.RedriveOutboxMessage;
using Xunit;

namespace Trellis.Application.UnitTests.Features.Outbox.RedriveOutboxMessage;

public sealed class RedriveOutboxMessageCommandHandlerTests
{
    private static readonly DateTimeOffset Now = new(2026, 7, 20, 12, 0, 0, TimeSpan.Zero);

    private readonly IOutboxOperations _outbox = Substitute.For<IOutboxOperations>();
    private readonly FakeTimeProvider _time = new(Now);

    [Fact]
    public async Task A_dead_letter_the_port_finds_is_redriven_at_the_clocks_instant()
    {
        Guid id = Guid.CreateVersion7();
        _outbox.RedriveAsync(id, Now, Arg.Any<CancellationToken>()).Returns(true);
        var handler = new RedriveOutboxMessageCommandHandler(_outbox, _time);

        var result = await handler.Handle(new RedriveOutboxMessageCommand(id), TestContext.Current.CancellationToken);

        result.ShouldBeSuccess();
        await _outbox.Received(1).RedriveAsync(id, Now, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task No_dead_letter_with_the_id_is_not_found()
    {
        Guid id = Guid.CreateVersion7();
        _outbox.RedriveAsync(id, Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>()).Returns(false);
        var handler = new RedriveOutboxMessageCommandHandler(_outbox, _time);

        var result = await handler.Handle(new RedriveOutboxMessageCommand(id), TestContext.Current.CancellationToken);

        result.Error.ShouldBe(OutboxOperationErrors.DeadLetterNotFound(id));
    }
}
