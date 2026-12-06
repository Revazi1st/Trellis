using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Trellis.Api.Common.Idempotency;
using Trellis.Api.Contracts.Common;
using Trellis.Api.Contracts.Outbox;
#if (UseMultitenancy)
using Trellis.Application.Abstractions;
#endif
using Trellis.Application.Authorization;
using Trellis.Persistence;
using Trellis.Persistence.Outbox;
using Xunit;

namespace Trellis.ApiTests.InProcess;

/// <summary>
/// The outbox operations on the wire (docs/features/outbox.md), over the Development sample dead letter: what a
/// dead letter's JSON holds, the backlog's and the sample's values while the state is known exactly, and a
/// re-drive's answer and its replay. Nothing is asserted about the row after a re-drive: the host's own processor
/// owns it from the commit on.
/// </summary>
public sealed class OutboxApiTests(ApiFactory factory) : IClassFixture<ApiFactory>
{
    /// <summary>The processor's reason for the sample's type, written out: <c>OutboxErrors</c> is Persistence's own.</summary>
    private const string UnknownTypeError =
        "Unknown event type 'samples.retired-event.v1': no domain event carries that [DomainEventName]. It was removed or renamed "
        + "while this row was in flight — redeploy a type with that name and re-drive the row.";

    /// <summary>
    /// One fact, read in order: the re-drive leaves the fixture's only dead letter pending until the host's processor
    /// polls (up to <c>Outbox:PollInterval</c>), and the sample is not written again meanwhile, so a second fact that
    /// needed a dead letter would depend on the order the two ran in.
    /// </summary>
    [Fact]
    public async Task A_dead_letter_reads_without_its_payload_and_its_redrive_answers_204_and_replays()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await EnsureSampleAsync(ct);
        HttpClient operatorClient = factory.CreateClientWithPermissions(Permissions.Outbox.Operate);

        // Before the re-drive the state is known exactly: the sample is the only row of this fixture's database, dead,
        // and nothing waits. The values the API sends are read here, where a wrong mapping cannot hide.
        DateTimeOffset before = factory.Time.GetUtcNow();
        OutboxSummaryDto summary = (await operatorClient.GetFromJsonAsync<OutboxSummaryDto>("/api/v1/outbox", ct)).ShouldNotBeNull();
        DateTimeOffset after = factory.Time.GetUtcNow();
        (summary.Pending, summary.OldestPendingOccurredAtUtc, summary.DeadLettered).ShouldBe((0L, (DateTimeOffset?)null, 1L), "the sample is dead and nothing waits");
        summary.AsOfUtc.ShouldBeInRange(before, after, "asOfUtc is the host's clock when it read the backlog");
        HttpResponseMessage listed = await operatorClient.GetAsync("/api/v1/outbox/dead-letters?pageSize=100", ct);
        listed.StatusCode.ShouldBe(HttpStatusCode.OK);
        using JsonDocument body = JsonDocument.Parse(await listed.Content.ReadAsStringAsync(ct));
        JsonElement item = body.RootElement.GetProperty("items").EnumerateArray().ShouldHaveSingleItem("the sample is the only dead letter");
        // A dead letter's JSON never carries its payload.
        item.EnumerateObject().Select(static member => member.Name)
            .ShouldBe(["id", "type", "occurredAtUtc", "attempts", "error", "errorTruncated"], ignoreOrder: true);
        DeadLetterDto sample = item.Deserialize<DeadLetterDto>(JsonSerializerOptions.Web).ShouldNotBeNull();
        (sample.Type, sample.Attempts, sample.Error, sample.ErrorTruncated).ShouldBe((OutboxSampleData.RetiredEventType, 0, UnknownTypeError, false),
            "the sample as the processor writes an unknown type's dead letter: no attempt spent, its whole reason");
        Guid id = sample.Id;
        string key = Guid.NewGuid().ToString();

        HttpResponseMessage first = await RedriveAsync(operatorClient, id, key, ct);

        first.StatusCode.ShouldBe(HttpStatusCode.NoContent);
        first.Headers.Contains(IdempotencyFilter.ReplayedHeaderName).ShouldBeFalse();

        HttpResponseMessage retry = await RedriveAsync(operatorClient, id, key, ct);

        retry.StatusCode.ShouldBe(HttpStatusCode.NoContent);
        retry.Headers.GetValues(IdempotencyFilter.ReplayedHeaderName).ShouldHaveSingleItem().ShouldBe("true");
    }

    private static async Task<HttpResponseMessage> RedriveAsync(HttpClient client, Guid id, string key, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/outbox/dead-letters/{id}/redrive");
        request.Headers.Add(ApiHeaders.IdempotencyKey, key);
        return await client.SendAsync(request, ct);
    }

    /// <summary>The Development seed's dead letter, saved in a scope of its own (no request, so no tenant of its own).</summary>
    private async Task EnsureSampleAsync(CancellationToken ct)
    {
#if (UseMultitenancy)
        // The row must carry the tenant the fixture's tokens carry, or no caller would see it.
        AmbientTenant.CurrentTenantId = ApiFactory.TenantA;
        try
        {
            await EnsureSampleInScopeAsync(ct);
        }
        finally
        {
            AmbientTenant.CurrentTenantId = null;
        }
#else
        await EnsureSampleInScopeAsync(ct);
#endif
    }

    private async Task EnsureSampleInScopeAsync(CancellationToken ct)
    {
        using IServiceScope scope = factory.Services.CreateScope();
        await OutboxSampleData.EnsureDeadLetterAsync(scope.ServiceProvider.GetRequiredService<AppDbContext>(), factory.Time.GetUtcNow(), ct);
    }
}
