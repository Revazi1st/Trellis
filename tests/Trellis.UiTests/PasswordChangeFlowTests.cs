using System.Text.RegularExpressions;
using Microsoft.Playwright;
using Shouldly;
using Xunit;

namespace Trellis.UiTests;

/// <summary>
/// Changing a password in a browser, on an account the test registers for itself: the seeded
/// administrator's password is every other test's way in, and a run pointed at a running application
/// (UI_TESTS_BASE_URL) must not change a real one. Registration is open where the browser tests run (the
/// AppHost runs the API in Development). It spends two of the web host's ten sign-ins a minute (the
/// registration and the sign-in; the two changes are limited per user) and one of the account's five
/// lockout strikes. That the old password no longer signs in is the API's fact (AuthFlowTests): asserting
/// it here would cost an eleventh sign-in. Opt-in (RUN_UI_TESTS=1), like <see cref="LoginFlowTests"/>.
/// </summary>
public sealed class PasswordChangeFlowTests(AppHostFixture app)
{
    private const string FirstPassword = "Fl0w-first-pass!";
    private const string SecondPassword = "Fl0w-second-pass!";

    [Fact]
    public async Task Changing_my_password_keeps_me_signed_in_under_a_new_session_and_ends_my_other_tabs()
    {
        Assert.SkipUnless(UiTestEnvironment.Enabled,
            "Browser UI test — set RUN_UI_TESTS=1 with the browser installed (needs Docker and a .NET SDK on the host, or CI).");

        using IPlaywright playwright = await Playwright.CreateAsync();
        await using IBrowser browser = await playwright.Chromium.LaunchAsync(new() { Headless = true });
        IBrowserContext context = await browser.NewContextAsync(new() { IgnoreHTTPSErrors = true });
        IPage page = await context.NewPageAsync();
        string web = await app.WebBaseUrlAsync();
        string email = $"pw-{Guid.NewGuid():N}@test.dev";

        // An account of the test's own.
        await page.GotoAsync($"{web}/register");
        // Wait for the Blazor Server circuit to attach — values typed before it are lost.
        await page.WaitForLoadStateAsync(LoadState.NetworkIdle);
        await page.FillAsync("main input[autocomplete='username']", email);
        await page.FillAsync("main input[autocomplete='new-password']", FirstPassword);
        await page.ClickAsync("main button[type='submit']");
        await page.Locator("main h1", new() { HasText = "Sign in" })
            .Or(page.Locator("main p.error[role='alert']"))
            .WaitForAsync(new() { Timeout = 15_000 });
        (await page.Locator("main p.error[role='alert']").AllInnerTextsAsync()).ShouldBeEmpty(
            "the registration was refused: this flow registers its own account, so the application needs Registration:Mode=Open (Development has it), and the run needs room under the API's ten sign-ins a minute");
        await Session.SignInAsync(page, web, email, FirstPassword);
        string sessionBefore = await SessionCookieAsync(context, "after signing in");

        // A second tab of the same browser, on a protected page.
        IPage second = await context.NewPageAsync();
        await second.GotoAsync($"{web}/invoices");
        await Assertions.Expect(second.GetByRole(AriaRole.Button, new() { Name = "Sign out" }),
                "the second tab is signed in before the change: it sends the browser's one cookie")
            .ToBeVisibleAsync(new() { Timeout = 15_000 });

        // Through the top bar and the account's summary, as a user finds the page.
        await page.ClickAsync("header.topbar a.nav-link:has-text('Account')");
        await Assertions.Expect(page, "the top bar's Account link opens the account's summary")
            .ToHaveURLAsync(new Regex("/account$", RegexOptions.None, TimeSpan.FromSeconds(5)), new() { Timeout = 15_000 });
        await page.ClickAsync("main a:has-text('Change password')");
        await Assertions.Expect(page, "the summary's link opens the change-password page")
            .ToHaveURLAsync(new Regex("/account/password$", RegexOptions.None, TimeSpan.FromSeconds(5)), new() { Timeout = 15_000 });
        await Assertions.Expect(page.Locator("main h1", new() { HasText = "Change password" }), "the change-password page's circuit rendered its heading")
            .ToBeVisibleAsync(new() { Timeout = 15_000 });
        ILocator current = page.Locator("main input[autocomplete='current-password']");
        ILocator next = page.Locator("main input[autocomplete='new-password']");

        // A wrong current password is said under its own input, and nothing changes.
        await current.FillAsync("not-the-current-one");
        await next.Nth(0).FillAsync(SecondPassword);
        await next.Nth(1).FillAsync(SecondPassword);
        await page.ClickAsync("main button[type='submit']");
        // The inner locator of Has is queried from inside each label, so it names no ancestor of the label.
        await Assertions.Expect(page.Locator("main label", new() { Has = page.Locator("input[autocomplete='current-password']") }).Locator(".validation-message"),
                "a wrong current password is answered under the current-password input (the API's 400 at its field)")
            .ToHaveTextAsync("The current password is incorrect.", new() { Timeout = 15_000 });
        (await SessionCookieAsync(context, "after the refused change") == sessionBefore).ShouldBeTrue(
            "a refused change kept the browser's session: nothing was handed over");

        // The right one: back on the page under a new session, told that it worked, the form empty.
        await current.FillAsync(FirstPassword);
        await page.ClickAsync("main button[type='submit']");
        await Assertions.Expect(page, "the hand-over's form post brought the browser back to the page with its flag, never to sign-in")
            .ToHaveURLAsync(new Regex("/account/password\\?changed=1$", RegexOptions.None, TimeSpan.FromSeconds(5)), new() { Timeout = 15_000 });
        await Assertions.Expect(page.Locator("main .notifications .callout"), "the page the browser landed on says the change worked")
            .ToContainTextAsync("Password changed.", new() { Timeout = 15_000 });
        await Assertions.Expect(page.GetByRole(AriaRole.Button, new() { Name = "Sign out" }),
                "the page the browser landed on is signed in: the new session started with the new pair")
            .ToBeVisibleAsync(new() { Timeout = 15_000 });
        await Assertions.Expect(page.Locator("main input[autocomplete='current-password']"), "the form the page shows after a change is empty")
            .ToHaveValueAsync(string.Empty);
        (await SessionCookieAsync(context, "after the change") != sessionBefore).ShouldBeTrue(
            "the browser kept its session id across a change of password: the new pair must start a new session");

        // The other tab's session ended with the old one: its protected page left for sign-in…
        await Assertions.Expect(second, "the other tab left its protected page for sign-in: the end of the replaced session reached its circuit")
            .ToHaveURLAsync(new Regex("/login\\?returnUrl=invoices$", RegexOptions.None, TimeSpan.FromSeconds(5)), new() { Timeout = 15_000 });
        // …and the browser already holds the new session, so loading the page again is signed in.
        await second.GotoAsync($"{web}/invoices");
        await Assertions.Expect(second.GetByRole(AriaRole.Button, new() { Name = "Sign out" }),
                "the other tab is signed in again after a load: the browser's cookie names the new session")
            .ToBeVisibleAsync(new() { Timeout = 15_000 });
    }

    /// <summary>The value of the browser's session cookie, never printed: a fact compares it and says only whether it changed.</summary>
    private static async Task<string> SessionCookieAsync(IBrowserContext context, string when)
        => (await context.CookiesAsync()).Where(static cookie => cookie.Name == Session.CookieName)
            .ShouldHaveSingleItem($"{when}, the browser holds no single '{Session.CookieName}' cookie: the web host set none, or the browser refused it")
            .Value;
}
