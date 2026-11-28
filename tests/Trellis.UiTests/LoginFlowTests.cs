using System.Text.RegularExpressions;
using Microsoft.Playwright;
using Shouldly;
using Xunit;

namespace Trellis.UiTests;

/// <summary>
/// Drives the Blazor UI in a real browser: sign in as the seeded admin, then land on the invoice list; a
/// reload, a typed address and a second tab keep the session, and signing out ends it in every tab.
/// Opt-in (RUN_UI_TESTS=1): needs the browser installed; <see cref="AppHostFixture"/> starts the application.
/// </summary>
public sealed class LoginFlowTests(AppHostFixture app)
{
    [Fact]
    public async Task Signing_in_lands_on_the_invoice_list()
    {
        Assert.SkipUnless(UiTestEnvironment.Enabled,
            "Browser UI test — set RUN_UI_TESTS=1 with the browser installed (needs Docker and a .NET SDK on the host, or CI).");

        using IPlaywright playwright = await Playwright.CreateAsync();
        await using IBrowser browser = await playwright.Chromium.LaunchAsync(new() { Headless = true });
        IPage page = await browser.NewPageAsync(new() { IgnoreHTTPSErrors = true });

        await page.GotoAsync($"{await app.WebBaseUrlAsync()}/login");
        // Wait for the Blazor Server circuit to attach — values typed before it are lost.
        await page.WaitForLoadStateAsync(LoadState.NetworkIdle);

        await page.FillAsync("input[autocomplete='username']", UiTestEnvironment.SeededAdminEmail);
        await page.FillAsync("input[autocomplete='current-password']", UiTestEnvironment.SeededAdminPassword);
        await page.ClickAsync("button[type='submit']");

        await page.WaitForURLAsync("**/invoices", new() { Timeout = 15_000 });
        // The sign-in ends in a page load that is not prerendered: its document carries only the
        // application's name as its title until the circuit renders the page's own (App.razor). Expect()
        // is the auto-retrying assertion; a bare TitleAsync() is a race that passes on a fast agent and
        // fails on a loaded one.
        await Assertions.Expect(page).ToHaveTitleAsync(
            new Regex("Invoices", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(5)),
            new() { Timeout = 15_000 });
    }

    [Fact]
    public async Task Wrong_password_shows_an_error_and_stays_on_the_login_page()
    {
        Assert.SkipUnless(UiTestEnvironment.Enabled,
            "Browser UI test — set RUN_UI_TESTS=1 with the browser installed (needs Docker and a .NET SDK on the host, or CI).");

        using IPlaywright playwright = await Playwright.CreateAsync();
        await using IBrowser browser = await playwright.Chromium.LaunchAsync(new() { Headless = true });
        IPage page = await browser.NewPageAsync(new() { IgnoreHTTPSErrors = true });

        await page.GotoAsync($"{await app.WebBaseUrlAsync()}/login");
        await page.WaitForLoadStateAsync(LoadState.NetworkIdle);
        await page.FillAsync("input[autocomplete='username']", UiTestEnvironment.SeededAdminEmail);
        await page.FillAsync("input[autocomplete='current-password']", "definitely-not-the-password");
        await page.ClickAsync("button[type='submit']");

        await page.Locator("p.error[role='alert']").WaitForAsync(new() { Timeout = 15_000 });
        page.Url.ShouldContain("/login");
    }

    [Fact]
    public async Task Signing_in_from_a_protected_page_returns_to_it()
    {
        Assert.SkipUnless(UiTestEnvironment.Enabled,
            "Browser UI test — set RUN_UI_TESTS=1 with the browser installed (needs Docker and a .NET SDK on the host, or CI).");

        using IPlaywright playwright = await Playwright.CreateAsync();
        await using IBrowser browser = await playwright.Chromium.LaunchAsync(new() { Headless = true });
        IPage page = await browser.NewPageAsync(new() { IgnoreHTTPSErrors = true });

        // Anonymous on a protected page: sent to sign-in, carrying the page as returnUrl.
        await page.GotoAsync($"{await app.WebBaseUrlAsync()}/invoices/new");
        await page.WaitForURLAsync(
            new Regex("/login\\?returnUrl=invoices%2Fnew$", RegexOptions.None, TimeSpan.FromSeconds(5)),
            new() { Timeout = 15_000 });
        await page.WaitForLoadStateAsync(LoadState.NetworkIdle);

        await page.FillAsync("input[autocomplete='username']", UiTestEnvironment.SeededAdminEmail);
        await page.FillAsync("input[autocomplete='current-password']", UiTestEnvironment.SeededAdminPassword);
        await page.ClickAsync("button[type='submit']");

        await page.WaitForURLAsync(
            new Regex("/invoices/new$", RegexOptions.None, TimeSpan.FromSeconds(5)),
            new() { Timeout = 15_000 });
        await page.Locator("h1", new() { HasText = "New invoice" }).WaitForAsync(new() { Timeout = 15_000 });
    }

    [Fact]
    public async Task A_reload_keeps_me_signed_in()
    {
        Assert.SkipUnless(UiTestEnvironment.Enabled,
            "Browser UI test — set RUN_UI_TESTS=1 with the browser installed (needs Docker and a .NET SDK on the host, or CI).");

        using IPlaywright playwright = await Playwright.CreateAsync();
        await using IBrowser browser = await playwright.Chromium.LaunchAsync(new() { Headless = true });
        IBrowserContext context = await browser.NewContextAsync(new() { IgnoreHTTPSErrors = true });
        IPage page = await context.NewPageAsync();
        string web = await app.WebBaseUrlAsync();

        await Session.SignInAsAdminAsync(page, web);

        // The browser kept the one cookie the sign-in set, with the flags the host gave it. Secure follows the
        // address: a Development host reached over plain HTTP, as under the AppHost, sets the cookie without it.
        bool https = new Uri(web).Scheme == Uri.UriSchemeHttps;
        BrowserContextCookiesResult cookie = (await context.CookiesAsync()).Where(static c => c.Name == Session.CookieName).ShouldHaveSingleItem(
            $"the browser holds no single '{Session.CookieName}' cookie after signing in: the web host set none, or the browser refused the one it set");
        cookie.Secure.ShouldBe(https, $"the session cookie is Secure exactly when the address is https ({web})");
        cookie.HttpOnly.ShouldBeTrue("the session cookie is HttpOnly: no script reads it");
        cookie.SameSite.ShouldBe(SameSiteAttribute.Lax, "the session cookie is SameSite=Lax: a cross-site post or subrequest carries none");
        cookie.Expires.ShouldBe(-1, "the session cookie has no lifetime of its own (a browser-session cookie): the server decides how long a session lasts");

        // A reload: the same page, still signed in.
        await page.ReloadAsync();
        await Assertions.Expect(page.GetByRole(AriaRole.Button, new() { Name = "Sign out" }),
                "after a reload the top bar offers Sign out: the reloaded page's circuit found the session through the cookie")
            .ToBeVisibleAsync(new() { Timeout = 15_000 });
        await Assertions.Expect(page, "the reload stayed on the invoice list instead of going to sign-in")
            .ToHaveURLAsync(new Regex("/invoices$", RegexOptions.None, TimeSpan.FromSeconds(5)));

        // A protected address typed into the bar: the page, not sign-in.
        await page.GotoAsync($"{web}/invoices/new");
        await Assertions.Expect(page.Locator("h1", new() { HasText = "New invoice" }),
                "a protected address typed into the bar renders its page: the new page load's circuit found the session")
            .ToBeVisibleAsync(new() { Timeout = 15_000 });
        await Assertions.Expect(page, "the typed address stayed where it was instead of going to sign-in")
            .ToHaveURLAsync(new Regex("/invoices/new$", RegexOptions.None, TimeSpan.FromSeconds(5)));

        // A second tab of the same browser is signed in too.
        IPage second = await context.NewPageAsync();
        await second.GotoAsync($"{web}/invoices");
        await Assertions.Expect(second.GetByRole(AriaRole.Button, new() { Name = "Sign out" }),
                "a second tab of the same browser is signed in: it sends the same cookie, which names the same session")
            .ToBeVisibleAsync(new() { Timeout = 15_000 });
    }

    [Fact]
    public async Task Signing_out_ends_the_session_in_every_tab()
    {
        Assert.SkipUnless(UiTestEnvironment.Enabled,
            "Browser UI test — set RUN_UI_TESTS=1 with the browser installed (needs Docker and a .NET SDK on the host, or CI).");

        using IPlaywright playwright = await Playwright.CreateAsync();
        await using IBrowser browser = await playwright.Chromium.LaunchAsync(new() { Headless = true });
        IBrowserContext context = await browser.NewContextAsync(new() { IgnoreHTTPSErrors = true });
        IPage page = await context.NewPageAsync();
        string web = await app.WebBaseUrlAsync();
        await Session.SignInAsAdminAsync(page, web);
        IPage second = await context.NewPageAsync();
        await second.GotoAsync($"{web}/invoices");
        await Assertions.Expect(second.GetByRole(AriaRole.Button, new() { Name = "Sign out" }),
                "the second tab is signed in before the first one signs out")
            .ToBeVisibleAsync(new() { Timeout = 15_000 });

        await page.GetByRole(AriaRole.Button, new() { Name = "Sign out" }).ClickAsync();

        // The tab that signed out: a fresh sign-in page, loaded from the server.
        await Assertions.Expect(page, "the tab that signed out loads the sign-in page, without a page to return to")
            .ToHaveURLAsync(new Regex("/login$", RegexOptions.None, TimeSpan.FromSeconds(5)), new() { Timeout = 15_000 });
        await Assertions.Expect(page.Locator("h1", new() { HasText = "Sign in" }), "the sign-in page the tab that signed out loaded shows its heading")
            .ToBeVisibleAsync(new() { Timeout = 15_000 });
        // The other tab was on a protected page: its guard sends it to sign-in, with the page to return to.
        await Assertions.Expect(second, "the other tab left its protected page for sign-in: the end of the session reached its circuit")
            .ToHaveURLAsync(new Regex("/login\\?returnUrl=invoices$", RegexOptions.None, TimeSpan.FromSeconds(5)), new() { Timeout = 15_000 });
        // The cookie went with the sign-in page the first tab loaded.
        (await context.CookiesAsync()).ShouldNotContain(static c => c.Name == Session.CookieName,
            "the sign-in page the first tab loaded deletes the cookie of the session that ended");
        // And nothing brings the session back: a protected address is sign-in again.
        await page.GotoAsync($"{web}/invoices");
        await Assertions.Expect(page, "a protected address after signing out goes to sign-in: the session is gone on the server too")
            .ToHaveURLAsync(new Regex("/login\\?returnUrl=invoices$", RegexOptions.None, TimeSpan.FromSeconds(5)), new() { Timeout = 15_000 });
    }

    [Fact]
    public async Task Creating_a_draft_invoice_lands_on_its_detail_page()
    {
        Assert.SkipUnless(UiTestEnvironment.Enabled,
            "Browser UI test — set RUN_UI_TESTS=1 with the browser installed (needs Docker and a .NET SDK on the host, or CI).");

        using IPlaywright playwright = await Playwright.CreateAsync();
        await using IBrowser browser = await playwright.Chromium.LaunchAsync(new() { Headless = true });
        IPage page = await browser.NewPageAsync(new() { IgnoreHTTPSErrors = true });

        await Session.SignInAsAdminAsync(page, await app.WebBaseUrlAsync());

        // Through the nav link, as a user would.
        await page.ClickAsync("a.nav-link:has-text('New')");
        await page.WaitForURLAsync("**/invoices/new", new() { Timeout = 15_000 });
        string customer = $"Browser Test {Guid.NewGuid():N}";
        await page.FillAsync("label:has-text('Customer name') input", customer);
        await page.FillAsync("label:has-text('Customer email') input", "browser@test.dev");
        await page.FillAsync("label:has-text('Currency') input", "USD");
        await page.ClickAsync("button[type='submit']");

        // The success path navigates to /invoices/{guid} — the detail page shows the customer as the heading.
        await page.WaitForURLAsync(
            new System.Text.RegularExpressions.Regex(
                "/invoices/[0-9a-fA-F-]{36}$", System.Text.RegularExpressions.RegexOptions.None, TimeSpan.FromSeconds(5)),
            new() { Timeout = 15_000 });
        await page.Locator("h1", new() { HasText = customer }).WaitForAsync(new() { Timeout = 15_000 });
    }

    [Fact]
    public async Task An_issued_invoice_heads_the_list_the_back_link_returns_to_and_is_not_overdue()
    {
        Assert.SkipUnless(UiTestEnvironment.Enabled,
            "Browser UI test — set RUN_UI_TESTS=1 with the browser installed (needs Docker and a .NET SDK on the host, or CI).");

        using IPlaywright playwright = await Playwright.CreateAsync();
        await using IBrowser browser = await playwright.Chromium.LaunchAsync(new() { Headless = true });
        IPage page = await browser.NewPageAsync(new() { IgnoreHTTPSErrors = true });

        await Session.SignInAsAdminAsync(page, await app.WebBaseUrlAsync());

        // Create, add a line, issue due in 30 days: never overdue today.
        await page.ClickAsync("a.nav-link:has-text('New')");
        await page.WaitForURLAsync("**/invoices/new", new() { Timeout = 15_000 });
        string customer = $"Listed {Guid.NewGuid():N}";
        await page.FillAsync("label:has-text('Customer name') input", customer);
        await page.FillAsync("label:has-text('Customer email') input", "listed@test.dev");
        await page.FillAsync("label:has-text('Currency') input", "USD");
        await page.ClickAsync("button[type='submit']");
        await page.Locator("h1", new() { HasText = customer }).WaitForAsync(new() { Timeout = 15_000 });

        await page.FillAsync("label:has-text('Description') input", "Listing check");
        await page.FillAsync("label:has-text('Amount') input", "120");
        await page.ClickAsync("button:has-text('Add line')");
        await page.Locator("td", new() { HasText = "Listing check" }).WaitForAsync(new() { Timeout = 15_000 });
        string dueDate = DateTime.UtcNow.AddDays(30).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        await page.FillAsync("label:has-text('Due date') input", dueDate);
        await page.ClickAsync("button:has-text('Issue invoice')");
        await Assertions.Expect(page.Locator("dl.summary dd").First).ToHaveTextAsync("Issued", new() { Timeout = 15_000 });

        // Back to the list through the page's own link: the newest invoice heads it under All.
        await page.ClickAsync("a.back:has-text('Back to invoices')");
        await page.WaitForURLAsync(
            new Regex("/invoices$", RegexOptions.None, TimeSpan.FromSeconds(5)), new() { Timeout = 15_000 });
        await Assertions.Expect(page.Locator("a.filter[aria-current='page']")).ToHaveTextAsync("All", new() { Timeout = 15_000 });
        ILocator firstRow = page.Locator("table.grid tbody tr").First;
        await Assertions.Expect(firstRow.Locator("td").First).ToHaveTextAsync(customer, new() { Timeout = 15_000 });
        await Assertions.Expect(firstRow.Locator("td").Nth(1)).ToHaveTextAsync("Issued");

        // Not under Overdue: wait for that list to finish loading, then look for the customer.
        await page.ClickAsync("a.filter:has-text('Overdue')");
        await page.WaitForURLAsync("**/invoices?status=Overdue", new() { Timeout = 15_000 });
        await Assertions.Expect(page.Locator("a.filter[aria-current='page']")).ToHaveTextAsync("Overdue", new() { Timeout = 15_000 });
        await Assertions.Expect(page.Locator("main p[role='status']")).ToHaveCountAsync(0, new() { Timeout = 15_000 });
        await Assertions.Expect(page.Locator("td", new() { HasText = customer })).ToHaveCountAsync(0);
    }
}
