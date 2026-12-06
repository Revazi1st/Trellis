using Trellis.Application.Abstractions;
using Trellis.SharedKernel.Messaging;
using Trellis.SharedKernel.Specifications;

namespace Trellis.Application.Features.Outbox.ListDeadLetters;

public sealed record ListDeadLettersQuery(int Page = 1, int PageSize = 20) : IQuery<PagedList<DeadLetter>>;
