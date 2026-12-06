#if (IncludeUI)
using System.Collections.Concurrent;
using System.Net;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Components.Web.HtmlRendering;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Trellis.UI.Common;
using Trellis.UI.Common.Services;

namespace Trellis.ApiTests.Ui;

/// <summary>
/// One page rendered in one scope (one circuit) at an address, signed in or not, over the real
/// <c>AddSharedUi</c> graph, a scripted API and a <see cref="ManualClock"/> at <see cref="UiHarness.Start"/>:
/// the framework's <see cref="HtmlRenderer"/>, no browser, no circuit. <see cref="Services"/> is the scope a
/// page resolves from, so a test reaches what the page reached (the auth state provider, a probe it
/// registered) and <see cref="Navigation"/> where it was sent.
/// </summary>
internal sealed class PageHost : IAsyncDisposable
{
    private readonly ServiceProvider _root;
    private readonly AsyncServiceScope _scope;
    private readonly HtmlRenderer _renderer;
    private HtmlRootComponent? _page;

    private PageHost(string address, bool navigatesInPlace, Action<IServiceCollection>? configureServices)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.ConfigureHttpClientDefaults(http => http.ConfigurePrimaryHttpMessageHandler(() => Api));
        services.AddScoped<NavigationManager>(_ => new RecordingNavigationManager(address, navigatesInPlace));
        services.AddScoped<ITokenStore, InMemoryTokenStore>();
        // Before AddSharedUi, whose TryAdd would otherwise register the machine clock.
        services.AddSingleton<TimeProvider>(Clock);
        services.AddSharedUi(static (_, client) => client.BaseAddress = new Uri("http://api.test/"));
        // What a Blazor host's AddRazorComponents registers: [SupplyParameterFromQuery] reads the address.
        services.AddSupplyValueFromQueryProvider();
        configureServices?.Invoke(services);

        _root = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        _scope = _root.CreateAsyncScope();
        _renderer = new HtmlRenderer(_scope.ServiceProvider, _root.GetRequiredService<ILoggerFactory>());
    }

    public ScriptedApi Api { get; } = new();

    /// <summary>The page's clock: the session's expiry and every date a page derives from now read it.</summary>
    public ManualClock Clock { get; } = new(UiHarness.Start);

    /// <summary>The page's scope: what it injects is what a test reads here.</summary>
    public IServiceProvider Services => _scope.ServiceProvider;

    public RecordingNavigationManager Navigation => (RecordingNavigationManager)Services.GetRequiredService<NavigationManager>();

    /// <summary>
    /// A host at <paramref name="address"/> (relative to the app's base), whose API answers every request
    /// with <paramref name="respond"/> (204 when none is given), signed in with <paramref name="permissions"/>
    /// unless <paramref name="signedIn"/> is false; <paramref name="configureServices"/> adds what a test's
    /// page needs beside the shared UI. A navigation is only recorded unless <paramref name="navigatesInPlace"/>.
    /// </summary>
    public static async Task<PageHost> OpenAsync(
        string address = "",
        Func<HttpRequestMessage, HttpResponseMessage>? respond = null,
        IReadOnlyList<string>? permissions = null,
        bool signedIn = true,
        Action<IServiceCollection>? configureServices = null,
        bool navigatesInPlace = false)
    {
        var host = new PageHost(address, navigatesInPlace, configureServices);
        host.Api.Always(respond ?? (static _ => Responses.Status(HttpStatusCode.NoContent)));
        if (signedIn)
        {
            await host.Services.GetRequiredService<ITokenStore>()
                .SetTokensAsync(TestJwt.ExpiringAt(host.Clock.GetUtcNow().AddHours(1), permissions: permissions), "refresh-1");
        }

        return host;
    }

    /// <summary>Renders <typeparamref name="TPage"/> and waits for its loads, then returns the HTML.</summary>
    public Task<string> RenderAsync<TPage>(IDictionary<string, object?>? parameters = null)
        where TPage : IComponent
        => _renderer.Dispatcher.InvokeAsync(async () =>
        {
            HtmlRootComponent root = await _renderer.RenderComponentAsync<TPage>(
                parameters is null ? ParameterView.Empty : ParameterView.FromDictionary(parameters));
            await root.QuiescenceTask;
            _page = root;
            return root.ToHtmlString();
        });

    /// <summary>
    /// Starts rendering <typeparamref name="TPage"/> and returns without waiting for its loads, so a fact can read the
    /// page while a call it made is still at the API (<see cref="CurrentHtmlAsync"/>); <see cref="LoadedAsync"/> then
    /// waits for the rest.
    /// </summary>
    public Task StartRenderingAsync<TPage>()
        where TPage : IComponent
        => _renderer.Dispatcher.InvokeAsync(() => { _page = _renderer.BeginRenderingComponent<TPage>(); });

    /// <summary>Waits until the page <see cref="StartRenderingAsync{TPage}"/> started has finished its loads.</summary>
    public Task LoadedAsync() => (_page ?? throw new InvalidOperationException("Render a page first.")).QuiescenceTask;

    /// <summary>The HTML of the page <see cref="RenderAsync{TPage}"/> rendered, as it stands now (after a submit, say).</summary>
    public Task<string> CurrentHtmlAsync()
        => _renderer.Dispatcher.InvokeAsync(() => (_page ?? throw new InvalidOperationException("Render a page first.")).ToHtmlString());

    /// <summary>Runs <paramref name="work"/> on the page's dispatcher, where the framework runs what a browser's event starts.</summary>
    public Task InvokeAsync(Func<Task> work) => _renderer.Dispatcher.InvokeAsync(work);

    public async ValueTask DisposeAsync()
    {
        await _renderer.DisposeAsync();
        await _scope.DisposeAsync();
        await _root.DisposeAsync();
        Api.Dispose();
    }
}

/// <summary>
/// Creates each component as the framework creates one with no constructor parameters, and keeps it, so a fact
/// reaches the form a page rendered and submits it as <c>EditForm</c> submits a valid form: the static renderer
/// dispatches no browser event.
/// </summary>
internal sealed class RecordingComponentActivator : IComponentActivator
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

/// <summary>
/// Starts at an address and records where a page sent the user instead of going there; or, when it
/// <c>navigatesInPlace</c>, records it and goes there as an interactive host does inside the application: the
/// page stays and its address changes, so what it reads from the query changes too.
/// </summary>
internal sealed class RecordingNavigationManager : NavigationManager
{
    private readonly List<string> _navigations = [];
    private readonly TaskCompletionSource<string> _first = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly bool _navigatesInPlace;

    public RecordingNavigationManager(string address, bool navigatesInPlace = false)
    {
        _navigatesInPlace = navigatesInPlace;
        Initialize("http://ui.test/", "http://ui.test/" + address);
    }

    public IReadOnlyList<string> Navigations => _navigations;

    /// <summary>The first navigation, waiting up to five seconds for it.</summary>
    public Task<string> NextAsync() => _first.Task.WaitAsync(TimeSpan.FromSeconds(5));

    protected override void NavigateToCore(string uri, NavigationOptions options)
    {
        _navigations.Add(uri);
        _first.TrySetResult(uri);
        if (_navigatesInPlace)
        {
            Uri = ToAbsoluteUri(uri).ToString();
            NotifyLocationChanged(isInterceptedLink: false);
        }
    }
}
#endif
