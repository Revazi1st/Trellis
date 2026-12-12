#if (IncludeUI)
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Trellis.Api.Contracts.Auth;
using Trellis.UI.Common.Forms;
using Trellis.UI.Common.Pages;
using Trellis.UI.Common.Services;
using Xunit;

namespace Trellis.ApiTests.Ui;

/// <summary>
/// The account pages (spec-3 D33, 9.6.2): <c>/account</c> summarises the account and signs the user out everywhere
/// behind the step-up gate; <c>/account/two-factor</c> sets an authenticator up, turns it on with a code and the
/// password, shows the ten recovery codes once and hands the confirmation's pair to the session host only when the
/// user says the codes are saved, makes new codes for the password, and turns the factor off, which ends the session.
/// Rendered with <see cref="ClickRenderer"/> over the real <c>AddSharedUi</c> graph, a scripted API whose step-up
/// status is satisfied, and a recording session host. The key and the codes are built at run time; no password,
/// code or key reaches an assertion's message.
/// </summary>
public sealed partial class AccountPagesTests
{
    private const string TypedPassword = "a-typed-one!";
    private const string TypedCode = "123456";

    private const string PasswordRefused =
        """{"type":"urn:problem-type:Auth.CurrentPasswordIncorrect","title":"Validation failed","status":400,"detail":"The current password is incorrect.","code":"Auth.CurrentPasswordIncorrect","errors":[{"field":"password","code":"Auth.CurrentPasswordIncorrect","description":"The current password is incorrect."}]}""";

    /// <summary>A key as the API answers one: 32 base32 characters, built here so that no literal reads as one.</summary>
    private static readonly string Key = string.Concat(Enumerable.Range(0, 32).Select(static i => (char)('A' + (i * 7 % 26))));

    /// <summary>Every page has a <c>&lt;PageTitle&gt;</c> and one <c>h1</c> (ui.md, Accessibility).</summary>
    [Fact]
    public async Task Each_account_page_has_its_title_and_one_h1()
    {
        await using (Pages account = await Pages.OpenAsync("account", enabled: true))
        {
            string html = await account.Host.RenderAsync<Account>();
            Heading().Matches(html).Select(static m => m.Groups["text"].Value).ShouldBe(["Account"], "/account has one h1");
            account.Title().ShouldBe("Account — Trellis");
        }

        await using Pages twoFactor = await Pages.OpenAsync("account/two-factor", enabled: true);
        string page = await twoFactor.Host.RenderAsync<TwoFactor>();
        Heading().Matches(page).Select(static m => m.Groups["text"].Value).ShouldBe(["Two-factor authentication"], "/account/two-factor has one h1");
        twoFactor.Title().ShouldBe("Two-factor authentication — Trellis");
    }

    [Fact]
    public async Task The_account_page_summarises_the_account_and_signs_out_everywhere()
    {
        await using Pages pages = await Pages.OpenAsync("account", enabled: true);
        await pages.Page.RenderAsync<Account>();

        RenderedElement[] shown = await pages.Page.ElementsAsync(descend: true);
        shown.Where(static e => e.Name == "dd").Select(static e => e.Text.Trim()).ShouldContain(static text => text.StartsWith("On", StringComparison.Ordinal), "two-factor sign-in is said to be on");
        shown.Where(static e => e.Name == "dd").Select(static e => e.Text.Trim()).ShouldContain(static text => text == "7", "the recovery codes left are counted");
        shown.Where(static e => e.Name == "a").Select(static e => e["href"]).ShouldBe(["account/password", "account/two-factor"], "the page links to the password page and the two-factor page");
        shown.Where(static e => e.Name == "a" && e["href"] == "account/two-factor").ShouldHaveSingleItem()["aria-label"]
            .ShouldBe("Manage two-factor authentication", "the short link text names its target for a screen reader's list of links");

        await pages.Page.ClickAsync("Sign out everywhere", descend: true);

        pages.Host.Api.Requests.Select(static r => (r.Method, r.Path)).ShouldContain(("POST", "/api/v1/auth/revoke-all"));
        pages.Sessions.Ended.ShouldBe(1, "after the API ended every session, this one ends here and the host takes the user to sign-in");
        pages.Sessions.Started.ShouldBeEmpty();
    }

    /// <summary>None left wants attention: the count takes the danger chip; any other count is plain text.</summary>
    [Theory]
    [InlineData(0, true)]
    [InlineData(3, false)]
    public async Task No_recovery_codes_left_is_marked_on_both_pages(int left, bool marked)
    {
        await using Pages pages = await Pages.OpenAsync("account/two-factor", enabled: true, codesLeft: left);
        string account = await pages.Host.RenderAsync<Account>();
        string twoFactor = await pages.Host.RenderAsync<TwoFactor>();

        foreach ((string page, string html) in new[] { ("account", account), ("two-factor", twoFactor) })
        {
            html.Contains($"<dd><span class=\"pill danger\">{left}</span></dd>", StringComparison.Ordinal).ShouldBe(marked, $"{page} with {left} left");
            html.Contains($"<dd>{left}</dd>", StringComparison.Ordinal).ShouldBe(!marked, $"{page} with {left} left");
        }
    }

    [Fact]
    public async Task The_setup_shows_the_key_in_groups_of_four_and_as_a_link()
    {
        await using Pages pages = await Pages.OpenAsync("account/two-factor", enabled: false);
        await pages.Page.RenderAsync<TwoFactor>();

        await pages.Page.ClickAsync("Set up an authenticator app", descend: true);

        RenderedElement[] shown = await pages.Page.ElementsAsync(descend: true);
        string grouped = string.Join(' ', Key.Chunk(4).Select(static group => new string(group)));
        (shown.Where(static e => e["class"] == "secret").ShouldHaveSingleItem("the key is shown once, as text").Text.Trim() == grouped)
            .ShouldBeTrue("the key is in the page's text, in groups of four");
        RenderedElement link = shown.Where(static e => e.Name == "a" && e.Text.Trim() == "Open in an authenticator app").ShouldHaveSingleItem("the address is a link an app opens");
        (link["href"] == Pages.Uri).ShouldBeTrue("the link is the API's otpauth address as it stands");
        shown.Where(static e => e.Name == "input" && e["autocomplete"] == "one-time-code").ShouldHaveSingleItem("the code from the app")["inputmode"].ShouldBe("numeric");
        shown.Where(static e => e.Name == "input" && e["type"] == "password").ShouldHaveSingleItem("and the password")["autocomplete"].ShouldBe("current-password");
        shown.Where(static e => e.Name == "button" && e["type"] == "submit").Select(static e => e.Text.Trim()).ShouldBe(["Turn on"]);
    }

    [Fact]
    public async Task Turn_on_sends_the_code_and_the_password_and_hands_the_pair_over_only_after_the_codes_are_saved()
    {
        await using Pages pages = await Pages.OpenAsync("account/two-factor", enabled: false);
        await pages.Page.RenderAsync<TwoFactor>();
        await pages.Page.ClickAsync("Set up an authenticator app", descend: true);

        await pages.SubmitAsync<TwoFactorCodeForm>(static form => { form.Code = TypedCode; form.Password = TypedPassword; });

        using (JsonDocument body = JsonDocument.Parse(pages.Host.Api.Requests.Single(static r => r.Path == "/api/v1/auth/two-factor/confirm").Body.ShouldNotBeNull()))
        {
            body.RootElement.EnumerateObject().Select(static p => p.Name).ShouldBe(["code", "password"], "Turn on sends the code and the password");
            (body.RootElement.GetProperty("code").GetString() == TypedCode).ShouldBeTrue("the code is sent as typed");
            (body.RootElement.GetProperty("password").GetString() == TypedPassword).ShouldBeTrue("the password is sent as typed");
        }

        RenderedElement[] codes = await pages.Page.ElementsAsync(descend: true);
        codes.Where(static e => e.Name == "ol" && e["class"] == "code-list").ShouldHaveSingleItem("the codes are one ordered list");
        codes.Where(static e => e.Name == "li").Select(static e => e.Text.Trim()).ShouldBe(Pages.FirstCodes, "the ten codes the API answered, in its order");
        pages.Sessions.Started.ShouldBeEmpty("the pair is not handed over while the codes are on screen: a page load would take them away");

        await pages.Page.ClickAsync("I have saved them", descend: true);

        (string access, string refresh, string? returnUrl) = pages.Sessions.Started.ShouldHaveSingleItem("the pair goes to the session host once the codes are saved");
        (access == pages.Access && refresh == "refresh-2").ShouldBeTrue("the session host got the confirmation's pair");
        returnUrl.ShouldBe("account/two-factor?on=1", "the new session opens on the two-factor page, which says the factor is on");
        pages.Sessions.Ended.ShouldBe(0);
    }

    [Fact]
    public async Task A_wrong_password_at_Turn_on_is_said_under_its_field_and_the_key_stays()
    {
        await using Pages pages = await Pages.OpenAsync("account/two-factor", enabled: false, confirm: static () => Responses.Problem(HttpStatusCode.BadRequest, PasswordRefused));
        await pages.Page.RenderAsync<TwoFactor>();
        await pages.Page.ClickAsync("Set up an authenticator app", descend: true);

        await pages.SubmitAsync<TwoFactorCodeForm>(static form => { form.Code = TypedCode; form.Password = TypedPassword; });

        RenderedElement[] shown = await pages.Page.ElementsAsync(descend: true);
        shown.Where(static e => e["class"] == "validation-message").Select(static e => e.Text.Trim())
            .ShouldBe(["The current password is incorrect."], "the API's own sentence, under the password field");
        int password = Array.FindIndex(shown, static e => e.Name == "input" && e["type"] == "password");
        int message = Array.FindIndex(shown, static e => e["class"] == "validation-message");
        message.ShouldBeGreaterThan(password, "the sentence follows the password field");
        shown.Where(static e => e["class"] == "secret").ShouldHaveSingleItem("the key stays on screen: the user types the next code from the same app");
        pages.Sessions.Started.ShouldBeEmpty();
        pages.Host.Api.CountTo("/api/v1/auth/two-factor/setup").ShouldBe(1, "the key is not replaced");
    }

    [Fact]
    public async Task New_recovery_codes_send_the_password_and_show_the_new_set_once()
    {
        await using Pages pages = await Pages.OpenAsync("account/two-factor", enabled: true);
        await pages.Page.RenderAsync<TwoFactor>();

        await pages.Page.ClickAsync("New recovery codes", descend: true);
        RenderedElement[] confirming = await pages.Page.ElementsAsync(descend: true);
        confirming.Where(static e => e.Name == "input" && e["type"] == "password").ShouldHaveSingleItem("the confirmation asks for the password")["autocomplete"].ShouldBe("current-password");
        confirming.Where(static e => e.Name == "button").Select(static e => e.AccessibleName).ShouldContain(static name => name == "Cancel");

        await pages.SubmitAsync<NewRecoveryCodesForm>(static form => form.Password = TypedPassword);

        using (JsonDocument body = JsonDocument.Parse(pages.Host.Api.Requests.Single(static r => r.Path == "/api/v1/auth/two-factor/recovery-codes").Body.ShouldNotBeNull()))
        {
            body.RootElement.EnumerateObject().Select(static p => p.Name).ShouldBe(["password"], "the new codes are asked for with the password");
        }

        (await pages.Page.ElementsAsync(descend: true)).Where(static e => e.Name == "li").Select(static e => e.Text.Trim()).ShouldBe(Pages.NewCodes);
        pages.Notifier.Current.ShouldNotBeNull("the new codes are a success, said as a notification").Message.ShouldBe("Recovery codes replaced.");

        await pages.Page.ClickAsync("I have saved them", descend: true);

        (await pages.Page.ElementsAsync(descend: true)).Any(static e => e.Name == "li").ShouldBeFalse("the codes are shown once");
        pages.Sessions.Started.ShouldBeEmpty("new codes move no session");
        pages.Sessions.Ended.ShouldBe(0);
    }

    [Fact]
    public async Task Turning_it_off_ends_the_session()
    {
        await using Pages pages = await Pages.OpenAsync("account/two-factor", enabled: true);
        await pages.Page.RenderAsync<TwoFactor>();

        await pages.Page.ClickAsync("Turn off", descend: true);
        pages.Host.Api.CountTo("/api/v1/auth/two-factor/disable").ShouldBe(0, "Turn off asks first");
        await pages.Page.ClickAsync("Yes, turn it off", descend: true);

        pages.Host.Api.CountTo("/api/v1/auth/two-factor/disable").ShouldBe(1);
        pages.Sessions.Ended.ShouldBe(1, "switching off ended every session at the API; this one ends here and the host takes the user to sign-in");
        pages.Sessions.Started.ShouldBeEmpty("switching off answers no pair");
    }

    /// <summary>
    /// Opened at the address the hand-over after turning on names, the page says the factor is on, once the render has
    /// reached the browser (the layout's live region is in the page by then), and only then; any other address says
    /// nothing.
    /// </summary>
    [Theory]
    [InlineData("account/two-factor?on=1", "Two-factor sign-in turned on.")]
    [InlineData("account/two-factor", null)]
    [InlineData("account/two-factor?on=yes", null)]
    public async Task Opened_after_turning_on_the_page_says_so_once(string address, string? said)
    {
        await using Pages pages = await Pages.OpenAsync(address, enabled: true);
        await pages.Page.RenderAsync<TwoFactor>();

        if (said is null)
        {
            pages.Notifier.Current.ShouldBeNull($"{address}: nothing is announced");
            return;
        }

        pages.Notifier.Current.ShouldNotBeNull($"{address}: the page says the factor is on").Message.ShouldBe(said);
        pages.Notifier.Dismiss();

        await pages.Page.ClickAsync("Turn off", descend: true);
        await pages.Page.ClickAsync("Cancel", descend: true);
        pages.Notifier.Current.ShouldBeNull("said once: a later render of the same page says it no more");
    }

    /// <summary>
    /// The hand-over's address opened again on an account whose factor is off (a bookmark, a reload after turning it off)
    /// says nothing: the sentence follows the factor's state, not the address.
    /// </summary>
    [Fact]
    public async Task The_turned_on_address_says_nothing_while_the_factor_is_off()
    {
        await using Pages pages = await Pages.OpenAsync("account/two-factor?on=1", enabled: false);
        await pages.Page.RenderAsync<TwoFactor>();

        pages.Notifier.Current.ShouldBeNull("the factor is off: nothing is announced");
    }

    /// <summary>
    /// Each part of the two-factor page that replaces the button the user pressed takes the focus to what replaced it:
    /// the setup's code field, the codes' heading, a confirmation's password or its Cancel, and back to the button that
    /// opened a confirmation once it is cancelled. Otherwise the focus is on nothing and a screen reader says nothing.
    /// </summary>
    [Fact]
    public async Task A_part_that_replaces_the_pressed_button_takes_the_focus()
    {
        await using (Pages off = await Pages.OpenAsync("account/two-factor", enabled: false))
        {
            await off.Page.RenderAsync<TwoFactor>();
            off.Page.FocusMoves.ShouldBe(0, "opening the page moves no focus: the host's own navigation focus stands");

            await off.Page.ClickAsync("Set up an authenticator app", descend: true);
            RenderedElement code = (await off.Page.FocusedAsync()).ShouldNotBeNull("the setup takes the focus");
            code["autocomplete"].ShouldBe("one-time-code", "to its code field");
            code["aria-describedby"].ShouldBe("setup-hint setup-key", "which is described by the instruction and the key");

            await off.SubmitAsync<TwoFactorCodeForm>(static form => { form.Code = TypedCode; form.Password = TypedPassword; });
            RenderedElement heading = (await off.Page.FocusedAsync()).ShouldNotBeNull("the codes take the focus");
            (heading.Name, heading["tabindex"], heading.Text.Trim()).ShouldBe(("h2", "-1", "Recovery codes"), "to their heading, focusable by script only");
        }

        await using Pages on = await Pages.OpenAsync("account/two-factor", enabled: true);
        await on.Page.RenderAsync<TwoFactor>();

        await on.Page.ClickAsync("Turn off", descend: true);
        RenderedElement cancel = (await on.Page.FocusedAsync()).ShouldNotBeNull("the confirmation takes the focus");
        cancel.AccessibleName.ShouldBe("Cancel", "to Cancel, so that a stray Enter turns nothing off");
        cancel["aria-describedby"].ShouldBe("turn-off-warning", "which is described by what turning off does");

        await on.Page.ClickAsync("Cancel", descend: true);
        (await on.Page.FocusedAsync()).ShouldNotBeNull("a cancelled confirmation gives the focus back").AccessibleName.ShouldBe("Turn off");

        await on.Page.ClickAsync("New recovery codes", descend: true);
        (await on.Page.FocusedAsync()).ShouldNotBeNull("the confirmation takes the focus")["type"].ShouldBe("password", "to the password it asks for");

        await on.Page.ClickAsync("Cancel", descend: true);
        (await on.Page.FocusedAsync()).ShouldNotBeNull("a cancelled confirmation gives the focus back").AccessibleName.ShouldBe("New recovery codes");

        await on.Page.ClickAsync("New recovery codes", descend: true);
        await on.SubmitAsync<NewRecoveryCodesForm>(static form => form.Password = TypedPassword);
        (await on.Page.FocusedAsync()).ShouldNotBeNull("the new codes take the focus").Name.ShouldBe("h2");

        await on.Page.ClickAsync("I have saved them", descend: true);
        (await on.Page.FocusedAsync()).ShouldNotBeNull("the summary comes back with the focus on its first action").AccessibleName.ShouldBe("New recovery codes");
    }

    /// <summary>A page of the account area over a scripted API that answers each account request, and a recording session host.</summary>
    private sealed class Pages : IAsyncDisposable
    {
        public static readonly string Uri = $"otpauth://totp/Trellis:someone%40example.com?secret={Key}&issuer=Trellis&digits=6";

        public static readonly string[] FirstCodes = [.. Enumerable.Range(1, 10).Select(static i => $"FIRST-{i:D2}")];

        public static readonly string[] NewCodes = [.. Enumerable.Range(1, 10).Select(static i => $"AGAIN-{i:D2}")];

        private readonly RecordingComponentActivator _components;

        private Pages(PageHost host, RecordingComponentActivator components, string access)
        {
            Host = host;
            _components = components;
            Access = access;
            Page = new ClickRenderer(host.Services);
        }

        public PageHost Host { get; }

        public ClickRenderer Page { get; }

        public string Access { get; }

        public RecordingSessionHost Sessions => (RecordingSessionHost)Host.Services.GetRequiredService<ISessionHost>();

        public INotificationService Notifier => Host.Services.GetRequiredService<INotificationService>();

        public static async Task<Pages> OpenAsync(string address, bool enabled, Func<HttpResponseMessage>? confirm = null, int codesLeft = 7)
        {
            var components = new RecordingComponentActivator();
            PageHost host = await PageHost.OpenAsync(address, configureServices: services =>
            {
                services.AddSingleton<IComponentActivator>(components);
                services.AddScoped<ISessionHost, RecordingSessionHost>();
            });
            string access = TestJwt.ExpiringAt(host.Clock.GetUtcNow().AddMinutes(15));
            host.Api.Always(request => request.RequestUri!.AbsolutePath switch
            {
                "/api/v1/auth/step-up" => Responses.Json(new StepUpStatusResponse(true, true, 600, [enabled ? "totp" : "password"])),
                "/api/v1/auth/two-factor" => Responses.Json(new TwoFactorStatusResponse(enabled, enabled ? codesLeft : 0, false)),
                "/api/v1/auth/two-factor/setup" => Responses.Json(new TwoFactorSetupResponse(Key, Uri)),
                "/api/v1/auth/two-factor/confirm" => confirm?.Invoke() ?? Responses.Json(new TwoFactorEnabledResponse(new TokenResponse(access, "refresh-2", 900), FirstCodes)),
                "/api/v1/auth/two-factor/recovery-codes" => Responses.Json(new RecoveryCodesResponse(NewCodes)),
                _ => Responses.Status(HttpStatusCode.NoContent),
            });
            return new Pages(host, components, access);
        }

        /// <summary>The text of the last <c>&lt;PageTitle&gt;</c> a page rendered.</summary>
        public string Title() => ClickRenderer.TextOf(_components.Created.OfType<PageTitle>().Last().ChildContent.ShouldNotBeNull("the page has a title")).Trim();

        /// <summary>Types into the page's form of <typeparamref name="TForm"/> and submits it as <c>EditForm</c> submits a valid form.</summary>
        public async Task SubmitAsync<TForm>(Action<TForm> type)
        {
            EditForm form = _components.Created.OfType<EditForm>().Last(static f => f.Model is TForm);
            type((TForm)form.Model!);
            await Page.Dispatcher.InvokeAsync(() => form.OnValidSubmit.InvokeAsync());
        }

        public async ValueTask DisposeAsync()
        {
            await ((IAsyncDisposable)Page).DisposeAsync();
            await Host.DisposeAsync();
        }
    }

    [GeneratedRegex(@"<h1\b[^>]*>(?<text>.*?)</h1>", RegexOptions.Singleline, matchTimeoutMilliseconds: 1000)]
    private static partial Regex Heading();
}
#endif
