#if (IncludeUI)
extern alias webhost;

using System.Net;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Net.Http.Headers;
using Shouldly;
using webhost::Trellis.UI.Web.Authentication;
using Xunit;

namespace Trellis.ApiTests.Ui;

/// <summary>
/// UI.Web as it runs outside Development, where <c>UseExceptionHandler("/Error")</c> sends every unhandled
/// failure: the error page exists and renders statically (no circuit to fail again), pages carry the
/// circuit-failure bar and the theme switch with its script, and the session form with its script, and the
/// session cookie carries its flags.
/// Every response carries the host's security headers, its Content-Security-Policy taking styles from the
/// host's own stylesheets alone (ADR-0021's amendment), and they are the same in every environment: a
/// Development host, the one the browser proof drives, sends the same four on a page and on the dialog's
/// script, which it serves too. Every page carries the reconnect
/// dialog Blazor looks for when a circuit's connection drops, outside the interactive root, and loads the
/// dialog's script, which the host serves. No API behind it: these pages make no call.
/// </summary>
public sealed partial class WebHostTests(WebHostTests.ProductionWebHost host, WebHostTests.DevelopmentWebHost development)
    : IClassFixture<WebHostTests.ProductionWebHost>, IClassFixture<WebHostTests.DevelopmentWebHost>
{
    private const string ThemeScript = "<script src=\"_content/Trellis.UI.Common/theme.js\"></script>";
    private static readonly string SessionFormScriptPath = WebSessionHost.FormScript.TrimStart('.', '/');
    private const string SessionFormTag = "<form id=\"session-start\" method=\"post\" action=\"session/start\" hidden>";

    private const string Policy =
        "script-src 'self'; style-src 'self'; object-src 'none'; base-uri 'self'; form-action 'self'; frame-ancestors 'none'";
    private const string ReconnectScriptPath = "Components/Layout/ReconnectModal.razor.js";
    private const string ReconnectScript = $"<script type=\"module\" src=\"{ReconnectScriptPath}\"></script>";

    /// <summary>
    /// Style sources the policy may name beyond 'self', keyed "directive source" (as "style-src-attr 'unsafe-hashes'"),
    /// each with its reason and the date of ADR-0021's amendment that admits it. Empty on purpose.
    /// </summary>
    private static readonly Dictionary<string, string> StyleSourcesBeyondSelf = new(StringComparer.Ordinal);

    /// <summary>The directives that override <c>style-src</c>, each with what it governs.</summary>
    private static readonly (string Directive, string Governs)[] StyleOverrides =
        [("style-src-elem", "style elements"), ("style-src-attr", "style attributes")];

    [Theory]
    [InlineData("/login")]
    [InlineData("/Error")]
    [InlineData("/_content/Trellis.UI.Common/tokens.css")]
    [InlineData("/Components/Layout/ReconnectModal.razor.js")]
    public async Task Every_response_carries_the_security_headers_and_takes_styles_from_the_host_alone(string path)
    {
        using HttpClient client = host.CreateClient();

        using HttpResponseMessage response = await client.GetAsync(new Uri(path, UriKind.Relative), TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.OK, $"GET {path}");
        string policy = response.Headers.GetValues("Content-Security-Policy").ShouldHaveSingleItem();
        StyleProblemsIn(policy).ShouldBeEmpty($"the Content-Security-Policy on {path}: {policy}");
        policy.ShouldBe(Policy, StringComparer.Ordinal, $"the Content-Security-Policy on {path} (UI.Web Program.cs; ADR-0021's amendment)");
        foreach (string admitted in StyleSourcesBeyondSelf.Keys)
        {
            string[] directiveAndSource = admitted.Split(' ', 2);
            policy.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(static directive => directive.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                .Any(directive => string.Equals(directive[0], directiveAndSource[0], StringComparison.OrdinalIgnoreCase)
                    && directive.Skip(1).Contains(directiveAndSource[1], StringComparer.Ordinal))
                .ShouldBeTrue($"StyleSourcesBeyondSelf admits '{admitted}', which the policy no longer names: remove the row");
        }

        response.Headers.GetValues("X-Frame-Options").ShouldHaveSingleItem().ShouldBe("DENY");
        response.Headers.GetValues("X-Content-Type-Options").ShouldHaveSingleItem().ShouldBe("nosniff");
        response.Headers.GetValues("Referrer-Policy").ShouldHaveSingleItem().ShouldBe("same-origin");
    }

    /// <summary>
    /// The browser proof drives a Development host (the AppHost sets the web host's environment), so what it
    /// proves of the policy holds for production only while Development sends the same: one string, no
    /// environment branch (ADR-0021's amendment, Development). <paramref name="shownInDevelopmentOnly"/> is
    /// text the response carries in Development alone, so a row cannot pass on a host that stayed Production.
    /// </summary>
    [Theory]
    [InlineData("/login", "Admin123!")]
    [InlineData("/Components/Layout/ReconnectModal.razor.js", null)]
    [InlineData("/Authentication/SessionForm.razor.js", null)]
    public async Task The_Development_host_the_browser_proof_drives_sends_the_same_policy_and_serves_the_reconnect_script(
        string path, string? shownInDevelopmentOnly)
    {
        development.Services.GetRequiredService<IHostEnvironment>().EnvironmentName
            .ShouldBe(Environments.Development, "the fixture boots UI.Web in Development, as the browser proof runs it");
        using HttpClient client = development.CreateClient();

        using HttpResponseMessage response = await client.GetAsync(new Uri(path, UriKind.Relative), TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.OK, $"GET {path} on a Development host");
        if (shownInDevelopmentOnly is not null)
        {
            string body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
            body.ShouldContain(shownInDevelopmentOnly, customMessage: $"GET {path}: Development for real, the seeded-admin hint shows only there");
        }

        string policy = response.Headers.GetValues("Content-Security-Policy").ShouldHaveSingleItem();
        StyleProblemsIn(policy).ShouldBeEmpty($"the Content-Security-Policy of a Development host on {path}: {policy}");
        policy.ShouldBe(Policy, StringComparer.Ordinal, $"the Content-Security-Policy on {path} is the same in every environment (ADR-0021's amendment, Development)");
        response.Headers.GetValues("X-Frame-Options").ShouldHaveSingleItem().ShouldBe("DENY");
        response.Headers.GetValues("X-Content-Type-Options").ShouldHaveSingleItem().ShouldBe("nosniff");
        response.Headers.GetValues("Referrer-Policy").ShouldHaveSingleItem().ShouldBe("same-origin");
    }

    /// <summary>
    /// Positive control for the policy check: a policy without <c>style-src</c> (today's before this change,
    /// and one that leaves styles to <c>default-src</c>), one that widens it, repeats it or overrides it for
    /// elements or attributes is flagged; the shipped policy, its directive name in any case, is not.
    /// </summary>
    [Theory]
    [InlineData("script-src 'self'; object-src 'none'; base-uri 'self'; form-action 'self'; frame-ancestors 'none'", true)]
    [InlineData("default-src 'self'", true)]
    [InlineData("style-src 'self' 'unsafe-inline'", true)]
    [InlineData("style-src 'self'; style-src-attr 'unsafe-inline'", true)]
    [InlineData("style-src 'self'; style-src-elem https:", true)]
    [InlineData("style-src *", true)]
    [InlineData("style-src 'none'", true)]
    [InlineData("style-src 'self'; style-src 'self' 'unsafe-inline'", true)]
    [InlineData("STYLE-SRC 'self'", false)]
    [InlineData(Policy, false)]
    public void The_policy_check_flags_a_style_source_beyond_the_host(string policy, bool flagged)
    {
        List<string> problems = StyleProblemsIn(policy);

        (problems.Count > 0).ShouldBe(flagged, $"{policy} -> [{string.Join("; ", problems)}]");
    }

    [Fact]
    public async Task Error_page_renders_statically_in_production()
    {
        using HttpClient client = host.CreateClient();

        using HttpResponseMessage response = await client.GetAsync(new Uri("/Error", UriKind.Relative), TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        response.ShouldHaveMediaType("text/html");
        string html = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        html.ShouldContain("Something went wrong");
        html.ShouldContain("role=\"alert\"");
        // Interactive components leave Blazor markers in the prerendered HTML; the error page has none.
        html.ShouldNotContain("<!--Blazor:");
    }

    [Fact]
    public async Task Pages_render_interactively_and_carry_the_circuit_failure_bar()
    {
        using HttpClient client = host.CreateClient();

        using HttpResponseMessage response = await client.GetAsync(new Uri("/login", UriKind.Relative), TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        string html = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        html.ShouldContain("id=\"blazor-error-ui\"");
        html.ShouldContain("<!--Blazor:");
        // Production: the seeded-admin hint stays off.
        html.ShouldNotContain("Admin123!");
        // The theme switch: its script in the head ahead of the stylesheets (so the kept theme is set before
        // the first paint), and its select in the top bar, signed out too.
        int script = html.IndexOf(ThemeScript, StringComparison.Ordinal);
        script.ShouldBeGreaterThanOrEqualTo(0, $"the head loads the theme script: {ThemeScript}");
        script.ShouldBeLessThan(html.IndexOf("</head>", StringComparison.Ordinal));
        script.ShouldBeLessThan(html.IndexOf("_content/Trellis.UI.Common/tokens.css", StringComparison.Ordinal));
        html.ShouldContain("<select class=\"theme-select\"");
    }

    [Fact]
    public async Task The_theme_script_is_served_from_the_shared_UI()
    {
        using HttpClient client = host.CreateClient();

        using HttpResponseMessage response = await client.GetAsync(
            new Uri("/_content/Trellis.UI.Common/theme.js", UriKind.Relative), TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        response.ShouldHaveMediaType("text/javascript");
        string script = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        script.ShouldContain("window.appTheme");
    }

    [Fact]
    public async Task Pages_carry_the_reconnect_dialog_outside_the_interactive_root_and_load_its_script()
    {
        using HttpClient client = host.CreateClient();

        using HttpResponseMessage response = await client.GetAsync(new Uri("/login", UriKind.Relative), TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        string html = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        int dialog = html.IndexOf("id=\"components-reconnect-modal\"", StringComparison.Ordinal);
        dialog.ShouldBeGreaterThanOrEqualTo(0,
            "the page carries the element blazor.web.js looks for when the connection drops: without it blazor.web.js builds its own overlay, "
            + "whose inline style the policy refuses (Components/Layout/ReconnectModal.razor, placed by App.razor)");
        html.LastIndexOf("id=\"components-reconnect-modal\"", StringComparison.Ordinal).ShouldBe(dialog, "one element carries the id");
        int element = html.IndexOf("<dialog id=\"components-reconnect-modal\"", StringComparison.Ordinal);
        element.ShouldBe(dialog - "<dialog ".Length, "the element with the id is the host's <dialog>, the id its first attribute");
        html[element..html.IndexOf('>', element)].ShouldContain("closedby=\"none\"", Case.Sensitive,
            "Escape must not dismiss the dialog while the connection is down: the browser is told so on the element (the script's reopen is the path of a browser that does not know the attribute)");
        // Outside the interactive root: after the last of its markers, so it is there when the circuit is not,
        // and before blazor.web.js, so it is in the document when the framework starts.
        element.ShouldBeGreaterThan(html.LastIndexOf("<!--Blazor:", StringComparison.Ordinal), "the dialog sits after the interactive root, never in it");
        element.ShouldBeLessThan(html.IndexOf("_framework/blazor.web.js", StringComparison.Ordinal), "the dialog comes before blazor.web.js");
        CountOf(html, "id=\"components-seconds-to-next-attempt\"").ShouldBe(1, "the span blazor.web.js writes the seconds to the next attempt into");
        CountOf(html, "id=\"components-reconnect-button\"").ShouldBe(1, "the Retry button the dialog's script listens to");
        html.ShouldContain(ReconnectScript);
    }

    [Fact]
    public async Task The_reconnect_script_is_served_by_the_host()
    {
        using HttpClient client = host.CreateClient();

        using HttpResponseMessage response = await client.GetAsync(
            new Uri("/" + ReconnectScriptPath, UriKind.Relative), TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.OK, $"GET /{ReconnectScriptPath}: the script beside the reconnect dialog's component");
        response.ShouldHaveMediaType("text/javascript");
        string script = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        script.ShouldContain("components-reconnect-state-changed");
    }

    /// <summary>
    /// The one cookie a sign-in sets, as the browser receives it from <c>POST /session/start</c>: Secure outside
    /// Development whatever the request's scheme (a Production host and a Staging one; a proxy that forwards no
    /// scheme costs nothing), and on a Development host only over HTTPS, so that any browser keeps a session from
    /// a plain-HTTP development host; HttpOnly, SameSite=Lax, on the path <c>/</c>, host-only and without a
    /// lifetime everywhere.
    /// </summary>
    [Theory]
    [InlineData("Production", "http", true)]
    [InlineData("Production", "https", true)]
    [InlineData("Development", "http", false)]
    [InlineData("Development", "https", true)]
    [InlineData("Staging", "http", true)]
    public async Task The_session_cookie_is_Secure_HttpOnly_SameSite_Lax_and_host_only(string environment, string scheme, bool secure)
    {
        // A third environment is the Production fixture booted in it: disposed with the class fixture.
        WebApplicationFactory<webhost::Program> fixture = environment switch
        {
            "Production" => host,
            "Development" => development,
            _ => host.WithWebHostBuilder(builder => builder.UseEnvironment(environment)),
        };
        fixture.Services.GetRequiredService<IHostEnvironment>().EnvironmentName.ShouldBe(environment, "the row's host runs in the environment it names");
        using HttpClient browser = fixture.CreateClient(new() { BaseAddress = new Uri($"{scheme}://localhost"), AllowAutoRedirect = false, HandleCookies = true });
        string token = await WebSessionTests.AntiforgeryTokenAsync(browser);
        string ticket = fixture.Services.GetRequiredService<WebSessionStore>().Park("opaque-access-token", "refresh-1");

        using HttpResponseMessage started = await WebSessionTests.PostStartAsync(browser, token, ticket, returnUrl: null);

        started.StatusCode.ShouldBe(HttpStatusCode.SeeOther, $"a session started on a {environment} host over {scheme}");
        List<string> cookies = WebSessionTests.SetCookiesFor(started, WebSessionTests.SessionCookieName);
        cookies.Count.ShouldBe(1, $"one Set-Cookie for {WebSessionTests.SessionCookieName}");
        SessionCookieProblemsIn(cookies[0], secure).ShouldBeEmpty(
            $"the session cookie a {environment} host sets over {scheme} (Authentication/SessionCookie.cs)");
        (started.Headers.CacheControl?.NoStore ?? false).ShouldBeTrue("the answer that sets the cookie is never stored");
    }

    /// <summary>
    /// Positive control for the cookie check: the shipped flags pass; a missing <c>Secure</c>, <c>HttpOnly</c> or
    /// <c>SameSite</c>, another <c>SameSite</c>, a <c>Domain</c>, a lifetime and another path are flagged; where no
    /// <c>Secure</c> is expected (a Development host over plain HTTP), the flags without it pass and with it are flagged.
    /// </summary>
    [Theory]
    [InlineData("web-session=x; path=/; secure; samesite=lax; httponly", true, false)]
    [InlineData("web-session=x; path=/; samesite=lax; httponly", true, true)]
    [InlineData("web-session=x; path=/; secure; samesite=lax", true, true)]
    [InlineData("web-session=x; path=/; secure; samesite=none; httponly", true, true)]
    [InlineData("web-session=x; path=/; secure; samesite=strict; httponly", true, true)]
    [InlineData("web-session=x; path=/; secure; httponly", true, true)]
    [InlineData("web-session=x; path=/; secure; samesite=lax; httponly; domain=example.com", true, true)]
    [InlineData("web-session=x; path=/; secure; samesite=lax; httponly; expires=Thu, 01 Jan 2099 00:00:00 GMT", true, true)]
    [InlineData("web-session=x; path=/; secure; samesite=lax; httponly; max-age=3600", true, true)]
    [InlineData("web-session=x; path=/app; secure; samesite=lax; httponly", true, true)]
    [InlineData("web-session=x; path=/; samesite=lax; httponly", false, false)]
    [InlineData("web-session=x; path=/; secure; samesite=lax; httponly", false, true)]
    public void The_cookie_check_flags_a_missing_flag_a_domain_and_a_lifetime(string setCookie, bool secure, bool flagged)
    {
        List<string> problems = SessionCookieProblemsIn(setCookie, secure);

        (problems.Count > 0).ShouldBe(flagged, $"{setCookie} (Secure expected: {secure}) -> [{string.Join("; ", problems)}]");
    }

    [Fact]
    public async Task The_session_form_s_script_is_served_by_the_host()
    {
        using HttpClient client = host.CreateClient();

        using HttpResponseMessage response = await client.GetAsync(
            new Uri("/" + SessionFormScriptPath, UriKind.Relative), TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.OK, $"GET /{SessionFormScriptPath}: the script beside the session form's component");
        response.ShouldHaveMediaType("text/javascript");
        string script = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        script.ShouldContain("session-start");
        script.ShouldContain("export function start(", Case.Sensitive, "the function the session host invokes (WebSessionHost.StartSessionAsync)");
        script.ShouldContain($"namedItem(\"{SessionEndpoints.TicketField}\")", Case.Sensitive, "the field the endpoint reads the ticket from (SessionEndpoints.TicketField)");
        script.ShouldContain($"namedItem(\"{SessionEndpoints.ReturnUrlField}\")", Case.Sensitive, "the field the endpoint reads the return address from (SessionEndpoints.ReturnUrlField)");
    }

    /// <summary>
    /// The minute sweep that ends the sessions that ran out and drops the pairs nobody came for is registered in
    /// the host as it ships (WebSessionTests' host removes it and sweeps by hand, against its manual clock).
    /// </summary>
    [Fact]
    public void The_host_registers_the_minute_sweep_once()
        => host.Services.GetServices<IHostedService>().OfType<SessionSweeper>().Count().ShouldBe(1, "the host registers the minute sweep once");

    /// <summary>
    /// Every page that gets a circuit carries the static form a sign-in ends in, outside the interactive root
    /// and before <c>blazor.web.js</c>, with the antiforgery token the page's request generated and the two
    /// empty fields the session host fills; the error page, which signs nobody in, carries none. No assertion
    /// prints the page: it holds an antiforgery token.
    /// </summary>
    [Fact]
    public async Task Pages_carry_the_session_form_with_its_antiforgery_token_and_the_error_page_does_not()
    {
        using HttpClient client = host.CreateClient();

        using HttpResponseMessage login = await client.GetAsync(new Uri("/login", UriKind.Relative), TestContext.Current.CancellationToken);
        using HttpResponseMessage error = await client.GetAsync(new Uri("/Error", UriKind.Relative), TestContext.Current.CancellationToken);

        login.StatusCode.ShouldBe(HttpStatusCode.OK);
        string html = await login.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        CountOf(html, "id=\"session-start\"").ShouldBe(1, "one session form on the page");
        int form = html.IndexOf(SessionFormTag, StringComparison.Ordinal);
        form.ShouldBeGreaterThanOrEqualTo(0, $"the form is {SessionFormTag}: posted to the one endpoint, hidden by its attribute");
        form.ShouldBeLessThan(html.IndexOf("_framework/blazor.web.js", StringComparison.Ordinal), "the form comes before blazor.web.js");
        form.ShouldBeGreaterThan(html.LastIndexOf("<!--Blazor:", StringComparison.Ordinal), "the form sits outside the interactive root");
        string body = html[form..html.IndexOf("</form>", form, StringComparison.Ordinal)];
        CountOf(body, "name=\"__RequestVerificationToken\"").ShouldBe(1, "the form carries one antiforgery token");
        FilledAntiforgeryField().IsMatch(body).ShouldBeTrue("the antiforgery token has a value, written with the page");
        body.Contains(EmptyField(SessionEndpoints.TicketField), StringComparison.Ordinal)
            .ShouldBeTrue($"the form carries {EmptyField(SessionEndpoints.TicketField)}, the field the endpoint reads the ticket from");
        body.Contains(EmptyField(SessionEndpoints.ReturnUrlField), StringComparison.Ordinal)
            .ShouldBeTrue($"the form carries {EmptyField(SessionEndpoints.ReturnUrlField)}, the field the endpoint reads the return address from");

        error.StatusCode.ShouldBe(HttpStatusCode.OK);
        string errorPage = await error.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        errorPage.Contains("id=\"session-start\"", StringComparison.Ordinal).ShouldBeFalse("the error page signs nobody in and carries no session form");
    }

    /// <summary>
    /// What makes a session cookie's <c>Set-Cookie</c> wrong: <c>Secure</c> missing where it is expected or
    /// present where it is not (a Development host over plain HTTP), no <c>HttpOnly</c>, a <c>SameSite</c> other
    /// than <c>Lax</c> or none, a <c>Domain</c> (a cookie a sibling host name would receive), an <c>Expires</c> or
    /// a <c>Max-Age</c> (a lifetime of its own), a path other than <c>/</c>. No problem names the cookie's value.
    /// </summary>
    internal static List<string> SessionCookieProblemsIn(string setCookie, bool secure = true)
    {
        if (!SetCookieHeaderValue.TryParse(setCookie, out SetCookieHeaderValue? cookie))
        {
            return ["not a Set-Cookie header"];
        }

        List<string> problems = [];
        if (cookie.Secure != secure)
        {
            problems.Add(secure ? "no Secure: the browser would send it over plain HTTP" : "Secure: a browser may refuse it from a plain-HTTP development host");
        }

        if (!cookie.HttpOnly)
        {
            problems.Add("no HttpOnly: a script in the page could read it");
        }

        if (cookie.SameSite != SameSiteMode.Lax)
        {
            problems.Add($"SameSite {cookie.SameSite}, not Lax");
        }

        if (cookie.Domain.HasValue)
        {
            problems.Add("a Domain: every host under it would receive the cookie");
        }

        if (cookie.Expires is not null || cookie.MaxAge is not null)
        {
            problems.Add("a lifetime of its own: the server decides how long a session lasts");
        }

        if (!cookie.Path.Equals("/", StringComparison.Ordinal))
        {
            problems.Add($"the path {cookie.Path}, not /");
        }

        return problems;
    }

    private static string EmptyField(string name) => $"<input type=\"hidden\" name=\"{name}\">";

    [GeneratedRegex("""name="__RequestVerificationToken" value="[^"]+""", RegexOptions.None, matchTimeoutMilliseconds: 1000)]
    private static partial Regex FilledAntiforgeryField();

    /// <summary>
    /// What lets a style through that is not one of the host's own stylesheet files: no <c>style-src</c> at
    /// all (<c>default-src</c> does not count: it is not the host's choice for styles), more than one, a source
    /// in it other than <c>'self'</c> or no <c>'self'</c>, and any source of <c>style-src-elem</c> or
    /// <c>style-src-attr</c>, which override it. A source <see cref="StyleSourcesBeyondSelf"/> admits under its
    /// directive is no problem. Directive names compare without case, as the browser reads them.
    /// </summary>
    internal static List<string> StyleProblemsIn(string policy)
    {
        List<string[]> directives = [.. policy
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(static directive => directive.Split(' ', StringSplitOptions.RemoveEmptyEntries))];
        List<string[]> styleSources = [.. directives.Where(static d => string.Equals(d[0], "style-src", StringComparison.OrdinalIgnoreCase))];

        List<string> problems = [];
        if (styleSources.Count == 0)
        {
            problems.Add("no style-src directive: every style source is allowed, inline included");
        }
        else if (styleSources.Count > 1)
        {
            problems.Add($"style-src appears {styleSources.Count} times: the browser reads the first and ignores the rest");
        }

        foreach (string[] styleSrc in styleSources)
        {
            if (!styleSrc.Skip(1).Contains("'self'", StringComparer.Ordinal))
            {
                problems.Add($"style-src without 'self': {string.Join(' ', styleSrc)}");
            }

            problems.AddRange(styleSrc.Skip(1)
                .Where(static source => !string.Equals(source, "'self'", StringComparison.Ordinal) && !Admitted("style-src", source))
                .Select(static source => $"style-src names {source}: only the host's own stylesheet files may apply"));
        }

        foreach ((string name, string what) in StyleOverrides)
        {
            problems.AddRange(directives
                .Where(d => string.Equals(d[0], name, StringComparison.OrdinalIgnoreCase))
                .SelectMany(static d => d.Skip(1))
                .Where(source => !Admitted(name, source))
                .Select(source => $"{name} names {source}: it overrides style-src for {what}"));
        }

        return problems;

        static bool Admitted(string directive, string source) => StyleSourcesBeyondSelf.ContainsKey($"{directive} {source}");
    }

    private static int CountOf(string text, string value)
    {
        int count = 0;
        for (int at = text.IndexOf(value, StringComparison.Ordinal); at >= 0; at = text.IndexOf(value, at + value.Length, StringComparison.Ordinal))
        {
            count++;
        }

        return count;
    }

    /// <summary>
    /// UI.Web booted as in production (the factory's default is Development). A published app serves the
    /// shared UI's static files from its own wwwroot; this one runs from the build output, whose files stay
    /// in their projects behind a manifest that only Development reads unless asked, so it is asked here.
    /// </summary>
    public sealed class ProductionWebHost : WebApplicationFactory<webhost::Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
            => builder.UseEnvironment("Production").UseStaticWebAssets();
    }

    /// <summary>UI.Web booted in Development, as the AppHost runs it for the browser proof.</summary>
    public sealed class DevelopmentWebHost : WebApplicationFactory<webhost::Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder) => builder.UseEnvironment("Development");
    }
}
#endif
