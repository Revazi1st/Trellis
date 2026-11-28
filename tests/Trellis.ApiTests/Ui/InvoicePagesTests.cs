#if (IncludeUI)
using System.Net;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Components.Web;
using Shouldly;
using Trellis.Api.Contracts.Common;
using Trellis.Api.Contracts.Invoices;
using Trellis.UI.Common.Pages;
using Xunit;

namespace Trellis.ApiTests.Ui;

/// <summary>
/// The invoice pages as a signed-in user sees them: the list calls the API the filter in the address names
/// (<c>?status=</c>, so Back and a bookmark keep it), marks that filter current, and names it in the empty
/// state and the pager; the detail and create pages open with a link back to the list. Rendered to HTML by
/// the framework's <see cref="HtmlRenderer"/> over the real <c>AddSharedUi</c> graph and a scripted API: no
/// browser, no circuit, so a click is out of reach here (the Playwright flow in Trellis.UiTests clicks).
/// </summary>
public sealed partial class InvoicePagesTests
{
    [Theory]
    [InlineData("invoices", "/api/v1/invoices", "?page=1&pageSize=20", "All")]
    [InlineData("", "/api/v1/invoices", "?page=1&pageSize=20", "All")]
    [InlineData("invoices?status=Draft", "/api/v1/invoices", "?status=Draft&page=1&pageSize=20", "Draft")]
    [InlineData("invoices?status=Issued", "/api/v1/invoices", "?status=Issued&page=1&pageSize=20", "Issued")]
    [InlineData("invoices?status=Paid", "/api/v1/invoices", "?status=Paid&page=1&pageSize=20", "Paid")]
    [InlineData("invoices?status=Voided", "/api/v1/invoices", "?status=Voided&page=1&pageSize=20", "Voided")]
    [InlineData("invoices?status=Overdue", "/api/v1/invoices/overdue", "?page=1&pageSize=20", "Overdue")]
    [InlineData("invoices?status=overdue", "/api/v1/invoices/overdue", "?page=1&pageSize=20", "Overdue")]
    [InlineData("invoices?status=bogus", "/api/v1/invoices", "?page=1&pageSize=20", "All")]
    public async Task The_list_asks_for_what_the_address_filters_and_marks_that_filter_current(
        string address, string path, string query, string current)
    {
        await using PageHost host = await PageHost.OpenAsync(address, static _ => Responses.Json(Page(totalCount: 0)));

        string html = await host.RenderAsync<Invoices>();

        RecordedRequest request = host.Api.Requests.ShouldHaveSingleItem();
        request.Path.ShouldBe(path);
        request.Query.ShouldBe(query);
        CurrentFilters(html).ShouldBe([current]);
    }

    [Fact]
    public async Task The_filter_row_is_a_labelled_group_of_links_to_every_filter()
    {
        await using PageHost host = await PageHost.OpenAsync("invoices", static _ => Responses.Json(Page(totalCount: 0)));

        string html = await host.RenderAsync<Invoices>();

        html.ShouldContain("<h1>Invoices</h1>");
        html.ShouldContain("""role="group" aria-labelledby="invoice-filter-label">""");
        html.ShouldContain("""<span id="invoice-filter-label" class="filters-label">Show</span>""");
        FilterLinks(html).ShouldBe(
        [
            ("invoices", "All"),
            ("invoices?status=Draft", "Draft"),
            ("invoices?status=Issued", "Issued"),
            ("invoices?status=Paid", "Paid"),
            ("invoices?status=Voided", "Voided"),
            ("invoices?status=Overdue", "Overdue"),
        ]);
    }

    [Theory]
    [InlineData("invoices", "No invoices yet.")]
    [InlineData("invoices?status=Draft", "No draft invoices.")]
    [InlineData("invoices?status=Voided", "No voided invoices.")]
    [InlineData("invoices?status=Overdue", "No overdue invoices.")]
    public async Task The_empty_state_names_the_filter(string address, string empty)
    {
        await using PageHost host = await PageHost.OpenAsync(address, static _ => Responses.Json(Page(totalCount: 0)));

        string html = await host.RenderAsync<Invoices>();

        html.ShouldContain($"<p>{empty}</p>");
        html.ShouldNotContain("<table");
    }

    [Theory]
    [InlineData("invoices", 42, "Page 1 of 3 (42 invoices)")]
    [InlineData("invoices", 1, "Page 1 of 1 (1 invoice)")]
    [InlineData("invoices?status=Issued", 21, "Page 1 of 2 (21 issued invoices)")]
    [InlineData("invoices?status=Overdue", 42, "Page 1 of 3 (42 overdue invoices)")]
    public async Task The_pager_names_the_filter_and_counts_its_invoices(string address, int totalCount, string pager)
    {
        await using PageHost host = await PageHost.OpenAsync(address, _ => Responses.Json(Page(totalCount, Invoice("Ada Lovelace"))));

        string html = await host.RenderAsync<Invoices>();

        html.ShouldContain(pager);
    }

    [Fact]
    public async Task A_list_that_cannot_load_says_so_and_keeps_the_filter_row()
    {
        await using PageHost host = await PageHost.OpenAsync("invoices?status=Paid", static _ => Responses.Status(HttpStatusCode.ServiceUnavailable));

        string html = await host.RenderAsync<Invoices>();

        html.ShouldContain("""<p class="error" role="alert">""");
        html.ShouldNotContain("Loading");
        CurrentFilters(html).ShouldBe(["Paid"]);
    }

    [Fact]
    public async Task Every_row_shows_when_the_invoice_was_created()
    {
        await using PageHost host = await PageHost.OpenAsync("invoices", static _ => Responses.Json(Page(1, Invoice("Ada Lovelace"))));

        string html = await host.RenderAsync<Invoices>();

        html.ShouldContain("<th>Created</th>");
        html.ShouldContain("""<td data-th="Customer">Ada Lovelace</td>""");
        html.ShouldContain("""<td data-th="Created">2026-10-05</td>""");
    }

    [Theory]
    [InlineData(InvoiceStatus.Draft, "pill")]
    [InlineData(InvoiceStatus.Issued, "pill")]
    [InlineData(InvoiceStatus.Paid, "pill success")]
    [InlineData(InvoiceStatus.Voided, "pill danger")]
    public async Task The_status_is_a_pill_that_shows_its_word_and_is_tinted_only_when_paid_or_voided(InvoiceStatus status, string classes)
    {
        await using PageHost host = await PageHost.OpenAsync("invoices", _ => Responses.Json(Page(1, Invoice("Ada Lovelace", status))));

        string html = await host.RenderAsync<Invoices>();

        Match pill = StatusCell().Match(html);
        pill.Success.ShouldBeTrue(html);
        pill.Groups["word"].Value.ShouldBe(status.ToString());
        pill.Groups["classes"].Value.Split(' ').ShouldBe(classes.Split(' '));
    }

    [Fact]
    public async Task Every_cell_but_the_link_carries_its_header_for_the_phone_layout()
    {
        await using PageHost host = await PageHost.OpenAsync(
            "invoices", static _ => Responses.Json(Page(2, Invoice("Ada Lovelace"), Invoice("Grace Hopper"))));

        string html = await host.RenderAsync<Invoices>();

        string[] headers = [.. VisibleHeader().Matches(html).Select(static m => m.Groups["text"].Value)];
        headers.ShouldBe(["Customer", "Status", "Total", "Due", "Created"]);
        CellLabels(html).ShouldBe([.. headers, null, .. headers, null]);
        TableCell().Matches(html).Where(static cell => !cell.Groups["label"].Success).Select(static cell => cell.Groups["content"].Value)
            .ShouldAllBe(content => content.Contains("aria-label=\"View the invoice for ", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_pager_buttons_are_secondary_buttons()
    {
        await using PageHost host = await PageHost.OpenAsync("invoices", static _ => Responses.Json(Page(42, Invoice("Ada Lovelace"))));

        string html = await host.RenderAsync<Invoices>();

        PagerButton().Matches(html).Select(static m => m.Groups["label"].Value).ShouldBe(["Previous", "Next"]);
    }

    [Fact]
    public async Task The_invoice_page_opens_with_a_link_back_to_the_list()
    {
        InvoiceDto invoice = Invoice("Ada Lovelace");
        await using PageHost host = await PageHost.OpenAsync($"invoices/{invoice.Id}", _ => Responses.Json(invoice));

        string html = await host.RenderAsync<InvoiceDetail>(new Dictionary<string, object?>(StringComparer.Ordinal) { [nameof(InvoiceDetail.Id)] = invoice.Id });

        html.ShouldContain("<h1>Ada Lovelace</h1>");
        BackLinkPrecedes(html, "<h1>").ShouldBeTrue(html);
    }

    [Fact]
    public async Task The_invoice_page_shows_its_status_as_the_lists_pill_and_labels_its_line_cells()
    {
        InvoiceDto invoice = Invoice("Ada Lovelace", InvoiceStatus.Paid);
        await using PageHost host = await PageHost.OpenAsync($"invoices/{invoice.Id}", _ => Responses.Json(invoice));

        string html = await host.RenderAsync<InvoiceDetail>(new Dictionary<string, object?>(StringComparer.Ordinal) { [nameof(InvoiceDetail.Id)] = invoice.Id });

        html.ShouldContain("""<dt>Status</dt><dd><span class="pill success">Paid</span></dd>""");
        CellLabels(html).ShouldBe(["Description", "Amount"]);
    }

    /// <summary>A draft can still get a line, so it says "yet"; a draft voided before it had one never will.</summary>
    [Theory]
    [InlineData(InvoiceStatus.Draft, "<p>No lines yet.</p>")]
    [InlineData(InvoiceStatus.Voided, "<p>No lines.</p>")]
    public async Task An_invoice_without_lines_says_so_instead_of_showing_an_empty_table(InvoiceStatus status, string sentence)
    {
        InvoiceDto invoice = Invoice("Ada Lovelace", status, lines: []);
        await using PageHost host = await PageHost.OpenAsync($"invoices/{invoice.Id}", _ => Responses.Json(invoice));

        string html = await host.RenderAsync<InvoiceDetail>(new Dictionary<string, object?>(StringComparer.Ordinal) { [nameof(InvoiceDetail.Id)] = invoice.Id });

        html.ShouldContain(sentence);
        html.ShouldNotContain("<table");
    }

    [Fact]
    public async Task The_invoice_page_keeps_the_way_back_when_the_invoice_cannot_be_loaded()
    {
        var missing = Guid.CreateVersion7();
        await using PageHost host = await PageHost.OpenAsync(
            $"invoices/{missing}",
            static _ => Responses.Problem(HttpStatusCode.NotFound, """{"status":404,"code":"Invoice.NotFound","title":"Not found","detail":"No invoice has that id."}"""));

        string html = await host.RenderAsync<InvoiceDetail>(new Dictionary<string, object?>(StringComparer.Ordinal) { [nameof(InvoiceDetail.Id)] = missing });

        html.ShouldContain("role=\"alert\"");
        BackLinkPrecedes(html, "role=\"alert\"").ShouldBeTrue(html);
    }

    [Fact]
    public async Task The_new_invoice_page_opens_with_a_link_back_to_the_list()
    {
        await using PageHost host = await PageHost.OpenAsync(
            "invoices/new", static _ => Responses.Status(HttpStatusCode.NoContent), permissions: ["invoices:read", "invoices:write"]);

        string html = await host.RenderAsync<CreateInvoice>();

        html.ShouldContain("<h1>New invoice</h1>");
        BackLinkPrecedes(html, "<h1>").ShouldBeTrue(html);
        host.Navigation.Navigations.ShouldBeEmpty("a writer stays on the page");
    }

    private static PagedResponse<InvoiceDto> Page(int totalCount, params InvoiceDto[] items)
    {
        int totalPages = (int)Math.Ceiling(totalCount / (double)PagingLimits.DefaultPageSize);
        return new(items, Page: 1, PageSize: PagingLimits.DefaultPageSize, totalCount, totalPages, HasNextPage: totalPages > 1, HasPreviousPage: false);
    }

    /// <summary>An invoice of <paramref name="customer"/>; with no <paramref name="lines"/> given, one line of 1200.</summary>
    private static InvoiceDto Invoice(string customer, InvoiceStatus status = InvoiceStatus.Issued, InvoiceLineDto[]? lines = null) => new(
        Guid.CreateVersion7(),
        customer,
        "ada@example.com",
        "EUR",
        status,
        CreatedAtUtc: new DateTimeOffset(2026, 10, 5, 9, 30, 0, TimeSpan.Zero),
        DueDate: new DateTimeOffset(2026, 11, 1, 0, 0, 0, TimeSpan.Zero),
        PaidAtUtc: null,
        Total: 1200m,
        Version: 7,
        Lines: lines ?? [new InvoiceLineDto(Guid.CreateVersion7(), "Analytical engine consulting", 1200m)]);

    /// <summary>The labels of the filter links marked current.</summary>
    private static string[] CurrentFilters(string html)
        => [.. FilterLink().Matches(html).Where(static m => m.Groups["current"].Success).Select(static m => m.Groups["label"].Value)];

    private static (string Href, string Label)[] FilterLinks(string html)
        => [.. FilterLink().Matches(html).Select(static m => (m.Groups["href"].Value, m.Groups["label"].Value))];

    /// <summary>Each table cell's <c>data-th</c> in document order, null for a cell without one.</summary>
    private static string?[] CellLabels(string html)
        => [.. TableCell().Matches(html).Select(static cell => cell.Groups["label"].Success ? cell.Groups["label"].Value : null)];

    /// <summary>The page's "Back to invoices" link exists, points at the list, and comes before <paramref name="marker"/>.</summary>
    private static bool BackLinkPrecedes(string html, string marker)
    {
        Match back = BackLink().Match(html);
        int at = html.IndexOf(marker, StringComparison.Ordinal);
        return back.Success && at >= 0 && back.Index < at;
    }

    [GeneratedRegex("""<a href="(?<href>[^"]*)" class="filter"(?<current> aria-current="page")?>(?<label>[^<]+)</a>""", RegexOptions.None, matchTimeoutMilliseconds: 1000)]
    private static partial Regex FilterLink();

    [GeneratedRegex("""<a href="invoices" class="back"[^>]*>Back to invoices</a>""", RegexOptions.None, matchTimeoutMilliseconds: 1000)]
    private static partial Regex BackLink();

    /// <summary>The list's status cell: the pill's classes and the word in it.</summary>
    [GeneratedRegex("""<td data-th="Status"><span class="(?<classes>[^"]*)">(?<word>[^<]*)</span></td>""", RegexOptions.None, matchTimeoutMilliseconds: 1000)]
    private static partial Regex StatusCell();

    /// <summary>A header with text of its own; the link column's, a visually hidden span, is not one.</summary>
    [GeneratedRegex("""<th(?: class="num")?>(?<text>[^<]+)</th>""", RegexOptions.None, matchTimeoutMilliseconds: 1000)]
    private static partial Regex VisibleHeader();

    /// <summary>Every table cell: its <c>data-th</c> label, when it has one, and what it holds.</summary>
    [GeneratedRegex("""<td(?: data-th="(?<label>[^"]*)")?[^>]*>(?<content>.*?)</td>""", RegexOptions.Singleline, matchTimeoutMilliseconds: 1000)]
    private static partial Regex TableCell();

    [GeneratedRegex("""<button class="secondary"[^>]*>(?<label>Previous|Next)</button>""", RegexOptions.None, matchTimeoutMilliseconds: 1000)]
    private static partial Regex PagerButton();
}
#endif
