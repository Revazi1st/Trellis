using Microsoft.AspNetCore.Components.Authorization;
using Trellis.UI.Common.Auth;

namespace Trellis.UI.Web.Authentication;

/// <summary>
/// The provider a circuit resolves. The application's auth state is UI.Common's, read from the access
/// token (<see cref="TokenAuthenticationStateProvider"/>); this type adds the one thing only the host can
/// know: which session a circuit belongs to. The framework hands it the user of the connection that
/// opened the circuit, at its start, on every reconnect and on resume (and a request's user while a page
/// renders statically); it reads the session claim UseWebSession put there and attaches the scope's
/// <see cref="SessionTokenStore"/>. Registered as the AuthenticationStateProvider only: registered as an
/// IHostEnvironmentAuthenticationStateProvider too, static rendering would hand it the application's
/// state, which carries no session claim.
/// </summary>
internal sealed class SessionAuthenticationStateProvider : AuthenticationStateProvider, IHostEnvironmentAuthenticationStateProvider, IDisposable
{
    private readonly TokenAuthenticationStateProvider _tokens;
    private readonly SessionTokenStore _store;
    private readonly WebSessionStore _sessions;

    /// <summary>True once anybody has asked this scope for its state, and so holds one a change must correct.</summary>
    private volatile bool _stateHandedOut;

    public SessionAuthenticationStateProvider(TokenAuthenticationStateProvider tokens, SessionTokenStore store, WebSessionStore sessions)
    {
        _tokens = tokens;
        _store = store;
        _sessions = sessions;
        _tokens.AuthenticationStateChanged += NotifyAuthenticationStateChanged;
        _store.SessionEnded += OnSessionEnded;
    }

    public override Task<AuthenticationState> GetAuthenticationStateAsync()
    {
        _stateHandedOut = true;
        return _tokens.GetAuthenticationStateAsync();
    }

    public void SetAuthenticationState(Task<AuthenticationState> authenticationStateTask)
    {
        // Both callers hand over a finished task (CircuitHost.SetCircuitUser, EndpointHtmlRenderer).
        if (!authenticationStateTask.IsCompletedSuccessfully)
        {
            throw new InvalidOperationException("The host hands a circuit its user as a completed task.");
        }

        string? sessionId = authenticationStateTask.Result.User.FindFirst(SessionCookie.ClaimType)?.Value;

        // Attaching reads no token. Until a state has been handed out nobody holds one to correct: a starting circuit
        // asks after this call, and a page request (the static renderer hands every request's user here too) asks for
        // none, so no HTTP request reads or rotates the pair.
        if (_store.Attach(_sessions.Find(sessionId)) && _stateHandedOut)
        {
            Announce();
        }
    }

    public void Dispose()
    {
        _tokens.AuthenticationStateChanged -= NotifyAuthenticationStateChanged;
        _store.SessionEnded -= OnSessionEnded;
    }

    private void OnSessionEnded(object? sender, EventArgs e) => Announce();

    // May run on another circuit's thread or the sweep's: the cascade dispatches to each renderer itself.
    private void Announce() => NotifyAuthenticationStateChanged(_tokens.GetAuthenticationStateAsync());
}
