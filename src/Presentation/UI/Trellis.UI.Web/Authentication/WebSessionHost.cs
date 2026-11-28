using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;
using Trellis.UI.Common.Auth;
using Trellis.UI.Common.Services;

namespace Trellis.UI.Web.Authentication;

/// <summary>
/// Starting and ending a session in a browser. A circuit cannot write a cookie, so a start parks the pair
/// under a one-time ticket and posts the shell's form (SessionForm.razor) to the endpoint that can; the
/// circuit that asked is never signed in, the page the browser lands on is. An end is the provider's
/// sign-out (every circuit of the session is told, the token revoked) and then a page load, which
/// deletes the cookie and leaves nothing of the user in this circuit.
/// </summary>
internal sealed class WebSessionHost(
    WebSessionStore sessions,
    TokenAuthenticationStateProvider authState,
    NavigationManager navigation,
    IJSRuntime js) : ISessionHost
{
    private const string FormScript = "./Authentication/SessionForm.razor.js";

    public async Task StartSessionAsync(string accessToken, string refreshToken, string? returnUrl, CancellationToken cancellationToken = default)
    {
        string ticket = sessions.Park(accessToken, refreshToken);
        try
        {
            // Never disposed: the document is leaving, and the reference goes with its circuit.
            IJSObjectReference form = await js.InvokeAsync<IJSObjectReference>("import", cancellationToken, FormScript);
            await form.InvokeVoidAsync("start", cancellationToken, ticket, returnUrl ?? string.Empty);
        }
        catch (JSDisconnectedException)
        {
            // The browser is already leaving the page: that is the form post under way.
        }
    }

    public async Task EndSessionAsync(CancellationToken cancellationToken = default)
    {
        await authState.SignOutAsync(cancellationToken);
        navigation.NavigateTo("login", forceLoad: true);
    }
}
