using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Options;

namespace Trellis.UI.Web.Authentication;

/// <summary>
/// The one cookie the web host gives a browser: a session id, protected, and nothing else. Secure
/// everywhere but on a Development host reached over plain HTTP, so that any browser keeps a session
/// during local work (<c>WebHostTests</c> holds the flag on a Production host, whatever the request's
/// scheme); never readable by script; sent on same-site requests and on a top-level navigation from
/// another site; host-only; and a browser-session cookie (a browser set to restore its tabs keeps it),
/// so the limits that count are the server's (<see cref="WebSessionStore"/>).
/// </summary>
internal sealed class SessionCookie(IDataProtectionProvider dataProtection, IOptions<WebSessionOptions> options, IHostEnvironment environment)
{
    /// <summary>The claim that carries a live session's id on the request's user, and from there on its circuit's.</summary>
    public const string ClaimType = "web-session";

    /// <summary>The Data Protection purpose the cookie's value is protected under.</summary>
    public const string Purpose = "UI.Web.Authentication.SessionCookie.v1";

    private readonly IDataProtector _protector = dataProtection.CreateProtector(Purpose);
    private readonly bool _development = environment.IsDevelopment();

    public string Name { get; } = options.Value.CookieName;

    /// <summary>The session id the request's cookie carries; null when there is no cookie or this host cannot read it.</summary>
    public string? Read(HttpRequest request)
    {
        if (!request.Cookies.TryGetValue(Name, out string? value) || string.IsNullOrEmpty(value))
        {
            return null;
        }

        try
        {
            return _protector.Unprotect(value);
        }
        catch (CryptographicException)
        {
            // Another application's cookie on this host name, or a key ring that is gone: not a session here.
            return null;
        }
    }

    public void Write(HttpContext context, string sessionId)
        => context.Response.Cookies.Append(Name, _protector.Protect(sessionId), Flags(context.Request));

    /// <summary>Deletes the cookie with the flags it was written with, which a browser needs to match it.</summary>
    public void Delete(HttpContext context) => context.Response.Cookies.Delete(Name, Flags(context.Request));

    // Outside Development the flag never depends on the request, so a proxy that forwards no scheme costs nothing.
    [SuppressMessage("Security", "S2092:Creating cookies without the \"secure\" flag is security-sensitive",
        Justification = "Secure on every response but one answering a plain-HTTP request on a Development host, so that any browser keeps a session during local work; WebHostTests holds the flag on a Production host.")]
    private CookieOptions Flags(HttpRequest request) => new()
    {
        Secure = !(_development && !request.IsHttps),
        HttpOnly = true,
        SameSite = SameSiteMode.Lax,
        Path = "/",
        IsEssential = true,
    };
}
