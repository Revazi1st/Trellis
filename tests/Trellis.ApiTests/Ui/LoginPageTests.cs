#if (IncludeUI)
using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Shouldly;
using Trellis.Api.Contracts.Auth;
using Trellis.UI.Common;
using Trellis.UI.Common.Pages;
using Trellis.UI.Common.Services;
using Xunit;

namespace Trellis.ApiTests.Ui;

/// <summary>
/// The sign-in page advertises the seeded admin's well-known credentials only where the host says it is
/// a developer's machine (<see cref="UiOptions.ShowDevelopmentHints"/>), and runs one sign-in at a time. An account
/// with an authenticator is asked for its code in place (spec-3 D31): the API's <c>Auth.SecondFactorRequired</c>
/// shows a second step with no error, the same request goes again with the code or a recovery code, and a session
/// starts only when the API answers a pair. Rendered with the framework's static <see cref="HtmlRenderer"/>, or with
/// <see cref="ClickRenderer"/> where a fact presses a button: no browser, no circuit. No password or code reaches an
/// assertion's message.
/// </summary>
public sealed class LoginPageTests
{
    private const string LoginPath = "/api/v1/auth/login";

    private const string TypedEmail = "someone@example.com";
    private const string TypedPassword = "a-typed-one!";
    private const string RightCode = "123456";

    private const string SecondFactorRequired =
        """{"type":"urn:problem-type:Auth.SecondFactorRequired","title":"Unauthorized","status":401,"detail":"This account signs in with a second factor: send a code from the authenticator or a recovery code.","code":"Auth.SecondFactorRequired"}""";

    private const string SecondFactorIncorrect =
        """{"type":"urn:problem-type:Auth.SecondFactorIncorrect","title":"Unauthorized","status":401,"detail":"The code or recovery code is incorrect.","code":"Auth.SecondFactorIncorrect"}""";

    private const string InvalidCredentials =
        """{"type":"urn:problem-type:Auth.InvalidCredentials","title":"Unauthorized","status":401,"detail":"The email or password is incorrect.","code":"Auth.InvalidCredentials"}""";

    private const string AccountLockedOut =
        """{"type":"urn:problem-type:Auth.AccountLockedOut","title":"Forbidden","status":403,"detail":"The account is temporarily locked after too many failed sign-in attempts. Try again later.","code":"Auth.AccountLockedOut"}""";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Seeded_admin_hint_renders_only_when_the_host_enables_development_hints(bool showDevelopmentHints)
    {
        string html = await RenderLoginAsync(options => options.ShowDevelopmentHints = showDevelopmentHints);

        html.Contains("Admin123!", StringComparison.Ordinal).ShouldBe(showDevelopmentHints);
        html.ShouldContain("Create one");
    }

    [Fact]
    public async Task Seeded_admin_hint_is_off_when_the_host_says_nothing()
    {
        string html = await RenderLoginAsync(configure: null);

        html.ShouldNotContain("Admin123!");
    }

    [Fact]
    public async Task A_second_submit_while_the_sign_in_is_at_the_API_signs_in_once()
    {
        var components = new RecordingComponentActivator();
        await using PageHost host = await PageHost.OpenAsync(
            "login", signedIn: false, configureServices: services => services.AddSingleton<IComponentActivator>(components));
        string access = TestJwt.ExpiringAt(host.Clock.GetUtcNow().AddMinutes(15));
        var hold = new Hold();
        host.Api.Respond = async (_, cancellationToken) =>
        {
            await hold.WaitAsync(cancellationToken);
            return Responses.Json(new TokenResponse(access, "refresh-1", 900));
        };
        _ = await host.RenderAsync<Login>(); // the markup is not this fact's subject
        EditForm form = components.Created.OfType<EditForm>().ShouldHaveSingleItem("the sign-in page has one form");

        // Submitted as EditForm submits a valid form: the static renderer dispatches no browser event.
        Task first = host.InvokeAsync(() => form.OnValidSubmit.InvokeAsync());
        await hold.Arrived.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Task second = host.InvokeAsync(() => form.OnValidSubmit.InvokeAsync());
        hold.Release();
        await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        host.Api.CountTo(LoginPath).ShouldBe(1, "a submit while the sign-in is at the API sends no second login");
        host.Navigation.Navigations.ShouldBe(["invoices"], "one session starts, and the user is taken on once");
    }

    [Fact]
    public async Task A_second_factor_is_asked_for_in_place()
    {
        var components = new RecordingComponentActivator();
        await using PageHost host = await PageHost.OpenAsync(
            "login", signedIn: false, configureServices: services => services.AddSingleton<IComponentActivator>(components));
        string access = TestJwt.ExpiringAt(host.Clock.GetUtcNow().AddMinutes(15));
        host.Api.Always(request => AnswerFor(request, access));
        await using var page = new ClickRenderer(host.Services);
        await page.RenderAsync<Login>();

        await SubmitAsync(page, components, form => Type(form, ("Email", TypedEmail), ("Password", TypedPassword)));

        RenderedElement[] step = await page.ElementsAsync(descend: true);
        host.Navigation.Navigations.ShouldBeEmpty("a 401 Auth.SecondFactorRequired starts no session and goes nowhere");
        step.Where(static e => e.Name == "p" && e["role"] == "alert").ShouldBeEmpty("the second step is no failure: it shows no alert");
        RenderedElement code = step.Where(static e => e.Name == "input" && e["autocomplete"] == "one-time-code")
            .ShouldHaveSingleItem("the step has one field for the authenticator's code");
        code["inputmode"].ShouldBe("numeric", "a phone shows its number pad for the code");
        RenderedElement focused = (await page.FocusedAsync()).ShouldNotBeNull("the Sign in button has left the page: the focus moves to the step");
        focused["autocomplete"].ShouldBe("one-time-code", "the focus is on the step's field");
        focused["aria-describedby"].ShouldBe("second-step-hint", "which is described by the step's instruction");
        step.Where(static e => e.Name == "input" && e["type"] == "password").ShouldBeEmpty("the password is not asked for twice");
        step.Where(static e => e.Name == "label").Select(static e => e.Text.Trim()).ShouldContain(static text => text == "Authenticator code", "the field is labelled by what it asks for");
        Buttons(step).ShouldBe(["Verify", "Use a recovery code instead", "Back"], "the step's submit, then its two links");

        await SubmitAsync(page, components, form => Type(form, ("Code", RightCode)));

        host.Navigation.Navigations.ShouldBe(["invoices"], "the pair the second request answered starts the session, once");
        RecordedRequest[] logins = [.. host.Api.Requests.Where(static r => r.Path == LoginPath)];
        logins.Length.ShouldBe(2, "the second step is the same request sent again");
        using JsonDocument second = JsonDocument.Parse(logins[1].Body.ShouldNotBeNull());
        (second.RootElement.GetProperty("email").GetString() == TypedEmail).ShouldBeTrue("the second request carries the e-mail typed at the first");
        (second.RootElement.GetProperty("password").GetString() == TypedPassword).ShouldBeTrue("the second request carries the password typed at the first");
        (second.RootElement.GetProperty("twoFactorCode").GetString() == RightCode).ShouldBeTrue("the second request carries the code");
        second.RootElement.GetProperty("recoveryCode").ValueKind.ShouldBe(JsonValueKind.Null, "a code and a recovery code are never sent together");
    }

    [Fact]
    public async Task A_recovery_code_is_sent_in_place_of_the_code_and_Back_returns_to_the_password()
    {
        var components = new RecordingComponentActivator();
        await using PageHost host = await PageHost.OpenAsync(
            "login", signedIn: false, configureServices: services => services.AddSingleton<IComponentActivator>(components));
        string access = TestJwt.ExpiringAt(host.Clock.GetUtcNow().AddMinutes(15));
        host.Api.Always(request => AnswerFor(request, access));
        await using var page = new ClickRenderer(host.Services);
        await page.RenderAsync<Login>();
        await SubmitAsync(page, components, form => Type(form, ("Email", TypedEmail), ("Password", TypedPassword)));

        await page.ClickAsync("Use a recovery code instead", descend: true);

        RenderedElement[] recovery = await page.ElementsAsync(descend: true);
        recovery.Where(static e => e.Name == "label").Select(static e => e.Text.Trim()).ShouldContain(static text => text == "Recovery code", "the swapped field is labelled by what it asks for");
        recovery.Where(static e => e.Name == "input" && e["autocomplete"] == "one-time-code").ShouldBeEmpty("the field is swapped, not added");
        Buttons(recovery).ShouldBe(["Verify", "Use a code from the app instead", "Back"]);

        await page.ClickAsync("Back", descend: true);

        RenderedElement[] first = await page.ElementsAsync(descend: true);
        first.Where(static e => e.Name == "input" && e["type"] == "password").ShouldHaveSingleItem("Back shows the password again");
        (await page.FocusedAsync()).ShouldNotBeNull("the Back button has left the page: the focus moves to the first step")["autocomplete"]
            .ShouldBe("username", "the first step's first field, the e-mail");
        Buttons(first).ShouldBe(["Sign in"]);

        await SubmitAsync(page, components, form => Type(form, ("Email", TypedEmail), ("Password", TypedPassword)));
        await page.ClickAsync("Use a recovery code instead", descend: true);
        await SubmitAsync(page, components, form => Type(form, ("RecoveryCode", "ABCDE-FGHJK-MNPQR-TVWXY-23456")));

        host.Navigation.Navigations.ShouldBe(["invoices"]);
        using JsonDocument last = JsonDocument.Parse(host.Api.Requests.Last(static r => r.Path == LoginPath).Body.ShouldNotBeNull());
        last.RootElement.GetProperty("twoFactorCode").ValueKind.ShouldBe(JsonValueKind.Null, "a recovery code is sent alone");
        last.RootElement.GetProperty("recoveryCode").ValueKind.ShouldBe(JsonValueKind.String, "the recovery code is sent");
    }

    [Theory]
    [InlineData("a wrong code", true, "That code is not right. Wait for the next one and try again.")]
    [InlineData("a wrong password", false, "Invalid email or password.")]
    [InlineData("a locked account", false, "The account is temporarily locked after too many failed sign-in attempts. Try again later.")]
    public async Task A_refused_second_step_stays_on_it_and_a_refused_password_goes_back_to_it(string refusal, bool staysOnTheStep, string said)
    {
        var components = new RecordingComponentActivator();
        await using PageHost host = await PageHost.OpenAsync(
            "login", signedIn: false, configureServices: services => services.AddSingleton<IComponentActivator>(components));
        host.Api.Always(request => SentACode(request) switch
        {
            false => Responses.Problem(HttpStatusCode.Unauthorized, SecondFactorRequired),
            true => refusal switch
            {
                "a wrong code" => Responses.Problem(HttpStatusCode.Unauthorized, SecondFactorIncorrect),
                "a wrong password" => Responses.Problem(HttpStatusCode.Unauthorized, InvalidCredentials),
                _ => Responses.Problem(HttpStatusCode.Forbidden, AccountLockedOut),
            },
        });
        await using var page = new ClickRenderer(host.Services);
        await page.RenderAsync<Login>();
        await SubmitAsync(page, components, form => Type(form, ("Email", TypedEmail), ("Password", TypedPassword)));

        await SubmitAsync(page, components, form => Type(form, ("Code", "654321")));

        RenderedElement[] after = await page.ElementsAsync(descend: true);
        after.Where(static e => e.Name == "p" && e["role"] == "alert").Select(static e => e.Text.Trim())
            .ShouldHaveSingleItem($"{refusal}: one alert").ShouldBe(said);
        after.Any(static e => e.Name == "input" && e["autocomplete"] == "one-time-code").ShouldBe(staysOnTheStep,
            staysOnTheStep ? $"{refusal}: the page stays on the second step" : $"{refusal}: the page goes back to the password");
        after.Any(static e => e.Name == "input" && e["type"] == "password").ShouldBe(!staysOnTheStep);
        host.Navigation.Navigations.ShouldBeEmpty($"{refusal}: no session starts");
    }

    [Fact]
    public async Task A_second_submit_of_the_code_while_the_first_is_at_the_API_signs_in_once()
    {
        var components = new RecordingComponentActivator();
        await using PageHost host = await PageHost.OpenAsync(
            "login", signedIn: false, configureServices: services => services.AddSingleton<IComponentActivator>(components));
        string access = TestJwt.ExpiringAt(host.Clock.GetUtcNow().AddMinutes(15));
        var hold = new Hold();
        host.Api.Respond = async (request, cancellationToken) =>
        {
            if (!SentACode(request))
            {
                return Responses.Problem(HttpStatusCode.Unauthorized, SecondFactorRequired);
            }

            await hold.WaitAsync(cancellationToken);
            return Responses.Json(new TokenResponse(access, "refresh-1", 900));
        };
        await using var page = new ClickRenderer(host.Services);
        await page.RenderAsync<Login>();
        await SubmitAsync(page, components, form => Type(form, ("Email", TypedEmail), ("Password", TypedPassword)));
        EditForm step = components.Created.OfType<EditForm>().Last();
        Type(step, ("Code", RightCode));

        Task first = page.Dispatcher.InvokeAsync(() => step.OnValidSubmit.InvokeAsync());
        await hold.Arrived.WaitAsync(TimeSpan.FromSeconds(5), Ct);
        (await page.ElementsAsync(descend: true)).Where(static e => e.Name == "button" && e["type"] == "submit")
            .ShouldHaveSingleItem().Text.Trim().ShouldBe("Verifying…", "the button says the code is at the API");
        Task second = page.Dispatcher.InvokeAsync(() => step.OnValidSubmit.InvokeAsync());
        hold.Release();
        await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(5), Ct);

        host.Api.CountTo(LoginPath).ShouldBe(2, "the password, then one code: a submit while the code is at the API sends nothing");
        host.Navigation.Navigations.ShouldBe(["invoices"], "one session starts, and the user is taken on once");
    }

    [Fact]
    public async Task A_new_page_starts_at_the_password()
    {
        var components = new RecordingComponentActivator();
        await using PageHost host = await PageHost.OpenAsync(
            "login", signedIn: false, configureServices: services => services.AddSingleton<IComponentActivator>(components));
        host.Api.Always(static _ => Responses.Problem(HttpStatusCode.Unauthorized, SecondFactorRequired));
        await using (var page = new ClickRenderer(host.Services))
        {
            await page.RenderAsync<Login>();
            await SubmitAsync(page, components, form => Type(form, ("Email", TypedEmail), ("Password", TypedPassword)));
            (await page.ElementsAsync(descend: true)).Any(static e => e["autocomplete"] == "one-time-code").ShouldBeTrue("the first page reached the second step");
        }

        // A reload: a new page over the same circuit's services. What was typed lived in the old one's private fields.
        await using var reloaded = new ClickRenderer(host.Services);
        await reloaded.RenderAsync<Login>();

        RenderedElement[] fresh = await reloaded.ElementsAsync(descend: true);
        fresh.Where(static e => e.Name == "input" && e["type"] == "password").ShouldHaveSingleItem("a new page asks for the password");
        fresh.Any(static e => e["autocomplete"] == "one-time-code").ShouldBeFalse("a new page never opens at the second step");
        fresh.Where(static e => e.Name == "input" && e["autocomplete"] == "username").ShouldHaveSingleItem()["value"].ShouldBeNullOrEmpty("nothing typed is carried into a new page");
    }

    /// <summary>The API of a sign-in with a second factor: the password alone is answered 401, a right code a pair, anything else refused.</summary>
    private static HttpResponseMessage AnswerFor(HttpRequestMessage request, string access)
    {
        using JsonDocument body = JsonDocument.Parse(request.Content!.ReadAsStringAsync(CancellationToken.None).GetAwaiter().GetResult());
        string? code = body.RootElement.TryGetProperty("twoFactorCode", out JsonElement c) ? c.GetString() : null;
        string? recovery = body.RootElement.TryGetProperty("recoveryCode", out JsonElement r) ? r.GetString() : null;
        return (code, recovery) switch
        {
            (null, null) => Responses.Problem(HttpStatusCode.Unauthorized, SecondFactorRequired),
            (RightCode, null) or (null, { Length: > 0 }) => Responses.Json(new TokenResponse(access, "refresh-1", 900)),
            _ => Responses.Problem(HttpStatusCode.Unauthorized, SecondFactorIncorrect),
        };
    }

    private static bool SentACode(HttpRequestMessage request)
    {
        using JsonDocument body = JsonDocument.Parse(request.Content!.ReadAsStringAsync(CancellationToken.None).GetAwaiter().GetResult());
        return (body.RootElement.TryGetProperty("twoFactorCode", out JsonElement code) && code.ValueKind == JsonValueKind.String)
            || (body.RootElement.TryGetProperty("recoveryCode", out JsonElement recovery) && recovery.ValueKind == JsonValueKind.String);
    }

    /// <summary>Types into the form's model as a user types into its inputs: each named property of the model gets its value.</summary>
    private static void Type(EditForm form, params (string Property, string Value)[] typed)
    {
        object model = form.Model.ShouldNotBeNull("the form has a model");
        foreach ((string property, string value) in typed)
        {
            model.GetType().GetProperty(property).ShouldNotBeNull($"the form's model has a {property}").SetValue(model, value);
        }
    }

    /// <summary>Types into the form the page shows now and submits it as <c>EditForm</c> submits a valid form.</summary>
    private static async Task SubmitAsync(ClickRenderer page, RecordingComponentActivator components, Action<EditForm> type)
    {
        EditForm form = components.Created.OfType<EditForm>().Last();
        type(form);
        await page.Dispatcher.InvokeAsync(() => form.OnValidSubmit.InvokeAsync());
    }

    private static string[] Buttons(IEnumerable<RenderedElement> elements)
        => [.. elements.Where(static e => e.Name == "button").Select(static e => e.AccessibleName)];

    private static async Task<string> RenderLoginAsync(Action<UiOptions>? configure)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddScoped<NavigationManager, StaticNavigationManager>();
        services.AddScoped<ITokenStore, InMemoryTokenStore>();
        services.AddSharedUi(static (_, client) => client.BaseAddress = new Uri("http://api.test/"));
        if (configure is not null)
        {
            services.Configure(configure);
        }

        await using ServiceProvider root = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        await using AsyncServiceScope scope = root.CreateAsyncScope();
        await using var renderer = new HtmlRenderer(scope.ServiceProvider, root.GetRequiredService<ILoggerFactory>());

        return await renderer.Dispatcher.InvokeAsync(async () =>
            (await renderer.RenderComponentAsync<Login>()).ToHtmlString());
    }

    private sealed class StaticNavigationManager : NavigationManager
    {
        public StaticNavigationManager() => Initialize("http://ui.test/", "http://ui.test/login");
    }
}
#endif
