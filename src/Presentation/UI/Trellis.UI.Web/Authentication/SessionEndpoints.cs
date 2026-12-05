using System.Text;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.Extensions.Primitives;
using Trellis.Api.Contracts.Auth;
using Trellis.UI.Common.Auth;
using Trellis.UI.Common.Services;

namespace Trellis.UI.Web.Authentication;

/// <summary>
/// The one request that writes the session cookie: the last step of a sign-in, posted by the form the
/// shell carries (SessionForm.razor). It takes a ticket once, starts the session under a new id, ends
/// the session the browser held before, and sends the browser on with a 303. Every refusal is a 303 to
/// sign-in that changes nothing.
/// </summary>
internal static class SessionEndpoints
{
    public const string StartPath = "/session/start";
    public const string TicketField = "ticket";
    public const string ReturnUrlField = "returnUrl";

    public static IEndpointRouteBuilder MapSessionEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapPost(StartPath, StartAsync).WithMetadata(new RequireAntiforgeryTokenAttribute());
        return endpoints;
    }

    private static async Task StartAsync(HttpContext context)
    {
        IServiceProvider services = context.RequestServices;
        ILogger logger = services.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(SessionEndpoints).FullName!);
        context.Response.Headers.CacheControl = "no-store";

        // UseAntiforgery validated the token and recorded the verdict; no verdict is a refusal too.
        if (context.Features.Get<IAntiforgeryValidationFeature>() is not { IsValid: true })
        {
            SessionLog.StartRefused(logger, SessionStartRefusal.Antiforgery);
            SeeOther(context, LoginRedirect.From(null));
            return;
        }

        // The token may come in a header, which the framework reads first, and then nothing has read the body yet.
        IFormCollection? form = await ReadFormAsync(context.Request, context.RequestAborted);
        if (form is null)
        {
            SessionLog.StartRefused(logger, SessionStartRefusal.Antiforgery);
            SeeOther(context, LoginRedirect.From(null));
            return;
        }

        string? returnUrl = LoginRedirect.LocalReturnUrl(Single(form[ReturnUrlField]));
        // A header value is ASCII on Kestrel, and an address this application made is percent-encoded already.
        if (returnUrl is not null && !Ascii.IsValid(returnUrl))
        {
            returnUrl = null;
        }

        var sessions = services.GetRequiredService<WebSessionStore>();
        var cookie = services.GetRequiredService<SessionCookie>();
        WebSession? previous = sessions.Find(cookie.Read(context.Request));
        WebSession? session = sessions.Start(Single(form[TicketField]), replaces: previous);
        if (session is null)
        {
            SessionLog.StartRefused(logger, SessionStartRefusal.Ticket);
            SeeOther(context, LoginRedirect.From(returnUrl));
            return;
        }

        if (previous is not null)
        {
            // The ticket is spent: the old session ends whether or not the browser waits for the answer.
            await ReplaceAsync(previous, sessions, services.GetRequiredService<IAuthApiClient>(), CancellationToken.None);
        }

        cookie.Write(context, session.Id);
        SeeOther(context, returnUrl ?? LoginRedirect.StartPage);
    }

    /// <summary>Ends the session this browser held and revokes its refresh token, as a sign-out does.</summary>
    private static async Task ReplaceAsync(WebSession previous, WebSessionStore sessions, IAuthApiClient authApi, CancellationToken cancellationToken)
    {
        string? refreshToken;
        using (await previous.Gate.EnterAsync(cancellationToken))
        {
            refreshToken = previous.Tokens?.RefreshToken;
            sessions.End(previous, SessionEndReason.Replaced);
        }

        if (!string.IsNullOrEmpty(refreshToken))
        {
            // Best-effort, like sign-out: a failure leaves a token nobody holds, which runs out by itself.
            _ = await authApi.LogoutAsync(new LogoutRequest(refreshToken), cancellationToken);
        }
    }

    /// <summary>
    /// The posted form; null for a body that is not a form, one the framework will not read (a missing boundary,
    /// over the form limits), or one the server will not read (over its body size limit, or cut off).
    /// </summary>
    private static async Task<IFormCollection?> ReadFormAsync(HttpRequest request, CancellationToken cancellationToken)
    {
        if (!request.HasFormContentType)
        {
            return null;
        }

        try
        {
            return await request.ReadFormAsync(cancellationToken);
        }
        catch (InvalidDataException)
        {
            return null;
        }
        catch (IOException)
        {
            return null;
        }
    }

    private static string? Single(StringValues values) => values.Count == 1 ? values[0] : null;

    /// <summary>303 to an address inside the application (already validated, relative to its base).</summary>
    private static void SeeOther(HttpContext context, string relative)
    {
        context.Response.StatusCode = StatusCodes.Status303SeeOther;
        context.Response.Headers.Location = $"{context.Request.PathBase}/{relative}";
    }
}
