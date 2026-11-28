#if (IncludeUI)
extern alias webhost;

using System.Net;
using Microsoft.AspNetCore.Components.Server.Circuits;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Xunit;

namespace Trellis.ApiTests.Ui;

/// <summary>
/// UI.Web as it runs outside Development, where <c>UseExceptionHandler("/Error")</c> sends every unhandled
/// failure: the error page exists and renders statically (no circuit to fail again), pages carry the
/// circuit-failure bar and the theme switch with its script, and a closing circuit revokes its session.
/// Every response carries the host's security headers, its Content-Security-Policy taking styles from the
/// host's own stylesheets alone (ADR-0021's amendment), and they are the same in every environment: a
/// Development host, the one the browser proof drives, sends the same four on a page and on the dialog's
/// script, which it serves too. Every page carries the reconnect
/// dialog Blazor looks for when a circuit's connection drops, outside the interactive root, and loads the
/// dialog's script, which the host serves. No API behind it: these pages make no call.
/// </summary>
public sealed class WebHostTests(WebHostTests.ProductionWebHost host, WebHostTests.DevelopmentWebHost development)
    : IClassFixture<WebHostTests.ProductionWebHost>, IClassFixture<WebHostTests.DevelopmentWebHost>
{
    private const string ThemeScript = "<script src=\"_content/Trellis.UI.Common/theme.js\"></script>";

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

    [Fact]
    public async Task A_closing_circuit_revokes_its_session()
    {
        await using AsyncServiceScope circuit = host.Services.CreateAsyncScope();

        CircuitHandler revoke = circuit.ServiceProvider.GetServices<CircuitHandler>()
            .Where(static handler => handler.GetType().Name == "RevokeSessionOnCircuitClose")
            .ShouldHaveSingleItem();

        // No session in this circuit: closing it completes without calling anything.
        await revoke.OnCircuitClosedAsync(circuit: null!, TestContext.Current.CancellationToken);
    }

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
