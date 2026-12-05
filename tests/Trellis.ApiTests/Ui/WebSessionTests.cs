#if (IncludeUI)
extern alias webhost;

using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Reflection;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Server.Circuits;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Patterns;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;
using Microsoft.JSInterop;
using Microsoft.JSInterop.Infrastructure;
using Shouldly;
using Trellis.Api.Contracts.Auth;
using Trellis.ApiTests.InProcess;
using Trellis.UI.Common.Auth;
using Trellis.UI.Common.Services;
using webhost::Trellis.UI.Web.Authentication;
using Xunit;

namespace Trellis.ApiTests.Ui;

/// <summary>
/// The web session without a browser (ADR-0007's amendment on the web session): UI.Web as in production on
/// <see cref="SessionWebHost"/>, one host per fact so that no fact sees another's sessions, clock or recorded
/// calls. A browser is an <see cref="HttpClient"/> that keeps cookies and follows no redirect; a circuit is a
/// scope of the host whose provider was handed the connection's user, as the framework hands it
/// (<c>CircuitHost.SetCircuitUser</c>). What these facts hold: the one endpoint that writes the cookie and
/// what it refuses, the return address, the page a session is answered with, a circuit's session and its
/// end, one refresh at a time, the same-origin rule, the idle and absolute limits, the bound on one user's
/// sessions, a cookie the host cannot read, the options checked at boot and the log events. No value of a token, a ticket, a session id or a
/// cookie reaches an assertion's message.
/// </summary>
public sealed partial class WebSessionTests
{
    private const string Evil = "https://evil.example";

    /// <summary>
    /// Endpoints that accept a method other than GET, HEAD, OPTIONS or TRACE without the antiforgery
    /// requirement, keyed by route, each with its reason. A row the host no longer needs fails the fact.
    /// </summary>
    private static readonly Dictionary<string, string> AntiforgeryAllowlist = new(StringComparer.Ordinal)
    {
        ["/health"] = "ServiceDefaults' readiness probe: mapped without a method list, it runs the health checks and changes nothing",
        ["/alive"] = "ServiceDefaults' liveness probe: mapped without a method list, it runs the live checks and changes nothing",
    };

    private static readonly HashSet<string> SafeMethods = new(StringComparer.OrdinalIgnoreCase) { "GET", "HEAD", "OPTIONS", "TRACE" };

    /// <summary>How long a fact waits for a refresh it holds or releases: a broken lock fails the fact instead of hanging it.</summary>
    private static readonly TimeSpan HoldLimit = TimeSpan.FromSeconds(10);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Task Within(Task task) => task.WaitAsync(HoldLimit, Ct);

    private static Task<T> Within<T>(Task<T> task) => task.WaitAsync(HoldLimit, Ct);

    // ---- the one endpoint that writes the cookie ----

    [Fact]
    public async Task Every_endpoint_that_changes_state_requires_an_antiforgery_token()
    {
        await using var host = new SessionWebHost();

        List<RouteEndpoint> endpoints = [.. host.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>()];

        endpoints.ShouldNotBeEmpty("the host maps no endpoint: is it booted?");
        endpoints.Where(ChangesState).Select(static endpoint => endpoint.RoutePattern.RawText)
            .Contains(SessionEndpoints.StartPath, StringComparer.Ordinal).ShouldBeTrue("the session's endpoint is among the ones the check reads");
        EndpointsWithoutTheRequirement(endpoints).ShouldBeEmpty(
            "an endpoint that takes a form post, or any method that changes state, carries RequireAntiforgeryTokenAttribute "
            + "(UseAntiforgery validates it; SessionEndpoints shows the shape). A probe that changes nothing goes on the allowlist with its reason");
        StaleAllowlistRows(endpoints).ShouldBeEmpty("an allowlist row names no endpoint that still needs it: remove the row");
    }

    /// <summary>
    /// Positive control for the endpoint check: a POST without the requirement and an endpoint that declares no
    /// method or an empty list (either accepts every one) are flagged; the requirement, a GET, the framework's
    /// hub under <c>/_blazor</c> and an allowlisted probe pass.
    /// </summary>
    [Theory]
    [InlineData("/planted", "POST", false, true)]
    [InlineData("/planted", "POST", true, false)]
    [InlineData("/planted", "GET", false, false)]
    [InlineData("/_blazor/planted", "POST", false, false)]
    [InlineData("/planted", null, false, true)]
    [InlineData("/planted", "", false, true)]
    [InlineData("/health", null, false, false)]
    public void The_endpoint_check_flags_a_post_without_the_requirement(string path, string? method, bool requiresToken, bool flagged)
    {
        List<object> metadata = [];
        if (method is not null)
        {
            string[] listed = method.Length == 0 ? [] : [method];
            metadata.Add(new HttpMethodMetadata(listed));
        }

        if (requiresToken)
        {
            metadata.Add(new RequireAntiforgeryTokenAttribute());
        }

        var endpoint = new RouteEndpoint(static _ => Task.CompletedTask, RoutePatternFactory.Parse(path), 0, new EndpointMetadataCollection(metadata), "planted");

        EndpointsWithoutTheRequirement([endpoint]).Any().ShouldBe(flagged, $"{method ?? "any method"} {path}, requirement: {requiresToken}");
    }

    [Theory]
    [InlineData("no token field")]
    [InlineData("a token from another browser's page")]
    [InlineData("the token with no antiforgery cookie")]
    [InlineData(TokenInAHeader + "a JSON body")]
    [InlineData(TokenInAHeader + "multipart without a boundary")]
    [InlineData(TokenInAHeader + "1100 form fields")]
    public async Task A_session_start_without_a_valid_antiforgery_token_starts_nothing(string post)
    {
        await using var host = new SessionWebHost();
        using HttpClient browser = host.CreateBrowser();
        string token = await AntiforgeryTokenAsync(browser);
        string ticket = host.Sessions.Park(Valid(host), "refresh-1");
        using HttpClient other = host.CreateBrowser();
        if (post == "a token from another browser's page")
        {
            _ = await AntiforgeryTokenAsync(other); // the other browser's own antiforgery cookie; it posts this browser's token
        }

        using HttpResponseMessage refused = post switch
        {
            "no token field" => await PostStartAsync(browser, token: null, ticket, "invoices/42"),
            _ when post.StartsWith(TokenInAHeader, StringComparison.Ordinal) => await PostWithTheTokenInAHeaderAsync(browser, token, post[TokenInAHeader.Length..]),
            _ => await PostStartAsync(other, token, ticket, "invoices/42"),
        };

        refused.StatusCode.ShouldBe(HttpStatusCode.SeeOther, $"{post}: refused as 'start over'");
        LocationOf(refused).ShouldBe("/login", $"{post}: back to sign-in, the address not kept (nothing of the post is read)");
        SetCookiesFor(refused, SessionCookieName).Count.ShouldBe(0, $"{post}: no session cookie");
        host.Sessions.Live.ShouldBeEmpty($"{post}: no session");

        // The refusal read nothing: the same ticket, posted properly, starts the session.
        using HttpResponseMessage started = await PostStartAsync(browser, token, ticket, "invoices/42");
        started.StatusCode.ShouldBe(HttpStatusCode.SeeOther);
        LocationOf(started).ShouldBe("/invoices/42");
        host.Sessions.Live.Count.ShouldBe(1);
    }

    [Theory]
    [InlineData("the token in a header")]
    [InlineData("the token in the form")]
    public async Task A_session_start_whose_body_the_server_will_not_read_starts_nothing(string post)
    {
        await using var host = new SessionWebHost();
        // Every POST body throws at its first read what Kestrel throws for a body over its size limit.
        await using WebApplicationFactory<webhost::Program> refusing = host.WithWebHostBuilder(static builder =>
            builder.ConfigureTestServices(static services => services.AddTransient<IStartupFilter, UnreadableBodyFilter>()));
        using HttpClient browser = refusing.CreateClient(new() { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false, HandleCookies = true });
        string token = await AntiforgeryTokenAsync(browser);
        WebSessionStore sessions = refusing.Services.GetRequiredService<WebSessionStore>();
        string ticket = sessions.Park(Valid(host), "refresh-1");
        bool inAHeader = post == "the token in a header";
        List<KeyValuePair<string, string>> fields = [new(SessionEndpoints.TicketField, ticket)];
        if (!inAHeader)
        {
            fields.Add(new("__RequestVerificationToken", token));
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(SessionEndpoints.StartPath, UriKind.Relative))
        {
            Content = new FormUrlEncodedContent(fields),
        };
        request.Headers.Add("Origin", browser.BaseAddress!.GetLeftPart(UriPartial.Authority));
        if (inAHeader)
        {
            // The framework reads a header token first, so the endpoint is the first to read the body.
            request.Headers.Add("RequestVerificationToken", token);
        }

        using HttpResponseMessage refused = await browser.SendAsync(request, Ct);

        refused.StatusCode.ShouldBe(HttpStatusCode.SeeOther, $"{post}: refused as 'start over', never a 500");
        LocationOf(refused).ShouldBe("/login", $"{post}: back to sign-in, the address not kept (nothing of the post is read)");
        SetCookiesFor(refused, SessionCookieName).Count.ShouldBe(0, $"{post}: no session cookie");
        string body = await refused.Content.ReadAsStringAsync(Ct);
        body.Contains(UnreadableBody.Refusal, StringComparison.OrdinalIgnoreCase).ShouldBeFalse($"{post}: the read's failure is not in the answer");
        body.Contains("Exception", StringComparison.Ordinal).ShouldBeFalse($"{post}: no exception text in the answer");
        sessions.Live.ShouldBeEmpty($"{post}: no session");
        sessions.Start(ticket).ShouldNotBeNull($"{post}: the refusal spent nothing, so the ticket still starts a session");
    }

    [Theory]
    [InlineData("used")]
    [InlineData("61 s old")]
    [InlineData("unknown")]
    [InlineData("field absent")]
    public async Task A_ticket_starts_one_session_and_only_within_a_minute(string ticketIs)
    {
        await using var host = new SessionWebHost();
        using HttpClient browser = host.CreateBrowser();
        string token = await AntiforgeryTokenAsync(browser);
        string? ticket = host.Sessions.Park(Valid(host), "refresh-1");
        List<WebSession> before = [];
        switch (ticketIs)
        {
            case "used":
                using (HttpResponseMessage first = await PostStartAsync(browser, token, ticket, "invoices/42"))
                {
                    first.StatusCode.ShouldBe(HttpStatusCode.SeeOther);
                    SetCookiesFor(first, SessionCookieName).Count.ShouldBe(1, "the first post starts the session");
                }

                before = [.. host.Sessions.Live];
                break;
            case "61 s old":
                host.Clock.Advance(TimeSpan.FromSeconds(61));
                break;
            case "unknown":
                ticket = "a-ticket-nobody-parked";
                break;
            default:
                ticket = null;
                break;
        }

        using HttpResponseMessage refused = await PostStartAsync(browser, token, ticket, "invoices/42");

        refused.StatusCode.ShouldBe(HttpStatusCode.SeeOther, $"a ticket {ticketIs}");
        LocationOf(refused).ShouldBe("/login?returnUrl=invoices%2F42", $"a ticket {ticketIs}: sign in again, the posted address kept");
        SetCookiesFor(refused, SessionCookieName).Count.ShouldBe(0, $"a ticket {ticketIs}: no cookie");
        host.Sessions.Live.ShouldBe(before, $"a ticket {ticketIs}: no new session, and the first post's session is still the only one");
    }

    [Theory]
    [InlineData(null, "/invoices")]
    [InlineData("invoices/new", "/invoices/new")]
    [InlineData("invoices?status=Draft", "/invoices?status=Draft")]
    [InlineData("//evil.example", "/invoices")]
    [InlineData("https://evil.example", "/invoices")]
    [InlineData("/\\evil.example", "/invoices")]
    [InlineData("..%2F..%2Fadmin", "/invoices")]
    [InlineData("javascript:alert(1)", "/invoices")]
    [InlineData("café", "/invoices")]
    public async Task The_return_address_is_followed_only_inside_the_application(string? returnUrl, string location)
    {
        await using var host = new SessionWebHost();
        using HttpClient browser = host.CreateBrowser();
        string token = await AntiforgeryTokenAsync(browser);
        string ticket = host.Sessions.Park(Valid(host), "refresh-1");

        using HttpResponseMessage started = await PostStartAsync(browser, token, ticket, returnUrl);

        started.StatusCode.ShouldBe(HttpStatusCode.SeeOther);
        string? sent = LocationOf(started);
        sent.ShouldBe(location, $"returnUrl {returnUrl ?? "(none)"}");
        sent.ShouldStartWith("/");
        sent.ShouldNotStartWith("//", customMessage: "a rooted path on this host, never another host");
        // TestServer does not check header characters; Kestrel refuses a non-ASCII header value, which is why
        // the endpoint never sends one (the session would start and the answer would be a 500).
        Ascii.IsValid(sent).ShouldBeTrue("the Location is ASCII, as Kestrel requires");
    }

    [Fact]
    public async Task A_sign_in_whose_form_script_the_browser_never_loads_fails_at_the_call_timeout()
    {
        await using var host = new SessionWebHost();
        await using AsyncServiceScope circuit = host.Services.CreateAsyncScope();
        using var browser = new SilentBrowser(callTimeout: TimeSpan.FromMilliseconds(200));
        var sessionHost = new WebSessionHost(
            host.Sessions,
            circuit.ServiceProvider.GetRequiredService<SessionTokenStore>(),
            circuit.ServiceProvider.GetRequiredService<TokenAuthenticationStateProvider>(),
            circuit.ServiceProvider.GetRequiredService<NavigationManager>(),
            browser);

        // No token, as the sign-in page calls it (Login.razor). The browser never answers, as when the connection
        // drops between the API's answer and the import: the call is not sent again after a reconnect.
        Task start = sessionHost.StartSessionAsync(Valid(host), "refresh-1", returnUrl: null, CancellationToken.None);

        await Should.ThrowAsync<TimeoutException>(() => Within(start));
        start.IsFaulted.ShouldBeTrue(
            "the sign-in ends at the runtime's call timeout instead of waiting for good: the fact's own wait ran out first");
        start.Exception?.InnerException.ShouldBeOfType<TimeoutException>(
            "said as a failure, which the page's error boundary shows: a component drops a handler that ends cancelled without a render");
        browser.Calls.ShouldBe(1, "the form's script was asked for once and nothing was posted");
    }

    // ---- the page a session is answered with ----

    [Fact]
    public async Task A_page_asked_for_with_a_live_session_is_left_to_its_circuit_and_is_never_stored()
    {
        await using var host = new SessionWebHost();
        // An access token the UI cannot read counts as expired: a page request that read the pair would rotate it.
        using SignedInBrowser signedIn = await SignedInAsync(host, "opaque-access-token");
        DateTimeOffset lastUsed = signedIn.Session.LastUsedAt;
        host.Clock.Advance(TimeSpan.FromMinutes(1));

        using HttpResponseMessage page = await signedIn.Browser.GetAsync(new Uri("/invoices", UriKind.Relative), Ct);

        page.StatusCode.ShouldBe(HttpStatusCode.OK, "a protected page asked for with a live session");
        page.Headers.Location.ShouldBeNull();
        string html = await page.Content.ReadAsStringAsync(Ct);
        html.Contains("<!--Blazor:", StringComparison.Ordinal).ShouldBeTrue("the page's circuit is started from the response");
        html.Contains("id=\"session-start\"", StringComparison.Ordinal).ShouldBeTrue("the shell carries the session form");
        html.Contains("class=\"page\"", StringComparison.Ordinal).ShouldBeFalse(
            "the layout was rendered into the response: a page asked for with a live session is not prerendered (App.razor)");
        html.Contains("<title>", StringComparison.Ordinal).ShouldBeTrue(
            "a page left to its circuit carries the application's title until the circuit renders the page's own (App.razor)");
        (page.Headers.CacheControl?.NoStore ?? false).ShouldBeTrue("an HTML page answered to a session cookie is never stored");
        host.AuthApi.Refreshes.ShouldBeEmpty("the page request read the pair and rotated it: no HTTP request may (SessionAuthenticationStateProvider)");
        host.Sessions.Live.ShouldBe([signedIn.Session]);
        signedIn.Session.Tokens.ShouldNotBeNull("the session keeps its pair");
        signedIn.Session.LastUsedAt.ShouldBe(lastUsed, "the page request read no token, so it did not count as a use");

        using HttpResponseMessage stylesheet = await signedIn.Browser.GetAsync(new Uri("/_content/Trellis.UI.Common/app.css", UriKind.Relative), Ct);
        stylesheet.StatusCode.ShouldBe(HttpStatusCode.OK);
        (stylesheet.Headers.CacheControl?.NoStore ?? false).ShouldBeFalse("a static file keeps its own caching");
        stylesheet.Headers.Contains("Set-Cookie").ShouldBeFalse("a static file a cache keeps never carries a Set-Cookie");

        // Control: signed out, the page is prerendered and its guard answers a redirect.
        using HttpClient stranger = host.CreateBrowser();
        using HttpResponseMessage signedOut = await stranger.GetAsync(new Uri("/invoices", UriKind.Relative), Ct);
        signedOut.StatusCode.ShouldBe(HttpStatusCode.Redirect);
        (LocationOf(signedOut) ?? string.Empty).ShouldEndWith("login?returnUrl=invoices");
    }

    // ---- a circuit's session ----

    [Fact]
    public async Task A_circuit_takes_its_session_from_the_connection_s_user()
    {
        await using var host = new SessionWebHost();
        WebSession session = Started(host, TestJwt.ExpiringAt(host.Clock.GetUtcNow().AddMinutes(15), subject: "circuit-user", permissions: ["invoices:read"]));
        await using AsyncServiceScope circuit = host.Services.CreateAsyncScope();
        AuthenticationStateProvider provider = circuit.ServiceProvider.GetRequiredService<AuthenticationStateProvider>();
        IHostEnvironmentAuthenticationStateProvider handedTheUser = provider.ShouldBeAssignableTo<IHostEnvironmentAuthenticationStateProvider>(
            "the framework hands a circuit its connection's user only through the registered provider, and only when it is this interface");
        var announced = new Announcements(provider);

        handedTheUser.SetAuthenticationState(StateOf(UserOf(session)));

        announced.Count.ShouldBe(0, "handed its user before anything asked, it announces nothing: nobody holds a state to correct");
        host.AuthApi.Refreshes.ShouldBeEmpty();
        AuthenticationState state = await provider.GetAuthenticationStateAsync();
        (state.User.Identity?.IsAuthenticated ?? false).ShouldBeTrue("the first ask reads the session's pair");
        state.User.FindFirst("sub").ShouldNotBeNull().Value.ShouldBe("circuit-user");
        state.User.IsInRole("invoices:read").ShouldBeTrue("the token's permissions are the state's roles");

        handedTheUser.SetAuthenticationState(StateOf(UserOf(session)));
        announced.Count.ShouldBe(0, "handed the same session again (a reconnect), nothing changes");

        handedTheUser.SetAuthenticationState(StateOf(new ClaimsPrincipal(new ClaimsIdentity())));
        announced.Count.ShouldBe(1, "asked once, then handed a user without the session claim: it lets go and announces once");
        (await provider.GetAuthenticationStateAsync()).User.Identity?.IsAuthenticated.ShouldBe(false);

        handedTheUser.SetAuthenticationState(StateOf(new ClaimsPrincipal(new ClaimsIdentity())));
        announced.Count.ShouldBe(1, "the same user twice: nothing more");

        await using AsyncServiceScope sessionless = host.Services.CreateAsyncScope();
        ITokenStore nothingAttached = sessionless.ServiceProvider.GetRequiredService<ITokenStore>();
        await Should.ThrowAsync<InvalidOperationException>(async () => await nothingAttached.SetTokensAsync("access", "refresh"));
    }

    [Fact]
    public async Task Signing_out_ends_the_session_for_every_circuit_revokes_the_token_and_the_next_page_deletes_the_cookie()
    {
        await using var host = new SessionWebHost();
        using SignedInBrowser signedIn = await SignedInAsync(host, Valid(host), "refresh-1");
        await using AsyncServiceScope first = CircuitOf(host, signedIn.Session);
        // Attached before the second, so it hears of the end first: its throw must not keep the second from hearing.
        await using AsyncServiceScope failing = CircuitOf(host, signedIn.Session);
        await using AsyncServiceScope second = CircuitOf(host, signedIn.Session);
        failing.ServiceProvider.GetRequiredService<AuthenticationStateProvider>().AuthenticationStateChanged +=
            static _ => throw new InvalidOperationException("planted: a circuit that fails to take the end of its session");
        var firstAnnounced = new Announcements(first.ServiceProvider.GetRequiredService<AuthenticationStateProvider>());
        AuthenticationStateProvider secondProvider = second.ServiceProvider.GetRequiredService<AuthenticationStateProvider>();
        var secondAnnounced = new Announcements(secondProvider);

        await first.ServiceProvider.GetRequiredService<TokenAuthenticationStateProvider>().SignOutAsync(Ct);

        host.Sessions.Live.ShouldBeEmpty("signing out in one circuit ends the session");
        secondAnnounced.Count.ShouldBe(1, "every other circuit of the session is told, a failing one before it notwithstanding");
        (await secondProvider.GetAuthenticationStateAsync()).User.Identity?.IsAuthenticated.ShouldBe(false);
        firstAnnounced.Count.ShouldBe(1, "the circuit that signed out announces its own change, once");
        host.AuthApi.Logouts.ShouldBe(["refresh-1"], Case.Sensitive, "the session's refresh token is revoked at the API, once");

        // Before the page request below, which deletes the cookie from the browser.
        using HttpResponseMessage stylesheet = await signedIn.Browser.GetAsync(new Uri("/_content/Trellis.UI.Common/app.css", UriKind.Relative), Ct);
        stylesheet.StatusCode.ShouldBe(HttpStatusCode.OK);
        SetCookiesFor(stylesheet, SessionCookieName).Count.ShouldBe(0,
            "a static file asked for with the cookie of a session that is gone deletes nothing: a cache may keep the file");

        using HttpResponseMessage login = await signedIn.Browser.GetAsync(new Uri("/login", UriKind.Relative), Ct);
        login.StatusCode.ShouldBe(HttpStatusCode.OK);
        List<string> deleted = SetCookiesFor(login, SessionCookieName);
        deleted.Count.ShouldBe(1, "the next page deletes the cookie of the session that is gone");
        ExpiresInThePast(deleted[0]).ShouldBeTrue("the Set-Cookie expires the cookie");
        using HttpResponseMessage page = await signedIn.Browser.GetAsync(new Uri("/invoices", UriKind.Relative), Ct);
        page.StatusCode.ShouldBe(HttpStatusCode.Redirect, "nothing brings the session back");
        (LocationOf(page) ?? string.Empty).ShouldEndWith("login?returnUrl=invoices");
    }

    [Theory]
    [InlineData("idle")]
    [InlineData("while its refresh is in flight")]
    public async Task A_closed_circuit_ends_nothing(string closes)
    {
        await using var host = new SessionWebHost();
        if (closes == "idle")
        {
            WebSession session = Started(host, Valid(host), "refresh-1");
            AsyncServiceScope circuit = CircuitOf(host, session);
            var announced = new Announcements(circuit.ServiceProvider.GetRequiredService<AuthenticationStateProvider>());

            await circuit.DisposeAsync();

            host.Sessions.Live.ShouldBe([session], "a closing circuit ends nothing: the tab may have been reloaded");
            session.Tokens.ShouldNotBeNull().RefreshToken.ShouldBe("refresh-1");
            host.AuthApi.Refreshes.ShouldBeEmpty();
            host.AuthApi.Logouts.ShouldBeEmpty("a closing circuit revokes nothing");
            host.Sessions.End(session, SessionEndReason.Closed).ShouldBeTrue();
            announced.Count.ShouldBe(0, "a later end of the session reaches no disposed circuit");

            using IServiceScope probe = host.Services.CreateScope();
            probe.ServiceProvider.GetServices<CircuitHandler>()
                .Where(static handler => handler.GetType().Assembly == typeof(SessionCookie).Assembly)
                .Select(static handler => handler.GetType().Name)
                .ShouldBeEmpty("UI.Web registers no circuit handler: nothing acts when a circuit closes");
        }
        else
        {
            WebSession session = Started(host, Expired(host), "refresh-1");
            string rotated = TestJwt.ExpiringAt(host.Clock.GetUtcNow().AddMinutes(15));
            Hold hold = host.AuthApi.HoldFirstRefresh(new TokenResponse(rotated, "refresh-2", 900));
            AsyncServiceScope circuit = CircuitOf(host, session);
            Task<string?> rotation = circuit.ServiceProvider.GetRequiredService<TokenAuthenticationStateProvider>().GetValidAccessTokenAsync(Ct).AsTask();
            await Within(hold.Arrived);

            await circuit.DisposeAsync();
            hold.Release();
            await Within(rotation);

            session.Tokens.ShouldNotBeNull().RefreshToken.ShouldBe("refresh-2", "a rotation that outlives its circuit still stores the pair it was issued");
            host.Clock.Advance(TimeSpan.FromMinutes(16));
            await using AsyncServiceScope next = CircuitOf(host, session);
            await next.ServiceProvider.GetRequiredService<TokenAuthenticationStateProvider>().GetValidAccessTokenAsync(Ct);
            host.AuthApi.Refreshes.ShouldBe(["refresh-1", "refresh-2"], Case.Sensitive, "the next refresh presents the rotated token, never the consumed one");
        }
    }

    // ---- one refresh at a time ----

    [Fact]
    public async Task Two_circuits_of_one_session_refresh_once()
    {
        await using var host = new SessionWebHost();
        WebSession session = Started(host, Expired(host), "refresh-1");
        string rotated = TestJwt.ExpiringAt(host.Clock.GetUtcNow().AddMinutes(15));
        Hold hold = host.AuthApi.HoldFirstRefresh(new TokenResponse(rotated, "refresh-2", 900));
        await using AsyncServiceScope first = CircuitOf(host, session);
        await using AsyncServiceScope second = CircuitOf(host, session);

        Task<string?> held = first.ServiceProvider.GetRequiredService<TokenAuthenticationStateProvider>().GetValidAccessTokenAsync(Ct).AsTask();
        await Within(hold.Arrived);
        Task<string?> asking = second.ServiceProvider.GetRequiredService<TokenAuthenticationStateProvider>().GetValidAccessTokenAsync(Ct).AsTask();
        hold.Release();

        string?[] tokens = await Within(Task.WhenAll(held, asking));
        tokens.All(token => token == rotated).ShouldBeTrue("both circuits hand out the rotated access token");
        host.AuthApi.Refreshes.ShouldBe(["refresh-1"], Case.Sensitive, "the session's refresh token is presented once: twice is a replay, and the API revokes every token of the user");
        session.Tokens.ShouldNotBeNull().RefreshToken.ShouldBe("refresh-2");
        (session.Tokens.ShouldNotBeNull().AccessToken == rotated).ShouldBeTrue("the session holds the rotated pair");
    }

    [Fact]
    public async Task A_rotation_that_outlives_its_scope_still_stores_the_pair()
    {
        await using var host = new SessionWebHost();
        WebSession session = Started(host, Expired(host), "refresh-1");
        string rotated = TestJwt.ExpiringAt(host.Clock.GetUtcNow().AddMinutes(15));
        Hold hold = host.AuthApi.HoldFirstRefresh(new TokenResponse(rotated, "refresh-2", 900));
        AsyncServiceScope circuit = CircuitOf(host, session);
        Task<string?> rotation = circuit.ServiceProvider.GetRequiredService<TokenAuthenticationStateProvider>().GetValidAccessTokenAsync(Ct).AsTask();
        await Within(hold.Arrived);

        // The scope ends first (a page request's scope, or a circuit the page left), then the API answers.
        await circuit.DisposeAsync();
        hold.Release();
        await Within(rotation);

        session.Tokens.ShouldNotBeNull().RefreshToken.ShouldBe("refresh-2", "the rotated pair is stored, though its scope has gone");
        await using AsyncServiceScope next = CircuitOf(host, session);
        string? token = await next.ServiceProvider.GetRequiredService<TokenAuthenticationStateProvider>().GetValidAccessTokenAsync(Ct);
        (token == rotated).ShouldBeTrue("the next circuit finds the rotated access token");
        host.AuthApi.Refreshes.ShouldBe(["refresh-1"], Case.Sensitive, "and calls nothing: the consumed token is never presented again");
    }

    [Fact]
    public async Task A_reconnect_without_the_session_cookie_during_a_rotation_keeps_the_rotated_pair_in_the_session()
    {
        await using var host = new SessionWebHost();
        WebSession session = Started(host, Expired(host), "refresh-1");
        string rotated = TestJwt.ExpiringAt(host.Clock.GetUtcNow().AddMinutes(15));
        Hold hold = host.AuthApi.HoldFirstRefresh(new TokenResponse(rotated, "refresh-2", 900));
        await using AsyncServiceScope circuit = CircuitOf(host, session);
        Task<string?> rotation = circuit.ServiceProvider.GetRequiredService<TokenAuthenticationStateProvider>().GetValidAccessTokenAsync(Ct).AsTask();
        await Within(hold.Arrived);

        // A reconnect whose handshake carried no session cookie (cleared in the browser) while the refresh is at the API.
        Reconnect(circuit, new ClaimsPrincipal(new ClaimsIdentity()));
        hold.Release();
        await Within(rotation);

        host.Sessions.Live.ShouldContain(session, "nothing ended the session");
        session.Tokens.ShouldNotBeNull().RefreshToken.ShouldBe("refresh-2",
            "the session whose lock the rotation took stores the pair the API issued: kept, the consumed token would be presented again, and the API revokes every token of the user");
    }

    [Fact]
    public async Task A_reconnect_under_another_session_during_a_rotation_writes_nothing_into_that_session()
    {
        await using var host = new SessionWebHost();
        WebSession session = Started(host, Expired(host), "refresh-1");
        WebSession other = Started(host, Valid(host), "other-refresh");
        string rotated = TestJwt.ExpiringAt(host.Clock.GetUtcNow().AddMinutes(15));
        Hold hold = host.AuthApi.HoldFirstRefresh(new TokenResponse(rotated, "refresh-2", 900));
        await using AsyncServiceScope circuit = CircuitOf(host, session);
        Task<string?> rotation = circuit.ServiceProvider.GetRequiredService<TokenAuthenticationStateProvider>().GetValidAccessTokenAsync(Ct).AsTask();
        await Within(hold.Arrived);

        // A reconnect whose handshake carried the cookie of another live session.
        Reconnect(circuit, UserOf(other));
        hold.Release();
        await Within(rotation);

        other.Tokens.ShouldNotBeNull().RefreshToken.ShouldBe("other-refresh", "a rotation of one session never writes into another");
        session.Tokens.ShouldNotBeNull().RefreshToken.ShouldBe("refresh-2", "it stores into the session whose lock it took");
    }

    [Fact]
    public async Task A_refused_refresh_after_a_reconnect_under_another_session_ends_the_session_it_was_presented_for()
    {
        await using var host = new SessionWebHost();
        WebSession session = Started(host, Expired(host), "refresh-1");
        WebSession other = Started(host, Valid(host), "other-refresh");
        var hold = new Hold();
        host.AuthApi.OnRefresh = async (_, cancellationToken) =>
        {
            await hold.WaitAsync(cancellationToken);
            return ApiResult.Failure<TokenResponse>("rejected", StatusCodes.Status401Unauthorized);
        };
        await using AsyncServiceScope circuit = CircuitOf(host, session);
        Task<string?> rotation = circuit.ServiceProvider.GetRequiredService<TokenAuthenticationStateProvider>().GetValidAccessTokenAsync(Ct).AsTask();
        await Within(hold.Arrived);

        Reconnect(circuit, UserOf(other));
        hold.Release();
        await Within(rotation);

        other.Tokens.ShouldNotBeNull("a refusal of one session's refresh token never ends another session");
        session.Tokens.ShouldBeNull("the session whose refresh token the API refused is over");
        host.Sessions.Live.ShouldBe([other]);
    }

    [Fact]
    public async Task A_rotation_whose_session_ran_out_while_its_scope_moved_to_another_session_stores_nothing()
    {
        await using var host = new SessionWebHost();
        WebSession session = Started(host, Expired(host), "refresh-1");
        WebSession other = Started(host, Valid(host), "other-refresh");
        string rotated = TestJwt.ExpiringAt(host.Clock.GetUtcNow().AddMinutes(15));
        Hold hold = host.AuthApi.HoldFirstRefresh(new TokenResponse(rotated, "refresh-2", 900));
        await using AsyncServiceScope circuit = CircuitOf(host, session);
        Task<string?> rotation = circuit.ServiceProvider.GetRequiredService<TokenAuthenticationStateProvider>().GetValidAccessTokenAsync(Ct).AsTask();
        await Within(hold.Arrived);

        // The session runs out without its lock (as the sweep ends one), then a reconnect hands the circuit the other session.
        host.Sessions.End(session, SessionEndReason.Expired).ShouldBeTrue();
        Reconnect(circuit, UserOf(other));
        hold.Release();

        (await Within(rotation) is null).ShouldBeTrue("a rotation that finishes after its session ended hands out nothing, the other session's token included");
        other.Tokens.ShouldNotBeNull().RefreshToken.ShouldBe("other-refresh", "the pair of a session that ran out is never written into another");
        session.Tokens.ShouldBeNull();
    }

    [Fact]
    public async Task The_end_of_a_session_a_scope_has_just_left_leaves_the_scope_on_the_session_it_moved_to()
    {
        await using var host = new SessionWebHost();
        WebSession session = Started(host, Valid(host), "refresh-1");
        WebSession other = Started(host, Valid(host), "other-refresh");
        await using AsyncServiceScope scope = host.Services.CreateAsyncScope();
        SessionTokenStore store = scope.ServiceProvider.GetRequiredService<SessionTokenStore>();
        // Told before the scope's own listener: it stands for a reconnect under the other session that lands
        // while the end is telling the listeners it took a snapshot of.
        session.Ended += (_, _) => store.Attach(other);
        store.Attach(session).ShouldBeTrue();
        int told = 0;
        store.SessionEnded += (_, _) => Interlocked.Increment(ref told);

        host.Sessions.End(session, SessionEndReason.Replaced).ShouldBeTrue();

        (await store.GetRefreshTokenAsync() == "other-refresh").ShouldBeTrue("the scope keeps the session it moved to");
        Volatile.Read(ref told).ShouldBe(0, "the end of a session the scope no longer holds is not its end: nothing is announced");
    }

    [Theory]
    [InlineData("on the same connection")]
    [InlineData("after a reconnect under another session")]
    public async Task A_sign_out_queued_behind_a_rotation_ends_and_revokes_the_session_it_was_asked_about(string meanwhile)
    {
        await using var host = new SessionWebHost();
        WebSession session = Started(host, Expired(host), "refresh-1");
        WebSession other = Started(host, Valid(host), "other-refresh");
        string rotated = TestJwt.ExpiringAt(host.Clock.GetUtcNow().AddMinutes(15));
        Hold hold = host.AuthApi.HoldFirstRefresh(new TokenResponse(rotated, "refresh-2", 900));
        await using AsyncServiceScope circuit = CircuitOf(host, session);
        TokenAuthenticationStateProvider provider = circuit.ServiceProvider.GetRequiredService<TokenAuthenticationStateProvider>();
        Task<string?> rotation = provider.GetValidAccessTokenAsync(Ct).AsTask();
        await Within(hold.Arrived);

        // Signed out while the refresh is at the API: the sign-out waits at the session's lock.
        Task signOut = provider.SignOutAsync(Ct);
        if (meanwhile == "after a reconnect under another session")
        {
            Reconnect(circuit, UserOf(other));
        }

        hold.Release();
        await Within(Task.WhenAll(rotation, signOut));

        host.Sessions.Live.ShouldBe([other], $"{meanwhile}: the sign-out ends the session it was asked about, and only that one");
        session.Tokens.ShouldBeNull($"{meanwhile}: the session signed out of is over");
        other.Tokens.ShouldNotBeNull().RefreshToken.ShouldBe("other-refresh", $"{meanwhile}: the other session keeps its pair");
        host.AuthApi.Logouts.ShouldBe(["refresh-2"], Case.Sensitive,
            $"{meanwhile}: the token revoked is that session's current one, which the rotation stored while the sign-out waited");
    }

    [Fact]
    public async Task A_lock_attempt_given_up_at_the_gate_leaves_the_flow_unbound()
    {
        await using var host = new SessionWebHost();
        WebSession session = Started(host, Valid(host), "refresh-1");
        WebSession other = Started(host, Valid(host), "other-refresh");
        await using AsyncServiceScope circuit = CircuitOf(host, session);
        SessionTokenStore store = circuit.ServiceProvider.GetRequiredService<SessionTokenStore>();
        using IDisposable holder = await session.Gate.EnterAsync(Ct);
        using var giveUp = new CancellationTokenSource();

        Task<IDisposable> attempt = store.LockAsync(giveUp.Token).AsTask();
        await giveUp.CancelAsync();
        await Should.ThrowAsync<OperationCanceledException>(attempt);

        // The flow that gave up holds no lock, so after a reconnect under another session it acts on that one.
        Reconnect(circuit, UserOf(other));
        (await store.GetRefreshTokenAsync() == "other-refresh").ShouldBeTrue(
            "a read after the attempt was given up comes from the session the scope holds, not the one the attempt named");
        await store.ClearAsync();
        other.Tokens.ShouldBeNull("a sign-out after the attempt was given up ends the session the scope holds");
        session.Tokens.ShouldNotBeNull("and never the session whose gate the attempt did not enter");
    }

    [Fact]
    public async Task A_flow_forked_under_the_lock_is_unbound_once_the_lock_is_left()
    {
        await using var host = new SessionWebHost();
        WebSession session = Started(host, Valid(host), "refresh-1");
        WebSession other = Started(host, Valid(host), "other-refresh");
        await using AsyncServiceScope circuit = CircuitOf(host, session);
        SessionTokenStore store = circuit.ServiceProvider.GetRequiredService<SessionTokenStore>();
        var go = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<string?> late;
        using (await store.LockAsync(Ct))
        {
            // Started under the lock, the flow copies its binding; it reads only once the lock is left.
            late = Task.Run(
                async () =>
                {
                    await go.Task;
                    return await store.GetRefreshTokenAsync();
                },
                Ct);
        }

        Reconnect(circuit, UserOf(other));
        go.SetResult();

        (await Within(late) == "other-refresh").ShouldBeTrue(
            "a flow forked under the lock, reading after the lock was left, reads the session the scope holds now");
    }

    [Fact]
    public async Task A_second_dispose_releases_and_unbinds_nothing_of_a_later_holder()
    {
        await using var host = new SessionWebHost();
        WebSession session = Started(host, Valid(host), "refresh-1");
        WebSession other = Started(host, Valid(host), "other-refresh");
        await using AsyncServiceScope circuit = CircuitOf(host, session);
        SessionTokenStore store = circuit.ServiceProvider.GetRequiredService<SessionTokenStore>();
        IDisposable first = await store.LockAsync(Ct);
        first.Dispose();
        first.Dispose();
        IDisposable second = await Within(store.LockAsync(Ct).AsTask());

        first.Dispose();

        ValueTask<IDisposable> third = session.Gate.EnterAsync(Ct);
        third.IsCompleted.ShouldBeFalse("a stale dispose let a holder in beside the later one");
        Reconnect(circuit, UserOf(other));
        (await store.GetRefreshTokenAsync() == "refresh-1").ShouldBeTrue("the later holder is still bound to the session it locked");
        second.Dispose();
        using IDisposable entered = await Within(third.AsTask());
        (await store.GetRefreshTokenAsync() == "other-refresh").ShouldBeTrue("out of the lock, the flow reads the session the scope holds");
    }

    [Fact]
    public async Task A_lock_entered_with_no_session_stays_bound_to_nothing()
    {
        await using var host = new SessionWebHost();
        WebSession session = Started(host, Valid(host), "refresh-1");
        await using AsyncServiceScope circuit = host.Services.CreateAsyncScope();
        SessionTokenStore store = circuit.ServiceProvider.GetRequiredService<SessionTokenStore>();

        using (await store.LockAsync(Ct))
        {
            // The scope is handed a session only after the lock was taken: what runs under the lock stays on none.
            Reconnect(circuit, UserOf(session));
            (await store.GetRefreshTokenAsync() is null).ShouldBeTrue("bound to no session, a read under the lock finds no pair");
            await store.ClearAsync();
            host.Sessions.Live.ShouldContain(session, "bound to no session, a sign-out under the lock ends nothing");
            await store.SetTokensAsync("planted-access", "planted-refresh");
            session.Tokens.ShouldNotBeNull().RefreshToken.ShouldBe("refresh-1", "bound to no session, a rotated pair is dropped");
        }

        (await store.GetRefreshTokenAsync() == "refresh-1").ShouldBeTrue("out of the lock, the flow reads the session the scope holds");
    }

    // ---- the same-origin rule ----

    [Theory]
    [InlineData("negotiate", Evil, true)]
    [InlineData("negotiate", "https://localhost", false)]
    [InlineData("session start", Evil, true)]
    [InlineData("page", Evil, true)]
    [InlineData("page", "null", true)]
    [InlineData("page", null, false)]
    [InlineData("socket", Evil, true)]
    public async Task A_request_that_names_another_origin_is_refused(string request, string? origin, bool refused)
    {
        await using var host = new SessionWebHost();
        using HttpClient browser = host.CreateBrowser();

        using HttpResponseMessage response = request switch
        {
            "negotiate" => await SendAsync(browser, HttpMethod.Post, "/_blazor/negotiate?negotiateVersion=1", origin),
            "session start" => await PostStartAsync(
                browser, await AntiforgeryTokenAsync(browser), host.Sessions.Park(Valid(host), "refresh-1"), returnUrl: null, origin),
            "page" => await SendAsync(browser, HttpMethod.Get, "/login", origin),
            _ => await SendAsync(browser, HttpMethod.Get, "/_blazor?id=planted", origin, static message =>
            {
                message.Headers.Connection.Add("Upgrade");
                message.Headers.Upgrade.Add(new ProductHeaderValue("websocket"));
                message.Headers.Add("Sec-WebSocket-Version", "13");
                // RFC 6455's own sample nonce, built here and named apart from the header: written out as
                // base64, or passed on the header's own line, it reads to a secret scanner as a key.
                string nonce = Convert.ToBase64String("the sample nonce"u8);
                message.Headers.Add("Sec-WebSocket-Key", nonce);
            }),
        };

        string named = origin ?? "(no Origin)";
        if (refused)
        {
            response.StatusCode.ShouldBe(HttpStatusCode.Forbidden, $"{request} from {named}");
            host.Sessions.Live.ShouldBeEmpty($"{request} from {named}: no session");
        }
        else
        {
            response.StatusCode.ShouldBe(HttpStatusCode.OK, $"{request} from {named}");
        }
    }

    /// <summary>
    /// Positive control for the origin check, for a request to <c>https://app.example.com</c>: its own origin in
    /// any spelling passes, and so does a listed public origin; another host, scheme or port, <c>null</c>, an
    /// empty value, two values and anything that is not an origin are foreign.
    /// </summary>
    [Theory]
    [InlineData("https://app.example.com", false)]
    [InlineData("https://app.example.com:443", false)]
    [InlineData("HTTPS://APP.EXAMPLE.COM", false)]
    [InlineData("https://other.example.com", true)]
    [InlineData("http://app.example.com", true)]
    [InlineData("https://app.example.com:8443", true)]
    [InlineData("null", true)]
    [InlineData("", true)]
    [InlineData("https://app.example.com|https://app.example.com", true)]
    [InlineData("not an origin", true)]
    [InlineData("https://public.example.com", false)]
    public void The_origin_check_passes_the_host_s_own_origin_and_the_listed_ones_only(string origin, bool foreign)
    {
        var named = new StringValues(origin.Split('|'));

        SameOrigin.IsForeign(named, "https", new HostString("app.example.com"), ["https://public.example.com"])
            .ShouldBe(foreign, $"Origin: {origin}");
    }

    // ---- the limits ----

    [Theory]
    [InlineData("idle")]
    [InlineData("absolute")]
    [InlineData("absolute, with a refresh in flight")]
    public async Task A_session_ends_when_idle_or_at_its_absolute_lifetime(string limit)
    {
        await using var host = new SessionWebHost();
        bool inFlight = limit.EndsWith("in flight", StringComparison.Ordinal);
        WebSession session = Started(host, inFlight ? Expired(host) : Valid(host), "refresh-1");
        WebSession? another = inFlight ? null : Started(host, Valid(host), "refresh-2");
        await using AsyncServiceScope circuit = CircuitOf(host, session);
        AuthenticationStateProvider provider = circuit.ServiceProvider.GetRequiredService<AuthenticationStateProvider>();
        var announced = new Announcements(provider);

        if (limit == "idle")
        {
            host.Clock.Advance(TimeSpan.FromHours(168) + TimeSpan.FromSeconds(1));
            host.Sessions.Find(session.Id).ShouldBeNull("a session nobody used for 168 hours has ended");
        }
        else if (limit == "absolute")
        {
            for (int hours = 100; hours <= 700; hours += 100)
            {
                host.Clock.Advance(TimeSpan.FromHours(100));
                host.Sessions.Read(session).ShouldNotBeNull($"read every 100 hours, the session is never idle (hour {hours})");
                host.Sessions.Read(another!).ShouldNotBeNull();
            }

            host.Clock.Advance(TimeSpan.FromHours(20) + TimeSpan.FromSeconds(1));
            host.Sessions.Find(session.Id).ShouldBeNull("a session ends 30 days after it started, however much it was used");
        }
        else
        {
            string rotated = TestJwt.ExpiringAt(host.Clock.GetUtcNow().AddMinutes(15));
            Hold hold = host.AuthApi.HoldFirstRefresh(new TokenResponse(rotated, "refresh-2", 900));
            Task<string?> rotation = circuit.ServiceProvider.GetRequiredService<TokenAuthenticationStateProvider>().GetValidAccessTokenAsync(Ct).AsTask();
            await Within(hold.Arrived);

            host.Clock.Advance(TimeSpan.FromDays(30) + TimeSpan.FromSeconds(1));
            host.Sessions.Sweep().ShouldBe(1, "the sweep ends the session while its refresh is in flight");
            hold.Release();

            (await Within(rotation)).ShouldBeNull("a rotation that finishes after the end hands out nothing");
            session.Tokens.ShouldBeNull("and stores nothing");
        }

        announced.Count.ShouldBe(1, "the circuit attached to the session is told");
        (await provider.GetAuthenticationStateAsync()).User.Identity?.IsAuthenticated.ShouldBe(false);
        if (another is not null)
        {
            host.Sessions.Sweep().ShouldBe(1, "the sweep ends the other session that ran out");
        }

        host.Sessions.Live.ShouldBeEmpty();
        string ticket = host.Sessions.Park(Valid(host), "refresh-3");
        host.Clock.Advance(TimeSpan.FromSeconds(61));
        host.Sessions.Start(ticket).ShouldBeNull("a ticket parked 61 seconds ago starts nothing");

        // A ticket of its own: Start takes a ticket out before it checks its age, so the one above is gone already.
        _ = host.Sessions.Park(Valid(host), "refresh-4");
        host.Sessions.Sweep().ShouldBe(0);
        host.Sessions.Parked.ShouldBe(1, "a sweep keeps a pair parked a moment ago");
        host.Clock.Advance(TimeSpan.FromSeconds(61));
        host.Sessions.Sweep().ShouldBe(0);
        host.Sessions.Parked.ShouldBe(0, "a sweep drops the pair nobody came for within a minute");
    }

    // ---- a new session per sign-in ----

    [Fact]
    public async Task Starting_a_session_mints_a_new_id_and_ends_the_one_the_browser_held()
    {
        await using var host = new SessionWebHost();
        using HttpClient browser = host.CreateBrowser();
        // The token the sign-in page carried before the first sign-in: a page left open in another tab.
        string before = await AntiforgeryTokenAsync(browser);
        using HttpResponseMessage first = await PostStartAsync(browser, before, host.Sessions.Park(Valid(host), "refresh-1"), returnUrl: null);
        first.StatusCode.ShouldBe(HttpStatusCode.SeeOther);
        string firstCookie = CookieValue(first);
        WebSession held = host.Sessions.Live.ShouldHaveSingleItem();
        await using AsyncServiceScope circuit = CircuitOf(host, held);
        AuthenticationStateProvider provider = circuit.ServiceProvider.GetRequiredService<AuthenticationStateProvider>();
        var announced = new Announcements(provider);

        using HttpResponseMessage second = await PostStartAsync(browser, before, host.Sessions.Park(Valid(host), "refresh-2"), returnUrl: null);

        second.StatusCode.ShouldBe(HttpStatusCode.SeeOther);
        LocationOf(second).ShouldBe("/invoices",
            "the token the browser read before it first signed in still starts a session: a token is never bound to a session, "
            + "because the request's user is not authenticated (SessionPipeline.UseWebSession)");
        (CookieValue(second) != firstCookie).ShouldBeTrue("the browser gets a new cookie");
        WebSession current = host.Sessions.Live.ShouldHaveSingleItem("the session the browser held has ended");
        (current.Id != held.Id).ShouldBeTrue("the new session has a new id");
        held.Tokens.ShouldBeNull();
        announced.Count.ShouldBe(1, "a circuit of the session the browser held is told");
        (await provider.GetAuthenticationStateAsync()).User.Identity?.IsAuthenticated.ShouldBe(false);
        host.AuthApi.Logouts.ShouldBe(["refresh-1"], Case.Sensitive, "the replaced session's refresh token is revoked, as a sign-out does");

        using SignedInBrowser other = await SignedInAsync(host, Valid(host), "refresh-3");
        (other.Session.Id != current.Id).ShouldBeTrue("two starts in two browsers have two ids");
    }

    [Fact]
    public async Task Starting_a_session_while_the_held_one_rotates_revokes_the_rotated_token()
    {
        await using var host = new SessionWebHost();
        using HttpClient browser = host.CreateBrowser();
        string token = await AntiforgeryTokenAsync(browser);
        using HttpResponseMessage first = await PostStartAsync(browser, token, host.Sessions.Park(Expired(host), "refresh-1"), returnUrl: null);
        first.StatusCode.ShouldBe(HttpStatusCode.SeeOther);
        WebSession held = host.Sessions.Live.ShouldHaveSingleItem();
        string rotated = TestJwt.ExpiringAt(host.Clock.GetUtcNow().AddMinutes(15));
        Hold hold = host.AuthApi.HoldFirstRefresh(new TokenResponse(rotated, "refresh-2", 900));
        await using AsyncServiceScope circuit = CircuitOf(host, held);
        Task<string?> rotation = circuit.ServiceProvider.GetRequiredService<TokenAuthenticationStateProvider>().GetValidAccessTokenAsync(Ct).AsTask();
        await Within(hold.Arrived);

        // A second sign-in in the same browser while the held session's refresh is at the API. The refresh is
        // released only once the new session has started (event 1401), so the replace has to wait at the held
        // session's lock to revoke the token the rotation stores.
        Task started = host.Events.Next(1401);
        Task<HttpResponseMessage> second = PostStartAsync(browser, token, host.Sessions.Park(Valid(host), "refresh-3"), returnUrl: null);
        await Within(started);
        hold.Release();
        using HttpResponseMessage answered = await Within(second);
        _ = await Within(rotation); // what the rotation hands out is not this fact's subject

        answered.StatusCode.ShouldBe(HttpStatusCode.SeeOther);
        host.AuthApi.Logouts.ShouldBe(["refresh-2"], Case.Sensitive,
            "the replaced session's current token is revoked, the one its rotation stored: revoking the consumed one would leave the rotated one live");
        held.Tokens.ShouldBeNull("the replaced session is over");
        host.Sessions.Live.Count.ShouldBe(1, "the new session is the only one");
    }

    [Fact]
    public async Task A_scope_that_asked_for_a_hand_over_is_not_told_when_its_session_is_replaced()
    {
        await using var host = new SessionWebHost();
        using SignedInBrowser signedIn = await SignedInAsync(host, Valid(host), "refresh-1");
        // A password change hands its new pair over from a signed-in page: the circuit that asks is attached to the
        // session its own form post replaces.
        await using AsyncServiceScope asking = CircuitOf(host, signedIn.Session);
        await using AsyncServiceScope other = CircuitOf(host, signedIn.Session);
        var askingAnnounced = new Announcements(asking.ServiceProvider.GetRequiredService<AuthenticationStateProvider>());
        AuthenticationStateProvider otherProvider = other.ServiceProvider.GetRequiredService<AuthenticationStateProvider>();
        var otherAnnounced = new Announcements(otherProvider);
        var browser = new PostingBrowser();
        var sessionHost = new WebSessionHost(
            host.Sessions,
            asking.ServiceProvider.GetRequiredService<SessionTokenStore>(),
            asking.ServiceProvider.GetRequiredService<TokenAuthenticationStateProvider>(),
            asking.ServiceProvider.GetRequiredService<NavigationManager>(),
            browser);

        // In a browser the form is posted while start runs, and the document leaves before start can answer: the
        // post goes out while the call is still open, as it does there.
        Task starting = sessionHost.StartSessionAsync(Valid(host), "refresh-2", "account/password?changed=1", CancellationToken.None);
        await Within(browser.StartArrived);
        string token = await AntiforgeryTokenAsync(signedIn.Browser);
        using HttpResponseMessage posted = await PostStartAsync(
            signedIn.Browser, token, browser.PostedTicket.ShouldNotBeNull("the session host posted the session form"), browser.PostedReturnUrl);

        starting.IsCompleted.ShouldBeFalse("the form was posted while start was still open, as in a browser that leaves the page");
        posted.StatusCode.ShouldBe(HttpStatusCode.SeeOther, "the browser's form post");
        LocationOf(posted).ShouldBe("/account/password?changed=1");
        signedIn.Session.Tokens.ShouldBeNull("the post replaced the session the asking circuit was attached to");
        askingAnnounced.Count.ShouldBe(0,
            "the circuit that asked stopped following its session before the form was posted: told of the end, its page would go to sign-in while the browser is already on its way to the new session");
        otherAnnounced.Count.ShouldBe(1, "another circuit of the replaced session is told, once");
        ((await otherProvider.GetAuthenticationStateAsync()).User.Identity?.IsAuthenticated ?? false).ShouldBeFalse();

        browser.AnswerStart();
        await Within(starting);
    }

    // ---- a bound per user ----

    [Fact]
    public async Task A_user_holds_at_most_the_configured_number_of_sessions_and_the_least_recently_used_ends_first()
    {
        await using var host = new SessionWebHost(("Session:MaxSessionsPerUser", "2"));
        string userOne = TestJwt.ExpiringAt(host.Clock.GetUtcNow().AddHours(1), subject: "user-1");
        using SignedInBrowser first = await SignedInAsync(host, userOne, "refresh-1");
        host.Clock.Advance(TimeSpan.FromMinutes(1));
        using SignedInBrowser second = await SignedInAsync(host, userOne, "refresh-2");
        await using AsyncServiceScope secondCircuit = CircuitOf(host, second.Session);
        AuthenticationStateProvider secondProvider = secondCircuit.ServiceProvider.GetRequiredService<AuthenticationStateProvider>();
        var secondAnnounced = new Announcements(secondProvider);
        host.Clock.Advance(TimeSpan.FromMinutes(1));
        // The first browser's pair read again after the second started: the second is now the least recently used.
        host.Sessions.Read(first.Session).ShouldNotBeNull("the first session is live and read again");
        using SignedInBrowser otherUser = await SignedInAsync(host, TestJwt.ExpiringAt(host.Clock.GetUtcNow().AddHours(1), subject: "user-2"), "refresh-other");
        host.Clock.Advance(TimeSpan.FromMinutes(1));

        using SignedInBrowser third = await SignedInAsync(host, userOne, "refresh-3");

        host.Sessions.Live.ShouldBe([first.Session, otherUser.Session, third.Session], ignoreOrder: true,
            "a third session of user-1 under a limit of two ends that user's least recently used, the second, and nobody else's");
        second.Session.Tokens.ShouldBeNull("the displaced session forgot its pair");
        secondAnnounced.Count.ShouldBe(1, "a circuit of the displaced session is told, once");
        ((await secondProvider.GetAuthenticationStateAsync()).User.Identity?.IsAuthenticated ?? false).ShouldBeFalse();
        host.AuthApi.Logouts.ShouldBeEmpty("a displaced session's pair is dropped, not revoked: nobody else ever held it, and it runs out at the API");
    }

    /// <summary>
    /// The bound groups sessions by the subject their token names, and a token that names none groups with every
    /// other such token: those sessions count as one user's, so they are bounded together rather than not at all.
    /// </summary>
    [Fact]
    public async Task Sessions_whose_token_names_no_subject_count_as_one_user_s()
    {
        await using var host = new SessionWebHost(("Session:MaxSessionsPerUser", "1"));
        using SignedInBrowser first = await SignedInAsync(host, TestJwt.ExpiringAt(host.Clock.GetUtcNow().AddHours(1), subject: null), "refresh-1");
        first.Session.Subject.ShouldBeNull("the first token names no subject");
        await using AsyncServiceScope firstCircuit = CircuitOf(host, first.Session);
        var firstAnnounced = new Announcements(firstCircuit.ServiceProvider.GetRequiredService<AuthenticationStateProvider>());
        host.Clock.Advance(TimeSpan.FromMinutes(1));

        using SignedInBrowser second = await SignedInAsync(host, TestJwt.ExpiringAt(host.Clock.GetUtcNow().AddHours(1), subject: null), "refresh-2");

        second.Session.Subject.ShouldBeNull("the second token names no subject either");
        host.Sessions.Live.ShouldBe([second.Session],
            "under a limit of one, a second session whose token names no subject ends the first: the two count as one user's");
        first.Session.Tokens.ShouldBeNull("the displaced session forgot its pair");
        firstAnnounced.Count.ShouldBe(1, "a circuit of the displaced session is told, once");
        host.AuthApi.Logouts.ShouldBeEmpty("displaced by the bound, not signed out: its pair is dropped, not revoked");
    }

    [Fact]
    public async Task A_session_the_same_browser_replaces_does_not_count_against_its_user_s_limit()
    {
        await using var host = new SessionWebHost(("Session:MaxSessionsPerUser", "2"));
        string userOne = TestJwt.ExpiringAt(host.Clock.GetUtcNow().AddHours(1), subject: "user-1");
        using SignedInBrowser browserOne = await SignedInAsync(host, userOne, "refresh-1");
        host.Clock.Advance(TimeSpan.FromMinutes(1));
        using SignedInBrowser browserTwo = await SignedInAsync(host, userOne, "refresh-2");
        host.Clock.Advance(TimeSpan.FromMinutes(1));
        // The first browser's session is read last, so the second one is the least recently used.
        host.Sessions.Read(browserOne.Session).ShouldNotBeNull("the first session is live and read again");
        host.Clock.Advance(TimeSpan.FromMinutes(1));
        string token = await AntiforgeryTokenAsync(browserOne.Browser);

        // The first browser starts another session (a sign-in again, or a password change's hand-over).
        using HttpResponseMessage again = await PostStartAsync(browserOne.Browser, token, host.Sessions.Park(userOne, "refresh-3"), returnUrl: null);

        again.StatusCode.ShouldBe(HttpStatusCode.SeeOther, "the browser's second form post");
        WebSession started = host.Sessions.Live.Except([browserOne.Session, browserTwo.Session]).ShouldHaveSingleItem("the post started one session");
        host.Sessions.Live.ShouldBe([browserTwo.Session, started], ignoreOrder: true,
            "the session the browser replaced does not count against the limit: the other browser's session stays");
        host.AuthApi.Logouts.ShouldBe(["refresh-1"], Case.Sensitive, "the replaced session's refresh token is revoked, as part 1's replace does; nothing else is");
    }

    // ---- the options ----

    [Theory]
    [InlineData("Session:IdleTimeoutHours", "0", null, null, "Session:IdleTimeoutHours")]
    [InlineData("Session:AbsoluteLifetimeDays", "366", null, null, "Session:AbsoluteLifetimeDays")]
    [InlineData("Session:CookieName", "bad name", null, null, "Session:CookieName")]
    [InlineData("Session:IdleTimeoutHours", "48", "Session:AbsoluteLifetimeDays", "1", "Session:IdleTimeoutHours")]
    [InlineData("Session:PublicOrigins:0", "app.example.com", null, null, "Session:PublicOrigins")]
    [InlineData("Session:PublicOrigins:0", "https://app.example.com/path", null, null, "Session:PublicOrigins")]
    [InlineData("Session:MaxSessionsPerUser", "0", null, null, "Session:MaxSessionsPerUser")]
    [InlineData("Session:MaxSessionsPerUser", "101", null, null, "Session:MaxSessionsPerUser")]
    public async Task Session_options_out_of_range_stop_the_host_at_boot(string key, string value, string? otherKey, string? otherValue, string named)
    {
        (string, string)[] settings = otherKey is null ? [(key, value)] : [(key, value), (otherKey, otherValue!)];

        Exception thrown = await BootFailure.OfAsync(() => new SessionWebHost(settings));

        OptionsValidationException? refused = BootFailure.Unwrap(thrown).OfType<OptionsValidationException>().FirstOrDefault();
        refused.ShouldNotBeNull($"{key}={value}: the host stops with the options' validation failure, not {thrown.GetType().Name}");
        refused.Message.ShouldContain(named, Case.Sensitive, $"{key}={value}: the failure names what to fix");
    }

    [Fact]
    public async Task A_public_origin_is_accepted()
    {
        await using var host = new SessionWebHost(("Session:PublicOrigins:0", "https://app.example.com"));

        host.Services.GetRequiredService<IOptions<WebSessionOptions>>().Value.PublicOrigins.ShouldBe(["https://app.example.com"]);
        using HttpClient browser = host.CreateBrowser();
        using HttpResponseMessage page = await SendAsync(browser, HttpMethod.Get, "/login", "https://app.example.com");
        page.StatusCode.ShouldBe(HttpStatusCode.OK, "a request that names a listed public origin is this host's");
    }

    // ---- the log events ----

    [Fact]
    public void No_session_event_takes_a_string()
    {
        EventsOf(typeof(SessionLog)).Count.ShouldBe(4, "SessionLog declares the four events docs/deployment.md lists under 14xx");
        EventsTakingMoreThanTheLoggerAndEnums(typeof(SessionLog)).ShouldBeEmpty(
            "a session event takes the logger and enums only: no session id, ticket, token, origin or address is ever written");
    }

    /// <summary>Positive control for the event check: an event that takes a string is flagged, one that takes an enum is not.</summary>
    [Fact]
    public void The_event_check_flags_an_event_that_takes_a_string()
        => EventsTakingMoreThanTheLoggerAndEnums(typeof(PlantedSessionLog)).ShouldBe(["Refused"]);

    // ---- a cookie the host cannot read ----

    [Theory]
    [InlineData("garbage")]
    [InlineData("from a key ring this host has never seen")]
    [InlineData("of a session started on another instance that shares the key ring")]
    public async Task A_cookie_the_host_cannot_read_is_left_alone_and_one_that_names_no_session_is_deleted(string cookie)
    {
        var sharedRing = new EphemeralDataProtectionProvider();
        await using var host = new SessionWebHost { KeyRing = sharedRing };
        await using var otherInstance = new SessionWebHost { KeyRing = sharedRing };
        string value = cookie switch
        {
            "garbage" => "garbage",
            "from a key ring this host has never seen" => new EphemeralDataProtectionProvider().CreateProtector(SessionCookie.Purpose).Protect("some-id"),
            _ => await StartedElsewhereAsync(otherInstance),
        };
        bool readable = cookie.StartsWith("of a session", StringComparison.Ordinal);
        using HttpClient browser = host.CreateClient(new() { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false, HandleCookies = false });

        using HttpResponseMessage page = await SendAsync(browser, HttpMethod.Get, "/invoices", origin: null, request => request.Headers.Add("Cookie", $"{SessionCookieName}={value}"));
        using HttpResponseMessage login = await SendAsync(browser, HttpMethod.Get, "/login", origin: null, request => request.Headers.Add("Cookie", $"{SessionCookieName}={value}"));

        page.StatusCode.ShouldBe(HttpStatusCode.Redirect, $"a cookie {cookie} is no session: the protected page sends the browser to sign-in");
        login.StatusCode.ShouldBe(HttpStatusCode.OK, $"a cookie {cookie}: the sign-in page answers");
        List<string> setCookies = SetCookiesFor(login, SessionCookieName);
        if (readable)
        {
            setCookies.Count.ShouldBe(1, "a cookie this host can read that names no session is deleted with the next page");
            ExpiresInThePast(setCookies[0]).ShouldBeTrue("the Set-Cookie expires the cookie");
        }
        else
        {
            setCookies.Count.ShouldBe(0, $"a cookie {cookie} may not be this host's to delete: it is left alone");
        }
    }

    // ---- helpers the WebHostTests share ----

    internal const string SessionCookieName = "web-session";

    /// <summary>The session form's antiforgery token from the sign-in page; the request also stores the antiforgery cookie in the browser.</summary>
    internal static async Task<string> AntiforgeryTokenAsync(HttpClient browser)
    {
        using HttpResponseMessage page = await browser.GetAsync(new Uri("/login", UriKind.Relative), Ct);
        page.StatusCode.ShouldBe(HttpStatusCode.OK, "GET /login, for the session form's antiforgery token");
        string html = await page.Content.ReadAsStringAsync(Ct);
        Match form = SessionForm().Match(html);
        form.Success.ShouldBeTrue("the sign-in page carries the session form (Authentication/SessionForm.razor)");
        Match token = AntiforgeryField().Match(form.Groups["body"].Value);
        token.Success.ShouldBeTrue("the session form carries an antiforgery token with a value");
        return token.Groups["token"].Value;
    }

    /// <summary>A form post to <c>/session/start</c> with the fields that are not null and an <c>Origin</c>: the browser's own unless one is named.</summary>
    internal static async Task<HttpResponseMessage> PostStartAsync(
        HttpClient browser, string? token, string? ticket, string? returnUrl, string? origin = null)
    {
        List<KeyValuePair<string, string>> fields = [];
        if (token is not null)
        {
            fields.Add(new("__RequestVerificationToken", token));
        }

        if (ticket is not null)
        {
            fields.Add(new(SessionEndpoints.TicketField, ticket));
        }

        if (returnUrl is not null)
        {
            fields.Add(new(SessionEndpoints.ReturnUrlField, returnUrl));
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(SessionEndpoints.StartPath, UriKind.Relative))
        {
            Content = new FormUrlEncodedContent(fields),
        };
        request.Headers.Add("Origin", origin ?? browser.BaseAddress!.GetLeftPart(UriPartial.Authority));
        return await browser.SendAsync(request, Ct);
    }

    private const string TokenInAHeader = "the token in a header, with ";

    /// <summary>
    /// A post to <c>/session/start</c> whose valid antiforgery token is in the <c>RequestVerificationToken</c> header,
    /// which the framework reads before the form, and whose body cannot be read as the form: <paramref name="body"/>.
    /// </summary>
    private static async Task<HttpResponseMessage> PostWithTheTokenInAHeaderAsync(HttpClient browser, string token, string body)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(SessionEndpoints.StartPath, UriKind.Relative));
        switch (body)
        {
            case "a JSON body":
                request.Content = new StringContent("{}", Encoding.UTF8, "application/json");
                break;
            case "multipart without a boundary":
                request.Content = new StringContent("x", Encoding.UTF8);
                request.Content.Headers.ContentType = new MediaTypeHeaderValue("multipart/form-data");
                break;
            default:
                // More fields than the framework's form limit of 1024.
                request.Content = new FormUrlEncodedContent(Enumerable.Range(0, 1100)
                    .Select(static field => new KeyValuePair<string, string>(string.Create(CultureInfo.InvariantCulture, $"field{field}"), "x")));
                break;
        }

        request.Headers.Add("Origin", browser.BaseAddress!.GetLeftPart(UriPartial.Authority));
        request.Headers.Add("RequestVerificationToken", token);
        return await browser.SendAsync(request, Ct);
    }

    /// <summary>The <c>Set-Cookie</c> values of a response for the cookie <paramref name="name"/>.</summary>
    internal static List<string> SetCookiesFor(HttpResponseMessage response, string name)
        => response.Headers.TryGetValues("Set-Cookie", out IEnumerable<string>? values)
            ? [.. values.Where(value => value.StartsWith(name + "=", StringComparison.Ordinal))]
            : [];

    /// <summary>The <c>Location</c> a response sent, as sent (TestServer does not check it, so neither does this).</summary>
    internal static string? LocationOf(HttpResponseMessage response)
        => response.Headers.NonValidated.TryGetValues("Location", out HeaderStringValues values) ? values.ToString() : null;

    // An empty method list is every method to routing, as no metadata is.
    private static bool ChangesState(RouteEndpoint endpoint)
        => endpoint.Metadata.GetMetadata<IHttpMethodMetadata>() is not { HttpMethods.Count: > 0 } methods
           || methods.HttpMethods.Any(static method => !SafeMethods.Contains(method));

    /// <summary>
    /// Every endpoint that has no method metadata or an empty list (it accepts every method) or lists a method
    /// that may change state, carries no antiforgery requirement, is not the framework's hub under
    /// <c>/_blazor</c> and has no allowlist row: as "METHODS route", every method written <c>*</c>.
    /// </summary>
    private static IEnumerable<string> EndpointsWithoutTheRequirement(IEnumerable<RouteEndpoint> endpoints)
        => endpoints
            .Where(ChangesState)
            .Where(static endpoint => endpoint.Metadata.GetMetadata<IAntiforgeryMetadata>() is not { RequiresValidation: true })
            .Where(static endpoint => endpoint.RoutePattern.RawText?.StartsWith("/_blazor", StringComparison.Ordinal) != true)
            .Where(static endpoint => !AntiforgeryAllowlist.ContainsKey(endpoint.RoutePattern.RawText ?? string.Empty))
            .Select(static endpoint => $"{MethodsOf(endpoint)} {endpoint.RoutePattern.RawText}");

    private static string MethodsOf(RouteEndpoint endpoint)
        => endpoint.Metadata.GetMetadata<IHttpMethodMetadata>() is { HttpMethods.Count: > 0 } methods ? string.Join(',', methods.HttpMethods) : "*";

    private static IEnumerable<string> StaleAllowlistRows(List<RouteEndpoint> endpoints)
        => AntiforgeryAllowlist.Keys.Where(route => !endpoints.Exists(endpoint =>
            string.Equals(endpoint.RoutePattern.RawText, route, StringComparison.Ordinal)
            && ChangesState(endpoint)
            && endpoint.Metadata.GetMetadata<IAntiforgeryMetadata>() is not { RequiresValidation: true }));

    private static List<MethodInfo> EventsOf(Type log)
        => [.. log.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)
            .Where(static method => method.IsDefined(typeof(LoggerMessageAttribute), inherit: false))];

    /// <summary>The events of <paramref name="log"/> that take anything but the logger and enums, by name.</summary>
    private static List<string> EventsTakingMoreThanTheLoggerAndEnums(Type log)
        => [.. EventsOf(log)
            .Where(static method => method.GetParameters().Any(static parameter => parameter.ParameterType != typeof(ILogger) && !parameter.ParameterType.IsEnum))
            .Select(static method => method.Name)];

    private static string Valid(SessionWebHost host) => TestJwt.ExpiringAt(host.Clock.GetUtcNow().AddMinutes(15));

    private static string Expired(SessionWebHost host) => TestJwt.ExpiringAt(host.Clock.GetUtcNow().AddMinutes(-1));

    /// <summary>A session started in the store itself, as the endpoint starts one: for facts about the store and its circuits.</summary>
    private static WebSession Started(SessionWebHost host, string access, string refresh = "refresh-1")
        => host.Sessions.Start(host.Sessions.Park(access, refresh)).ShouldNotBeNull("a fresh ticket starts a session");

    /// <summary>A browser that signed in through the form post: its session and its cookie.</summary>
    private static async Task<SignedInBrowser> SignedInAsync(SessionWebHost host, string access, string refresh = "refresh-1")
    {
        HttpClient browser = host.CreateBrowser();
        string token = await AntiforgeryTokenAsync(browser);
        List<WebSession> before = [.. host.Sessions.Live];
        using HttpResponseMessage started = await PostStartAsync(browser, token, host.Sessions.Park(access, refresh), returnUrl: null);
        started.StatusCode.ShouldBe(HttpStatusCode.SeeOther, "the sign-in's form post");
        WebSession session = host.Sessions.Live.Except(before).ShouldHaveSingleItem("the post started one session");
        return new SignedInBrowser(browser, session, CookieValue(started));
    }

    private static async Task<string> StartedElsewhereAsync(SessionWebHost otherInstance)
    {
        using SignedInBrowser signedIn = await SignedInAsync(otherInstance, Valid(otherInstance));
        return signedIn.Cookie;
    }

    /// <summary>The session cookie's value in a response that sets it once.</summary>
    private static string CookieValue(HttpResponseMessage response)
    {
        List<string> cookies = SetCookiesFor(response, SessionCookieName);
        cookies.Count.ShouldBe(1, "the response sets the session cookie once");
        string pair = cookies[0].Split(';', 2)[0];
        return pair[(SessionCookieName.Length + 1)..];
    }

    private static bool ExpiresInThePast(string setCookie)
        => Microsoft.Net.Http.Headers.SetCookieHeaderValue.TryParse(setCookie, out Microsoft.Net.Http.Headers.SetCookieHeaderValue? parsed)
           && parsed.Expires is { } expires && expires < UiHarness.Start;

    /// <summary>The principal UseWebSession builds for a live session: one claim, no authentication type.</summary>
    private static ClaimsPrincipal UserOf(WebSession session) => new(new ClaimsIdentity([new Claim(SessionCookie.ClaimType, session.Id)]));

    private static Task<AuthenticationState> StateOf(ClaimsPrincipal user) => Task.FromResult(new AuthenticationState(user));

    /// <summary>A circuit: a scope whose provider was handed the session's user, as the framework hands it at a circuit's start.</summary>
    private static AsyncServiceScope CircuitOf(SessionWebHost host, WebSession session)
    {
        AsyncServiceScope scope = host.Services.CreateAsyncScope();
        ((IHostEnvironmentAuthenticationStateProvider)scope.ServiceProvider.GetRequiredService<AuthenticationStateProvider>())
            .SetAuthenticationState(StateOf(UserOf(session)));
        return scope;
    }

    /// <summary>A reconnect of a circuit: the framework hands its scope the user of the new connection (<c>ComponentHub.ConnectCircuit</c>).</summary>
    private static void Reconnect(AsyncServiceScope circuit, ClaimsPrincipal user)
        => ((IHostEnvironmentAuthenticationStateProvider)circuit.ServiceProvider.GetRequiredService<AuthenticationStateProvider>())
            .SetAuthenticationState(StateOf(user));

    private static async Task<HttpResponseMessage> SendAsync(
        HttpClient browser, HttpMethod method, string path, string? origin, Action<HttpRequestMessage>? shape = null)
    {
        using var request = new HttpRequestMessage(method, new Uri(path, UriKind.Relative));
        if (origin is not null)
        {
            request.Headers.Add("Origin", origin);
        }

        shape?.Invoke(request);
        return await browser.SendAsync(request, Ct);
    }

    [GeneratedRegex("""<form id="session-start"[^>]*>(?<body>.*?)</form>""", RegexOptions.Singleline, matchTimeoutMilliseconds: 1000)]
    private static partial Regex SessionForm();

    [GeneratedRegex("""name="__RequestVerificationToken" value="(?<token>[^"]+)""", RegexOptions.None, matchTimeoutMilliseconds: 1000)]
    private static partial Regex AntiforgeryField();

    /// <summary>The shape S16's check refuses (an event that takes a string), beside one it accepts.</summary>
    internal static partial class PlantedSessionLog
    {
        [LoggerMessage(EventId = 9401, EventName = "Refused", Level = LogLevel.Information, Message = "Refused {Origin}")]
        public static partial void Refused(ILogger logger, string origin);

        [LoggerMessage(EventId = 9402, EventName = "Ended", Level = LogLevel.Information, Message = "Ended {Reason}")]
        public static partial void Ended(ILogger logger, PlantedReason reason);
    }

    internal enum PlantedReason
    {
        Planted,
    }
}

/// <summary>A browser that signed in: it keeps its cookies; <see cref="Cookie"/> is the session cookie's value, never printed.</summary>
internal sealed class SignedInBrowser(HttpClient browser, WebSession session, string cookie) : IDisposable
{
    public HttpClient Browser { get; } = browser;

    public WebSession Session { get; } = session;

    public string Cookie { get; } = cookie;

    public void Dispose() => Browser.Dispose();
}

/// <summary>Counts a provider's AuthenticationStateChanged notifications from construction on.</summary>
internal sealed class Announcements
{
    private int _count;

    public Announcements(AuthenticationStateProvider provider) => provider.AuthenticationStateChanged += _ => Interlocked.Increment(ref _count);

    public int Count => Volatile.Read(ref _count);
}

/// <summary>Hands every POST a body the server will not read (<see cref="UnreadableBody"/>), ahead of the host's own pipeline.</summary>
internal sealed class UnreadableBodyFilter : IStartupFilter
{
    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
    {
        app.Use(static (HttpContext context, RequestDelegate following) =>
        {
            if (HttpMethods.IsPost(context.Request.Method))
            {
                context.Request.Body = new UnreadableBody();
            }

            return following(context);
        });
        next(app);
    };
}

/// <summary>A request body that throws at its first read what Kestrel throws for a body over its size limit (an IOException).</summary>
internal sealed class UnreadableBody : Stream
{
    /// <summary>The failure's message, which the answer must not carry.</summary>
    public const string Refusal = "Request body too large.";

    public override bool CanRead => true;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Length => throw new NotSupportedException();

    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

    public override void Flush()
    {
        // Nothing is ever written.
    }

    public override int Read(byte[] buffer, int offset, int count) => throw Refused();

    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => throw Refused();

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => throw Refused();

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    private static BadHttpRequestException Refused() => new(Refusal, StatusCodes.Status413PayloadTooLarge);
}

/// <summary>A refresh the API holds until the fact releases it.</summary>
internal sealed class Hold
{
    private readonly TaskCompletionSource _arrived = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Task Arrived => _arrived.Task;

    public void Release() => _released.SetResult();

    internal async Task WaitAsync(CancellationToken cancellationToken)
    {
        _arrived.TrySetResult();
        await _released.Task.WaitAsync(cancellationToken);
    }
}

/// <summary>A browser that never answers a JS call: what a circuit's runtime meets when the connection drops mid-call.</summary>
internal sealed class SilentBrowser : JSRuntime
{
    private int _calls;

    public SilentBrowser(TimeSpan callTimeout) => DefaultAsyncTimeout = callTimeout;

    /// <summary>How many calls were sent to the browser.</summary>
    public int Calls => Volatile.Read(ref _calls);

    protected override void BeginInvokeJS(long taskId, string identifier, string? argsJson, JSCallResultType resultType, long targetInstanceId)
        => Interlocked.Increment(ref _calls);

    protected override void EndInvokeDotNet(DotNetInvocationInfo invocationInfo, in DotNetInvocationResult invocationResult)
    {
    }
}

/// <summary>
/// A browser as a leaving document is: it answers the session form's module import at once, keeps what the
/// module's <c>start</c> was given, says that it arrived and leaves it unanswered, since the form post that
/// <c>start</c> sends takes the document away. The post itself is the fact's to send while the call is still
/// open; <see cref="AnswerStart"/> then lets it return. The values are never printed.
/// </summary>
internal sealed class PostingBrowser : JSRuntime
{
    private readonly TaskCompletionSource _startArrived = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private long _startTaskId;

    /// <summary>The ticket the session host handed the form; null until it did.</summary>
    public string? PostedTicket { get; private set; }

    public string? PostedReturnUrl { get; private set; }

    /// <summary>Completes once <c>start</c> was called, with its arguments kept.</summary>
    public Task StartArrived => _startArrived.Task;

    /// <summary>Answers the open <c>start</c> call, as a browser that stayed on the page would.</summary>
    public void AnswerStart()
        => DotNetDispatcher.EndInvokeJS(this, string.Create(CultureInfo.InvariantCulture, $"[{Interlocked.Read(ref _startTaskId)},true,null]"));

    protected override void BeginInvokeJS(long taskId, string identifier, string? argsJson, JSCallResultType resultType, long targetInstanceId)
    {
        if (string.Equals(identifier, "start", StringComparison.Ordinal))
        {
            using JsonDocument arguments = JsonDocument.Parse(argsJson ?? "[]");
            PostedTicket = arguments.RootElement[0].GetString();
            PostedReturnUrl = arguments.RootElement[1].GetString();
            Interlocked.Exchange(ref _startTaskId, taskId);
            _startArrived.TrySetResult();
            return;
        }

        // The import answers a module (a JS object reference).
        DotNetDispatcher.EndInvokeJS(this, string.Create(CultureInfo.InvariantCulture, $$"""[{{taskId}},true,{"__jsObjectId":1}]"""));
    }

    protected override void EndInvokeDotNet(DotNetInvocationInfo invocationInfo, in DotNetInvocationResult invocationResult)
    {
    }
}

/// <summary>UI.Web as in production, over https://localhost, with a manual clock and an API that only records.</summary>
internal sealed class SessionWebHost(params (string Key, string Value)[] settings) : WebApplicationFactory<webhost::Program>
{
    public ManualClock Clock { get; } = new(UiHarness.Start);

    public RecordingAuthApi AuthApi { get; } = new();

    /// <summary>Tells a fact when the host logs an event (a session started, say), to order a race without a clock.</summary>
    public SessionEvents Events { get; } = new();

    /// <summary>
    /// The host's Data Protection key ring, a fresh one unless a fact hands two hosts the same (two instances
    /// that share a ring). The facts' cookies then never rest on the machine's profile directory; the hosts
    /// still open the ring there at start, as every host the suite boots does, so this frees the facts from
    /// that directory, not the run.
    /// </summary>
    public IDataProtectionProvider KeyRing { get; init; } = new EphemeralDataProtectionProvider();

    public WebSessionStore Sessions => Services.GetRequiredService<WebSessionStore>();

    /// <summary>A browser: it keeps cookies and follows no redirect, so a fact reads each answer.</summary>
    public HttpClient CreateBrowser()
        => CreateClient(new() { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false, HandleCookies = true });

    /// <summary>As <c>WebHostTests.ProductionWebHost</c> boots it, with the clock and the API swapped and the fact's settings applied.</summary>
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Production").UseStaticWebAssets();
        foreach ((string key, string value) in settings)
        {
            builder.UseSetting(key, value);
        }

        builder.ConfigureTestServices(services =>
        {
            services.AddSingleton<TimeProvider>(Clock);
            services.AddScoped<IAuthApiClient>(_ => AuthApi);
            services.AddSingleton<ILoggerProvider>(Events);
            services.AddSingleton(KeyRing);
            // The facts call Sweep() themselves: the minute sweep would run on the machine's timer, between a
            // fact's clock move and its own sweep.
            foreach (ServiceDescriptor sweeper in services.Where(static descriptor => descriptor.ImplementationType == typeof(SessionSweeper)).ToList())
            {
                services.Remove(sweeper);
            }
        });
    }
}

/// <summary>Completes a task the next time the host logs an event with a given id; reads nothing else of the line.</summary>
internal sealed class SessionEvents : ILoggerProvider
{
    private readonly ConcurrentDictionary<int, TaskCompletionSource> _waiting = new();

    /// <summary>A task that completes when the event is logged next.</summary>
    public Task Next(int eventId)
        => _waiting.GetOrAdd(eventId, static _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).Task;

    public ILogger CreateLogger(string categoryName) => new Listener(this);

    public void Dispose()
    {
    }

    private sealed class Listener(SessionEvents owner) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (owner._waiting.TryRemove(eventId.Id, out TaskCompletionSource? waiting))
            {
                waiting.TrySetResult();
            }
        }
    }
}

/// <summary>Stands in for the API's auth endpoints: records refreshes and logouts, answers a refresh as told.</summary>
internal sealed class RecordingAuthApi : IAuthApiClient
{
    public ConcurrentQueue<string> Refreshes { get; } = new();

    public ConcurrentQueue<string> Logouts { get; } = new();

    /// <summary>Answers a refresh; 401 unless a fact says otherwise.</summary>
    public Func<RefreshRequest, CancellationToken, Task<ApiResult<TokenResponse>>> OnRefresh { get; set; }
        = static (_, _) => Task.FromResult(ApiResult.Failure<TokenResponse>("rejected", StatusCodes.Status401Unauthorized));

    /// <summary>The first refresh waits for the fact's release and answers <paramref name="rotated"/>; any later one is refused.</summary>
    public Hold HoldFirstRefresh(TokenResponse rotated)
    {
        var hold = new Hold();
        int calls = 0;
        OnRefresh = async (_, cancellationToken) =>
        {
            if (Interlocked.Increment(ref calls) > 1)
            {
                return ApiResult.Failure<TokenResponse>("rejected", StatusCodes.Status401Unauthorized);
            }

            await hold.WaitAsync(cancellationToken);
            return ApiResult.Success(rotated);
        };
        return hold;
    }

    public Task<ApiResult<TokenResponse>> LoginAsync(LoginRequest request, CancellationToken cancellationToken = default)
        => throw new NotSupportedException("No web session fact signs in at the API: a session starts from a parked pair.");

    public async Task<ApiResult<TokenResponse>> RefreshAsync(RefreshRequest request, CancellationToken cancellationToken = default)
    {
        Refreshes.Enqueue(request.RefreshToken);
        return await OnRefresh(request, cancellationToken);
    }

    public Task<ApiResult<Guid>> RegisterAsync(RegisterRequest request, CancellationToken cancellationToken = default)
        => throw new NotSupportedException("No web session fact registers an account.");

    public Task<ApiResult<bool>> LogoutAsync(LogoutRequest request, CancellationToken cancellationToken = default)
    {
        Logouts.Enqueue(request.RefreshToken);
        return Task.FromResult(ApiResult.Success(true));
    }
}
#endif
