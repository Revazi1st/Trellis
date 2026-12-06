using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Http.HttpResults;
using Trellis.Api.Common.Authentication;
using Trellis.Api.Common.Endpoints;
using Trellis.Api.Common.Http;
using Trellis.Api.Common.Results;
using Trellis.Api.Contracts.Common;
using Trellis.Api.Contracts.Outbox;
using Trellis.Application.Abstractions;
using Trellis.Application.Authorization;
using Trellis.Application.Features.Outbox.ListDeadLetters;
using Trellis.SharedKernel.Messaging;
using Trellis.SharedKernel.Specifications;

namespace Trellis.Api.Features.Outbox;

internal sealed class ListDeadLetters : IEndpoint
{
    public static RouteHandlerBuilder Map(IEndpointRouteBuilder app) => app
        .MapGet("outbox/dead-letters", Handle)
        .RequirePermission(Permissions.Outbox.Operate)
        .WithTags(OutboxEndpoints.Tag)
        .WithSummary("List the dead-lettered messages, oldest first (paged)")
        .WithDescription(
            "Dead-lettered messages, oldest first. A message's payload is never returned; its last error is, cut at 2,000 characters.");

    // The paging parameters are inline, camelCase and bounded: that is how the document gets their names
    // and ranges (ADR-0025). The attributes document; the query's validator enforces the same bounds.
    private static async Task<Results<Ok<PagedResponse<DeadLetterDto>>, ProblemHttpResult>> Handle(
        IQueryHandler<ListDeadLettersQuery, PagedList<DeadLetter>> handler,
        CancellationToken cancellationToken,
        [Range(PagingLimits.MinPage, PagingLimits.MaxPage)] int page = PagingLimits.MinPage,
        [Range(PagingLimits.MinPageSize, PagingLimits.MaxPageSize)] int pageSize = PagingLimits.DefaultPageSize)
    {
        var result = await handler.Handle(new ListDeadLettersQuery(page, pageSize), cancellationToken);

        return result.IsSuccess
            ? TypedResults.Ok(result.Value.ToPagedResponse(static d => d.ToDto()))
            : CustomResults.Problem(result.Error);
    }
}
