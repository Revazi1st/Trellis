using Microsoft.AspNetCore.Components;
using Trellis.UI.Common.Services;

namespace Trellis.UI.Common.Auth;

/// <summary>
/// The session host of a process that holds its own tokens: the pair goes into the host's
/// <see cref="ITokenStore"/>, the change is announced, and the user moves on inside the application.
/// </summary>
internal sealed class InProcessSessionHost(TokenAuthenticationStateProvider authState, NavigationManager navigation) : ISessionHost
{
    public async Task StartSessionAsync(string accessToken, string refreshToken, string? returnUrl, CancellationToken cancellationToken = default)
    {
        await authState.SignInAsync(accessToken, refreshToken);
        navigation.NavigateTo(returnUrl ?? LoginRedirect.StartPage);
    }

    // The local sign-out is immediate (a protected page reacts by redirecting itself) and the API revoke
    // follows, best-effort. Then sign-in without a return address: signing out is not a detour.
    public async Task EndSessionAsync(CancellationToken cancellationToken = default)
    {
        await authState.SignOutAsync(cancellationToken);
        navigation.NavigateTo("login");
    }
}
