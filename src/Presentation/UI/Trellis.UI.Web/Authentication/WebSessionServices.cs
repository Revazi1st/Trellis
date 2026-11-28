using Microsoft.AspNetCore.Components.Authorization;
using Trellis.UI.Common.Services;

namespace Trellis.UI.Web.Authentication;

internal static class WebSessionServices
{
    /// <summary>
    /// The web session. Call it after AddSharedUi: the ITokenStore, the ISessionHost and the
    /// AuthenticationStateProvider registered here are the ones the host resolves, the last of them
    /// because a circuit gets its user through the provider registered last.
    /// </summary>
    public static IServiceCollection AddWebSession(this IServiceCollection services)
    {
        // ValidateOnStart() is the house form and is kept. Here the pipeline also reads the options while it
        // is built (UseSameOrigin, the store), so a bad value stops Program before the host starts either way.
        services.AddOptions<WebSessionOptions>()
            .BindConfiguration(WebSessionOptions.SectionName)
            .ValidateDataAnnotations()
            .ValidateOnStart();

        // Secure whenever the request is HTTPS. Not Always: the framework then refuses every plain-HTTP
        // request outright, and the hosts speak plain HTTP behind the proxy and in the browser tests.
        services.AddAntiforgery(static options => options.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest);

        services.AddSingleton<WebSessionStore>();
        services.AddSingleton<SessionCookie>();
        services.AddHostedService<SessionSweeper>();

        services.AddScoped<SessionTokenStore>();
        services.AddScoped<ITokenStore>(static sp => sp.GetRequiredService<SessionTokenStore>());
        services.AddScoped<WebSessionHost>();
        services.AddScoped<ISessionHost>(static sp => sp.GetRequiredService<WebSessionHost>());
        services.AddScoped<SessionAuthenticationStateProvider>();
        services.AddScoped<AuthenticationStateProvider>(static sp => sp.GetRequiredService<SessionAuthenticationStateProvider>());

        return services;
    }
}
