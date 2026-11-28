#if (IncludeUI)
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Trellis.UI.Common.Auth;
using Trellis.UI.Common.Services;
using Xunit;

namespace Trellis.ApiTests.Ui;

/// <summary>
/// The session host a process that holds its own tokens gets from <c>AddSharedUi</c> (a device host, and
/// every host that registers none): starting a session stores the pair, announces it and moves on inside the
/// application; ending it signs out (forgotten, announced, revoked at the API) and goes to sign-in. What the
/// sign-in page and the layout's "Sign out" did before the seam, unchanged.
/// </summary>
public sealed class InProcessSessionHostTests
{
    private const string LogoutPath = "/api/v1/auth/logout";

    [Theory]
    [InlineData("invoices/42", "invoices/42")]
    [InlineData(null, "invoices")]
    public async Task Starting_a_session_stores_the_pair_announces_it_and_goes_to_the_return_address(string? returnUrl, string landsOn)
    {
        await using PageHost host = await PageHost.OpenAsync(signedIn: false);
        ISessionHost session = host.Services.GetRequiredService<ISessionHost>();
        var authState = host.Services.GetRequiredService<TokenAuthenticationStateProvider>();
        var announced = new List<Task<AuthenticationState>>();
        authState.AuthenticationStateChanged += announced.Add;
        string access = TestJwt.ExpiringAt(host.Clock.GetUtcNow().AddMinutes(15), subject: "starter");

        await session.StartSessionAsync(access, "refresh-1", returnUrl, TestContext.Current.CancellationToken);

        ITokenStore tokens = host.Services.GetRequiredService<ITokenStore>();
        (await tokens.GetAccessTokenAsync()).ShouldBe(access);
        (await tokens.GetRefreshTokenAsync()).ShouldBe("refresh-1");
        (await Task.WhenAll(announced)).Select(static state => state.User.Identity?.IsAuthenticated == true).ShouldBe([true]);
        (await authState.GetAuthenticationStateAsync()).User.FindFirst("sub")?.Value.ShouldBe("starter");
        host.Navigation.Navigations.ShouldBe([landsOn]);
        host.Api.Requests.ShouldBeEmpty("starting a session in process calls nothing: the API issued the pair already");
    }

    [Fact]
    public async Task Ending_a_session_signs_out_and_goes_to_sign_in()
    {
        await using PageHost host = await PageHost.OpenAsync();
        ISessionHost session = host.Services.GetRequiredService<ISessionHost>();
        var authState = host.Services.GetRequiredService<TokenAuthenticationStateProvider>();
        var announced = new List<Task<AuthenticationState>>();
        authState.AuthenticationStateChanged += announced.Add;

        await session.EndSessionAsync(TestContext.Current.CancellationToken);

        ITokenStore tokens = host.Services.GetRequiredService<ITokenStore>();
        (await tokens.GetAccessTokenAsync()).ShouldBeNull();
        (await tokens.GetRefreshTokenAsync()).ShouldBeNull();
        (await Task.WhenAll(announced)).Select(static state => state.User.Identity?.IsAuthenticated == true).ShouldBe([false]);
        (await authState.GetAuthenticationStateAsync()).User.Identity?.IsAuthenticated.ShouldBe(false);
        RecordedRequest logout = host.Api.Requests.ShouldHaveSingleItem();
        (logout.Method, logout.Path).ShouldBe(("POST", LogoutPath));
        logout.Body.ShouldBe("""{"refreshToken":"refresh-1"}""");
        host.Navigation.Navigations.ShouldBe(["login"]);
    }
}
#endif
