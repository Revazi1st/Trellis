using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;

namespace Trellis.UI.Common.Services;

/// <summary>
/// Moves the focus to an element once a render has put it in the page. A view that replaces the control the user
/// pressed (a sign-in's second step, a confirmation, the step-up prompt) would otherwise leave the focus on nothing:
/// the keyboard starts again at the top of the document and a screen reader says nothing of the change. A page sets
/// what to focus when it changes its view and calls this from <c>OnAfterRenderAsync</c>, when the element exists.
/// <para>
/// <see cref="ElementReferenceExtensions.FocusAsync(ElementReference)"/> belongs to the Components stack and works in
/// every render mode, so UI.Common stays render-mode-agnostic (ADR-0015). Where no browser is attached (a prerender,
/// a renderer without one) or the connection has gone, the call fails and the focus stays where it was: focus is a
/// courtesy, never a reason for a page to fail.
/// </para>
/// </summary>
public static class Focus
{
    /// <summary>Focuses <paramref name="element"/> when there is one and a browser to focus it in.</summary>
    public static async Task MoveToAsync(ElementReference? element)
    {
        if (element is not { } target)
        {
            return;
        }

        try
        {
            await target.FocusAsync();
        }
        catch (Exception noBrowser) when (noBrowser is InvalidOperationException or JSException or JSDisconnectedException)
        {
            // Nothing to focus in: the page is rendered without a browser, or the browser has gone.
        }
    }
}
