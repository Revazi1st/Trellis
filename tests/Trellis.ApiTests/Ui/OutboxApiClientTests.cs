#if (IncludeUI)
using System.Net;
using Shouldly;
using Trellis.Api.Contracts.Common;
using Trellis.Api.Contracts.Outbox;
using Xunit;

namespace Trellis.ApiTests.Ui;

/// <summary>
/// The typed outbox client's requests beyond their routes (<c>ClientRoutesTests</c> holds those to the contract):
/// the dead letters are asked for a page at a time, twenty to a page, and each re-drive is a bodiless POST with an
/// Idempotency-Key of its own, so a repeat of one request replays its 204 while a second press is a new request.
/// </summary>
public sealed class OutboxApiClientTests
{
    [Theory]
    [InlineData(1, "?page=1&pageSize=20")]
    [InlineData(3, "?page=3&pageSize=20")]
    public async Task The_dead_letters_are_asked_for_a_page_of_twenty(int page, string query)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using var ui = new UiHarness();
        ui.Api.Always(static _ => Responses.Json(new PagedResponse<DeadLetterDto>([], Page: 1, PageSize: 20, TotalCount: 0, TotalPages: 0, HasNextPage: false, HasPreviousPage: false)));

        (await ui.OutboxApi.ListDeadLettersAsync(page, ct)).IsSuccess.ShouldBeTrue();

        RecordedRequest request = ui.Api.Requests.ShouldHaveSingleItem();
        request.Method.ShouldBe("GET");
        request.Path.ShouldBe("/api/v1/outbox/dead-letters");
        request.Query.ShouldBe(query);
    }

    [Fact]
    public async Task Each_redrive_is_a_bodiless_post_with_an_idempotency_key_of_its_own()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using var ui = new UiHarness();
        ui.Api.Always(static _ => Responses.Status(HttpStatusCode.NoContent));
        var id = Guid.CreateVersion7();

        (await ui.OutboxApi.RedriveAsync(id, ct)).IsSuccess.ShouldBeTrue();
        (await ui.OutboxApi.RedriveAsync(id, ct)).IsSuccess.ShouldBeTrue();

        // Read field by field: a recorded request also holds its bearer, which a failure's message must not print.
        RecordedRequest[] sent = [.. ui.Api.Requests];
        sent.Select(static request => $"{request.Method} {request.Path}").ShouldBe([$"POST /api/v1/outbox/dead-letters/{id}/redrive", $"POST /api/v1/outbox/dead-letters/{id}/redrive"]);
        sent.Select(static request => request.Body).ShouldAllBe(static body => body == null, "a re-drive sends no body");
        string?[] keys = [.. sent.Select(static request => request.IdempotencyKey)];
        keys.ShouldAllBe(static key => !string.IsNullOrEmpty(key), "every re-drive carries an Idempotency-Key");
        keys.Distinct(StringComparer.Ordinal).Count().ShouldBe(2, "two presses are two requests, each with a key of its own");
    }
}
#endif
