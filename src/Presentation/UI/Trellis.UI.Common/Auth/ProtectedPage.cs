using System.Security.Claims;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;

namespace Trellis.UI.Common.Auth;

/// <summary>
/// Base for pages that require authentication. Guards at the COMPONENT level (not endpoint [Authorize]),
/// which keeps this library render-mode-agnostic and is the only guard there is: the web host's cookie
/// names a session and authenticates nobody, so an endpoint <c>[Authorize]</c> would refuse everyone
/// (ADR-0015's amendment on why the guard stays in the component). Anonymous users are redirected
/// to login, carrying this page as the <c>returnUrl</c> (<see cref="LoginRedirect"/>); a session that owes a
/// second factor (its role requires one and the account has none) is taken to enrolment from any page outside
/// the account's; users lacking <see cref="RequiredPermission"/> are sent back to the invoice list.
/// <para>
/// The guard runs again whenever the auth state changes while the page is open — a sign-out, or a
/// session ended by a rejected refresh token — so the page never lingers for a user who is gone.
/// </para>
/// </summary>
public abstract class ProtectedPage : ComponentBase
{
    /// <summary>The claim the API sets on a session whose role requires a second factor the account does not have.</summary>
    private const string SecondFactorRequiredClaim = "second_factor_required";

    /// <summary>Where a second factor is set up.</summary>
    private const string Enrolment = "account/two-factor";

    /// <summary>The state the guard last ran against; the cascade hands down a new task on every change.</summary>
    private Task<AuthenticationState>? _guardedState;

    [CascadingParameter]
    protected Task<AuthenticationState> AuthStateTask { get; set; } = default!;

    [Inject]
    protected NavigationManager Navigation { get; set; } = default!;

    protected ClaimsPrincipal User { get; private set; } = new(new ClaimsIdentity());

    /// <summary>A permission (role claim) the user must hold; null means "signed in is enough".</summary>
    protected virtual string? RequiredPermission => null;

    protected sealed override async Task OnInitializedAsync()
    {
        _guardedState = AuthStateTask;
        if (await GuardAsync())
        {
            await OnAuthorizedAsync();
        }
    }

    /// <summary>
    /// Re-runs the guard when <c>CascadingAuthenticationState</c> hands down a new state (it does on every
    /// <c>AuthenticationStateChanged</c>). A page that overrides this must call the base.
    /// </summary>
    protected override async Task OnParametersSetAsync()
    {
        if (!ReferenceEquals(_guardedState, AuthStateTask))
        {
            _guardedState = AuthStateTask;
            await GuardAsync();
        }
    }

    /// <summary>Runs once the user is confirmed authenticated (and permitted). Load page data here.</summary>
    protected virtual Task OnAuthorizedAsync() => Task.CompletedTask;

    /// <summary>Sends the user elsewhere when they may not see this page; true when they may.</summary>
    private async Task<bool> GuardAsync()
    {
        User = (await AuthStateTask).User;

        if (User.Identity?.IsAuthenticated != true)
        {
            Navigation.NavigateTo(LoginRedirect.From(Navigation.ToBaseRelativePath(Navigation.Uri)));
            return false;
        }

        // Before the permission test, which would send the session to a list it may not read either. The
        // account's own pages stay open: they are where the factor is set up and the password changed.
        if (OwesSecondFactor(User) && !IsAccountPage(Navigation.ToBaseRelativePath(Navigation.Uri)))
        {
            Navigation.NavigateTo(Enrolment);
            return false;
        }

        if (RequiredPermission is { } permission && !User.IsInRole(permission))
        {
            Navigation.NavigateTo("invoices");
            return false;
        }

        return true;
    }

    private static bool OwesSecondFactor(ClaimsPrincipal user)
        => user.FindFirst(SecondFactorRequiredClaim) is { } claim && bool.TryParse(claim.Value, out bool owes) && owes;

    /// <summary>The account summary or a page under it; the query and the fragment do not count.</summary>
    private static bool IsAccountPage(string relativeAddress)
    {
        int end = relativeAddress.IndexOfAny(['?', '#']);
        string path = end < 0 ? relativeAddress : relativeAddress[..end];
        return string.Equals(path, "account", StringComparison.OrdinalIgnoreCase)
            || path.StartsWith("account/", StringComparison.OrdinalIgnoreCase);
    }
}
