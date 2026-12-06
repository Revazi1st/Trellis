using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Trellis.UI.Common.Auth;
using Trellis.UI.Common.Services;

namespace Trellis.UI.Common;

public static class DependencyInjection
{
    /// <summary>Named handler chain: pooled sockets + whatever ServiceDefaults layers on (resilience).</summary>
    private const string ApiClientName = "trellis-api";

    /// <summary>
    /// How long a page waits for the API before it shows the service-unavailable sentence. Shorter than
    /// the host's standard resilience handler (30 s total request timeout, 30 s circuit-breaker sampling
    /// window), which would otherwise hold a user for 30 s on a dead API; the handler's own 10 s attempt
    /// timeout and circuit still act inside it. The host's <c>configureApiClient</c> may set another value.
    /// </summary>
    public static readonly TimeSpan ApiTimeout = TimeSpan.FromSeconds(15);

    /// <summary>
    /// Registers the shared UI service layer (typed API clients, bearer handler, auth state, notifications).
    /// The host supplies <paramref name="configureApiClient"/> (base address — e.g. service discovery)
    /// and must register its own <see cref="ITokenStore"/> for the platform; it may register its own
    /// <see cref="ISessionHost"/>, before or after this call.
    /// </summary>
    // Deliberately not named after the project: the template substitutes the project name into
    // identifiers, and a name containing a dot (e.g. "Acme.Shop") would emit invalid C#.
    public static IServiceCollection AddSharedUi(
        this IServiceCollection services,
        Action<IServiceProvider, HttpClient> configureApiClient)
    {
        services.AddHttpClient(ApiClientName);

        // The clock for token expiry, the refresh hold-off, notifications and a Retry-After date. A host
        // (or a test) that registers its own TimeProvider first keeps it.
        services.TryAddSingleton(TimeProvider.System);

        // Deliberately NOT AddHttpClient<T>(...).AddHttpMessageHandler<BearerTokenHandler>():
        // IHttpClientFactory builds and caches handler chains in its own DI scope, so a handler
        // that depends on the *scoped* token state would get a different instance than the Blazor
        // circuit's — the token would never be attached and every call would 401. Building the
        // chain here means BearerTokenHandler sees the caller's (circuit's) token source.
        // The auth client stays bearer-free: its endpoints are anonymous, and the bearer chain's
        // token source needs IAuthApiClient to refresh — attaching it here would be a DI cycle.
        // Both take the registered clock too: a Retry-After date is a wait measured from its now.
        services.AddScoped<IInvoiceApiClient>(sp => new InvoiceApiClient(
            CreateApiClient(sp, configureApiClient, withBearer: true), sp.GetRequiredService<TimeProvider>()));
        services.AddScoped<IOutboxApiClient>(sp => new OutboxApiClient(
            CreateApiClient(sp, configureApiClient, withBearer: true), sp.GetRequiredService<TimeProvider>()));
        services.AddScoped<IAuthApiClient>(sp => new AuthApiClient(
            CreateApiClient(sp, configureApiClient, withBearer: false), sp.GetRequiredService<TimeProvider>()));

        // The account client carries the bearer: its endpoint acts on the signed-in caller. No cycle: the
        // token source refreshes through the bearer-free auth client above.
        services.AddScoped<IAccountApiClient>(sp => new AccountApiClient(
            CreateApiClient(sp, configureApiClient, withBearer: true), sp.GetRequiredService<TimeProvider>()));

        services.AddScoped<INotificationService, NotificationService>();

        // What "start a session" and "end it" mean is the host's to say (ISessionHost). A host that has
        // registered its own keeps it; every other gets the one that stores the pair and navigates in place.
        services.TryAddScoped<ISessionHost, InProcessSessionHost>();

        services.AddAuthorizationCore();
        services.AddScoped<TokenAuthenticationStateProvider>();
        services.AddScoped<AuthenticationStateProvider>(static sp => sp.GetRequiredService<TokenAuthenticationStateProvider>());
        services.AddScoped<IAccessTokenSource>(static sp => sp.GetRequiredService<TokenAuthenticationStateProvider>());
        services.AddCascadingAuthenticationState();

        return services;
    }

    private static HttpClient CreateApiClient(
        IServiceProvider sp,
        Action<IServiceProvider, HttpClient> configure,
        bool withBearer)
    {
        // The primary chain stays factory-owned (socket pooling, resilience) — hence disposeHandler: false.
        HttpMessageHandler primary = sp.GetRequiredService<IHttpMessageHandlerFactory>().CreateHandler(ApiClientName);
        HttpMessageHandler top = withBearer
            ? new BearerTokenHandler(sp.GetRequiredService<IAccessTokenSource>()) { InnerHandler = primary }
            : primary;

        HttpClient client = new(top, disposeHandler: false) { Timeout = ApiTimeout };
        configure(sp, client);
        return client;
    }
}
