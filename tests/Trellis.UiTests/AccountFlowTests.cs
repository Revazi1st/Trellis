using System.Text.RegularExpressions;
using Microsoft.Playwright;
using Shouldly;
using Trellis.TestSupport.Totp;
using Xunit;

namespace Trellis.UiTests;

/// <summary>
/// An account takes an authenticator and gives it up again, in a browser, on an account the test registers for itself:
/// the seeded administrator is never enrolled (every later sign-in of a run would need a code, and a run against a
/// developer's application would enrol a real account). The flow (spec-3 D36 as 9.6.9 has it): the account's summary,
/// two-factor off, the setup, turning it on with the first code and the password, the recovery codes, on; a sign-in
/// that asks for the second code; a password change under the satisfied gate; the two-factor page's prompt answered
/// with the new password and a recovery code; new recovery codes; a sign-in with one of them; turning it off; a sign-in
/// with the password alone; and "Sign out everywhere". Eight states are kept at two widths in two schemes through
/// <see cref="KeptPage.KeepAndCheckAsync"/>: 32 pictures and 32 axe results.
/// <para>
/// The codes come from <see cref="TestTotp"/> over the key the page shows: the current step's code, then the next
/// step's, both accepted without a wait. Two codes are all the flow may ask for, which is why the prompt is given a
/// recovery code. The flow spends 7 of the API's ten anonymous auth calls a minute from the web host (the
/// registration, and the sign-ins 1 + 2 + 2 + 1) and 4 under the user's own key (confirm, the password change, the
/// re-authentication, the new codes), so it runs alone: UI_TESTS_ACCOUNT_RUN=1, in a CI step of its own, as
/// <see cref="FirstRunPicturesTests"/> does. Opt-in (RUN_UI_TESTS=1) like every browser test.
/// </para>
/// </summary>
public sealed class AccountFlowTests(AppHostFixture app)
{
    private const string FirstPassword = "Fl0w-two-factor-first!";
    private const string SecondPassword = "Fl0w-two-factor-second!";

    private const int Phone = 400;
    private const int Laptop = 1280;
    private const int ViewportHeight = 900;

    private static readonly Regex Login = new("/login$", RegexOptions.None, TimeSpan.FromSeconds(5));

    [Fact]
    public async Task An_account_takes_a_second_factor_and_gives_it_up()
    {
        Assert.SkipUnless(UiTestEnvironment.Enabled && UiTestEnvironment.AccountRun,
            "Browser UI test of the account flow — set RUN_UI_TESTS=1 and UI_TESTS_ACCOUNT_RUN=1 with the browser installed, and run this class alone.");

        using IPlaywright playwright = await Playwright.CreateAsync();
        await using IBrowser browser = await playwright.Chromium.LaunchAsync(new() { Headless = true });
        await using IBrowserContext context = await browser.NewContextAsync(new() { IgnoreHTTPSErrors = true });
        // Before the first page, as ProofBrowser.NewPageAsync does: a kept page reads what the policy refused.
        await PolicyViolations.CollectOnAsync(context);
        IPage page = await context.NewPageAsync();
        await page.SetViewportSizeAsync(Laptop, ViewportHeight);
        string web = await app.WebBaseUrlAsync();
        string email = $"two-factor-{Guid.NewGuid():N}@test.dev";

        // An account of the test's own, signed in with its password (registration 1, sign-in 1).
        await RegisterAsync(page, web, email);
        await Session.SignInAsync(page, web, email, FirstPassword);

        // The account's summary, through the top bar.
        await page.ClickAsync("header.topbar a.nav-link:has-text('Account')");
        await page.WaitForURLAsync("**/account", new() { Timeout = 15_000 });
        await Assertions.Expect(page.Locator("main dl.summary"), "the summary says the factor is off")
            .ToContainTextAsync("Off", new() { Timeout = 15_000 });
        await Assertions.Expect(page.GetByRole(AriaRole.Button, new() { Name = "Sign out everywhere" }), "a fresh sign-in satisfies the gate around Sessions")
            .ToBeVisibleAsync(new() { Timeout = 15_000 });
        await KeepAsync(page, "account");

        // Off.
        await page.ClickAsync("main dl.summary a:has-text('Manage')");
        await page.WaitForURLAsync("**/account/two-factor", new() { Timeout = 15_000 });
        ILocator setUp = page.GetByRole(AriaRole.Button, new() { Name = "Set up an authenticator app" });
        await setUp.WaitForAsync(new() { Timeout = 15_000 });
        await KeepAsync(page, "two-factor-off");

        // Setup: the key in groups of four, its link, the code and the password.
        await setUp.ClickAsync();
        ILocator secret = page.Locator("main p.secret");
        await secret.WaitForAsync(new() { Timeout = 15_000 });
        (await page.GetByRole(AriaRole.Link, new() { Name = "Open in an authenticator app" }).GetAttributeAsync("href"))
            .ShouldNotBeNull().ShouldStartWith("otpauth://totp/", Case.Sensitive, "the link opens an authenticator app");
        await KeepAsync(page, "two-factor-setup");
        var authenticator = new TestTotp(await secret.InnerTextAsync(), TimeProvider.System);

        // Turned on with the first code and the password: the codes, shown once.
        await page.FillAsync("main input[autocomplete='one-time-code']", authenticator.NextCode());
        await page.FillAsync("main input[autocomplete='current-password']", FirstPassword);
        await page.ClickAsync("main button:has-text('Turn on')");
        string[] firstCodes = await CodesAsync(page, "turning it on");
        await KeepAsync(page, "two-factor-codes");

        // "I have saved them" hands the pair over: a new session, back on this page, which says the factor is on.
        await page.ClickAsync("main button:has-text('I have saved them')");
        await page.WaitForURLAsync("**/account/two-factor?on=1", new() { Timeout = 15_000 });
        await page.WaitForLoadStateAsync(LoadState.NetworkIdle);
        await page.GetByRole(AriaRole.Button, new() { Name = "Turn off" }).WaitForAsync(new() { Timeout = 15_000 });
        await Assertions.Expect(page.Locator(".notifications"), "the page says the factor is on")
            .ToContainTextAsync("Two-factor sign-in turned on.", new() { Timeout = 15_000 });
        await KeepAsync(page, "two-factor-on");

        // A sign-in now asks for a code in place, after the password (2 calls): the second code.
        await SignOutAsync(page);
        await PasswordStepAsync(page, web, email, FirstPassword);
        await KeepAsync(page, "sign-in-second-step");
        await page.FillAsync("main input[autocomplete='one-time-code']", authenticator.NextCode());
        await page.ClickAsync("main button:has-text('Verify')");
        await page.WaitForURLAsync("**/invoices", new() { Timeout = 15_000 });

        // The password changes under the gate, which the sign-in with the code satisfies.
        await page.ClickAsync("header.topbar a.nav-link:has-text('Account')");
        await page.WaitForURLAsync("**/account", new() { Timeout = 15_000 });
        await page.ClickAsync("main dl.summary a:has-text('Change password')");
        await page.WaitForURLAsync("**/account/password", new() { Timeout = 15_000 });
        ILocator next = page.Locator("main input[autocomplete='new-password']");
        await next.First.WaitForAsync(new() { Timeout = 15_000 });
        await page.FillAsync("main input[autocomplete='current-password']", FirstPassword);
        await next.Nth(0).FillAsync(SecondPassword);
        await next.Nth(1).FillAsync(SecondPassword);
        await page.ClickAsync("main button[type='submit']");
        await page.WaitForURLAsync("**/account/password?changed=1", new() { Timeout = 15_000 });

        // The two-factor page now asks first: the new password and a recovery code (no third code without a wait).
        await page.ClickAsync("main a.back");
        await page.WaitForURLAsync("**/account", new() { Timeout = 15_000 });
        await page.ClickAsync("main dl.summary a:has-text('Manage')");
        await page.WaitForURLAsync("**/account/two-factor", new() { Timeout = 15_000 });
        // The gate's own region, named by its heading: "main section" filtered by that heading also takes any section
        // around a gate, as the account page's Sessions section is.
        await Assertions.Expect(page.Locator("main h1"), "the two-factor page has rendered").ToHaveTextAsync("Two-factor authentication", new() { Timeout = 15_000 });
        ILocator prompt = page.Locator("main").GetByRole(AriaRole.Region, new() { Name = "Confirm it's you", Exact = true });
        await prompt.WaitForAsync(new() { Timeout = 15_000 });
        await KeepAsync(page, "step-up-prompt");
        await prompt.Locator("input[type='password']").FillAsync(SecondPassword);
        await prompt.Locator("button:has-text('Use a recovery code instead')").ClickAsync();
        await prompt.GetByLabel("Recovery code").FillAsync(firstCodes[0]);
        await prompt.Locator("button:has-text('Continue')").ClickAsync();
        await page.WaitForURLAsync("**/account/two-factor", new() { Timeout = 15_000 });
        await page.WaitForLoadStateAsync(LoadState.NetworkIdle);
        ILocator newCodes = page.GetByRole(AriaRole.Button, new() { Name = "New recovery codes" });
        await newCodes.WaitForAsync(new() { Timeout = 15_000 });

        // New recovery codes: the confirmation asks for the password, then shows a new set, once.
        await newCodes.ClickAsync();
        ILocator confirmation = page.Locator("main .callout.danger");
        await confirmation.Locator("input[type='password']").WaitForAsync(new() { Timeout = 15_000 });
        await KeepAsync(page, "two-factor-new-codes");
        await confirmation.Locator("input[type='password']").FillAsync(SecondPassword);
        await confirmation.Locator("button:has-text('Yes, make new codes')").ClickAsync();
        string[] secondCodes = await CodesAsync(page, "making new codes");
        secondCodes.Intersect(firstCodes, StringComparer.Ordinal).ShouldBeEmpty("a new set replaces the old one");
        await page.ClickAsync("main button:has-text('I have saved them')");
        await page.GetByRole(AriaRole.Button, new() { Name = "Turn off" }).WaitForAsync(new() { Timeout = 15_000 });

        // A sign-in with one of the new codes in place of the app's (2 calls).
        await SignOutAsync(page);
        await PasswordStepAsync(page, web, email, SecondPassword);
        await page.ClickAsync("main button:has-text('Use a recovery code instead')");
        await page.Locator("main").GetByLabel("Recovery code").FillAsync(secondCodes[0]);
        await page.ClickAsync("main button:has-text('Verify')");
        await page.WaitForURLAsync("**/invoices", new() { Timeout = 15_000 });

        // Turned off: the session ends with it.
        await page.ClickAsync("header.topbar a.nav-link:has-text('Account')");
        await page.WaitForURLAsync("**/account", new() { Timeout = 15_000 });
        await page.ClickAsync("main dl.summary a:has-text('Manage')");
        await page.WaitForURLAsync("**/account/two-factor", new() { Timeout = 15_000 });
        await page.GetByRole(AriaRole.Button, new() { Name = "Turn off" }).ClickAsync(new() { Timeout = 15_000 });
        await page.ClickAsync("main button:has-text('Yes, turn it off')");
        await Assertions.Expect(page, "turning the factor off ends the session").ToHaveURLAsync(Login, new() { Timeout = 15_000 });

        // The password alone signs in again (1 call).
        await Session.SignInAsync(page, web, email, SecondPassword);

        // "Sign out everywhere" ends this session with the others.
        await page.ClickAsync("header.topbar a.nav-link:has-text('Account')");
        await page.WaitForURLAsync("**/account", new() { Timeout = 15_000 });
        await Assertions.Expect(page.Locator("main dl.summary"), "the summary says the factor is off again")
            .ToContainTextAsync("Off", new() { Timeout = 15_000 });
        await page.GetByRole(AriaRole.Button, new() { Name = "Sign out everywhere" }).ClickAsync(new() { Timeout = 15_000 });
        await Assertions.Expect(page, "signing out everywhere ends this browser's session too").ToHaveURLAsync(Login, new() { Timeout = 15_000 });
    }

    /// <summary>The registration page, as <see cref="PasswordChangeFlowTests"/> registers its account.</summary>
    private static async Task RegisterAsync(IPage page, string web, string email)
    {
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
    }

    /// <summary>The sign-in page's first step, which an account with a factor answers with the second in place.</summary>
    private static async Task PasswordStepAsync(IPage page, string web, string email, string password)
    {
        await page.GotoAsync($"{web}/login");
        await page.WaitForLoadStateAsync(LoadState.NetworkIdle);
        await page.FillAsync("main input[autocomplete='username']", email);
        await page.FillAsync("main input[autocomplete='current-password']", password);
        await page.ClickAsync("main button[type='submit']");
        await page.Locator("main input[autocomplete='one-time-code']")
            .Or(page.Locator("main p.error[role='alert']"))
            .WaitForAsync(new() { Timeout = 15_000 });
        (await page.Locator("main p.error[role='alert']").AllInnerTextsAsync()).ShouldBeEmpty("the password step was refused");
    }

    private static async Task SignOutAsync(IPage page)
    {
        await page.GetByRole(AriaRole.Button, new() { Name = "Sign out", Exact = true }).ClickAsync(new() { Timeout = 15_000 });
        await Assertions.Expect(page).ToHaveURLAsync(Login, new() { Timeout = 15_000 });
    }

    /// <summary>The ten recovery codes the page shows, each five groups of five.</summary>
    private static async Task<string[]> CodesAsync(IPage page, string after)
    {
        ILocator codes = page.Locator("main ol.code-list li");
        await Assertions.Expect(codes, $"after {after} the page shows ten recovery codes").ToHaveCountAsync(10, new() { Timeout = 15_000 });
        string[] read = [.. (await codes.AllInnerTextsAsync()).Select(static code => code.Trim())];
        read.ShouldAllBe(static code => Regex.IsMatch(code, "^[A-Z0-9]{5}(?:-[A-Z0-9]{5}){4}$", RegexOptions.None, TimeSpan.FromSeconds(1)),
            $"after {after}: each code is five groups of five");
        return read;
    }

    /// <summary>The page as it stands, kept at both widths in both schemes, then left at the laptop's width in the light scheme.</summary>
    private static async Task KeepAsync(IPage page, string state)
    {
        foreach (int width in new[] { Phone, Laptop })
        {
            foreach ((ColorScheme scheme, string name) in new[] { (ColorScheme.Light, "light"), (ColorScheme.Dark, "dark") })
            {
                await page.SetViewportSizeAsync(width, ViewportHeight);
                await page.EmulateMediaAsync(new() { ColorScheme = scheme });
                await KeptPage.KeepAndCheckAsync(page, $"{state}-{width}-{name}", $"{state} at {width} px in {name}");
            }
        }

        await page.SetViewportSizeAsync(Laptop, ViewportHeight);
        await page.EmulateMediaAsync(new() { ColorScheme = ColorScheme.Light });
    }
}
