using Trellis.Application.Abstractions;
using Trellis.SharedKernel.Messaging;
using Trellis.SharedKernel.Results;
using Trellis.SharedKernel.Specifications;

namespace Trellis.Application.Features.Outbox.ListDeadLetters;

internal sealed class ListDeadLettersQueryHandler(IOutboxOperations outbox)
    : IQueryHandler<ListDeadLettersQuery, PagedList<DeadLetter>>
{
    public async Task<Result<PagedList<DeadLetter>>> Handle(ListDeadLettersQuery query, CancellationToken cancellationToken)
        => await outbox.ListDeadLettersAsync(query.Page, query.PageSize, cancellationToken);
}
