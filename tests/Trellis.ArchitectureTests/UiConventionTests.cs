#if (IncludeUI)
using System.Text.RegularExpressions;
using Shouldly;
using Xunit;

namespace Trellis.ArchitectureTests;

/// <summary>
/// Eight UI rules (.claude/rules/ui.md) held by source scan over the <c>.razor</c>, <c>.cs</c> and <c>.js</c>
/// files under <c>src/Presentation/UI</c>, and two about the browser tests under <c>tests/</c>:
/// <list type="bullet">
/// <item>no endpoint <c>[Authorize]</c>: the web host's cookie names a session and authenticates nobody, and the
/// shared library is render-mode-agnostic (ADR-0015), so a page inherits <c>ProtectedPage</c> and gates by
/// permission with <c>AuthorizeView</c>;</item>
/// <item>only the typed clients talk to the API: nothing in the UI but <c>AddSharedUi</c> builds an
/// <c>HttpClient</c>, no component takes one (or the factory that makes one) from the container, and no
/// page or layout POSTs, which would skip <c>ApiCall</c>'s failure mapping and the fresh
/// <c>Idempotency-Key</c> every logical POST carries;</item>
/// <item>no inline <c>&lt;script&gt;</c>: the host's Content-Security-Policy is <c>script-src 'self'</c>, so a
/// script lives in a file;</item>
/// <item>no style outside a stylesheet: the policy is <c>style-src 'self'</c>, so a <c>style</c> attribute or a
/// <c>&lt;style&gt;</c> element in markup, built in C# or written from a script is refused by the browser, and
/// so are the <c>style</c> attributes <c>&lt;Virtualize&gt;</c> writes until .NET 11;</item>
/// <item>nothing of the session in persisted component state: no file of an <c>Auth/</c>, <c>Authentication/</c> or
/// <c>Services/</c> folder names <c>[PersistentState]</c>, <c>PersistentComponentState</c> or
/// <c>RegisterPersistentService</c>, since that state is written into the page, and into the browser's storage when a
/// circuit is paused;</item>
/// <item>a page starts and ends a session through <c>ISessionHost</c>: no page or layout names
/// <c>TokenAuthenticationStateProvider</c> or <c>ITokenStore</c>, or calls <c>SignInAsync</c>, <c>SignOutAsync</c> or
/// <c>SetTokensAsync</c>, because on the web a session starts with a form post;</item>
/// <item>no persisted state beside a credential: a file that takes a password, a one-time code, recovery codes, an
/// authenticator key or a passkey names none of the three persisted-state words (spec-3 D35);</item>
/// <item>a Razor file of UI.Common that calls a step-up endpoint renders <c>&lt;StepUpGate</c>, so the form asks
/// for a recent sign-in before it is shown (spec-3 D32);</item>
/// <item>no browser test switches the policy off or adds a style element of its own: the proof is of the
/// policy the host sends;</item>
/// <item>no browser test sets a password while it holds the seeded administrator's: a test that fills a
/// new-password field works on an account it registered itself.</item>
/// </list>
/// Each fact has a positive control below it. The UI scans read <c>src/</c> only, so their controls' rows are
/// written out whole, but for the credential scan's, whose forbidden words are assembled from two literals as the
/// spec asks; the browser-test scans read <c>tests/</c>, this file included, so their controls
/// assemble each forbidden word from two literals. A deliberate exception goes on the fact's allowlist,
/// keyed by repository-relative path, with its reason; an entry the scan no longer needs fails it.
/// </summary>
public sealed partial class UiConventionTests
{
    private const string UiDirectory = "src/Presentation/UI";

    /// <summary>UI files that may carry an endpoint <c>[Authorize]</c>. Empty on purpose: the guard is the component's (ADR-0015).</summary>
    private static readonly Dictionary<string, string> EndpointAuthorizeAllowlist = new(StringComparer.Ordinal);

    /// <summary>
    /// UI files that may build or take an <c>HttpClient</c>, or POST from a page or layout, each with its reason.
    /// Only <c>AddSharedUi</c> builds one; everything else reaches the API through a typed client.
    /// </summary>
    private static readonly Dictionary<string, string> RawHttpAllowlist = new(StringComparer.Ordinal)
    {
        [$"{UiDirectory}/Trellis.UI.Common/DependencyInjection.cs"] =
            "AddSharedUi builds the typed clients' HttpClient over the factory-owned handler chain and the bearer handler",
    };

    /// <summary>Razor files that may carry an inline script. Empty on purpose: the Content-Security-Policy refuses one.</summary>
    private static readonly Dictionary<string, string> InlineScriptAllowlist = new(StringComparer.Ordinal);

    /// <summary>UI files that may write a style outside a stylesheet. Empty on purpose: style-src 'self' refuses one.</summary>
    private static readonly Dictionary<string, string> InlineStyleAllowlist = new(StringComparer.Ordinal);

    /// <summary>Test files that may switch the policy off or add a style element. Empty on purpose: the proof is of the policy.</summary>
    private static readonly Dictionary<string, string> PolicyBypassAllowlist = new(StringComparer.Ordinal);

    /// <summary>
    /// Browser-test files that may set a password while they name the seeded administrator's sign-in or credentials.
    /// Empty on purpose: the administrator's password is every other test's way in.
    /// </summary>
    private static readonly Dictionary<string, string> AdministratorPasswordAllowlist = new(StringComparer.Ordinal);

    /// <summary>Session files that may name persisted component state, each with its reason. Empty on purpose.</summary>
    private static readonly Dictionary<string, string> PersistedStateAllowlist = new(StringComparer.Ordinal);

    /// <summary>UI files that may persist component state beside a credential, each with its reason. Empty on purpose.</summary>
    private static readonly Dictionary<string, string> CredentialStateAllowlist = new(StringComparer.Ordinal);

    /// <summary>Razor files that may call a step-up endpoint outside the gate, each with its reason. Empty on purpose.</summary>
    private static readonly Dictionary<string, string> StepUpGateAllowlist = new(StringComparer.Ordinal);

    /// <summary>Pages and layouts that may hold the token pair themselves, each with its reason. Empty on purpose: a page goes through ISessionHost.</summary>
    private static readonly Dictionary<string, string> SessionBypassAllowlist = new(StringComparer.Ordinal);

    private static readonly Lazy<List<SourceFile>> UiFiles = new(() =>
    [
        .. RepositorySource.CSharpFiles(UiDirectory),
        .. RepositorySource.RazorAndCssFiles(UiDirectory).Where(static file => IsRazor(file.RelativePath)),
    ]);

    /// <summary>The UI's script files, comments stripped: theme.js and the reconnect dialog's.</summary>
    private static readonly Lazy<List<SourceFile>> UiScripts = new(() => [.. RepositorySource.FilesUnder(UiDirectory)
        .Where(static file => file.RelativePath.EndsWith(".js", StringComparison.OrdinalIgnoreCase))
        .Select(static file => new SourceFile(file.RelativePath, RepositorySource.StripComments(File.ReadAllText(file.FullPath))))]);

    [Fact]
    public void Pages_are_guarded_in_the_component_never_by_an_endpoint_Authorize()
    {
        List<SourceFile> files = UiFiles.Value;

        files.ShouldNotBeEmpty($"the scan found no .razor or .cs file under {UiDirectory}; is the repository root right?");
        SourceScan.StaleEntries(files, EndpointAuthorizeAllowlist, EndpointAuthorizesIn).ShouldBeEmpty();
        SourceScan.Violations(files, EndpointAuthorizeAllowlist, EndpointAuthorizesIn).ShouldBeEmpty(
            "inherit ProtectedPage and override OnAuthorizedAsync; gate a part of a page with <AuthorizeView Roles=\"permission:…\"> "
            + "(ui.md, ADR-0015). An endpoint [Authorize] would refuse everyone: the web host's cookie names a session, it authenticates nobody");
    }

    /// <summary>
    /// Positive control for the <c>[Authorize]</c> scan: the attribute is found on a page or a class, bare,
    /// with arguments or fully qualified; <c>AuthorizeView</c>, <c>AuthorizeRouteView</c> and
    /// <c>[AllowAnonymous]</c> are not.
    /// </summary>
    [Theory]
    [InlineData("@attribute [Authorize]", true)]
    [InlineData("@attribute [Authorize(Roles = \"permission:invoices.read\")]", true)]
    [InlineData("@attribute [Microsoft.AspNetCore.Authorization.Authorize]", true)]
    [InlineData("[Authorize] public sealed partial class Planted : ComponentBase;", true)]
    [InlineData("<AuthorizeView Roles=\"permission:invoices.write\">", false)]
    [InlineData("<AuthorizeRouteView RouteData=\"routeData\" />", false)]
    [InlineData("@attribute [AllowAnonymous]", false)]
    public void The_scan_flags_an_endpoint_Authorize_and_lets_AuthorizeView_through(string code, bool flagged)
        => EndpointAuthorizesIn(new SourceFile($"{UiDirectory}/Planted.razor", code)).Any().ShouldBe(flagged);

    [Fact]
    public void Only_the_typed_clients_talk_to_the_API()
    {
        List<SourceFile> files = UiFiles.Value;

        files.ShouldNotBeEmpty($"the scan found no .razor or .cs file under {UiDirectory}; is the repository root right?");
        SourceScan.StaleEntries(files, RawHttpAllowlist, RawHttpIn).ShouldBeEmpty();
        SourceScan.Violations(files, RawHttpAllowlist, RawHttpIn).ShouldBeEmpty(
            "call the API through a typed client (IInvoiceApiClient, IAuthApiClient) whose methods go through ApiCall; a new call is a "
            + "method there, which sends a fresh Idempotency-Key per logical POST (ui.md). AddSharedUi builds the clients' HttpClient");
    }

    /// <summary>
    /// Positive control for the raw-HTTP scan: an <c>HttpClient</c> built anywhere in the UI, in each spelling
    /// (the target-typed <c>new(…)</c> the IDE's IDE0090 suggests, an initializer without parentheses), one
    /// a component injects, the factory, and a POST from a page or a layout, are found; the typed client's own
    /// POST, a page calling the typed client and a page injecting one are not.
    /// </summary>
    [Theory]
    [InlineData("Services/Planted.cs", "var client = new HttpClient();", true)]
    [InlineData("Services/Planted.cs", "using var client = new System.Net.Http.HttpClient(handler);", true)]
    [InlineData("Services/Planted.cs", "HttpClient client = new(handler);", true)]
    [InlineData("Services/Planted.cs", "var client = new HttpClient { BaseAddress = uri };", true)]
    [InlineData("Pages/Planted.razor", "@inject HttpClient Http", true)]
    [InlineData("Pages/Planted.razor", "@inject IHttpClientFactory Factory", true)]
    [InlineData("Layout/Planted.cs", "[Inject] private HttpClient Http { get; set; } = default!;", true)]
    [InlineData("Pages/Planted.razor", "await Http.PostAsJsonAsync(\"api/v1/invoices\", _model);", true)]
    [InlineData("Layout/Planted.razor", "await Http.PostAsync(\"api/v1/auth/logout\", content: null);", true)]
    [InlineData("Services/Planted.cs", "=> ApiCall.SendAsync(ct => httpClient.PostAsJsonAsync(\"api/v1/auth/logout\", request, ct), cancellationToken);", false)]
    [InlineData("Pages/Planted.razor", "ApiResult<bool> result = await OrderApi.PayAsync(Id, _order.Version);", false)]
    [InlineData("Pages/Planted.razor", "@inject IInvoiceApiClient InvoiceApi", false)]
    public void The_scan_flags_a_raw_HttpClient_and_a_POST_from_a_page(string path, string code, bool flagged)
        => RawHttpIn(new SourceFile($"{UiDirectory}/Trellis.UI.Common/{path}", code)).Any().ShouldBe(flagged);

    [Fact]
    public void Scripts_live_in_files_never_inline()
    {
        List<SourceFile> pages = [.. UiFiles.Value.Where(static file => IsRazor(file.RelativePath))];

        pages.ShouldNotBeEmpty($"the scan found no .razor file under {UiDirectory}; is the repository root right?");
        SourceScan.StaleEntries(pages, InlineScriptAllowlist, InlineScriptsIn).ShouldBeEmpty();
        SourceScan.Violations(pages, InlineScriptAllowlist, InlineScriptsIn).ShouldBeEmpty(
            "move the script to a file (under wwwroot, or beside its component) and load it with <script src=…>: UI.Web's "
            + "Content-Security-Policy is script-src 'self', which refuses an inline script (ui.md)");
    }

    /// <summary>
    /// Positive control for the inline-script scan: a script element without a <c>src</c>, in any case, is
    /// found; one that loads a file, and <c>&lt;noscript&gt;</c>, are not.
    /// </summary>
    [Theory]
    [InlineData("<script>alert(1)</script>", true)]
    [InlineData("<script type=\"module\">import('./theme.js');</script>", true)]
    [InlineData("<SCRIPT>start()</SCRIPT>", true)]
    [InlineData("<script src=\"_framework/blazor.web.js\"></script>", false)]
    [InlineData("<script defer src=\"js/theme.js\"></script>", false)]
    [InlineData("<noscript>This page needs JavaScript.</noscript>", false)]
    public void The_scan_flags_an_inline_script_and_lets_a_script_file_through(string razor, bool flagged)
        => InlineScriptsIn(new SourceFile($"{UiDirectory}/Planted.razor", razor)).Any().ShouldBe(flagged);

    [Fact]
    public void Styles_live_in_stylesheets_never_inline()
    {
        List<SourceFile> scripts = UiScripts.Value;
        List<SourceFile> files = [.. UiFiles.Value, .. scripts];

        files.ShouldNotBeEmpty($"the scan found no .razor, .cs or .js file under {UiDirectory}; is the repository root right?");
        scripts.ShouldNotBeEmpty($"the scan found no .js file under {UiDirectory}: theme.js and the reconnect dialog's script are missing");
        SourceScan.StaleEntries(files, InlineStyleAllowlist, InlineStylesIn).ShouldBeEmpty();
        SourceScan.Violations(files, InlineStyleAllowlist, InlineStylesIn).ShouldBeEmpty(
            "give the element a class with its rule in app.css, or switch a class or a data attribute from script; a value only script "
            + "can compute is set through the element's style property, which the policy allows. UI.Web's Content-Security-Policy is "
            + "style-src 'self', which refuses a style attribute and a style element (ui.md); Virtualize writes style attributes until .NET 11");
    }

    /// <summary>
    /// Positive control for the inline-style scan, one reader per kind of file: a style attribute (its name in
    /// lower or upper case), a style element, an attribute named style in the page's C# (an @attributes
    /// dictionary) and Virtualize (alone or through QuickGrid) in a page; an attribute named style and markup
    /// carrying one in C#; setAttribute('style'), a style element created and markup carrying a style in a
    /// script, are found; a class, a variable named style, the style property, a data attribute and a class
    /// switched from script are not.
    /// </summary>
    [Theory]
    [InlineData("Pages/Planted.razor", "<p style=\"margin: 0\">x</p>", true)]
    [InlineData("Pages/Planted.razor", "<p STYLE=\"margin: 0\">x</p>", true)]
    [InlineData("Pages/Planted.razor", "<style>.a { }</style>", true)]
    [InlineData("Pages/Planted.razor", "private readonly Dictionary<string, object> _extra = new() { [\"style\"] = \"margin: 0\" };", true)]
    [InlineData("Pages/Planted.razor", "<Virtualize Items=\"_rows\" Context=\"row\">", true)]
    [InlineData("Pages/Planted.razor", "<QuickGrid Items=\"_rows\" Virtualize=\"true\">", true)]
    [InlineData("Pages/Planted.razor", "<p class=\"hint\">x</p>", false)]
    [InlineData("Services/Planted.cs", "builder.AddAttribute(2, \"style\", \"height: 4px\");", true)]
    [InlineData("Services/Planted.cs", "return \"<p style=\\\"margin: 0\\\">x</p>\";", true)]
    [InlineData("Services/Planted.cs", "string style = \"compact\";", false)]
    [InlineData("wwwroot/planted.js", "el.setAttribute(\"style\", \"display: none\");", true)]
    [InlineData("wwwroot/planted.js", "const sheet = document.createElement('style');", true)]
    [InlineData("wwwroot/planted.js", "host.innerHTML = '<p style=\"margin: 0\">x</p>';", true)]
    [InlineData("wwwroot/planted.js", "el.style.display = \"none\";", false)]
    [InlineData("wwwroot/planted.js", "root.dataset.theme = theme;", false)]
    [InlineData("wwwroot/planted.js", "dialog.classList.add(\"open\");", false)]
    public void The_scan_flags_an_inline_style_and_lets_a_class_and_the_style_property_through(string path, string code, bool flagged)
        => InlineStylesIn(new SourceFile($"{UiDirectory}/Trellis.UI.Common/{path}", code)).Any().ShouldBe(flagged);

    [Fact]
    public void Session_state_is_never_persisted_to_the_browser()
    {
        List<SourceFile> files = UiFiles.Value;

        files.Where(static file => IsSessionFile(file.RelativePath)).ShouldNotBeEmpty(
            $"the scan found no .cs or .razor file in an Auth/, Authentication/ or Services/ folder under {UiDirectory}; is the repository root right?");
        SourceScan.StaleEntries(files, PersistedStateAllowlist, PersistedStateIn).ShouldBeEmpty();
        SourceScan.Violations(files, PersistedStateAllowlist, PersistedStateIn).ShouldBeEmpty(
            "a token, a ticket or a session id put in persisted component state is written into the page, and into the browser's "
            + "storage when a circuit is paused; the session lives on the server (ui.md, Session lifetime)");
    }

    /// <summary>
    /// Positive control for the persisted-state scan: the attribute (alone or in a list), the state service and its
    /// registration in a file of a session folder are found; a page's own persisted state and a comment are not.
    /// </summary>
    [Theory]
    [InlineData("Trellis.UI.Web/Authentication/Planted.cs", "[PersistentState] public string? AccessToken { get; set; }", true)]
    [InlineData("Trellis.UI.Common/Auth/Planted.cs", "public Planted(PersistentComponentState state) => _state = state;", true)]
    [InlineData("Trellis.UI.Common/Services/Planted.cs", "services.RegisterPersistentService<SessionTokenStore>(RenderMode.InteractiveServer);", true)]
    [InlineData("Trellis.UI.Web/Authentication/Planted.cs", "[Parameter, PersistentState] public string? Ticket { get; set; }", true)]
    [InlineData("Trellis.UI.Common/Pages/Planted.razor", "[PersistentState] public Invoice? Invoice { get; set; }", false)]
    [InlineData("Trellis.UI.Web/Authentication/Planted.cs", "// persisted on the server", false)]
    public void The_scan_flags_persisted_state_in_a_session_file(string path, string code, bool flagged)
        => PersistedStateIn(new SourceFile($"{UiDirectory}/{path}", code)).Any().ShouldBe(flagged);

    [Fact]
    public void No_page_that_takes_a_credential_persists_state()
    {
        List<SourceFile> files = UiFiles.Value;

        files.Where(static file => TakesACredential(file.Code)).ShouldNotBeEmpty(
            $"the scan found no file under {UiDirectory} that takes a password or a code; is the repository root right?");
        SourceScan.StaleEntries(files, CredentialStateAllowlist, PersistedBesideACredentialIn).ShouldBeEmpty();
        SourceScan.Violations(files, CredentialStateAllowlist, PersistedBesideACredentialIn).ShouldBeEmpty(
            "a page that takes a password, a code, recovery codes or an authenticator key persists nothing: persisted state is "
            + "written into the page, and into the browser's storage when a circuit is paused (spec-3 D35; ui.md)");
    }

    /// <summary>
    /// Positive control for the credential scan, each row read as the scan reads its file (comments stripped): a page
    /// with a password input and the attribute, a component naming recovery codes and the state service, a code field
    /// and the registration are found; the invoice page's own persisted state, and a comment, are not.
    /// </summary>
    [Theory]
    [InlineData("Pages/Planted.razor", "<InputText type=\"pass" + "word\" @bind-Value=\"_model.Password\" />\n@code { [Persistent" + "State] public string? Typed { get; set; } }", true)]
    [InlineData("Auth/Planted.cs", "public IReadOnlyList<string> Recovery" + "Codes { get; set; } = [];\npublic Planted(Persistent" + "ComponentState state) => _state = state;", true)]
    [InlineData("Pages/Planted.razor", "<InputText autocomplete=\"one-time-" + "code\" @bind-Value=\"_model.Code\" />\n@code { [Parameter, Persistent" + "State] public string? Code { get; set; } }", true)]
    [InlineData("Pages/Planted.razor", "<p class=\"secret\">@_setup.Shared" + "Key</p>\n@code { protected override void OnInitialized() => Register" + "PersistentService(); }", true)]
    [InlineData("Pages/Planted.razor", "@code { [Persistent" + "State] public Invoice? Invoice { get; set; } }", false)]
    [InlineData("Pages/Planted.razor", "@* Nothing of this page is [Persistent" + "State]: it takes a password. *@\n<InputText type=\"pass" + "word\" @bind-Value=\"_model.Password\" />", false)]
    public void The_scan_flags_persisted_state_beside_a_credential(string path, string code, bool flagged)
        => PersistedBesideACredentialIn(AsScanned($"{UiDirectory}/Trellis.UI.Common/{path}", code)).Any().ShouldBe(flagged);

    [Fact]
    public void A_page_that_calls_a_step_up_endpoint_sits_in_the_gate()
    {
        List<SourceFile> files = UiFiles.Value;

        // Positive control on the real tree (spec-3 F13): the password page calls its endpoint, inside the gate.
        SourceFile passwordPage = files.SingleOrDefault(static file => file.RelativePath.EndsWith("/Pages/ChangePassword.razor", StringComparison.Ordinal))
            .ShouldNotBeNull($"the scan found no ChangePassword.razor under {UiDirectory}; is the repository root right?");
        StepUpCall().IsMatch(passwordPage.Code).ShouldBeTrue("the password page calls a step-up endpoint, so the scan has something to read");
        StepUpCallsOutsideTheGateIn(passwordPage).ShouldBeEmpty("the password page calls it inside the gate");

        SourceScan.StaleEntries(files, StepUpGateAllowlist, StepUpCallsOutsideTheGateIn).ShouldBeEmpty();
        SourceScan.Violations(files, StepUpGateAllowlist, StepUpCallsOutsideTheGateIn).ShouldBeEmpty(
            "a page that calls an endpoint which needs a recent sign-in puts its form inside <StepUpGate>, and calls the gate's "
            + "RequireAsync() when the API still answers Auth.StepUpRequired (spec-3 D32; ui.md)");
    }

    /// <summary>
    /// Positive control for the gate scan: a page that signs out everywhere, or turns off the factor, with no gate is
    /// found; the same call inside a gate, a page that calls none, and a component outside UI.Common are not.
    /// </summary>
    [Theory]
    [InlineData("Trellis.UI.Common/Pages/Planted.razor", "<button @onclick=\"GoAsync\">Go</button>\n@code { private Task GoAsync() => AccountApi.RevokeSessionsAsync(); }", true)]
    [InlineData("Trellis.UI.Common/Pages/Planted.razor", "@code { private async Task OffAsync() => await AccountApi.DisableTwoFactorAsync(); }", true)]
    [InlineData("Trellis.UI.Common/Pages/Planted.razor", "<StepUpGate Requirement=\"StepUpNeed.RecentSignIn\" ReturnUrl=\"account\"><button @onclick=\"GoAsync\">Go</button></StepUpGate>\n@code { private Task GoAsync() => AccountApi.RevokeSessionsAsync(); }", false)]
    [InlineData("Trellis.UI.Common/Pages/Planted.razor", "@code { private Task LoadAsync() => AccountApi.GetTwoFactorAsync(); }", false)]
    [InlineData("Trellis.UI.Web/Planted.razor", "@code { private Task GoAsync() => AccountApi.RevokeSessionsAsync(); }", false)]
    public void The_scan_flags_a_step_up_call_outside_the_gate(string path, string code, bool flagged)
        => StepUpCallsOutsideTheGateIn(AsScanned($"{UiDirectory}/{path}", code)).Any().ShouldBe(flagged);

    [Fact]
    public void Pages_start_and_end_a_session_through_the_session_host()
    {
        List<SourceFile> files = UiFiles.Value;

        files.Where(static file => IsPageOrLayout(file.RelativePath)).ShouldNotBeEmpty(
            $"the scan found no page or layout under {UiDirectory}; is the repository root right?");
        SourceScan.StaleEntries(files, SessionBypassAllowlist, SessionBypassesIn).ShouldBeEmpty();
        SourceScan.Violations(files, SessionBypassAllowlist, SessionBypassesIn).ShouldBeEmpty(
            "inject ISessionHost: StartSessionAsync after the API issued a pair, EndSessionAsync to sign out. A page never stores "
            + "tokens or navigates after signing in itself: on the web a session starts with a form post, because only an HTTP "
            + "response can write its cookie (ui.md, Session lifetime)");
    }

    /// <summary>
    /// Positive control for the session-host scan: a page or a layout that injects the token provider or the store,
    /// or signs in, signs out or stores a pair itself, is found; a page that injects the session host, and the
    /// provider named outside a page, are not.
    /// </summary>
    [Theory]
    [InlineData("Pages/Planted.razor", "@inject TokenAuthenticationStateProvider AuthState", true)]
    [InlineData("Layout/Planted.razor", "[Inject] private ITokenStore Tokens { get; set; } = default!;", true)]
    [InlineData("Pages/Planted.razor", "await AuthState.SignInAsync(access, refresh);", true)]
    [InlineData("Layout/Planted.razor", "await AuthState.SignOutAsync();", true)]
    [InlineData("Pages/Planted.razor", "await Tokens.SetTokensAsync(access, refresh);", true)]
    [InlineData("Pages/Planted.razor", "@inject ISessionHost Session", false)]
    [InlineData("Auth/Planted.cs", "public Planted(TokenAuthenticationStateProvider authState) => _authState = authState;", false)]
    public void The_scan_flags_a_page_that_keeps_tokens_itself(string path, string code, bool flagged)
        => SessionBypassesIn(new SourceFile($"{UiDirectory}/Trellis.UI.Common/{path}", code)).Any().ShouldBe(flagged);

    [Fact]
    public void No_browser_test_switches_the_policy_off_or_adds_a_style_element()
    {
        List<SourceFile> files = [.. RepositorySource.CSharpFiles("tests")];

        files.ShouldNotBeEmpty("the scan found no .cs file under tests; is the repository root right?");
        SourceScan.StaleEntries(files, PolicyBypassAllowlist, PolicyBypassesIn).ShouldBeEmpty();
        SourceScan.Violations(files, PolicyBypassAllowlist, PolicyBypassesIn).ShouldBeEmpty(
            "a browser test proves the policy the host sends, so it never switches it off (the context option Bypass" + "CSP), adds a "
            + "style element (AddStyleTag" + "Async) or passes a style to a screenshot (its Sty" + "le option): each lets through what the "
            + "policy refuses and hides the refusal the proof step reports (ui.md; ADR-0021's amendment)");
    }

    /// <summary>
    /// Positive control for the browser-test scan: the bypass option, the protocol command behind it sent
    /// through a CDP session, an added style tag and a screenshot's style option in a browser test are found;
    /// a property of that name in another test project, a screenshot without one and an inline style in lower
    /// case (the markup of a page a test serves itself) are not. This file is under tests/, which the scan
    /// reads, so each forbidden word is assembled from two literals.
    /// </summary>
    [Theory]
    [InlineData("tests/Planted.UiTests/Planted.cs", "new() { Bypass" + "CSP = true }", true)]
    [InlineData("tests/Planted.UiTests/Planted.cs", "await cdp.SendAsync(\"Page.setBypass" + "CSP\", args);", true)]
    [InlineData("tests/Planted.UiTests/Planted.cs", "await page.AddStyleTag" + "Async(new() { Content = css });", true)]
    [InlineData("tests/Planted.UiTests/Planted.cs", "new() { Path = file, Sty" + "le = css }", true)]
    [InlineData("tests/Planted.ApiTests/Planted.cs", "var options = new Options { Sty" + "le = name };", false)]
    [InlineData("tests/Planted.UiTests/Planted.cs", "new() { Path = file, FullPage = true }", false)]
    [InlineData("tests/Planted.UiTests/Planted.cs", "<p style=\"margin: 0\">An inline style the policy refuses.</p>", false)]
    public void The_scan_flags_a_browser_test_that_bypasses_the_policy_or_adds_a_style(string path, string code, bool flagged)
        => PolicyBypassesIn(new SourceFile(path, code)).Any().ShouldBe(flagged);

    [Fact]
    public void No_browser_test_sets_a_password_while_it_holds_the_seeded_administrator_s()
    {
        List<SourceFile> files = [.. RepositorySource.CSharpFiles("tests")];

        files.ShouldNotBeEmpty("the scan found no .cs file under tests; is the repository root right?");
        SourceScan.StaleEntries(files, AdministratorPasswordAllowlist, AdministratorWhileSettingAPasswordIn).ShouldBeEmpty();
        SourceScan.Violations(files, AdministratorPasswordAllowlist, AdministratorWhileSettingAPasswordIn).ShouldBeEmpty(
            "a browser test that sets a password works on an account it registered itself: the seeded administrator's password is "
            + "every other test's way in, and a run pointed at a running application would change a real one (tests.md, UiTests)");
    }

    /// <summary>
    /// Positive control for the administrator scan: a browser test that fills a new-password field and signs in as
    /// the administrator, or names the administrator's password, is flagged; one that fills it on an account of its
    /// own, and one that signs in as the administrator with a current-password field only, are not. This file is
    /// under tests/, which the scan reads, so each name is assembled from two literals.
    /// </summary>
    [Theory]
    [InlineData("await page.FillAsync(\"input[autocomplete='new-" + "password']\", next);\nawait Session.SignInAs" + "AdminAsync(page, web);", true)]
    [InlineData("await page.FillAsync(\"input[autocomplete=\\\"new-" + "password\\\"]\", UiTestEnvironment.SeededAdmin" + "Password);", true)]
    [InlineData("await page.FillAsync(\"input[autocomplete='new-" + "password']\", next);\nawait Session.SignInAsync(page, web, email, password);", false)]
    [InlineData("await Session.SignInAs" + "AdminAsync(page, web);\nawait page.FillAsync(\"input[autocomplete='current-password']\", password);", false)]
    public void The_scan_flags_a_test_that_fills_a_new_password_as_the_administrator(string code, bool flagged)
        => AdministratorWhileSettingAPasswordIn(new SourceFile("tests/Planted.UiTests/Planted.cs", code)).Any().ShouldBe(flagged);

    private static bool IsRazor(string path) => path.EndsWith(".razor", StringComparison.OrdinalIgnoreCase);

    /// <summary>A file of a session folder: where the token pair, a ticket or a session id is held or handled.</summary>
    private static bool IsSessionFile(string path)
        => path.Contains("/Auth/", StringComparison.Ordinal)
            || path.Contains("/Authentication/", StringComparison.Ordinal)
            || path.Contains("/Services/", StringComparison.Ordinal);

    private static IEnumerable<int> PersistedStateIn(SourceFile file)
        => IsSessionFile(file.RelativePath) ? PersistedState().Matches(file.Code).Select(static m => m.Index) : [];

    private static IEnumerable<int> SessionBypassesIn(SourceFile file)
        => IsPageOrLayout(file.RelativePath) ? SessionBypass().Matches(file.Code).Select(static m => m.Index) : [];

    /// <summary>A page or a layout: the files that render, which reach the API only through a typed client.</summary>
    private static bool IsPageOrLayout(string path)
        => path.Contains("/Pages/", StringComparison.Ordinal) || path.Contains("/Layout/", StringComparison.Ordinal);

    /// <summary>A row of a positive control, read as the scan reads a file of its kind: comments stripped.</summary>
    private static SourceFile AsScanned(string path, string code)
        => new(path, IsRazor(path) ? RepositorySource.StripMarkupComments(code) : RepositorySource.StripComments(code));

    /// <summary>The words of a file that takes a credential: a password input, a one-time code, recovery codes, an authenticator key, a passkey.</summary>
    private static readonly string[] CredentialWords = ["type=\"password\"", "autocomplete=\"one-time-code\"", "RecoveryCodes", "SharedKey", "IPasskeyBrowser"];

    private static bool TakesACredential(string code) => CredentialWords.Any(word => code.Contains(word, StringComparison.Ordinal));

    /// <summary>In a file that takes a credential, each place it names persisted component state.</summary>
    private static IEnumerable<int> PersistedBesideACredentialIn(SourceFile file)
        => TakesACredential(file.Code) ? PersistedState().Matches(file.Code).Select(static m => m.Index) : [];

    /// <summary>In a Razor file of UI.Common that renders no <c>&lt;StepUpGate</c>, each call of a step-up member.</summary>
    private static IEnumerable<int> StepUpCallsOutsideTheGateIn(SourceFile file)
        => IsRazor(file.RelativePath)
            && file.RelativePath.Contains("/Trellis.UI.Common/", StringComparison.Ordinal)
            && !file.Code.Contains("<StepUpGate", StringComparison.Ordinal)
            ? StepUpCall().Matches(file.Code).Select(static m => m.Index)
            : [];

    private static IEnumerable<int> EndpointAuthorizesIn(SourceFile file) => EndpointAuthorize().Matches(file.Code).Select(static m => m.Index);

    private static IEnumerable<int> RawHttpIn(SourceFile file)
        => NewHttpClient().Matches(file.Code)
            .Concat(InjectedHttpClient().Matches(file.Code))
            .Concat(IsPageOrLayout(file.RelativePath) ? PostCall().Matches(file.Code) : Enumerable.Empty<Match>())
            .Select(static m => m.Index)
            .Order();

    private static IEnumerable<int> InlineScriptsIn(SourceFile file) => InlineScript().Matches(file.Code).Select(static m => m.Index);

    /// <summary>A style outside a stylesheet, read by the pattern of the file's kind; a file of another kind has none.</summary>
    private static IEnumerable<int> InlineStylesIn(SourceFile file)
    {
        Regex? pattern = Path.GetExtension(file.RelativePath).ToUpperInvariant() switch
        {
            ".RAZOR" => RazorInlineStyle(),
            ".CS" => CSharpInlineStyle(),
            ".JS" => ScriptInlineStyle(),
            _ => null,
        };

        return pattern is null ? [] : pattern.Matches(file.Code).Select(static m => m.Index);
    }

    /// <summary>
    /// The bypass option and an added style tag in any test file, and the screenshot's style option in a
    /// browser test (a file under a <c>.UiTests/</c> project). Case-sensitive: the markup of a page a test
    /// serves itself writes a lower-case <c>style=</c>, and its refusal is the point.
    /// </summary>
    private static IEnumerable<int> PolicyBypassesIn(SourceFile file)
        => PolicyBypass().Matches(file.Code)
            .Concat(file.RelativePath.Contains(".UiTests/", StringComparison.Ordinal) ? ScreenshotStyle().Matches(file.Code) : Enumerable.Empty<Match>())
            .Select(static m => m.Index)
            .Order();

    /// <summary>
    /// In a browser test (a file under a <c>.UiTests/</c> project) that names a field for a new password, each place
    /// it names the administrator's sign-in or credentials; nothing in a file that names no such field.
    /// </summary>
    private static IEnumerable<int> AdministratorWhileSettingAPasswordIn(SourceFile file)
        => file.RelativePath.Contains(".UiTests/", StringComparison.Ordinal) && NewPasswordField().IsMatch(file.Code)
            ? Administrator().Matches(file.Code).Select(static m => m.Index)
            : [];

    /// <summary>A field for a new password as a selector names it: <c>autocomplete='new-…'</c> or <c>autocomplete="new-…"</c>, quotes escaped or not.</summary>
    [GeneratedRegex(@"autocomplete=\\?[""']new-[p]assword\\?[""']", RegexOptions.None, matchTimeoutMilliseconds: 1000)]
    private static partial Regex NewPasswordField();

    /// <summary>The administrator's sign-in and credentials. Written so that this file does not match.</summary>
    [GeneratedRegex(@"\b(?:SignInAs[A]dminAsync|SeededAdmin[E]mail|SeededAdmin[P]assword)\b", RegexOptions.None, matchTimeoutMilliseconds: 1000)]
    private static partial Regex Administrator();

    /// <summary><c>[Authorize]</c> or <c>[AuthorizeAttribute]</c>, qualified or not; <c>AuthorizeView</c> is another word.</summary>
    [GeneratedRegex(@"\[\s*(?:global::)?(?:\w+\.)*Authorize(?:Attribute)?\b", RegexOptions.None, matchTimeoutMilliseconds: 1000)]
    private static partial Regex EndpointAuthorize();

    /// <summary>
    /// An <c>HttpClient</c> built here: <c>new HttpClient(…)</c> or <c>new HttpClient { … }</c>, qualified or not,
    /// and the target-typed <c>HttpClient client = new(…)</c>.
    /// </summary>
    [GeneratedRegex(
        @"\bnew\s+(?:global::)?(?:System\.Net\.Http\.)?HttpClient\s*[({]|\bHttpClient\s+\w+\s*=\s*new\s*\(",
        RegexOptions.None, matchTimeoutMilliseconds: 1000)]
    private static partial Regex NewHttpClient();

    /// <summary>
    /// An <c>HttpClient</c> taken from the container by a component (<c>@inject</c>, an <c>[Inject]</c> property),
    /// or <c>IHttpClientFactory</c> named at all: neither carries the base address or the bearer handler.
    /// </summary>
    [GeneratedRegex(
        @"@inject\s+(?:global::)?(?:System\.Net\.Http\.)?HttpClient\b|\[\s*Inject\b[^\]]*\][^;{=]*\bHttpClient\b|\bIHttpClientFactory\b",
        RegexOptions.None, matchTimeoutMilliseconds: 1000)]
    private static partial Regex InjectedHttpClient();

    [GeneratedRegex(@"\.Post(?:AsJson)?Async\s*\(", RegexOptions.None, matchTimeoutMilliseconds: 1000)]
    private static partial Regex PostCall();

    /// <summary>A script element whose start tag carries no <c>src</c> attribute.</summary>
    [GeneratedRegex(@"<script\b(?![^>]*\bsrc\s*=)[^>]*>", RegexOptions.IgnoreCase, matchTimeoutMilliseconds: 1000)]
    private static partial Regex InlineScript();

    /// <summary>
    /// In a page: a <c>style</c> attribute and a style element (each in any case, as HTML reads them), an attribute
    /// named <c>"style"</c> in the page's C# (an <c>@attributes</c> dictionary, <c>AddAttribute</c>),
    /// <c>&lt;Virtualize&gt;</c>, and <c>Virtualize="true"</c> on a grid, which writes the same attributes.
    /// </summary>
    [GeneratedRegex(@"(?i:\bstyle\s*=)|""style""|(?i:<style\b)|<Virtualize\b|\bVirtualize\s*=\s*""?@?\(?true\b", RegexOptions.None, matchTimeoutMilliseconds: 1000)]
    private static partial Regex RazorInlineStyle();

    /// <summary>In C#: an attribute named <c>"style"</c>, a style element in a string, and markup in a string that carries a style attribute.</summary>
    [GeneratedRegex(@"""style""|<style\b|<[a-zA-Z][^<>]*\sstyle\s*=", RegexOptions.None, matchTimeoutMilliseconds: 1000)]
    private static partial Regex CSharpInlineStyle();

    /// <summary>In a script: <c>setAttribute('style', …)</c>, a style element created, and markup in a string that carries a style element or attribute.</summary>
    [GeneratedRegex(
        @"setAttribute\(\s*[""']style[""']|createElement\(\s*[""']style[""']|<style\b|<[a-zA-Z][^<>]*\sstyle\s*=",
        RegexOptions.None, matchTimeoutMilliseconds: 1000)]
    private static partial Regex ScriptInlineStyle();

    /// <summary>
    /// The context option that switches the policy off and the protocol command behind it (<c>Page.setBypass…</c>, sent
    /// through a CDP session), and the page method that adds a style element. Written so that this file does not match.
    /// </summary>
    [GeneratedRegex(@"Bypass[C]SP\b|\bAddStyleTag[A]sync\b", RegexOptions.None, matchTimeoutMilliseconds: 1000)]
    private static partial Regex PolicyBypass();

    /// <summary>The screenshot's style option, a style sheet Playwright adds to the page while it takes the picture.</summary>
    [GeneratedRegex(@"\bSty[l]e\s*=", RegexOptions.None, matchTimeoutMilliseconds: 1000)]
    private static partial Regex ScreenshotStyle();

    /// <summary>
    /// Persisted component state: the <c>[PersistentState]</c> attribute (first in its list or after another,
    /// qualified or not), the <c>PersistentComponentState</c> service and <c>RegisterPersistentService</c>.
    /// </summary>
    [GeneratedRegex(
        @"[\[,]\s*(?:global::)?(?:\w+\.)*PersistentState(?:Attribute)?\b|\bPersistentComponentState\b|\bRegisterPersistentService\b",
        RegexOptions.None, matchTimeoutMilliseconds: 1000)]
    private static partial Regex PersistedState();

    /// <summary>
    /// A call, on something, of a member of <c>IAccountApiClient</c> whose endpoint answers <c>Auth.StepUpRequired</c>:
    /// B's copy of the spec's D16 table. A member added to that table is added here.
    /// </summary>
    [GeneratedRegex(
        @"\.\s*(?:RevokeSessionsAsync|ChangePasswordAsync|SetUpTwoFactorAsync|ConfirmTwoFactorAsync|RegenerateRecoveryCodesAsync|DisableTwoFactorAsync)\s*\(",
        RegexOptions.None, matchTimeoutMilliseconds: 1000)]
    private static partial Regex StepUpCall();

    /// <summary>The token provider or the store named, or a sign-in, a sign-out or a store write called on something.</summary>
    [GeneratedRegex(
        @"\bTokenAuthenticationStateProvider\b|\bITokenStore\b|\.\s*(?:SignInAsync|SignOutAsync|SetTokensAsync)\s*\(",
        RegexOptions.None, matchTimeoutMilliseconds: 1000)]
    private static partial Regex SessionBypass();
}
#endif
