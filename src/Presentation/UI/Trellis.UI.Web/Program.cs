#if (UseSerilog)
using Serilog;
#endif
using Trellis.ServiceDefaults;
using Trellis.UI.Common;
using Trellis.UI.Common.Services;
using Trellis.UI.Web.Authentication;
using Trellis.UI.Web.Components;

var builder = WebApplication.CreateBuilder(args);

#if (UseSerilog)
// Serilog replaces the logger factory below and hands every event on to the ILoggerProviders still
// registered (writeToProviders). Clearing first leaves exactly one: the OpenTelemetry provider that
// AddServiceDefaults adds, so OTLP log export keeps working and the console is not written twice.
builder.Logging.ClearProviders();

#endif
builder.AddServiceDefaults();

#if (UseSerilog)
// Levels come from a "Serilog" section when the host has one: Serilog does not read Logging:LogLevel.
// preserveStaticLogger: the host keeps its own logger instead of replacing the process-wide Log.Logger.
builder.Services.AddSerilog(
    static (services, config) => config
        .ReadFrom.Configuration(services.GetRequiredService<IConfiguration>())
        .Enrich.FromLogContext()
        // Explicit format provider: log output must not vary with the host's locale (CA1305).
        .WriteTo.Console(formatProvider: System.Globalization.CultureInfo.InvariantCulture),
    preserveStaticLogger: true,
    writeToProviders: true);
#endif

builder.Services.AddRazorComponents()
    .AddInteractiveServerComponents();

// The shared UI's services, pointing at the API through service discovery; then the web session: the
// browser holds one cookie that names a session kept in this host with the API's token pair (ADR-0007's
// amendment on the web session). After AddSharedUi on purpose: what the session registers replaces the
// shared defaults.
builder.Services.AddSharedUi(static (_, client) =>
    // Not a hardcoded URL: "https+http://" plus the API's resource name is an Aspire service-discovery reference,
    // resolved to the API's real endpoint at runtime.
    client.BaseAddress = new Uri($"https+http://{ServiceNames.Api}"));
builder.Services.AddWebSession();

// Only the host knows its environment; the shared UI reads the answer (e.g. the seeded-admin hint on /login).
bool isDevelopment = builder.Environment.IsDevelopment();
builder.Services.Configure<UiOptions>(options => options.ShowDevelopmentHints = isDevelopment);

var app = builder.Build();

// Security response headers, the browser-facing counterpart of the API's set (ADR-0021 and its amendment
// of 2026-11-28). Set when the response starts, so every response carries them: pages, static assets, the
// Blazor endpoints, and the error page (the exception handler clears headers before re-executing;
// OnStarting runs after that). The same in every environment: the browser tests drive a Development host,
// and a policy relaxed there would leave the production one unproved in a browser.
// - frame-ancestors 'none' (+ X-Frame-Options for old browsers): no page can be framed (clickjacking).
// - script-src 'self': only the app's own script files run, never an injected inline script. blazor.web.js,
//   theme.js, the reconnect dialog's and the session form's scripts and the dev-time browser-refresh script
//   are same-origin files.
// - style-src 'self': only the app's own stylesheets apply, never an inline <style> or a style attribute.
//   Nothing in the UI writes one, and Blazor's reconnect overlay, which did, is never built: the host
//   carries the element it looks for (Components/Layout/ReconnectModal.razor). A style set from script
//   through an element's style property is not inline and still works. In Development the developer
//   exception page and dotnet watch's overlays lose their inline styles; nothing else does.
// - object-src 'none', base-uri 'self', form-action 'self': no plugins, no <base> hijack, no form posting
//   off-site.
// - Referrer-Policy same-origin: page URLs (which carry ids) never reach another origin. Unlike the API's
//   no-referrer, it keeps the real Origin on the app's own POSTs (no-referrer would send "Origin: null").
const string contentSecurityPolicy =
    "script-src 'self'; style-src 'self'; object-src 'none'; base-uri 'self'; form-action 'self'; frame-ancestors 'none'";
app.Use(static (context, next) =>
{
    context.Response.OnStarting(static state =>
    {
        IHeaderDictionary headers = ((HttpContext)state).Response.Headers;
        headers.ContentSecurityPolicy = contentSecurityPolicy;
        headers.XFrameOptions = "DENY";
        headers.XContentTypeOptions = "nosniff";
        headers["Referrer-Policy"] = "same-origin";
        return Task.CompletedTask;
    }, context);

    return next(context);
});

app.MapDefaultEndpoints();

if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error", createScopeForErrors: true);
    app.UseHsts();
}

app.UseHttpsRedirection();

// A request that names another origin is refused before anything reads a cookie; then the session cookie
// becomes the request's user, which is how a circuit learns its session (Authentication/SessionPipeline.cs).
app.UseSameOrigin();
app.UseWebSession();
app.UseAntiforgery();
app.MapStaticAssets();

// The one request that writes the session cookie (Authentication/SessionEndpoints.cs).
app.MapSessionEndpoints();

app.MapRazorComponents<App>()
    .AddInteractiveServerRenderMode()
    .AddAdditionalAssemblies(typeof(Trellis.UI.Common.DependencyInjection).Assembly);

await app.RunAsync();
