using System.Text.RegularExpressions;
using Microsoft.Playwright;
using Shouldly;
using Xunit;

namespace Trellis.UiTests;

// The host's reconnect dialog (docs/design-system.md, Reconnect dialog) brought up for real: each case opens
// the sign-in page on a page of its own, waits for the circuit, routes the requests a reconnect attempt opens
// with, and closes the circuit's connection, so blazor.web.js looks the dialog up, sets its state and counts
// down as it does in an outage. The dialog is kept in each state at both widths in both schemes, each picture
// through the proof step. Each expectation names the link it holds, so a failure says which one broke: the
// framework finding the element, the script opening it, the state the framework set.
public sealed partial class DesignSystemProofTests
{
    private const string ReconnectDialog = "dialog#components-reconnect-modal";

    /// <summary>
    /// The request a reconnect attempt opens with: a POST the page sends, so a route can refuse or hold it.
    /// Never the WebSocket itself: a socket that fails to start shows the host's error bar, a failed
    /// negotiate goes to the reconnect handling quietly (CircuitManager.startConnection in blazor.web.js).
    /// </summary>
    private static readonly Regex Negotiate = new("/_blazor/negotiate", RegexOptions.None, TimeSpan.FromSeconds(5));

    private static readonly Regex ShowClass = new(@"\bcomponents-reconnect-show\b", RegexOptions.None, TimeSpan.FromSeconds(5));

    private static readonly Regex RetryingClass = new(@"\bcomponents-reconnect-retrying\b", RegexOptions.None, TimeSpan.FromSeconds(5));

    private static readonly Regex FailedClass = new(@"\bcomponents-reconnect-failed\b", RegexOptions.None, TimeSpan.FromSeconds(5));

    private static readonly Regex WholeSeconds = new("^[0-9]+$", RegexOptions.None, TimeSpan.FromSeconds(5));

    /// <summary>
    /// Closes the circuit's connection through the hook ASP.NET Core's own reconnect tests use
    /// (ServerReconnectionCustomUITest): the real close, the real handler, the real lookup of the dialog.
    /// The hook is internal to blazor.web.js; when a later SDK drops it, close the socket from here
    /// instead (page.RouteWebSocketAsync over /_blazor, registered before the page loads).
    /// </summary>
    private const string CloseTheConnection = "Blazor._internal.forceCloseConnection()";

    /// <summary>How many elements carry the id, the first one's tag, whether it has no shadow root, whether it is a modal.</summary>
    private const string WhatBlazorFound = """
        (() => {
          const found = document.querySelectorAll('#components-reconnect-modal');
          const dialog = found[0];
          return [String(found.length), dialog?.tagName ?? '', String(dialog?.shadowRoot === null), String(dialog?.matches(':modal') ?? false)];
        })()
        """;

    private const string FocusIsInTheDialog = "document.getElementById('components-reconnect-modal').contains(document.activeElement)";

    /// <summary>What a browser without the closedby attribute does on Escape: the dialog closes.</summary>
    private const string CloseTheDialog = "document.getElementById('components-reconnect-modal').close()";

    /// <summary>
    /// What blazor.web.js does to the dialog after its last attempt (UserSpecifiedDisplay.failed): the state
    /// classes off, the failed one on, the event. Thirty attempts take about six minutes by the defaults,
    /// so the case sets the state itself, on the dialog the framework opened.
    /// </summary>
    private const string ShowTheFailedState = """
        (() => {
          const dialog = document.getElementById('components-reconnect-modal');
          dialog.classList.remove('components-reconnect-show', 'components-reconnect-retrying');
          dialog.classList.add('components-reconnect-failed');
          dialog.dispatchEvent(new CustomEvent('components-reconnect-state-changed', { detail: { state: 'failed' } }));
        })()
        """;

    private enum ReconnectAnswer { Through, Refused, Held }

    [Fact]
    public async Task The_reconnect_dialog_opens_when_the_connection_drops_counts_down_between_attempts_and_closes_when_it_is_back()
    {
        Assert.SkipUnless(UiTestEnvironment.Enabled,
            "Browser UI test — set RUN_UI_TESTS=1 with the browser installed (needs Docker and a .NET SDK on the host, or CI).");

        CancellationToken ct = TestContext.Current.CancellationToken;
        // A page of its own: a forced close ends the circuit's session, which the shared signed-in page must keep.
        IPage page = await browser.NewPageAsync();
        try
        {
            await OpenSignedOutAsync(page);

            var reconnects = new Reconnects { Answer = ReconnectAnswer.Refused };
            await page.RouteAsync(Negotiate, reconnects.HandleAsync);
            await page.EvaluateAsync(CloseTheConnection).WaitAsync(TimeSpan.FromSeconds(15), ct);

            ILocator open = page.Locator($"{ReconnectDialog}[open]");
            await Assertions.Expect(page.Locator(ReconnectDialog), "blazor.web.js found the host's element and set its first state")
                .ToHaveClassAsync(ShowClass, new() { Timeout = 15_000 });
            await Assertions.Expect(open, "the component's script opened the dialog on the framework's show event")
                .ToHaveCountAsync(1, new() { Timeout = 15_000 });
            await Assertions.Expect(open,
                    "the framework waits between attempts: ten refused attempts follow each other at once and the eleventh waits, so the class is set without a wait of the test's")
                .ToHaveClassAsync(RetryingClass, new() { Timeout = 15_000 });

            (await page.EvaluateAsync<string[]>(WhatBlazorFound)).ShouldBe(["1", "DIALOG", "true", "true"],
                "one element carries the id, and it is the host's dialog, open as a modal: not the framework's own overlay, a div with a shadow root");
            (await page.EvaluateAsync<bool>(FocusIsInTheDialog)).ShouldBeTrue("opening the dialog moves the focus into it");

            await Assertions.Expect(open.Locator(".reconnect-trying"), "the retrying state keeps the first line").ToBeVisibleAsync();
            await Assertions.Expect(open.Locator(".reconnect-wait"), "the retrying state adds the countdown line").ToBeVisibleAsync();
            await Assertions.Expect(open.Locator("#components-seconds-to-next-attempt"), "blazor.web.js writes the seconds to the next attempt")
                .ToHaveTextAsync(WholeSeconds);
            await Assertions.Expect(open.Locator("button"), "Retry shows only after the last attempt").ToBeHiddenAsync();
            await Assertions.Expect(page.Locator("#blazor-error-ui"), "a dropped connection is the dialog's, never the error bar's")
                .ToBeHiddenAsync();

            await page.Keyboard.PressAsync("Escape");
            await Assertions.Expect(open, "the dialog is open after Escape: kept by closedby, or reopened by the component's script").ToHaveCountAsync(1);
            await page.EvaluateAsync(CloseTheDialog);
            await Assertions.Expect(open,
                    "the component's script opens a dialog closed while the connection is down: the path a browser without closedby takes")
                .ToHaveCountAsync(1, new() { Timeout = 15_000 });

            await KeepTheDialogAsync(page, "retrying");
            await Assertions.Expect(open, "the four pictures are of the waiting state: the framework gives up after about 350 s")
                .ToHaveClassAsync(RetryingClass);

            reconnects.Answer = ReconnectAnswer.Through;
            await Assertions.Expect(open, "the next attempt goes through and the framework's hide closes the dialog (the next attempt is at most one interval away)")
                .ToHaveCountAsync(0, new() { Timeout = 45_000 });
            await Assertions.Expect(page.Locator("h1"), "closing the dialog returns the focus to the element that had it").ToBeFocusedAsync();
            await TheCircuitAnswersAsync(page);
        }
        finally
        {
            await page.Context.CloseAsync();
        }
    }

    [Fact]
    public async Task The_reconnect_dialog_in_the_failed_state_the_case_sets_offers_Retry_and_Retry_brings_the_circuit_back()
    {
        Assert.SkipUnless(UiTestEnvironment.Enabled,
            "Browser UI test — set RUN_UI_TESTS=1 with the browser installed (needs Docker and a .NET SDK on the host, or CI).");

        CancellationToken ct = TestContext.Current.CancellationToken;
        IPage page = await browser.NewPageAsync();
        try
        {
            await OpenSignedOutAsync(page);

            // The first reconnect attempt is held unanswered: the framework stays in its first state. SignalR
            // gives a held negotiate 100 s, so the case ends well inside that from the forced close.
            var reconnects = new Reconnects { Answer = ReconnectAnswer.Held };
            await page.RouteAsync(Negotiate, reconnects.HandleAsync);
            await page.EvaluateAsync(CloseTheConnection).WaitAsync(TimeSpan.FromSeconds(15), ct);

            ILocator open = page.Locator($"{ReconnectDialog}[open]");
            await Assertions.Expect(open, "blazor.web.js found the host's element, and the component's script opened it")
                .ToHaveClassAsync(ShowClass, new() { Timeout = 15_000 });
            await reconnects.FirstHeld.WaitAsync(TimeSpan.FromSeconds(15), ct);
            await Assertions.Expect(open.Locator(".reconnect-trying"), "the first state shows the first line").ToBeVisibleAsync();
            await Assertions.Expect(open.Locator(".reconnect-wait"), "the first attempt is in flight: no countdown yet").ToBeHiddenAsync();
            await Assertions.Expect(open.Locator("button"), "Retry shows only after the last attempt").ToBeHiddenAsync();

            await page.EvaluateAsync(ShowTheFailedState);
            await Assertions.Expect(open, "the failed state the case set").ToHaveClassAsync(FailedClass);
            await Assertions.Expect(open, "the failed state describes the dialog by its sentence").ToHaveAttributeAsync("aria-describedby", "reconnect-failed");
            await Assertions.Expect(open.Locator(".reconnect-trying"), "the failed state replaces the first line").ToBeHiddenAsync();
            await Assertions.Expect(open.Locator("p.reconnect-failed"), "the failed state shows its sentence").ToBeVisibleAsync();
            ILocator retry = open.Locator("button#components-reconnect-button");
            await Assertions.Expect(retry, "the failed state shows Retry").ToBeVisibleAsync();
            await Assertions.Expect(retry, "the component's script moves the focus to Retry").ToBeFocusedAsync();
            await Assertions.Expect(retry, "Retry is a plain button, never a form's submit").ToHaveAttributeAsync("type", "button");

            await KeepTheDialogAsync(page, "failed");

            reconnects.Answer = ReconnectAnswer.Through;
            await retry.ClickAsync();
            await Assertions.Expect(open, "Retry reconnects the circuit and the framework's hide closes the dialog")
                .ToHaveCountAsync(0, new() { Timeout = 15_000 });
            await TheCircuitAnswersAsync(page);
        }
        finally
        {
            await page.Context.CloseAsync();
        }
    }

    /// <summary>The sign-in page at the laptop width, signed out, once its circuit has rendered (the h1 takes the focus).</summary>
    private async Task OpenSignedOutAsync(IPage page)
    {
        await page.SetViewportSizeAsync(Laptop, ViewportHeight);
        await OpenAsync(page, Login, customer: string.Empty);
        await Assertions.Expect(page.Locator("h1"), "the sign-in page's circuit rendered (FocusOnNavigate puts the focus on its h1)")
            .ToBeFocusedAsync(new() { Timeout = 15_000 });
    }

    /// <summary>The circuit is back: the theme switch, which the circuit handles, still works, and no error bar shows.</summary>
    private static async Task TheCircuitAnswersAsync(IPage page)
    {
        await page.SelectOptionAsync("select.theme-select", Dark);
        await Assertions.Expect(page.Locator("html"), "the circuit answers again: the theme switch's change reached it")
            .ToHaveAttributeAsync("data-theme", Dark, new() { Timeout = 15_000 });
        await Assertions.Expect(page.Locator("#blazor-error-ui"), "the circuit came back without an error").ToBeHiddenAsync();
    }

    /// <summary>The open dialog at both widths in both schemes, each picture through the proof step.</summary>
    private static async Task KeepTheDialogAsync(IPage page, string state)
    {
        foreach (int width in Widths)
        {
            foreach (string scheme in Schemes)
            {
                await page.SetViewportSizeAsync(width, ViewportHeight);
                await page.EmulateMediaAsync(new() { ColorScheme = scheme is Dark ? ColorScheme.Dark : ColorScheme.Light });
                await KeptPage.KeepAndCheckAsync(page, $"reconnect-{state}-{width}-{scheme}",
                    $"the reconnect dialog ({state}) over {Login} at {width} px in {scheme}");
                // A modal dialog is in the top layer and the document behind it cannot scroll: the proof step's
                // sideways-scroll check cannot see a dialog wider than the window, so its box is held here.
                LocatorBoundingBoxResult? box = await page.Locator($"{ReconnectDialog}[open]").BoundingBoxAsync();
                box.ShouldNotBeNull($"the reconnect dialog ({state}) is not on the page at {width} px");
                box.X.ShouldBeGreaterThanOrEqualTo(0f, $"the reconnect dialog ({state}) starts left of a {width} px window");
                (box.X + box.Width).ShouldBeLessThanOrEqualTo(width, $"the reconnect dialog ({state}) is wider than a {width} px window");
            }
        }
    }

    /// <summary>What happens to one page's reconnect requests, changed by the case as it goes.</summary>
    private sealed class Reconnects
    {
        private readonly TaskCompletionSource _held = new(TaskCreationOptions.RunContinuationsAsynchronously);

        // Written on the test's thread, read in Playwright's route callback.
        private volatile ReconnectAnswer _answer;

        public ReconnectAnswer Answer
        {
            get => _answer;
            set => _answer = value;
        }

        /// <summary>Completes when the first request is being held: the attempt is in flight and stays there.</summary>
        public Task FirstHeld => _held.Task;

        public Task HandleAsync(IRoute route)
        {
            switch (Answer)
            {
                case ReconnectAnswer.Refused:
                    return route.AbortAsync();
                case ReconnectAnswer.Held:
                    _held.TrySetResult();
                    return Task.CompletedTask;   // never answered
                default:
                    return route.ContinueAsync();
            }
        }
    }
}
