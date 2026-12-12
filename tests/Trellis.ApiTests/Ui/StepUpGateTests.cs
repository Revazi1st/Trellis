#if (IncludeUI)
using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Trellis.Api.Contracts.Auth;
using Trellis.UI.Common.Auth;
using Trellis.UI.Common.Forms;
using Trellis.UI.Common.Services;
using Xunit;

namespace Trellis.ApiTests.Ui;

/// <summary>
/// <see cref="StepUpGate"/> asks the API what the session satisfies before it shows a form that needs a recent
/// sign-in (spec-3 D32): satisfied, its content; otherwise a prompt for the password, and a code when the account
/// has an authenticator, whose pair starts a new session at the gate's return address; while it asks, neither; and
/// when the status call says the session's chain has ended (a 401), neither, and the session ends here too (SEC11).
/// Rendered with <see cref="ClickRenderer"/> over the real <c>AddSharedUi</c> graph, a scripted API and a recording
/// session host. No password or code reaches an assertion's message.
/// </summary>
public sealed class StepUpGateTests
{
    private const string StepUpPath = "/api/v1/auth/step-up";
    private const string ReauthenticatePath = "/api/v1/auth/reauthenticate";
    private const string ReturnAddress = "account/two-factor";
    private const string TypedPassword = "a-typed-one!";

    private const string Unauthenticated =
        """{"type":"urn:problem-type:Auth.Unauthenticated","title":"Unauthorized","status":401,"detail":"Authentication is required.","code":"Auth.Unauthenticated"}""";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(StepUpNeed.RecentSignIn, true, true, true)]
    [InlineData(StepUpNeed.RecentSignIn, false, true, false)]
    [InlineData(StepUpNeed.SecondFactorIfEnrolled, false, true, true)]
    [InlineData(StepUpNeed.SecondFactorIfEnrolled, false, false, false)]
    public async Task A_satisfied_session_sees_the_form(StepUpNeed requirement, bool recentSignIn, bool secondFactorIfEnrolled, bool seesTheForm)
    {
        await using Gate gate = await Gate.OpenAsync(requirement, new StepUpStatusResponse(recentSignIn, secondFactorIfEnrolled, 600, ["password"]));

        RenderedElement[] shown = await gate.Page.ElementsAsync(descend: true);

        HasTheForm(shown).ShouldBe(seesTheForm, $"{requirement} with recent {recentSignIn}, if enrolled {secondFactorIfEnrolled}");
        HasThePrompt(shown).ShouldBe(!seesTheForm, "the prompt stands where the form would");
        gate.Host.Api.CountTo(StepUpPath).ShouldBe(1, "the gate asks once when it opens");
    }

    [Fact]
    public async Task An_unsatisfied_one_sees_the_prompt_and_not_the_form()
    {
        await using Gate gate = await Gate.OpenAsync(StepUpNeed.RecentSignIn, new StepUpStatusResponse(false, true, 600, ["password"]));

        RenderedElement[] shown = await gate.Page.ElementsAsync(descend: true);

        HasTheForm(shown).ShouldBeFalse("the form is not shown before the session satisfies the gate");
        RenderedElement password = shown.Where(static e => e.Name == "input" && e["type"] == "password").ShouldHaveSingleItem("the prompt asks for the password");
        password["autocomplete"].ShouldBe("current-password");
        shown.Any(static e => e["autocomplete"] == "one-time-code").ShouldBeFalse("an account without an authenticator is asked for no code");
        Buttons(shown).ShouldBe(["Continue"], "the prompt's one button");
        shown.Where(static e => e.Name == "p" && e["role"] == "alert").ShouldBeEmpty("the prompt is no failure");
        gate.Page.FocusMoves.ShouldBe(0, "a prompt shown as the page opens moves no focus: the host's own navigation focus stands");
        gate.Host.Api.Requests.Select(static r => r.Path).ShouldBe([StepUpPath], "the gate asked and sent nothing else");
    }

    /// <summary>
    /// The prompt's heading sits at the level the page gives (an h3 inside a section headed by an h2), names its
    /// section under an id no other gate shares, and the prompt tells a password manager which account it is for.
    /// </summary>
    [Fact]
    public async Task The_prompt_takes_its_heading_level_an_id_of_its_own_and_names_the_account()
    {
        await using Gate first = await Gate.OpenAsync(StepUpNeed.RecentSignIn, new StepUpStatusResponse(false, true, 600, ["password"]), headingLevel: 3);
        await using Gate second = await Gate.OpenAsync(StepUpNeed.RecentSignIn, new StepUpStatusResponse(false, true, 600, ["password"]));

        RenderedElement[] shown = await first.Page.ElementsAsync(descend: true);
        shown.Any(static e => e.Name == "h2").ShouldBeFalse("a gate given level 3 renders no h2");
        RenderedElement heading = shown.Where(static e => e.Name == "h3").ShouldHaveSingleItem("the prompt is headed at the level the page gave");
        heading.Text.Trim().ShouldBe("Confirm it's you");
        shown.Where(static e => e.Name == "section").ShouldHaveSingleItem()["aria-labelledby"].ShouldBe(heading["id"], "the section is named by its heading");
        RenderedElement other = (await second.Page.ElementsAsync(descend: true)).Where(static e => e.Name == "h2").ShouldHaveSingleItem("level 2 by default");
        string.Equals(other["id"], heading["id"], StringComparison.Ordinal).ShouldBeFalse("two gates never share a heading id");

        RenderedElement userName = shown.Where(static e => e.Name == "input" && e["autocomplete"] == "username")
            .ShouldHaveSingleItem("one user-name input, for a password manager: which account the password belongs to");
        userName["type"].ShouldBe("text");
        userName.Has("hidden").ShouldBeTrue("hidden by its attribute, never by a style");
        userName.Has("readonly").ShouldBeTrue();
    }

    [Fact]
    public async Task An_account_with_an_authenticator_is_asked_for_a_code()
    {
        await using Gate gate = await Gate.OpenAsync(StepUpNeed.SecondFactorIfEnrolled, new StepUpStatusResponse(false, false, 600, ["totp"]));

        RenderedElement[] shown = await gate.Page.ElementsAsync(descend: true);
        shown.Where(static e => e.Name == "input" && e["type"] == "password").ShouldHaveSingleItem("the password is asked for as always");
        shown.Where(static e => e.Name == "input" && e["autocomplete"] == "one-time-code").ShouldHaveSingleItem("and the authenticator's code")["inputmode"].ShouldBe("numeric");
        Buttons(shown).ShouldBe(["Use a recovery code instead", "Continue"]);

        await gate.Page.ClickAsync("Use a recovery code instead", descend: true);
        RenderedElement[] swapped = await gate.Page.ElementsAsync(descend: true);
        swapped.Any(static e => e["autocomplete"] == "one-time-code").ShouldBeFalse("the code field is swapped for the recovery code's");
        swapped.Where(static e => e.Name == "label").Select(static e => e.Text.Trim()).ShouldContain(static text => text == "Recovery code", "the swapped field is labelled");

        await gate.SubmitAsync(form => { form.Password = TypedPassword; form.RecoveryCode = "ABCDE-FGHJK-MNPQR-TVWXY-23456"; });

        using JsonDocument body = JsonDocument.Parse(gate.Host.Api.Requests.Single(static r => r.Path == ReauthenticatePath).Body.ShouldNotBeNull());
        (body.RootElement.GetProperty("password").GetString() == TypedPassword).ShouldBeTrue("the password is sent");
        body.RootElement.GetProperty("twoFactorCode").ValueKind.ShouldBe(JsonValueKind.Null, "a recovery code is sent alone");
        body.RootElement.GetProperty("recoveryCode").ValueKind.ShouldBe(JsonValueKind.String, "the recovery code is sent");
    }

    [Fact]
    public async Task Confirming_starts_a_new_session_at_the_return_address()
    {
        await using Gate gate = await Gate.OpenAsync(StepUpNeed.RecentSignIn, new StepUpStatusResponse(false, true, 600, ["password"]));

        await gate.SubmitAsync(static form => form.Password = TypedPassword);

        RecordedRequest reauthenticate = gate.Host.Api.Requests.Single(static r => r.Path == ReauthenticatePath);
        using JsonDocument body = JsonDocument.Parse(reauthenticate.Body.ShouldNotBeNull());
        (body.RootElement.GetProperty("password").GetString() == TypedPassword).ShouldBeTrue("the password typed into the prompt is sent");
        (string access, string refresh, string? returnUrl) = gate.Sessions.Started.ShouldHaveSingleItem("the pair goes to the session host, once");
        (access == gate.Access && refresh == "refresh-2").ShouldBeTrue("the session host got the pair the API answered");
        returnUrl.ShouldBe(ReturnAddress, "the new session opens at the gate's return address");
        gate.Sessions.Ended.ShouldBe(0);
    }

    [Fact]
    public async Task A_second_submit_is_ignored()
    {
        var hold = new Hold();
        await using Gate gate = await Gate.OpenAsync(StepUpNeed.RecentSignIn, new StepUpStatusResponse(false, true, 600, ["password"]), hold);
        EditForm form = gate.Form();
        form.Model.ShouldBeOfType<StepUpForm>().Password = TypedPassword;

        Task first = gate.Page.Dispatcher.InvokeAsync(() => form.OnValidSubmit.InvokeAsync());
        await hold.Arrived.WaitAsync(TimeSpan.FromSeconds(5), Ct);
        Task second = gate.Page.Dispatcher.InvokeAsync(() => form.OnValidSubmit.InvokeAsync());
        hold.Release();
        await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(5), Ct);

        gate.Host.Api.CountTo(ReauthenticatePath).ShouldBe(1, "a submit while the first is at the API sends nothing");
        gate.Sessions.Started.Count.ShouldBe(1, "one session starts");
    }

    [Fact]
    public async Task Require_shows_the_prompt()
    {
        await using Gate gate = await Gate.OpenAsync(StepUpNeed.RecentSignIn, new StepUpStatusResponse(true, true, 600, ["password"]));
        HasTheForm(await gate.Page.ElementsAsync(descend: true)).ShouldBeTrue("satisfied when it opened");

        // What a page does when its submit is refused with Auth.StepUpRequired: the window ran out while the form was open.
        await gate.Page.Dispatcher.InvokeAsync(() => gate.Page.Root.ShouldBeOfType<StepUpGate>().RequireAsync());

        RenderedElement[] shown = await gate.Page.ElementsAsync(descend: true);
        HasTheForm(shown).ShouldBeFalse("the form gives way to the prompt");
        HasThePrompt(shown).ShouldBeTrue("the prompt asks for the password");
        shown.Where(static e => e.Name == "p" && e["role"] == "alert").ShouldHaveSingleItem("the prompt says why it is back").Text.Trim()
            .ShouldBe("Confirm it's you to continue.");
        RenderedElement focused = (await gate.Page.FocusedAsync()).ShouldNotBeNull("the pressed button has left the page: the focus moves to the prompt");
        (focused.Name, focused["type"]).ShouldBe(("input", "password"), "the prompt's first field takes the focus");
    }

    /// <summary>
    /// A factor turned on after the gate's first check (a host that navigates in place keeps the same gate) is asked for
    /// when the window runs out: <c>RequireAsync</c> asks for the account's factors again.
    /// </summary>
    [Fact]
    public async Task Require_asks_for_a_code_turned_on_since_the_first_check()
    {
        var factors = new List<string> { "password" };
        await using Gate gate = await Gate.OpenAsync(
            StepUpNeed.SecondFactorIfEnrolled,
            status: null,
            respondToStatus: () => Responses.Json(new StepUpStatusResponse(true, true, 600, [.. factors])));
        HasTheForm(await gate.Page.ElementsAsync(descend: true)).ShouldBeTrue("satisfied when it opened, with no authenticator");

        factors.Add("totp");
        await gate.Page.Dispatcher.InvokeAsync(() => gate.Page.Root.ShouldBeOfType<StepUpGate>().RequireAsync());

        RenderedElement[] shown = await gate.Page.ElementsAsync(descend: true);
        shown.Where(static e => e.Name == "input" && e["autocomplete"] == "one-time-code").ShouldHaveSingleItem("the authenticator turned on since is asked for");
    }

    /// <summary>
    /// A gate that opened satisfied still knows the account's factors: when the window runs out, an account with an
    /// authenticator is asked for its code as well, or the API's <c>Auth.TwoFactorCodeRequired</c> has no field to land on.
    /// </summary>
    [Fact]
    public async Task Require_asks_an_account_with_an_authenticator_for_a_code()
    {
        await using Gate gate = await Gate.OpenAsync(StepUpNeed.SecondFactorIfEnrolled, new StepUpStatusResponse(true, true, 600, ["password", "totp"]));
        HasTheForm(await gate.Page.ElementsAsync(descend: true)).ShouldBeTrue("satisfied when it opened");

        await gate.Page.Dispatcher.InvokeAsync(() => gate.Page.Root.ShouldBeOfType<StepUpGate>().RequireAsync());

        RenderedElement[] shown = await gate.Page.ElementsAsync(descend: true);
        HasThePrompt(shown).ShouldBeTrue("the prompt asks for the password");
        shown.Where(static e => e.Name == "input" && e["autocomplete"] == "one-time-code").ShouldHaveSingleItem("and the authenticator's code");
        Buttons(shown).ShouldBe(["Use a recovery code instead", "Continue"]);
    }

    [Fact]
    public async Task While_it_asks_the_API_it_shows_neither_the_form_nor_the_prompt()
    {
        var holdStatus = new Hold();
        PageHost host = await PageHost.OpenAsync(ReturnAddress, configureServices: static services => services.AddScoped<ISessionHost, RecordingSessionHost>());
        await using (host)
        {
            host.Api.Respond = async (_, cancellationToken) =>
            {
                await holdStatus.WaitAsync(cancellationToken);
                return Responses.Json(new StepUpStatusResponse(true, true, 600, ["password"]));
            };
            await using var page = new ClickRenderer(host.Services);

            Task rendering = page.RenderAsync<StepUpGate>(Gate.Parameters(StepUpNeed.RecentSignIn));
            await holdStatus.Arrived.WaitAsync(TimeSpan.FromSeconds(5), Ct);
            RenderedElement[] asking = await page.ElementsAsync(descend: true);
            holdStatus.Release();
            await rendering.WaitAsync(TimeSpan.FromSeconds(5), Ct);

            HasTheForm(asking).ShouldBeFalse("the content is not rendered while the status is unknown");
            HasThePrompt(asking).ShouldBeFalse("nor the prompt");
            HasTheForm(await page.ElementsAsync(descend: true)).ShouldBeTrue("the answer said satisfied: the content");
        }
    }

    [Fact]
    public async Task A_session_ended_elsewhere_is_sent_to_sign_in()
    {
        await using Gate gate = await Gate.OpenAsync(
            StepUpNeed.RecentSignIn, status: null, respondToStatus: static () => Responses.Problem(HttpStatusCode.Unauthorized, Unauthenticated));

        RenderedElement[] shown = await gate.Page.ElementsAsync(descend: true);

        HasTheForm(shown).ShouldBeFalse("a session whose chain has ended sees no form");
        HasThePrompt(shown).ShouldBeFalse("and no prompt: there is no factor to ask for");
        gate.Sessions.Ended.ShouldBe(1, "the gate ends the session, and the host takes the user to sign-in");
        gate.Sessions.Started.ShouldBeEmpty();
    }

    /// <summary>
    /// The page around the gate sends a signed-out visitor to sign-in; the gate asks nothing meanwhile. Asked, the API
    /// would answer 401 and the gate would end a session that is not there, racing the page's own redirect.
    /// </summary>
    [Fact]
    public async Task A_signed_out_visitor_asks_the_API_nothing_and_ends_no_session()
    {
        await using Gate gate = await Gate.OpenAsync(
            StepUpNeed.RecentSignIn, status: null, respondToStatus: static () => Responses.Problem(HttpStatusCode.Unauthorized, Unauthenticated), signedIn: false);

        RenderedElement[] shown = await gate.Page.ElementsAsync(descend: true);

        gate.Host.Api.Requests.ShouldBeEmpty("no one is signed in: there is no session to ask about");
        HasTheForm(shown).ShouldBeFalse("a signed-out visitor sees no form");
        HasThePrompt(shown).ShouldBeFalse("and no prompt");
        gate.Sessions.Ended.ShouldBe(0, "the page's redirect to sign-in is the only navigation");
    }

    private static bool HasTheForm(IEnumerable<RenderedElement> shown) => shown.Any(static e => e.Name == "p" && e["class"] == "probe");

    private static bool HasThePrompt(IEnumerable<RenderedElement> shown) => shown.Any(static e => e.Name == "input" && e["type"] == "password");

    private static string[] Buttons(IEnumerable<RenderedElement> shown)
        => [.. shown.Where(static e => e.Name == "button").Select(static e => e.AccessibleName)];

    /// <summary>A gate rendered alone around a probe paragraph that stands for the form it guards.</summary>
    private sealed class Gate : IAsyncDisposable
    {
        private readonly RecordingComponentActivator _components;

        private Gate(PageHost host, ClickRenderer page, RecordingComponentActivator components, string access)
        {
            Host = host;
            Page = page;
            _components = components;
            Access = access;
        }

        public PageHost Host { get; }

        public ClickRenderer Page { get; }

        public RecordingSessionHost Sessions => (RecordingSessionHost)Host.Services.GetRequiredService<ISessionHost>();

        /// <summary>The access token the API's re-authentication answers.</summary>
        public string Access { get; }

        public static Dictionary<string, object?> Parameters(StepUpNeed requirement, int? headingLevel = null)
        {
            var parameters = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                [nameof(StepUpGate.Requirement)] = requirement,
                [nameof(StepUpGate.ReturnUrl)] = ReturnAddress,
                [nameof(StepUpGate.ChildContent)] = (RenderFragment)Probe,
            };
            if (headingLevel is { } level)
            {
                parameters[nameof(StepUpGate.HeadingLevel)] = level;
            }

            return parameters;
        }

        public static async Task<Gate> OpenAsync(
            StepUpNeed requirement,
            StepUpStatusResponse? status,
            Hold? holdReauthentication = null,
            Func<HttpResponseMessage>? respondToStatus = null,
            bool signedIn = true,
            int? headingLevel = null)
        {
            var components = new RecordingComponentActivator();
            PageHost host = await PageHost.OpenAsync(ReturnAddress, signedIn: signedIn, configureServices: services =>
            {
                services.AddSingleton<IComponentActivator>(components);
                services.AddScoped<ISessionHost, RecordingSessionHost>();
            });
            string access = TestJwt.ExpiringAt(host.Clock.GetUtcNow().AddMinutes(15));
            host.Api.Respond = async (request, cancellationToken) =>
            {
                if (request.RequestUri!.AbsolutePath == StepUpPath)
                {
                    return respondToStatus?.Invoke() ?? Responses.Json(status!);
                }

                if (holdReauthentication is not null)
                {
                    await holdReauthentication.WaitAsync(cancellationToken);
                }

                return Responses.Json(new TokenResponse(access, "refresh-2", 900));
            };
            var page = new ClickRenderer(host.Services);
            await page.RenderAsync<StepUpGate>(Parameters(requirement, headingLevel));
            return new Gate(host, page, components, access);
        }

        public EditForm Form() => _components.Created.OfType<EditForm>().Last();

        /// <summary>Types into the prompt's model and submits it as <c>EditForm</c> submits a valid form.</summary>
        public async Task SubmitAsync(Action<StepUpForm> type)
        {
            EditForm form = Form();
            type(form.Model.ShouldBeOfType<StepUpForm>());
            await Page.Dispatcher.InvokeAsync(() => form.OnValidSubmit.InvokeAsync());
        }

        public async ValueTask DisposeAsync()
        {
            await ((IAsyncDisposable)Page).DisposeAsync();
            await Host.DisposeAsync();
        }

        private static void Probe(RenderTreeBuilder builder)
        {
            builder.OpenElement(0, "p");
            builder.AddAttribute(1, "class", "probe");
            builder.AddContent(2, "The form");
            builder.CloseElement();
        }
    }
}
#endif
