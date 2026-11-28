#if (IncludeUI)
using System.Collections.Concurrent;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Shouldly;
using Trellis.Api.Contracts.Auth;
using Trellis.UI.Common;
using Trellis.UI.Common.Pages;
using Trellis.UI.Common.Services;
using Xunit;

namespace Trellis.ApiTests.Ui;

/// <summary>
/// The sign-in page advertises the seeded admin's well-known credentials only where the host says it is
/// a developer's machine (<see cref="UiOptions.ShowDevelopmentHints"/>), and runs one sign-in at a time.
/// Rendered to HTML with the framework's static <see cref="HtmlRenderer"/>: no browser, no circuit.
/// </summary>
public sealed class LoginPageTests
{
    private const string LoginPath = "/api/v1/auth/login";

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Seeded_admin_hint_renders_only_when_the_host_enables_development_hints(bool showDevelopmentHints)
    {
        string html = await RenderLoginAsync(options => options.ShowDevelopmentHints = showDevelopmentHints);

        html.Contains("Admin123!", StringComparison.Ordinal).ShouldBe(showDevelopmentHints);
        html.ShouldContain("Create one");
    }

    [Fact]
    public async Task Seeded_admin_hint_is_off_when_the_host_says_nothing()
    {
        string html = await RenderLoginAsync(configure: null);

        html.ShouldNotContain("Admin123!");
    }

    [Fact]
    public async Task A_second_submit_while_the_sign_in_is_at_the_API_signs_in_once()
    {
        var components = new RecordingComponentActivator();
        await using PageHost host = await PageHost.OpenAsync(
            "login", signedIn: false, configureServices: services => services.AddSingleton<IComponentActivator>(components));
        string access = TestJwt.ExpiringAt(host.Clock.GetUtcNow().AddMinutes(15));
        var hold = new Hold();
        host.Api.Respond = async (_, cancellationToken) =>
        {
            await hold.WaitAsync(cancellationToken);
            return Responses.Json(new TokenResponse(access, "refresh-1", 900));
        };
        _ = await host.RenderAsync<Login>(); // the markup is not this fact's subject
        EditForm form = components.Created.OfType<EditForm>().ShouldHaveSingleItem("the sign-in page has one form");

        // Submitted as EditForm submits a valid form: the static renderer dispatches no browser event.
        Task first = host.InvokeAsync(() => form.OnValidSubmit.InvokeAsync());
        await hold.Arrived.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Task second = host.InvokeAsync(() => form.OnValidSubmit.InvokeAsync());
        hold.Release();
        await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        host.Api.CountTo(LoginPath).ShouldBe(1, "a submit while the sign-in is at the API sends no second login");
        host.Navigation.Navigations.ShouldBe(["invoices"], "one session starts, and the user is taken on once");
    }

    private static async Task<string> RenderLoginAsync(Action<UiOptions>? configure)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddScoped<NavigationManager, StaticNavigationManager>();
        services.AddScoped<ITokenStore, InMemoryTokenStore>();
        services.AddSharedUi(static (_, client) => client.BaseAddress = new Uri("http://api.test/"));
        if (configure is not null)
        {
            services.Configure(configure);
        }

        await using ServiceProvider root = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        await using AsyncServiceScope scope = root.CreateAsyncScope();
        await using var renderer = new HtmlRenderer(scope.ServiceProvider, root.GetRequiredService<ILoggerFactory>());

        return await renderer.Dispatcher.InvokeAsync(async () =>
            (await renderer.RenderComponentAsync<Login>()).ToHtmlString());
    }

    private sealed class StaticNavigationManager : NavigationManager
    {
        public StaticNavigationManager() => Initialize("http://ui.test/", "http://ui.test/login");
    }

    /// <summary>Creates each component as the framework creates one with no constructor parameters, and keeps it, so a fact reaches the form a page rendered.</summary>
    private sealed class RecordingComponentActivator : IComponentActivator
    {
        private readonly ConcurrentQueue<IComponent> _created = new();

        public IReadOnlyCollection<IComponent> Created => _created;

        public IComponent CreateInstance(Type componentType)
        {
            var component = (IComponent)Activator.CreateInstance(componentType)!;
            _created.Enqueue(component);
            return component;
        }
    }
}
#endif
