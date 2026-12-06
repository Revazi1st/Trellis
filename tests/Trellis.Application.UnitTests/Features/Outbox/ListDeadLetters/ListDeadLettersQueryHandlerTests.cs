using NSubstitute;
using Shouldly;
using Trellis.Application.Abstractions;
using Trellis.Application.Features.Outbox.ListDeadLetters;
using Trellis.SharedKernel.Specifications;
using Xunit;

namespace Trellis.Application.UnitTests.Features.Outbox.ListDeadLetters;

public sealed class ListDeadLettersQueryHandlerTests
{
    private readonly IOutboxOperations _outbox = Substitute.For<IOutboxOperations>();

    [Fact]
    public async Task The_page_the_port_answers_is_the_page_returned()
    {
        var dead = new DeadLetter(Guid.CreateVersion7(), "invoices.paid.v1", new DateTimeOffset(2026, 7, 20, 12, 0, 0, TimeSpan.Zero), 5, "downstream down", ErrorTruncated: false);
        var page = new PagedList<DeadLetter>([dead], Page: 3, PageSize: 10, TotalCount: 21);
        _outbox.ListDeadLettersAsync(3, 10, Arg.Any<CancellationToken>()).Returns(page);
        var handler = new ListDeadLettersQueryHandler(_outbox);

        var result = await handler.Handle(new ListDeadLettersQuery(Page: 3, PageSize: 10), TestContext.Current.CancellationToken);

        result.ShouldBeSuccess().ShouldBeSameAs(page);
    }
}
