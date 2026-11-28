using System.Security.Claims;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;

namespace Trellis.UI.Web.Authentication;

/// <summary>The same-origin rule (docs/threat-model.md): this host answers no request that names another origin.</summary>
internal static class SameOrigin
{
    /// <summary>
    /// True when the request names an origin that is neither its own (scheme, host and port as the request
    /// arrived, forwarded scheme included) nor one of <paramref name="publicOrigins"/>. No Origin header
    /// is not foreign: a browser sends one on every request another origin can make that matters here (a
    /// form post, a fetch, a WebSocket handshake), and a client that is not a browser carries no cookie.
    /// "null", two values and anything that is not an origin are foreign.
    /// </summary>
    public static bool IsForeign(StringValues origin, string scheme, HostString host, IReadOnlyList<string> publicOrigins)
    {
        if (origin.Count == 0)
        {
            return false;
        }

        if (origin.Count > 1 || !TryParse(origin.ToString(), out (string Scheme, string Host, int Port) named))
        {
            return true;
        }

        if (TryParse($"{scheme}://{host.Value}", out (string Scheme, string Host, int Port) own) && named == own)
        {
            return false;
        }

        foreach (string known in publicOrigins)
        {
            if (TryParse(known, out (string Scheme, string Host, int Port) allowed) && named == allowed)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>True for <c>http(s)://host[:port]</c> with nothing after: what the options accept.</summary>
    public static bool IsAnOrigin(string? value) => TryParse(value, out _);

    private static bool TryParse(string? value, out (string Scheme, string Host, int Port) origin)
    {
        origin = default;
        if (string.IsNullOrEmpty(value)
            || value.EndsWith('/')
            || !Uri.TryCreate(value, UriKind.Absolute, out Uri? uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
            || uri.AbsolutePath != "/"
            || uri.Query.Length > 0
            || uri.Fragment.Length > 0
            || uri.UserInfo.Length > 0)
        {
            return false;
        }

        origin = (uri.Scheme, uri.IdnHost.ToLowerInvariant(), uri.Port);
        return true;
    }
}

internal static class SessionPipeline
{
    /// <summary>Refuses, with 403 and before anything reads a cookie, a request that names another origin.</summary>
    public static IApplicationBuilder UseSameOrigin(this IApplicationBuilder app)
    {
        IReadOnlyList<string> publicOrigins = app.ApplicationServices.GetRequiredService<IOptions<WebSessionOptions>>().Value.PublicOrigins;
        ILogger logger = app.ApplicationServices.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(SameOrigin).FullName!);

        return app.Use((context, next) =>
        {
            if (!SameOrigin.IsForeign(context.Request.Headers.Origin, context.Request.Scheme, context.Request.Host, publicOrigins))
            {
                return next(context);
            }

            SessionLog.ForeignOriginRefused(logger);
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return Task.CompletedTask;
        });
    }

    /// <summary>
    /// Turns the session cookie into the request's user: when it names a live session, an identity that is
    /// not authenticated and carries the session id as one claim. The hub hands that user to the circuit
    /// (SessionAuthenticationStateProvider), and nothing on this host takes it for a verified person: who
    /// the user is and what they may do is read from the API's access token. An HTML page answered to a
    /// cookie is never stored, and a cookie that names a session that is gone is deleted with the next page.
    /// </summary>
    public static IApplicationBuilder UseWebSession(this IApplicationBuilder app)
    {
        var cookie = app.ApplicationServices.GetRequiredService<SessionCookie>();
        var sessions = app.ApplicationServices.GetRequiredService<WebSessionStore>();

        return app.Use((context, next) =>
        {
            if (cookie.Read(context.Request) is not { } sessionId)
            {
                return next(context);
            }

            bool live = sessions.Find(sessionId) is not null;
            if (live)
            {
                // No authentication type: the identity stays not authenticated, so an antiforgery token is never
                // bound to the session (a sign-in page left open in another tab still posts) and an endpoint
                // [Authorize] would refuse it.
                context.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(SessionCookie.ClaimType, sessionId)]));
            }

            context.Response.OnStarting(() =>
            {
                // Pages only: a static file may be kept by a cache, and a cached Set-Cookie would reach other browsers.
                if (context.Response.ContentType?.StartsWith("text/html", StringComparison.OrdinalIgnoreCase) == true)
                {
                    context.Response.Headers.CacheControl = "no-store";
                    if (!live)
                    {
                        cookie.Delete(context);
                    }
                }

                return Task.CompletedTask;
            });

            return next(context);
        });
    }

    /// <summary>True when the request came with the cookie of a live session.</summary>
    public static bool HasWebSession(this HttpContext context) => context.User.HasClaim(static claim => claim.Type == SessionCookie.ClaimType);
}
