using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Trellis.Api.Common.Http;
using Trellis.Api.Common.OpenApi;
using Xunit;

namespace Trellis.ApiTests;

/// <summary>
/// <c>StringSchemaTransformer</c> on a slim host of its own (no database), beside the host's string converter: a list of
/// strings gets its items back as strings, and a dictionary, whose element type the serializer also reports as its
/// value's, gets none, since <c>items</c> describes an array. The served document has no dictionary today, so
/// <c>OpenApiDocumentTests</c> cannot see the second row.
/// </summary>
public sealed class StringSchemaTransformerTests
{
    [Theory]
    [InlineData("list", true)]
    [InlineData("array", true)]
    [InlineData("labels", false)]
    [InlineData("groups", false)]
    public async Task A_list_of_strings_gets_its_items_and_a_dictionary_none(string member, bool itemsOfStrings)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        WebApplicationBuilder builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.Configure<JsonOptions>(static options => options.SerializerOptions.Converters.Add(new NulFreeStringJsonConverter()));

        // A method group, not a call: the OpenAPI source generator intercepts calls only, and this host is not the API.
        Func<IServiceCollection, string, Action<OpenApiOptions>, IServiceCollection> addOpenApi = OpenApiServiceCollectionExtensions.AddOpenApi;
        addOpenApi(builder.Services, "v1", static options => options.AddSchemaTransformer<StringSchemaTransformer>());
        await using WebApplication app = builder.Build();
        app.MapGet("/strings", static () => TypedResults.Ok(new Strings([], [], new Dictionary<string, string>(StringComparer.Ordinal), new Dictionary<string, string[]>(StringComparer.Ordinal))));
        app.MapOpenApi();
        await app.StartAsync(ct);

        using JsonDocument document = JsonDocument.Parse(await app.GetTestClient().GetStringAsync("/openapi/v1.json", ct));
        JsonElement schema = document.RootElement.GetProperty("components").GetProperty("schemas")
            .GetProperty(nameof(Strings)).GetProperty("properties").GetProperty(member);

        if (itemsOfStrings)
        {
            schema.GetProperty("items").GetProperty("type").GetString().ShouldBe("string", schema.GetRawText());
        }
        else
        {
            schema.TryGetProperty("items", out _).ShouldBeFalse($"items describes an array, not a dictionary: {schema.GetRawText()}");
        }
    }

    /// <summary>The members the theory reads, by their JSON names.</summary>
    public sealed record Strings(
        IReadOnlyList<string> List,
        string[] Array,
        IReadOnlyDictionary<string, string> Labels,
        IReadOnlyDictionary<string, string[]> Groups);
}
