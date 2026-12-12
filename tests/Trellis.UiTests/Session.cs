using Microsoft.Playwright;

namespace Trellis.UiTests;

/// <summary>
/// Signing in as an arrange step, through the sign-in page as a user does. The web host keeps the session
/// on its side and gives the browser one cookie (ADR-0007's amendment on the web session), so a session lasts
/// across page loads and is shared by every page of one browser context: a signed-in test may open any
/// address with GotoAsync, reload, or open a second page in the same context. A new context is a new
/// browser: signed out. The API still allows ten sign-ins a minute from one address, and every browser
/// test signs in from the web host's, so a test signs in once and a class that needs many signed-in
/// pages shares one context (<see cref="DesignSystemProofTests"/> shares one page). The run spends all
/// ten when every sign-in falls in one minute (LoginFlowTests 6, the design proof 2, PasswordChangeFlowTests
/// 2, its registration counted: the API limits registration and sign-in together). A new test that needs a
/// session shares a context with one that has it, or runs in a step of its own, as FirstRunPicturesTests does.
/// AccountFlowTests runs in a step of its own and counts in its own application: its registration and sign-ins
/// (1 + 2 + 2 + 1, an account with a second factor spending two) are 7 of the ten; its confirm, password change,
/// re-authentication and new recovery codes are 4 of the ten allowed under the user's own key.
/// </summary>
internal static class Session
{
    /// <summary>The session cookie's name (UI.Web's <c>Session:CookieName</c> default).</summary>
    public const string CookieName = "web-session";

    /// <summary>
    /// Signs in as the seeded admin at <paramref name="webBaseUrl"/> (<see cref="AppHostFixture.WebBaseUrlAsync"/>)
    /// and waits for the invoice list the sign-in lands on.
    /// </summary>
    public static Task SignInAsAdminAsync(IPage page, string webBaseUrl)
        => SignInAsync(page, webBaseUrl, UiTestEnvironment.SeededAdminEmail, UiTestEnvironment.SeededAdminPassword);

    /// <summary>Signs in at <paramref name="webBaseUrl"/> with these credentials and waits for the invoice list the sign-in lands on.</summary>
    public static async Task SignInAsync(IPage page, string webBaseUrl, string email, string password)
    {
        await page.GotoAsync($"{webBaseUrl}/login");
        // Wait for the Blazor Server circuit to attach — values typed before it are lost.
        await page.WaitForLoadStateAsync(LoadState.NetworkIdle);
        await page.FillAsync("input[autocomplete='username']", email);
        await page.FillAsync("input[autocomplete='current-password']", password);
        await page.ClickAsync("button[type='submit']");
        // Where the session form's post redirects to: a new page load, signed in by the cookie.
        try
        {
            await page.WaitForURLAsync("**/invoices", new() { Timeout = 15_000 });
        }
        catch (TimeoutException timedOut)
        {
            // A refused sign-in (the API's ten a minute from one address, say) stays on the sign-in page with the
            // API's sentence in its one alert: say that, not a bare timeout. The alert never holds a credential.
            ILocator refused = page.Locator("p.error[role='alert']");
            if (await refused.CountAsync() > 0)
            {
                throw new InvalidOperationException($"The sign-in was refused: {await refused.First.InnerTextAsync()}", timedOut);
            }

            throw;
        }
    }
}
