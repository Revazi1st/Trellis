#if (IncludeUI)
using System.Globalization;
using System.Net;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Web;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;
using Shouldly;
using Trellis.Api.Contracts.Common;
using Trellis.Api.Contracts.Outbox;
using Trellis.Application.Authorization;
using Trellis.UI.Common.Layout;
using Trellis.UI.Common.Pages;
using Trellis.UI.Common.Services;
using Xunit;

namespace Trellis.ApiTests.Ui;

/// <summary>
/// The outbox page (<c>/outbox</c>) as an operator sees it, state by state: loading, a read that failed, nothing
/// dead, a table of dead letters under the callout that says what a re-drive costs, the oldest pending message's
/// age in words from the API's clock, a long error that wraps and a cut one that says so, an error text shown as
/// text, and the re-drive: one request however often it is pressed while it runs, the pager disabled meanwhile,
/// announced, and the page read again (the new last page when it emptied a later one); a 404 or a 409 one alert in
/// the API's words, and the list read again; any other failure one alert, and the list as it was; paging away clears
/// a re-drive's alert. The page and its top-bar link are
/// for holders of <see cref="Permissions.Outbox.Operate"/> only. Rendered by the framework's <see cref="HtmlRenderer"/>
/// over the real <c>AddSharedUi</c> graph and a scripted API: the static renderer dispatches no click, so a press
/// runs the handler a row's button names, through an <see cref="EventCallback"/> on the page, as the framework runs
/// a click (<see cref="PressAsync"/>). Which handler a button is bound to is a click's subject: those facts render the
/// page through <see cref="ClickRenderer"/>, which dispatches the button's own <c>onclick</c>.
/// </summary>
public sealed partial class OutboxPageTests
{
    private const string Address = "outbox";
    private const string SummaryPath = "/api/v1/outbox";
    private const string DeadLettersPath = "/api/v1/outbox/dead-letters";
    private const string RetiredEvent = "samples.retired-event.v1";
    private const string PaidEvent = "invoices.paid.v1";

    private const string Callout =
        "Fix the cause before you re-drive: a re-driven message gets a fresh retry budget, and a handler that still fails will "
        + "dead-letter it again. Handlers that already succeeded are not run again.";

    private const string NotFoundDetail = "No dead-lettered message has this id; it may already have been re-driven or removed.";
    private const string ConflictDetail = "The resource was modified by someone else. Reload and try again.";
    private const string ServiceUnavailable = "The service is unavailable right now. Try again shortly.";

    /// <summary>The API's clock when it read the backlog: weeks before the page's own clock (<see cref="UiHarness.Start"/>).</summary>
    private static readonly DateTimeOffset AsOf = new(2026, 8, 28, 9, 15, 0, TimeSpan.Zero);

    private static readonly DateTimeOffset Occurred = new(2026, 8, 27, 7, 5, 42, TimeSpan.Zero);

    private static readonly string[] Operator = [Permissions.Outbox.Operate];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Loading_is_a_status()
    {
        await using PageHost host = await PageHost.OpenAsync(Address, permissions: Operator);
        var hold = new Hold();
        var script = new Script(Summary(dead: 1), Letters(Letter(RetiredEvent))) { Hold = hold };
        host.Api.Respond = script.RespondAsync;

        await host.StartRenderingAsync<Outbox>();
        await hold.Arrived.WaitAsync(TimeSpan.FromSeconds(5), Ct);
        string loading = await host.CurrentHtmlAsync();
        hold.Release();
        await host.LoadedAsync().WaitAsync(TimeSpan.FromSeconds(5), Ct);

        Headings(loading).ShouldBe(["Outbox"], "the heading is there while the page loads");
        loading.ShouldContain("""<p role="status" aria-live="polite">Loading…</p>""");
        loading.ShouldNotContain("<table", Case.Sensitive, "nothing is listed before the API answered");
        loading.ShouldNotContain("""<dl class="summary">""", Case.Sensitive, "no number is shown before the API answered");
        Alerts(loading).ShouldBeEmpty();
        (await host.CurrentHtmlAsync()).ShouldNotContain("Loading", Case.Sensitive, "once the API answered, the status is gone");
    }

    [Theory]
    [InlineData(SummaryPath)]
    [InlineData(DeadLettersPath)]
    public async Task A_failed_read_is_one_alert(string failing)
    {
        await using PageHost host = await PageHost.OpenAsync(Address, permissions: Operator);
        host.Api.Respond = new Script(Summary(dead: 1), Letters(Letter(RetiredEvent))) { Failing = failing }.RespondAsync;

        string html = await host.RenderAsync<Outbox>();

        Headings(html).ShouldBe(["Outbox"]);
        Alerts(html).ShouldBe([ServiceUnavailable], $"a failed read of {failing} is one alert in the system's words");
        html.ShouldNotContain("Loading", Case.Sensitive);
        html.ShouldNotContain("<table", Case.Sensitive);
        html.ShouldNotContain("""<dl class="summary">""", Case.Sensitive, "no half of the page is shown when the other could not be read");
    }

    [Fact]
    public async Task Nothing_dead_says_so_and_shows_no_table()
    {
        await using PageHost host = await PageHost.OpenAsync(Address, permissions: Operator);
        host.Api.Respond = new Script(Summary(pending: 3, oldest: TimeSpan.FromSeconds(90), dead: 0), Letters()).RespondAsync;

        string html = await host.RenderAsync<Outbox>();

        Headings(html).ShouldBe(["Outbox"]);
        SummaryEntries(html).ShouldBe([("Pending", "3"), ("Oldest pending", "1 minute"), ("Dead-lettered", """<span class="pill">0</span>""")],
            "the three numbers, and a plain pill at zero");
        html.ShouldContain("<p>No dead letters.</p>");
        html.ShouldNotContain("<table", Case.Sensitive);
        html.ShouldNotContain("""class="callout""", Case.Sensitive, "the callout is about re-driving, and nothing can be re-driven");
        Alerts(html).ShouldBeEmpty();
    }

    [Fact]
    public async Task Dead_letters_are_a_table_with_the_callout_before_it()
    {
        await using PageHost host = await PageHost.OpenAsync(Address, permissions: Operator);
        host.Api.Respond = new Script(
            Summary(pending: 0, dead: 2),
            Letters(Letter(RetiredEvent, error: "No event type is registered under 'samples.retired-event.v1'."), Letter(PaidEvent, attempts: 5, error: "The relay refused the message."))).RespondAsync;

        string html = await host.RenderAsync<Outbox>();

        Headings(html).ShouldBe(["Outbox"], "the page has one h1");
        SummaryEntries(html).ShouldBe([("Pending", "0"), ("Oldest pending", "none"), ("Dead-lettered", """<span class="pill danger">2</span>""")],
            "a dead letter turns the pill to danger; its number is still in it");
        int callout = html.IndexOf($"""<p class="callout">{Callout}</p>""", StringComparison.Ordinal);
        int table = html.IndexOf("""<table class="grid">""", StringComparison.Ordinal);
        callout.ShouldBeGreaterThanOrEqualTo(0, "the callout says what a re-drive costs");
        table.ShouldBeGreaterThan(callout, "the callout stands before the table");
        string[] headers = [.. VisibleHeader().Matches(html).Select(static m => m.Groups["text"].Value)];
        headers.ShouldBe(["Event", "Occurred", "Attempts", "Error"]);
        html.ShouldContain("""<th><span class="visually-hidden">Actions</span></th>""");
        CellLabels(html).ShouldBe([.. headers, null, .. headers, null], "every cell but the button's carries its header for the phone layout");
        Cells(html, "Occurred").ShouldBe(["2026-08-27 07:05 UTC", "2026-08-27 07:05 UTC"]);
        Cells(html, "Attempts").ShouldBe(["0", "5"]);
        html.ShouldContain("Page 1 of 1 (2 dead letters)");
        PagerButton().Matches(html).Select(static m => m.Groups["label"].Value).ShouldBe(["Previous", "Next"]);
        Alerts(html).ShouldBeEmpty();
    }

    [Theory]
    [InlineData(null, "none")]
    [InlineData(30, "under a minute")]
    [InlineData(90, "1 minute")]
    [InlineData(3 * 3600, "3 hours")]
    [InlineData(2 * 86400, "2 days")]
    public async Task The_oldest_pending_age_is_counted_from_the_APIs_clock(int? seconds, string words)
    {
        await using PageHost host = await PageHost.OpenAsync(Address, permissions: Operator);
        TimeSpan? age = seconds is { } s ? TimeSpan.FromSeconds(s) : null;
        host.Api.Respond = new Script(Summary(pending: age is null ? 0 : 1, oldest: age, dead: 0), Letters()).RespondAsync;

        string html = await host.RenderAsync<Outbox>();

        SummaryEntries(html).ShouldContain(("Oldest pending", words),
            $"the oldest pending message raised {seconds?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "never"} s before the API's clock, which is weeks before the page's own");
    }

    [Fact]
    public async Task A_long_error_carries_the_wrapping_class_and_a_cut_one_says_so()
    {
        string unbroken = new('x', 2000);
        await using PageHost host = await PageHost.OpenAsync(Address, permissions: Operator);
        host.Api.Respond = new Script(
            Summary(dead: 2),
            Letters(Letter(RetiredEvent, error: unbroken, truncated: true), Letter(PaidEvent, error: "The relay refused the message."))).RespondAsync;

        string html = await host.RenderAsync<Outbox>();

        TableCell().Matches(html).Where(static cell => cell.Groups["label"].Value is "Event" or "Error")
            .Select(static cell => cell.Groups["class"].Value)
            .ShouldBe(["long-text", "long-text", "long-text", "long-text"], "the event and the error cells wrap anywhere: one unbroken run narrows the table, not the page");
        Cells(html, "Error").ShouldBe([$"{unbroken} (cut)", "The relay refused the message."], "a cut error says so; a whole one does not");
    }

    [Fact]
    public async Task An_error_that_holds_markup_renders_as_text()
    {
        await using PageHost host = await PageHost.OpenAsync(Address, permissions: Operator);
        host.Api.Respond = new Script(Summary(dead: 1), Letters(Letter(RetiredEvent, error: "Rejected <b>x</b> for the customer."))).RespondAsync;

        string html = await host.RenderAsync<Outbox>();

        string cell = Cells(html, "Error").ShouldHaveSingleItem();
        cell.ShouldBe("Rejected &lt;b&gt;x&lt;/b&gt; for the customer.", "a handler's error text is shown as the text it is");
        cell.ShouldNotContain("<b>", Case.Sensitive, "the cell holds no element the error text named");
    }

    [Fact]
    public async Task Every_redrive_button_names_its_message()
    {
        await using PageHost host = await PageHost.OpenAsync(Address, permissions: Operator);
        host.Api.Respond = new Script(Summary(dead: 2), Letters(Letter(RetiredEvent), Letter(PaidEvent, occurred: Occurred.AddHours(3)))).RespondAsync;

        string html = await host.RenderAsync<Outbox>();

        Match[] buttons = [.. Button().Matches(html).Where(static m => m.Groups["text"].Value == "Re-drive")];
        buttons.Select(static m => AttributeOf(m.Value, "aria-label")).ShouldBe(
        [
            $"Re-drive the {RetiredEvent} message of 2026-08-27 07:05 UTC",
            $"Re-drive the {PaidEvent} message of 2026-08-27 10:05 UTC",
        ]);
        buttons.ShouldAllBe(static m => AttributeOf(m.Value, "class") == "secondary", "a re-drive is a secondary button");
        buttons.ShouldAllBe(static m => !HasFlag(m.Value, "disabled"), "nothing runs yet, so every button is free");
    }

    [Fact]
    public async Task A_click_on_a_rows_redrive_button_redrives_that_rows_message()
    {
        await using PageHost host = await PageHost.OpenAsync(Address, permissions: Operator);
        DeadLetterDto a = Letter(RetiredEvent);
        DeadLetterDto b = Letter(PaidEvent, occurred: Occurred.AddHours(3));
        host.Api.Respond = new Script(Summary(dead: 2), Letters(a, b)).RespondAsync;
        await using var page = new ClickRenderer(host.Services);
        await page.RenderAsync<Outbox>();

        await page.ClickAsync($"Re-drive the {PaidEvent} message of 2026-08-27 10:05 UTC");

        // Paths only: a recorded request also holds its bearer, which a failure's message must not print.
        string[] redrives = [.. host.Api.Requests.Where(static request => request.Method == "POST").Select(static request => request.Path)];
        redrives.ShouldHaveSingleItem("one click is one re-drive").ShouldBe($"{DeadLettersPath}/{b.Id}/redrive", "the button that names the second row re-drives that row's message");
    }

    [Fact]
    public async Task A_redrive_posts_once_announces_and_reads_the_page_again()
    {
        var components = new RecordingComponentActivator();
        await using PageHost host = await PageHost.OpenAsync(
            Address, permissions: Operator, configureServices: services => services.AddSingleton<IComponentActivator>(components));
        DeadLetterDto letter = Letter(RetiredEvent);
        var hold = new Hold();
        var script = new Script(Summary(dead: 1), Letters(letter)) { RedriveHold = hold };
        host.Api.Respond = script.RespondAsync;
        _ = await host.RenderAsync<Outbox>(); // the markup before the press is the other facts' subject

        Task first = PressAsync(host, components, letter);
        await hold.Arrived.WaitAsync(TimeSpan.FromSeconds(5), Ct);
        string running = await host.CurrentHtmlAsync();
        Task second = PressAsync(host, components, letter);
        script.Backlog = Summary(dead: 0);
        script.DeadLetters = Letters();
        hold.Release();
        await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(5), Ct);

        Match[] busy = [.. Button().Matches(running).Where(static m => m.Groups["text"].Value == "Re-drive")];
        busy.ShouldHaveSingleItem("the one letter's button is still there while its re-drive runs");
        busy.ShouldAllBe(static m => HasFlag(m.Value, "disabled"), "while a re-drive runs, every re-drive button is disabled");
        // Paths only: a recorded request also holds its bearer, which a failure's message must not print.
        string[] redrives = [.. host.Api.Requests.Where(static request => request.Method == "POST").Select(static request => request.Path)];
        redrives.ShouldHaveSingleItem("a press while a re-drive runs sends nothing").ShouldBe($"{DeadLettersPath}/{letter.Id}/redrive");
        host.Services.GetRequiredService<INotificationService>().Current.ShouldNotBeNull("a re-drive that worked is announced").Message.ShouldBe("Message re-driven.");
        host.Api.CountTo(SummaryPath).ShouldBe(2, "the summary is read again after the re-drive");
        host.Api.CountTo(DeadLettersPath).ShouldBe(2, "the current page is read again after the re-drive");
        string html = await host.CurrentHtmlAsync();
        html.ShouldContain("<p>No dead letters.</p>", Case.Sensitive, "the page shows what the API now answers");
        Alerts(html).ShouldBeEmpty("success is a notification, never an alert");
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, "Outbox.DeadLetterNotFound", NotFoundDetail)]
    [InlineData(HttpStatusCode.Conflict, "Concurrency.Conflict", ConflictDetail)]
    public async Task A_redrive_that_finds_nothing_is_one_alert_and_the_list_is_read_again(HttpStatusCode status, string code, string detail)
    {
        var components = new RecordingComponentActivator();
        await using PageHost host = await PageHost.OpenAsync(
            Address, permissions: Operator, configureServices: services => services.AddSingleton<IComponentActivator>(components));
        DeadLetterDto gone = Letter(RetiredEvent);
        DeadLetterDto left = Letter(PaidEvent);
        var script = new Script(Summary(dead: 2), Letters(gone, left))
        {
            Redrive = () => Responses.Problem(status, $$"""{"type":"urn:problem-type:{{code}}","title":"Refused","status":{{(int)status}},"detail":"{{detail}}","code":"{{code}}"}"""),
        };
        host.Api.Respond = script.RespondAsync;
        _ = await host.RenderAsync<Outbox>(); // the markup before the press is the other facts' subject
        script.Backlog = Summary(dead: 1);
        script.DeadLetters = Letters(left);

        await PressAsync(host, components, gone);

        string html = await host.CurrentHtmlAsync();
        Alerts(html).ShouldBe([detail], $"a {(int)status} is one alert in the API's words");
        host.Api.CountTo(DeadLettersPath).ShouldBe(2, "the list is read again, so the row that is gone leaves the table");
        Cells(html, "Event").ShouldBe([PaidEvent]);
        host.Services.GetRequiredService<INotificationService>().Current.ShouldBeNull("nothing is announced for a re-drive that did not happen");
        Match[] free = [.. Button().Matches(html).Where(static m => m.Groups["text"].Value == "Re-drive")];
        free.ShouldHaveSingleItem("the remaining letter's button");
        free.ShouldAllBe(static m => !HasFlag(m.Value, "disabled"), "the buttons are free again");
    }

    [Fact]
    public async Task A_redrive_the_service_could_not_take_is_one_alert_and_the_list_stays_as_it_was()
    {
        var components = new RecordingComponentActivator();
        await using PageHost host = await PageHost.OpenAsync(
            Address, permissions: Operator, configureServices: services => services.AddSingleton<IComponentActivator>(components));
        DeadLetterDto failed = Letter(RetiredEvent);
        DeadLetterDto other = Letter(PaidEvent);
        var script = new Script(Summary(dead: 2), Letters(failed, other)) { Redrive = static () => Responses.Status(HttpStatusCode.ServiceUnavailable) };
        host.Api.Respond = script.RespondAsync;
        _ = await host.RenderAsync<Outbox>(); // the markup before the press is the other facts' subject

        await PressAsync(host, components, failed);

        string html = await host.CurrentHtmlAsync();
        Alerts(html).ShouldBe([ServiceUnavailable], "a 503 is one alert in the system's words");
        host.Api.CountTo(SummaryPath).ShouldBe(1, "nothing is known to have changed, so the summary is not read again");
        host.Api.CountTo(DeadLettersPath).ShouldBe(1, "nor the list");
        Cells(html, "Event").ShouldBe([RetiredEvent, PaidEvent], "both rows are still in the table");
        host.Services.GetRequiredService<INotificationService>().Current.ShouldBeNull("nothing is announced for a re-drive that did not happen");
        Match[] free = [.. Button().Matches(html).Where(static m => m.Groups["text"].Value == "Re-drive")];
        free.Length.ShouldBe(2, "both letters' buttons");
        free.ShouldAllBe(static m => !HasFlag(m.Value, "disabled"), "the buttons are free again");
    }

    [Fact]
    public async Task A_redrive_that_empties_the_last_page_shows_the_page_that_is_now_the_last()
    {
        await using PageHost host = await PageHost.OpenAsync(Address, permissions: Operator);
        DeadLetterDto[] first = [.. Enumerable.Range(1, PagingLimits.DefaultPageSize)
            .Select(static i => Letter(string.Create(CultureInfo.InvariantCulture, $"tests.row-{i:00}.v1")))];
        DeadLetterDto alone = Letter(PaidEvent, occurred: Occurred.AddHours(3));
        var script = new Script(Summary(dead: first.Length + 1), Letters())
        {
            Pages = new Dictionary<int, PagedResponse<DeadLetterDto>>
            {
                [1] = Page(1, of: 2, total: first.Length + 1, first),
                [2] = Page(2, of: 2, total: first.Length + 1, alone),
            },
        };
        host.Api.Respond = script.RespondAsync;
        await using var page = new ClickRenderer(host.Services);
        await page.RenderAsync<Outbox>();
        await page.ClickAsync("Next");
        PagerText(await page.ElementsAsync()).ShouldBe("Page 2 of 2 (21 dead letters)", "the arrange: the last page, holding one row");
        script.Backlog = Summary(dead: first.Length);
        script.Pages = new Dictionary<int, PagedResponse<DeadLetterDto>>
        {
            [1] = Page(1, of: 1, total: first.Length, first),
            [2] = Page(2, of: 1, total: first.Length),
        };

        await page.ClickAsync($"Re-drive the {PaidEvent} message of 2026-08-27 10:05 UTC");

        RenderedElement[] after = await page.ElementsAsync();
        PagerText(after).ShouldBe("Page 1 of 1 (20 dead letters)", "page 2 came back empty, so the page shows the page that is now the last");
        CellsOf(after, "Event").ShouldBe([.. first.Select(static letter => letter.Type)], "page 1's rows");
        AlertsOf(after).ShouldBeEmpty();
    }

    [Fact]
    public async Task While_a_redrive_runs_the_pager_is_disabled_as_every_redrive_button_is()
    {
        await using PageHost host = await PageHost.OpenAsync(Address, permissions: Operator);
        DeadLetterDto[] middle = [Letter(RetiredEvent), Letter(PaidEvent)];
        var hold = new Hold();
        var script = new Script(Summary(dead: 41), Letters())
        {
            RedriveHold = hold,
            Pages = new Dictionary<int, PagedResponse<DeadLetterDto>>
            {
                [1] = Page(1, of: 3, total: 41, Letter(RetiredEvent)),
                [2] = Page(2, of: 3, total: 41, middle),
                [3] = Page(3, of: 3, total: 41, Letter(PaidEvent)),
            },
        };
        host.Api.Respond = script.RespondAsync;
        await using var page = new ClickRenderer(host.Services);
        await page.RenderAsync<Outbox>();
        await page.ClickAsync("Next");
        RenderedElement[] before = await page.ElementsAsync();
        PagerButtons(before).ShouldAllBe(static b => !b.Has("disabled"), "on page 2 of 3 both ways are open before the press");
        RedriveButtons(before).ShouldAllBe(static b => !b.Has("disabled"), "and every re-drive button is free");

        Task redrive = page.ClickAsync($"Re-drive the {PaidEvent} message of 2026-08-27 07:05 UTC");
        await hold.Arrived.WaitAsync(TimeSpan.FromSeconds(5), Ct);
        RenderedElement[] running = await page.ElementsAsync();
        hold.Release();
        await redrive.WaitAsync(TimeSpan.FromSeconds(5), Ct);

        RenderedElement[] busy = RedriveButtons(running);
        busy.Length.ShouldBe(2, "both letters' buttons are there while one re-drive runs");
        busy.ShouldAllBe(static b => b.Has("disabled"), "while a re-drive runs, every re-drive button is disabled");
        PagerButtons(running).ShouldAllBe(static b => b.Has("disabled"), "and so is the pager: a page read now would race the re-drive's own re-read");
        PagerButtons(await page.ElementsAsync()).ShouldAllBe(static b => !b.Has("disabled"), "the pager is free again once the re-drive is done");
    }

    [Fact]
    public async Task Paging_away_clears_a_redrives_alert()
    {
        await using PageHost host = await PageHost.OpenAsync(Address, permissions: Operator);
        DeadLetterDto gone = Letter(RetiredEvent);
        DeadLetterDto next = Letter(PaidEvent, occurred: Occurred.AddHours(3));
        var script = new Script(Summary(dead: 21), Letters())
        {
            Redrive = static () => Responses.Problem(HttpStatusCode.NotFound,
                $$"""{"type":"urn:problem-type:Outbox.DeadLetterNotFound","title":"Not found","status":404,"detail":"{{NotFoundDetail}}","code":"Outbox.DeadLetterNotFound"}"""),
            Pages = new Dictionary<int, PagedResponse<DeadLetterDto>>
            {
                [1] = Page(1, of: 2, total: 21, gone),
                [2] = Page(2, of: 2, total: 21, next),
            },
        };
        host.Api.Respond = script.RespondAsync;
        await using var page = new ClickRenderer(host.Services);
        await page.RenderAsync<Outbox>();
        await page.ClickAsync($"Re-drive the {RetiredEvent} message of 2026-08-27 07:05 UTC");
        AlertsOf(await page.ElementsAsync()).ShouldBe([NotFoundDetail], "the arrange: the refused re-drive's alert above the table");

        await page.ClickAsync("Next");

        RenderedElement[] after = await page.ElementsAsync();
        AlertsOf(after).ShouldBeEmpty("a re-drive's alert belongs to the page it was raised on");
        CellsOf(after, "Event").ShouldBe([PaidEvent], "page 2 is shown");
    }

    [Fact]
    public async Task The_page_and_its_link_are_for_holders_of_the_catalogues_permission()
    {
        string[] everyOther = [.. Permissions.All.Where(static permission => permission != Permissions.Outbox.Operate)];
        everyOther.ShouldNotBeEmpty("the catalogue holds permissions beside the operator's");

        await using (PageHost holder = await OpenWithLayoutAsync(Operator))
        {
            string page = await holder.RenderAsync<Outbox>();
            holder.Navigation.Navigations.ShouldBeEmpty("a holder of the permission stays on the page");
            Headings(page).ShouldBe(["Outbox"]);
            holder.Api.CountTo(SummaryPath).ShouldBe(1, "the page asks for the backlog once it lets the holder in");

            string layout = await holder.RenderAsync<MainLayout>();
            NavLinks(layout).ShouldContain(("outbox", "Outbox"), "a holder of the permission has the top bar's link");
        }

        await using (PageHost other = await OpenWithLayoutAsync(everyOther))
        {
            _ = await other.RenderAsync<Outbox>(); // where the guard sent the user is the subject, not the markup
            other.Navigation.Navigations.ShouldBe(["invoices"], "a user with every other permission is sent to the invoice list");
            other.Api.Requests.Select(static request => $"{request.Method} {request.Path}").ShouldBeEmpty("the page asks the API nothing for a user it does not let in");

            string layout = await other.RenderAsync<MainLayout>();
            (string Href, string Text)[] links = NavLinks(layout);
            links.ShouldContain(("invoices", "Invoices"), "the top bar is the signed-in one");
            links.ShouldNotContain(("outbox", "Outbox"), "the link is for holders of the permission only");
        }
    }

    /// <summary>
    /// What a press of <paramref name="letter"/>'s "Re-drive" button runs: the page's handler, invoked through an
    /// <see cref="EventCallback"/> on the page on its dispatcher, as the framework runs a click, so the page renders
    /// while the call runs and again after it. That the button is bound to it is the click facts' subject
    /// (<see cref="ClickRenderer"/>).
    /// </summary>
    private static Task PressAsync(PageHost host, RecordingComponentActivator components, DeadLetterDto letter)
    {
        Outbox page = components.Created.OfType<Outbox>().ShouldHaveSingleItem("the page was rendered once");
        MethodInfo handler = typeof(Outbox).GetMethod("RedriveAsync", BindingFlags.Instance | BindingFlags.NonPublic, [typeof(DeadLetterDto)])
            .ShouldNotBeNull("the page's re-drive handler, RedriveAsync(DeadLetterDto), which each row's button calls");
        EventCallback press = EventCallback.Factory.Create(page, () => (Task)handler.Invoke(page, [letter])!);
        return host.InvokeAsync(() => press.InvokeAsync());
    }

    /// <summary>
    /// A host at the page's address, signed in with <paramref name="permissions"/>, able to render the layout too: what
    /// a Blazor host registers for the layout's theme switch and its error boundary.
    /// </summary>
    private static Task<PageHost> OpenWithLayoutAsync(IReadOnlyList<string> permissions)
        => PageHost.OpenAsync(Address, new Script(Summary(dead: 0), Letters()).Respond, permissions, configureServices: static services =>
        {
            services.AddScoped<IJSRuntime, StaticRenderJsRuntime>();
            services.AddSingleton<IErrorBoundaryLogger, UnusedErrorBoundaryLogger>();
        });

    private static OutboxSummaryDto Summary(long pending = 0, TimeSpan? oldest = null, long dead = 0)
        => new(pending, AsOf - oldest, dead, AsOf);

    private static PagedResponse<DeadLetterDto> Letters(params DeadLetterDto[] items)
    {
        int totalPages = (int)Math.Ceiling(items.Length / (double)PagingLimits.DefaultPageSize);
        return new(items, Page: 1, PageSize: PagingLimits.DefaultPageSize, items.Length, totalPages, HasNextPage: totalPages > 1, HasPreviousPage: false);
    }

    /// <summary>Page <paramref name="number"/> of <paramref name="of"/>, holding <paramref name="items"/> of <paramref name="total"/> dead letters.</summary>
    private static PagedResponse<DeadLetterDto> Page(int number, int of, int total, params DeadLetterDto[] items)
        => new(items, number, PagingLimits.DefaultPageSize, total, of, HasNextPage: number < of, HasPreviousPage: number > 1);

    private static DeadLetterDto Letter(string type, int attempts = 0, string? error = "Planted failure.", bool truncated = false, DateTimeOffset? occurred = null)
        => new(Guid.CreateVersion7(), type, occurred ?? Occurred, attempts, error, truncated);

    /// <summary>The pager's two buttons, Previous then Next, as a click renderer reads them.</summary>
    private static RenderedElement[] PagerButtons(RenderedElement[] elements)
    {
        RenderedElement[] pager = [.. elements.Where(static e => e.Name == "button" && e.Text is "Previous" or "Next")];
        pager.Select(static b => b.Text).ShouldBe(["Previous", "Next"], "the pager's two buttons are there");
        return pager;
    }

    /// <summary>The rows' Re-drive buttons, as a click renderer reads them; there is at least one.</summary>
    private static RenderedElement[] RedriveButtons(RenderedElement[] elements)
    {
        RenderedElement[] buttons = [.. elements.Where(static e => e.Name == "button" && e.Text == "Re-drive")];
        buttons.ShouldNotBeEmpty("the rows' re-drive buttons are there");
        return buttons;
    }

    /// <summary>The pager's live count (<c>Page 1 of 2 (21 dead letters)</c>), as a click renderer reads it.</summary>
    private static string PagerText(RenderedElement[] elements)
        => elements.Where(static e => e.Name == "span" && e["aria-live"] == "polite").ShouldHaveSingleItem("the pager's count").Text;

    private static string[] AlertsOf(RenderedElement[] elements)
        => [.. elements.Where(static e => e.Name == "p" && e["role"] == "alert").Select(static e => e.Text)];

    private static string[] CellsOf(RenderedElement[] elements, string header)
        => [.. elements.Where(e => e.Name == "td" && e["data-th"] == header).Select(static e => e.Text)];

    private static string[] Headings(string html) => [.. Heading().Matches(html).Select(static m => m.Groups["text"].Value)];

    private static string[] Alerts(string html) => [.. Alert().Matches(html).Select(static m => m.Groups["text"].Value)];

    private static (string Term, string Value)[] SummaryEntries(string html)
        => [.. SummaryEntry().Matches(html).Select(static m => (m.Groups["term"].Value, m.Groups["value"].Value))];

    /// <summary>Each table cell's <c>data-th</c> in document order, null for a cell without one.</summary>
    private static string?[] CellLabels(string html)
        => [.. TableCell().Matches(html).Select(static cell => cell.Groups["label"].Success ? cell.Groups["label"].Value : null)];

    /// <summary>What the cells under <paramref name="header"/> hold, row by row.</summary>
    private static string[] Cells(string html, string header)
        => [.. TableCell().Matches(html).Where(cell => cell.Groups["label"].Value == header).Select(static cell => cell.Groups["content"].Value)];

    private static (string Href, string Text)[] NavLinks(string html)
        => [.. NavLink().Matches(html).Select(static m => (m.Groups["href"].Value, m.Groups["text"].Value))];

    /// <summary>The value of <paramref name="name"/> in a start tag; null when the tag has no such attribute with a value.</summary>
    private static string? AttributeOf(string tag, string name)
        => Regex.Match(tag, string.Concat(@"\s", Regex.Escape(name), "=\"(?<value>[^\"]*)\""), RegexOptions.None, TimeSpan.FromSeconds(1)) is { Success: true } match
            ? match.Groups["value"].Value
            : null;

    /// <summary>True when the start tag carries the attribute <paramref name="name"/> with no value (a flag such as <c>disabled</c>).</summary>
    private static bool HasFlag(string tag, string name)
        => Regex.IsMatch(tag, string.Concat(@"\s", Regex.Escape(name), @"(?=[\s/>])"), RegexOptions.None, TimeSpan.FromSeconds(1));

    [GeneratedRegex(@"<h1\b[^>]*>(?<text>.*?)</h1>", RegexOptions.Singleline, matchTimeoutMilliseconds: 1000)]
    private static partial Regex Heading();

    [GeneratedRegex(@"<p class=""error"" role=""alert"">(?<text>.*?)</p>", RegexOptions.Singleline, matchTimeoutMilliseconds: 1000)]
    private static partial Regex Alert();

    [GeneratedRegex(@"<dt>(?<term>[^<]*)</dt><dd>(?<value>.*?)</dd>", RegexOptions.Singleline, matchTimeoutMilliseconds: 1000)]
    private static partial Regex SummaryEntry();

    /// <summary>A header with text of its own; the actions column's, a visually hidden span, is not one.</summary>
    [GeneratedRegex("""<th(?: class="num")?>(?<text>[^<]+)</th>""", RegexOptions.None, matchTimeoutMilliseconds: 1000)]
    private static partial Regex VisibleHeader();

    /// <summary>Every table cell: its <c>data-th</c> label and its classes, when it has them, and what it holds.</summary>
    [GeneratedRegex("""<td(?: data-th="(?<label>[^"]*)")?(?: class="(?<class>[^"]*)")?>(?<content>.*?)</td>""", RegexOptions.Singleline, matchTimeoutMilliseconds: 1000)]
    private static partial Regex TableCell();

    [GeneratedRegex(@"<button\b[^>]*>(?<text>.*?)</button>", RegexOptions.Singleline, matchTimeoutMilliseconds: 1000)]
    private static partial Regex Button();

    [GeneratedRegex("""<button class="secondary"[^>]*>(?<label>Previous|Next)</button>""", RegexOptions.None, matchTimeoutMilliseconds: 1000)]
    private static partial Regex PagerButton();

    [GeneratedRegex("""<a href="(?<href>[^"]*)" class="nav-link[^"]*"[^>]*>(?<text>[^<]*)</a>""", RegexOptions.None, matchTimeoutMilliseconds: 1000)]
    private static partial Regex NavLink();

    /// <summary>
    /// The outbox's API as the page meets it: the backlog and the page of dead letters it holds now (a fact changes
    /// them between two reads), or each page by its number when a fact pages, a re-drive's answer (204 unless a fact
    /// says otherwise), a read that fails with a 503, and a hold on the first read or on the re-drive.
    /// </summary>
    private sealed class Script(OutboxSummaryDto summary, PagedResponse<DeadLetterDto> letters)
    {
        public OutboxSummaryDto Backlog { get; set; } = summary;

        public PagedResponse<DeadLetterDto> DeadLetters { get; set; } = letters;

        /// <summary>The pages by the number the read asks for; when null, <see cref="DeadLetters"/> answers every page.</summary>
        public IReadOnlyDictionary<int, PagedResponse<DeadLetterDto>>? Pages { get; set; }

        public Func<HttpResponseMessage> Redrive { get; init; } = static () => Responses.Status(HttpStatusCode.NoContent);

        /// <summary>The path whose read answers 503.</summary>
        public string? Failing { get; init; }

        /// <summary>Holds the first read of the backlog until the fact releases it.</summary>
        public Hold? Hold { get; init; }

        /// <summary>Holds every re-drive until the fact releases it.</summary>
        public Hold? RedriveHold { get; init; }

        public HttpResponseMessage Respond(HttpRequestMessage request) => request.RequestUri!.AbsolutePath switch
        {
            string path when path == Failing => Responses.Status(HttpStatusCode.ServiceUnavailable),
            SummaryPath => Responses.Json(Backlog),
            DeadLettersPath => Responses.Json(Pages is { } pages ? pages[PageAsked(request.RequestUri)] : DeadLetters),
            _ when request.Method == HttpMethod.Post => Redrive(),
            _ => Responses.Status(HttpStatusCode.NotFound),
        };

        private static int PageAsked(Uri uri)
            => int.Parse(HttpUtility.ParseQueryString(uri.Query)["page"].ShouldNotBeNull("the page asks for a page by number"), CultureInfo.InvariantCulture);

        public async Task<HttpResponseMessage> RespondAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (Hold is { } hold && request.RequestUri!.AbsolutePath == SummaryPath && !hold.Arrived.IsCompleted)
            {
                await hold.WaitAsync(cancellationToken);
            }

            if (RedriveHold is { } redriveHold && request.Method == HttpMethod.Post)
            {
                await redriveHold.WaitAsync(cancellationToken);
            }

            return Respond(request);
        }
    }

    /// <summary>The error boundary's logger, which a render that fails nothing never calls.</summary>
    private sealed class UnusedErrorBoundaryLogger : IErrorBoundaryLogger
    {
        public ValueTask LogErrorAsync(Exception exception) => throw new InvalidOperationException("The layout's error boundary caught an error.", exception);
    }

    /// <summary>JavaScript as a static render sees it: there is no browser, so every call is refused (the top bar's theme switch calls none while it renders).</summary>
    private sealed class StaticRenderJsRuntime : IJSRuntime
    {
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args)
            => throw new InvalidOperationException("No browser: the component is being statically rendered.");

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args)
            => throw new InvalidOperationException("No browser: the component is being statically rendered.");
    }
}
#endif
