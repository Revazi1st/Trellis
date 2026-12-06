using System.Text.RegularExpressions;
using Microsoft.Playwright;
using Shouldly;
using Xunit;

namespace Trellis.UiTests;

/// <summary>
/// The design system's proof (docs/design-system.md, Proof) in a real browser: every page at 400 and 1280 px
/// wide in the light and the dark scheme, and the reconnect dialog in two of its states, each saved as a
/// full-page screenshot for a reviewer to open (CI keeps them as the ui-screenshots artifact) and put through
/// one step that fails a page that scrolls sideways, one on which the browser refused something under the
/// host's Content-Security-Policy, and one that breaks an accessibility rule axe decides; Dark chosen in the
/// switch over a light system; and the focus ring on the first top-bar link a keyboard reaches, after the
/// sign-in page's h1, focused by the navigation, showed none. Nothing
/// compares the images: fonts render differently from one machine to the next, so a screenshot is looked
/// at, never diffed.
/// Opt-in (RUN_UI_TESTS=1), like <see cref="LoginFlowTests"/>: needs the browser installed.
/// </summary>
public sealed partial class DesignSystemProofTests(AppHostFixture app, DesignSystemProofTests.ProofBrowser browser)
    : IClassFixture<DesignSystemProofTests.ProofBrowser>
{
    private const string Login = "login";
    private const string Register = "register";
    private const string InvoiceList = "invoices";
    private const string OverdueList = "invoices?status=Overdue";
    private const string NewInvoice = "invoices/new";
    private const string InvoiceDetail = "invoices/{id}";   // a draft the case creates through the New page
    private const string AccountPassword = "account/password";   // opened through the top bar, never typed into or submitted
    private const string Outbox = "outbox";   // the Development seed's sample dead letter; opened through the top bar, never re-driven

    private const string Light = "light";
    private const string Dark = "dark";

    /// <summary>
    /// The web host's Content-Security-Policy. It repeats the string of UI.Web's <c>Program.cs</c> because the
    /// browser tests reference no project of src/; <c>WebHostTests</c> pins the host to the same string.
    /// </summary>
    private const string Policy =
        "script-src 'self'; style-src 'self'; object-src 'none'; base-uri 'self'; form-action 'self'; frame-ancestors 'none'";

    private const int Phone = 400;
    private const int Laptop = 1280;
    private const int ViewportHeight = 900;

    /// <summary>
    /// The focused element's outline (style, width, colour, offset), then the one <c>outline: var(--focus-ring);
    /// outline-offset: var(--focus-offset)</c> gives a probe at the end of the body, in the page's colour
    /// scheme like the focused element; the script removes the probe again before it returns.
    /// </summary>
    private const string TheFocusedRingAndTheTokensRing = """
        (() => {
          const ring = s => [s.outlineStyle, s.outlineWidth, s.outlineColor, s.outlineOffset].join(' ');
          const focused = ring(getComputedStyle(document.activeElement));
          const probe = document.body.appendChild(document.createElement('span'));
          probe.style.outline = 'var(--focus-ring)';
          probe.style.outlineOffset = 'var(--focus-offset)';
          const tokens = ring(getComputedStyle(probe));
          probe.remove();
          return [focused, tokens];
        })()
        """;

    /// <summary>
    /// The focused element's tag in lower case, its tabindex attribute (empty when it has none), its computed
    /// outline style, and whether it matches <c>:focus-visible</c> ("true" or "false").
    /// </summary>
    private const string TheFocusedElementAndItsOutline = """
        (() => {
          const e = document.activeElement;
          return [e.tagName.toLowerCase(), e.getAttribute('tabindex') ?? '', getComputedStyle(e).outlineStyle, String(e.matches(':focus-visible'))];
        })()
        """;

    private const string PlantedOrigin = "http://planted.test/";

    /// <summary>
    /// A page that breaks four rules axe decides (an image without a text, an input without a label, grey text on
    /// a white ground, two adjacent 12 px targets) and, served under style-src 'self', one the policy refuses.
    /// </summary>
    private const string PlantedPage = """
        <!doctype html>
        <html lang="en">
        <head><meta charset="utf-8"><title>Planted</title><link rel="stylesheet" href="planted.css"></head>
        <body>
          <main>
            <h1>Planted</h1>
            <p style="margin: 0">An inline style the policy refuses.</p>
            <p class="faint">Grey text on a white ground.</p>
            <img src="missing.png">
            <input type="text">
            <div><button class="tiny">a</button><button class="tiny">b</button></div>
          </main>
        </body>
        </html>
        """;

    private const string PlantedStylesheet =
        "body { background: #ffffff; color: #000000; } .faint { color: #aaaaaa; } "
        + ".tiny { display: inline-block; width: 12px; height: 12px; padding: 0; border: 0; }";

    private static readonly string[] Addresses = [Login, Register, InvoiceList, OverdueList, NewInvoice, InvoiceDetail, AccountPassword, Outbox];
    private static readonly int[] Widths = [Phone, Laptop];
    private static readonly string[] Schemes = [Light, Dark];

    /// <summary>Every page at every width in every scheme, each named for what it keeps and checks.</summary>
    public static IEnumerable<TheoryDataRow<string, int, string>> Cases()
    {
        foreach (string address in Addresses)
        {
            foreach (int width in Widths)
            {
                foreach (string scheme in Schemes)
                {
                    yield return new TheoryDataRow<string, int, string>(address, width, scheme)
                    {
                        TestDisplayName =
                            $"Design system proof, {Describe(address, width, scheme)}: kept as {FileName(address, width, scheme)}.png with its axe result; no sideways scroll, nothing refused by the policy, no axe violation",
                    };
                }
            }
        }
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task Every_page_is_kept_at_both_widths_in_both_schemes_and_never_scrolls_sideways(
        string address, int width, string scheme)
    {
        Assert.SkipUnless(UiTestEnvironment.Enabled,
            "Browser UI test — set RUN_UI_TESTS=1 with the browser installed (needs Docker and a .NET SDK on the host, or CI).");

        // The sign-in pages each get a page of their own; the protected ones share the class's signed-in page.
        bool signedOut = address is Login or Register;
        IPage page = signedOut ? await browser.NewPageAsync() : await browser.SignedInPageAsync();
        try
        {
            await page.SetViewportSizeAsync(width, ViewportHeight);
            await page.EmulateMediaAsync(new() { ColorScheme = scheme is Dark ? ColorScheme.Dark : ColorScheme.Light });

            await OpenAsync(page, address, customer: $"Design proof {width} {scheme}");

            await KeepAndCheckAsync(page, FileName(address, width, scheme), Describe(address, width, scheme));
        }
        finally
        {
            if (signedOut)
            {
                await page.Context.CloseAsync();
            }
        }
    }

    [Fact]
    public async Task Dark_chosen_in_the_switch_holds_over_a_light_system_on_the_invoice_list()
    {
        Assert.SkipUnless(UiTestEnvironment.Enabled,
            "Browser UI test — set RUN_UI_TESTS=1 with the browser installed (needs Docker and a .NET SDK on the host, or CI).");

        // A page of its own: the choice is kept in its browser storage, which the shared page must not see.
        IPage page = await browser.NewPageAsync();
        try
        {
            await page.SetViewportSizeAsync(Laptop, ViewportHeight);
            await page.EmulateMediaAsync(new() { ColorScheme = ColorScheme.Light });
            await Session.SignInAsAdminAsync(page, await app.WebBaseUrlAsync());
            await WaitForTheListAsync(page, "All");

            await page.SelectOptionAsync("select.theme-select", Dark);
            await Assertions.Expect(page.Locator("html")).ToHaveAttributeAsync("data-theme", Dark, new() { Timeout = 15_000 });
            string colorScheme = await page.EvaluateAsync<string>("getComputedStyle(document.documentElement).colorScheme");
            colorScheme.ShouldBe(Dark, StringComparer.Ordinal,
                "data-theme=\"dark\" sets color-scheme: dark, which light-dark() follows over the system's light scheme");

            await KeepAndCheckAsync(page, $"{Slug(InvoiceList)}-{Laptop}-dark-switch",
                $"{InvoiceList} at {Laptop} px, Dark chosen in the switch over a light system");
        }
        finally
        {
            await page.Context.CloseAsync();
        }
    }

    [Fact]
    public async Task Tab_from_the_top_of_the_page_reaches_the_first_top_bar_link_with_its_focus_ring_showing()
    {
        Assert.SkipUnless(UiTestEnvironment.Enabled,
            "Browser UI test — set RUN_UI_TESTS=1 with the browser installed (needs Docker and a .NET SDK on the host, or CI).");

        IPage page = await browser.NewPageAsync();
        try
        {
            await page.GotoAsync($"{await app.WebBaseUrlAsync()}/{Login}");
            await page.WaitForLoadStateAsync(LoadState.NetworkIdle);
            // Once the circuit renders, FocusOnNavigate (Routes.razor) puts focus on the h1, as after every
            // navigation, and a Tab would go on from there. A click on the top bar's top edge, where nothing
            // focusable sits, takes focus off the h1 and starts the keyboard's order at the top of the document.
            await Assertions.Expect(page.Locator("h1")).ToBeFocusedAsync(new() { Timeout = 15_000 });
            // The heading is focused to be announced, not operated, so it draws no ring, though Chromium takes a
            // script's focus on a fresh page for a keyboard's (h1[tabindex="-1"]:focus-visible in app.css).
            string[] heading = await page.EvaluateAsync<string[]>(TheFocusedElementAndItsOutline);
            heading[0].ShouldBe("h1", StringComparer.Ordinal,
                "the sign-in page's h1 still has the focus FocusOnNavigate gave it when its outline is read");
            // Without this the outline would prove nothing: an element that does not match :focus-visible draws
            // no ring whatever the stylesheet says.
            heading[3].ShouldBe("true", StringComparer.Ordinal,
                "the h1 FocusOnNavigate focused matches :focus-visible, which is what would draw the ring on it");
            heading[2].ShouldBe("none", StringComparer.Ordinal,
                $"the h1 FocusOnNavigate focused draws no focus ring: it is announced, not operated (h1[tabindex=\"-1\"]:focus-visible in app.css; the rule needs tabindex \"-1\", the h1 has \"{heading[1]}\")");
            await page.Locator("header.topbar").ClickAsync(new() { Position = new() { X = 1, Y = 1 } });

            await page.Keyboard.PressAsync("Tab");

            await Assertions.Expect(page.Locator("header.topbar a").First).ToBeFocusedAsync();
            // The focused link's ring against the one the tokens draw, so the check holds whatever a project
            // sets them to and the browser's own ring (outline-style auto, 1 px) does not pass for app.css's.
            string[] rings = await page.EvaluateAsync<string[]>(TheFocusedRingAndTheTokensRing);
            string focused = rings[0];
            string tokens = rings[1];
            tokens.ShouldNotStartWith("none",
                customMessage: $"--focus-ring in tokens.css draws an outline (resolved: {tokens})");
            focused.ShouldBe(tokens, StringComparer.Ordinal,
                "the first top-bar link a keyboard reaches shows the design system's focus ring, --focus-ring offset by --focus-offset (:focus-visible in app.css), not the browser's own");
        }
        finally
        {
            await page.Context.CloseAsync();
        }
    }

    /// <summary>
    /// The control of the proof step, on a page the test serves itself through a route, so it starts no
    /// application: the collector hears the inline style the page's policy refuses, and axe flags each rule the
    /// page breaks and still passes others. Each expectation names the link of the step that broke.
    /// </summary>
    [Fact]
    public async Task The_proof_step_flags_a_planted_page()
    {
        Assert.SkipUnless(UiTestEnvironment.Enabled,
            "Browser UI test — set RUN_UI_TESTS=1 with the browser installed (needs Docker and a .NET SDK on the host, or CI).");

        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        string report = Path.Combine(Path.GetTempPath(), $"{Path.GetRandomFileName()}.axe.json");
        IPage page = await browser.NewPageAsync();
        try
        {
            await page.RouteAsync($"{PlantedOrigin}**", static route => route.Request.Url switch
            {
                PlantedOrigin => route.FulfillAsync(new()
                {
                    Status = 200,
                    ContentType = "text/html",
                    Headers = new Dictionary<string, string>(StringComparer.Ordinal) { ["Content-Security-Policy"] = "style-src 'self'" },
                    Body = PlantedPage,
                }),
                $"{PlantedOrigin}planted.css" => route.FulfillAsync(new() { Status = 200, ContentType = "text/css", Body = PlantedStylesheet }),
                _ => route.AbortAsync(),
            });
            await page.GotoAsync(PlantedOrigin);

            string[] refused = await PolicyViolations.ReadAsync(page);
            refused.ShouldContain(static entry => entry.StartsWith("style-src", StringComparison.Ordinal),
                $"the collector heard nothing the policy refused on a page with an inline style under style-src 'self' (it holds: {string.Join("; ", refused)})");

            Accessibility.Scan scan = await Accessibility.ScanAsync(page, report, cancellationToken);
            string[] broken = ["image-alt", "label", "color-contrast", "target-size"];
            foreach (string rule in broken)
            {
                scan.RuleIds.ShouldContain(id => string.Equals(id, rule, StringComparison.Ordinal),
                    $"axe did not report {rule} on the planted page (violated: {string.Join(", ", scan.RuleIds)}; undecided: {string.Join(", ", scan.Incomplete)})");
            }

            scan.Violations.ShouldNotBeEmpty("the scan found violated rules but described none, so a failing page would fail with no list");
            scan.RulesPassed.ShouldBeGreaterThan(0, "axe passed no rule on the planted page, so a scan that checks nothing would pass a page");
        }
        finally
        {
            await page.Context.CloseAsync();
            File.Delete(report);
        }
    }

    /// <summary>
    /// Brings the page to the address and waits until it shows its content, the way LoginFlowTests waits. The
    /// protected pages are reached through the app's links, as a user moves, on the class's one signed-in page.
    /// <paramref name="customer"/> names the draft the invoice page's case creates.
    /// </summary>
    private async Task OpenAsync(IPage page, string address, string customer)
    {
        switch (address)
        {
            case Login or Register:
                IResponse? response = await page.GotoAsync($"{await app.WebBaseUrlAsync()}/{address}");
                response.ShouldNotBeNull($"no response for /{address}");
                (await response.HeaderValueAsync("content-security-policy")).ShouldBe(Policy, StringComparer.Ordinal,
                    $"/{address} was not served under the host's Content-Security-Policy: without it the collector hears nothing and the proof step proves nothing");
                // Wait for the Blazor Server circuit to attach: the page is the interactive one from here.
                await page.WaitForLoadStateAsync(LoadState.NetworkIdle);
                await page.Locator("h1").WaitForAsync(new() { Timeout = 15_000 });
                break;

            case InvoiceList:
                await ShowTheListAsync(page);
                break;

            case OverdueList:
                await ShowTheListAsync(page);
                await page.ClickAsync("a.filter:has-text('Overdue')");
                await page.WaitForURLAsync("**/invoices?status=Overdue", new() { Timeout = 15_000 });
                await WaitForTheListAsync(page, "Overdue");
                break;

            case NewInvoice:
                await page.ClickAsync("a.nav-link:has-text('New')");
                await page.WaitForURLAsync("**/invoices/new", new() { Timeout = 15_000 });
                await page.Locator("h1", new() { HasText = "New invoice" }).WaitForAsync(new() { Timeout = 15_000 });
                break;

            case InvoiceDetail:
                // Created the way LoginFlowTests creates a draft; the success path lands on its page.
                await page.ClickAsync("a.nav-link:has-text('New')");
                await page.WaitForURLAsync("**/invoices/new", new() { Timeout = 15_000 });
                await page.FillAsync("label:has-text('Customer name') input", customer);
                await page.FillAsync("label:has-text('Customer email') input", "proof@test.dev");
                await page.FillAsync("label:has-text('Currency') input", "USD");
                await page.ClickAsync("button[type='submit']");
                await page.WaitForURLAsync(
                    new Regex("/invoices/[0-9a-fA-F-]{36}$", RegexOptions.None, TimeSpan.FromSeconds(5)),
                    new() { Timeout = 15_000 });
                // Its h1, or the alert a failed load shows in its place: either is kept, and the alert fails the case.
                await page.Locator("h1", new() { HasText = customer })
                    .Or(page.Locator("p.error[role='alert']"))
                    .WaitForAsync(new() { Timeout = 15_000 });
                break;

            case AccountPassword:
                // The shared page is the administrator's: the case looks at the form and never types into it.
                await page.ClickAsync("header.topbar a.nav-link:has-text('Account')");
                await page.WaitForURLAsync("**/account/password", new() { Timeout = 15_000 });
                await page.Locator("main h1", new() { HasText = "Change password" }).WaitForAsync(new() { Timeout = 15_000 });
                break;

            case Outbox:
                // The seeded administrator holds outbox:operate, so the top bar has the link. The page loads before it
                // shows the table: wait for a row, or for the alert a failed read shows in its place, which fails the case.
                await page.ClickAsync("header.topbar a.nav-link:has-text('Outbox')");
                await page.WaitForURLAsync("**/outbox", new() { Timeout = 15_000 });
                await page.Locator("table.grid tbody tr").Or(page.Locator("p.error[role='alert']")).First.WaitForAsync(new() { Timeout = 15_000 });
                break;

            default:
                throw new ArgumentOutOfRangeException(nameof(address), address, "No case knows the way to this page.");
        }
    }

    /// <summary>The invoice list under All, through the top bar's link.</summary>
    private static async Task ShowTheListAsync(IPage page)
    {
        await page.ClickAsync("a.nav-link:has-text('Invoices')");
        await page.WaitForURLAsync("**/invoices", new() { Timeout = 15_000 });
        await WaitForTheListAsync(page, "All");
    }

    /// <summary>The list shows the filter as current and has finished loading (no "Loading…" status).</summary>
    private static async Task WaitForTheListAsync(IPage page, string filter)
    {
        await Assertions.Expect(page.Locator("a.filter[aria-current='page']")).ToHaveTextAsync(filter, new() { Timeout = 15_000 });
        await Assertions.Expect(page.Locator("main p[role='status']")).ToHaveCountAsync(0, new() { Timeout = 15_000 });
    }

    /// <summary>
    /// The proof step every kept page goes through. Saves the full page as <paramref name="name"/>.png in
    /// <see cref="UiTestEnvironment.ScreenshotRoot"/>, reads what the browser refused under the host's
    /// Content-Security-Policy, scans the page with axe and writes the whole result beside the picture as
    /// <paramref name="name"/>.axe.json; only then it fails the page: on an error instead of its content, a
    /// sideways scroll, anything refused, or a rule axe decides and the page breaks. The picture and the
    /// result come first, so a failing page is in the artifact too.
    /// </summary>
    private static async Task KeepAndCheckAsync(IPage page, string name, string what)
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        Directory.CreateDirectory(UiTestEnvironment.ScreenshotRoot);
        string file = Path.Combine(UiTestEnvironment.ScreenshotRoot, $"{name}.png");
        await page.ScreenshotAsync(new() { Path = file, FullPage = true });

        // Read before the scan, so nothing the scanner does is taken for the page's own; and after it, so
        // nothing the scanner does is carried to the next page kept on this one.
        string[] refused = await PolicyViolations.ReadAsync(page);
        string report = Path.ChangeExtension(file, ".axe.json");
        Accessibility.Scan scan = await Accessibility.ScanAsync(page, report, cancellationToken);
        string[] refusedDuringTheScan = await PolicyViolations.ReadAsync(page);

        int alerts = await page.Locator("p.error[role='alert']").CountAsync();
        alerts.ShouldBe(0, $"{what} shows an error instead of its content (see {file})");
        bool fits = await page.EvaluateAsync<bool>(
            "document.documentElement.scrollWidth <= document.documentElement.clientWidth");
        fits.ShouldBeTrue($"{what} scrolls sideways: something on it is wider than the window (see {file})");
        refused.ShouldBeEmpty($"{what}: the browser refused something under the host's Content-Security-Policy (see {file})");
        refusedDuringTheScan.ShouldBeEmpty($"{what}: the accessibility scan itself wrote something the policy refuses; the page is not at fault (see {report})");
        scan.RulesPassed.ShouldBeGreaterThan(0, $"{what}: axe passed no rule, so the scan checked nothing (see {report})");
        scan.Violations.ShouldBeEmpty($"{what} breaks accessibility rules axe decides ({string.Join(", ", Accessibility.Tags)}); the whole result is {report}, the picture {file}");
    }

    private static string Describe(string address, int width, string scheme) => $"{address} at {width} px in {scheme}";

    private static string FileName(string address, int width, string scheme) => $"{Slug(address)}-{width}-{scheme}";

    private static string Slug(string address) => address switch
    {
        OverdueList => "invoices-overdue",
        NewInvoice => "invoices-new",
        InvoiceDetail => "invoice-detail",
        AccountPassword => "account-password",
        _ => address,
    };

    /// <summary>
    /// One Chromium for the class and one page signed in as the seeded admin, which the protected pages' cases
    /// share: the API allows ten sign-ins a minute from one address and every browser test signs in from the web
    /// host's, so a sign-in per case would be refused. Both are made on first use, after a case's opt-in guard,
    /// so a run without browsers starts nothing; a failed sign-in is kept, and every later case fails with it
    /// instead of signing in again. The cases of one class run one at a time, taking turns on the shared page.
    /// </summary>
    public sealed class ProofBrowser(AppHostFixture app) : IAsyncDisposable
    {
        private IPlaywright? _playwright;
        private Task<IBrowser>? _browser;
        private Task<IPage>? _signedIn;

        /// <summary>
        /// A fresh page in a browser context of its own (its own storage, signed out), listening for what the
        /// browser refuses under the page's Content-Security-Policy; close its context.
        /// </summary>
        public async Task<IPage> NewPageAsync()
        {
            IBrowser chromium = await (_browser ??= LaunchAsync());
            IBrowserContext context = await chromium.NewContextAsync(new() { IgnoreHTTPSErrors = true });
            await PolicyViolations.CollectOnAsync(context);
            return await context.NewPageAsync();
        }

        /// <summary>The shared signed-in page, with no notification an earlier case raised still showing.</summary>
        public async Task<IPage> SignedInPageAsync()
        {
            IPage page = await (_signedIn ??= SignInAsync());
            // A notification shows for 8 s (the draft's "created", say), on whatever page comes next.
            await Assertions.Expect(page.Locator(".notifications .callout")).ToHaveCountAsync(0, new() { Timeout = 15_000 });
            return page;
        }

        public async ValueTask DisposeAsync()
        {
            if (_browser is { IsCompletedSuccessfully: true })
            {
                IBrowser chromium = await _browser;
                await chromium.DisposeAsync();   // closes every context and page it opened
            }

            _playwright?.Dispose();
        }

        private async Task<IBrowser> LaunchAsync()
        {
            _playwright = await Playwright.CreateAsync();
            return await _playwright.Chromium.LaunchAsync(new() { Headless = true });
        }

        private async Task<IPage> SignInAsync()
        {
            IPage page = await NewPageAsync();
            await Session.SignInAsAdminAsync(page, await app.WebBaseUrlAsync());
            return page;
        }
    }
}
