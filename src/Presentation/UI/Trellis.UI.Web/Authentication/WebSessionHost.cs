using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;
using Trellis.UI.Common.Auth;
using Trellis.UI.Common.Services;

namespace Trellis.UI.Web.Authentication;

/// <summary>
/// Starting and ending a session in a browser. A circuit cannot write a cookie, so a start parks the pair
/// under a one-time ticket and posts the shell's form (SessionForm.razor) to the endpoint that can; the
/// circuit that asked is never signed in, the page the browser lands on is, and the circuit that asked
/// stops following its session before the post (a password change asks from a page of the session the
/// post replaces). An end is the provider's sign-out (every circuit of the session is told, the token
/// revoked) and then a page load, which deletes the cookie and leaves nothing of the user in this circuit.
/// </summary>
internal sealed class WebSessionHost(
    WebSessionStore sessions,
    SessionTokenStore tokens,
    TokenAuthenticationStateProvider authState,
    NavigationManager navigation,
    IJSRuntime js) : ISessionHost
{
    /// <summary>The session form's script, as the import asks for it (WebHostTests asks the host for the same path).</summary>
    internal const string FormScript = "./Authentication/SessionForm.razor.js";

    public async Task StartSessionAsync(string accessToken, string refreshToken, string? returnUrl, CancellationToken cancellationToken = default)
    {
        string ticket = sessions.Park(accessToken, refreshToken);
        try
        {
            // Without a token of the caller's the import takes the framework's call timeout (a token, even an
            // empty one, switches it off): a call the browser never answers, sent to a connection that dropped
            // after the API's answer, would otherwise leave the page waiting for good.
            // Never disposed: the document is leaving, and the reference goes with its circuit.
            IJSObjectReference form = cancellationToken.CanBeCanceled
                ? await js.InvokeAsync<IJSObjectReference>("import", cancellationToken, FormScript)
                : await js.InvokeAsync<IJSObjectReference>("import", FormScript);

            // The post ends the session the browser holds, and this circuit may be one of its own (a password
            // change asks from a signed-in page): told of that end, its page would go to sign-in while the
            // browser is already on its way to the new session. So it stops listening first, and keeps the
            // session for whatever it still reads.
            tokens.StopListening();

            // The start keeps the caller's token and so no timeout: the document leaves while it runs, and an
            // answer lost then must not end the sign-in that worked in an error a minute later.
            await form.InvokeVoidAsync("start", cancellationToken, ticket, returnUrl ?? string.Empty);
        }
        catch (JSDisconnectedException)
        {
            // The browser is already leaving the page: that is the form post under way.
        }
        catch (OperationCanceledException timedOut) when (!cancellationToken.IsCancellationRequested)
        {
            // The call timeout ends the import as a cancellation, and a component drops an event handler that ends
            // cancelled without a render: it is said as a failure, which the page's error boundary shows (or the
            // page's own alert, where a page has more to say: the password page, whose change already stands).
            throw new TimeoutException("The browser did not answer the last step of the sign-in.", timedOut);
        }
    }

    public async Task EndSessionAsync(CancellationToken cancellationToken = default)
    {
        await authState.SignOutAsync(cancellationToken);
        navigation.NavigateTo("login", forceLoad: true);
    }
}
