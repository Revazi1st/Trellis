#if (IncludeUI)
#pragma warning disable BL0006 // a test renderer dispatches the button's own click, as bUnit does: it reads the render tree's frames
using System.Collections.Concurrent;
using System.Runtime.ExceptionServices;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.RenderTree;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;
using Shouldly;

namespace Trellis.ApiTests.Ui;

/// <summary>
/// A renderer that does what a browser's click does, which the framework's <c>HtmlRenderer</c> cannot: it renders one
/// component over a host's services (<see cref="PageHost.Services"/>, a circuit's scope), keeps every
/// <see cref="RenderBatch"/> it is handed (<see cref="Batches"/>: the DOM edits a browser would apply), reads the
/// component's elements from its render tree (<see cref="ElementsAsync"/>) and presses a button by dispatching that
/// button's own <c>onclick</c> handler (<see cref="ClickAsync"/>), so a fact proves which handler a button is bound to.
/// It also stands in for the browser's half of <c>ElementReference.FocusAsync</c>: each element the component moves the
/// focus to is recorded (<see cref="FocusedAsync"/>), as a browser's <c>document.activeElement</c> would show it.
/// The render-tree types are the framework's (BL0006, suppressed in this file alone); nothing of them leaves it.
/// </summary>
internal sealed class ClickRenderer : Renderer
{
    private readonly ConcurrentQueue<IReadOnlyList<string>> _batches = new();
    private readonly FocusRecorder _focus = new();
    private int? _root;

    /// <summary>The element references this renderer hands out answer to a browser that records each focus call.</summary>
    public ClickRenderer(IServiceProvider services)
        : base(services, services.GetRequiredService<ILoggerFactory>())
        => ElementReferenceContext = _focus.Context;

    public override Dispatcher Dispatcher { get; } = Dispatcher.CreateDefault();

    /// <summary>
    /// The element the component last moved the focus to, as it stands now (its reference read from the render tree),
    /// or null when nothing has been focused or that element has left the page.
    /// </summary>
    public Task<RenderedElement?> FocusedAsync() => Dispatcher.InvokeAsync(() =>
        _focus.Last is { } id ? ReadElements(descend: true).FirstOrDefault(element => element.Reference == id) : null);

    /// <summary>How many times the component moved the focus.</summary>
    public int FocusMoves => _focus.Count;

    /// <summary>
    /// The text a fragment writes, such as a <c>&lt;PageTitle&gt;</c>'s content, which a renderer without the host's
    /// <c>HeadOutlet</c> never puts in a page: its text and markup frames, in order.
    /// </summary>
    public static string TextOf(RenderFragment fragment)
    {
        var builder = new Microsoft.AspNetCore.Components.Rendering.RenderTreeBuilder();
        fragment(builder);
        ArrayRange<RenderTreeFrame> frames = builder.GetFrames();
        var text = new System.Text.StringBuilder();
        for (int i = 0; i < frames.Count; i++)
        {
            RenderTreeFrame frame = frames.Array[i];
            text.Append(frame.FrameType switch
            {
                RenderTreeFrameType.Text => frame.TextContent,
                RenderTreeFrameType.Markup => frame.MarkupContent,
                _ => null,
            });
        }

        return text.ToString();
    }

    /// <summary>Each batch's edits in order, one line each (<c>UpdateText 'Invoice paid.'</c>); an empty batch changed nothing in the DOM.</summary>
    public IReadOnlyList<IReadOnlyList<string>> Batches => [.. _batches];

    /// <summary>
    /// Renders <typeparamref name="TComponent"/> as this renderer's one root, with <paramref name="parameters"/> when
    /// given (a gate's requirement and its content), and waits for its loads.
    /// </summary>
    public Task RenderAsync<TComponent>(IDictionary<string, object?>? parameters = null)
        where TComponent : IComponent
        => Dispatcher.InvokeAsync(async () =>
        {
            _root.ShouldBeNull("a click renderer renders one component");
            IComponent component = InstantiateComponent(typeof(TComponent));
            int root = AssignRootComponentId(component);
            _root = root;
            Root = component;
            await RenderRootComponentAsync(root, parameters is null ? ParameterView.Empty : ParameterView.FromDictionary(parameters));
        });

    /// <summary>The component <see cref="RenderAsync{TComponent}"/> rendered, for a fact that calls one of its public members.</summary>
    public IComponent? Root { get; private set; }

    /// <summary>
    /// The root component's elements as they stand now, in document order. A child component's are its own, unless
    /// <paramref name="descend"/>: then each child component's elements stand where the child does (a form's inputs,
    /// rendered by <c>EditForm</c> and <c>InputText</c>, among the page's own).
    /// </summary>
    public Task<RenderedElement[]> ElementsAsync(bool descend = false) => Dispatcher.InvokeAsync(() => ReadElements(descend));

    /// <summary>
    /// Presses the one button whose accessible name (its <c>aria-label</c>, else its text) is <paramref name="name"/>:
    /// dispatches that button's own <c>onclick</c> as a browser's click, and completes when its handler has. With
    /// <paramref name="descend"/>, a button a child component renders (one inside an <c>EditForm</c>) is found too.
    /// </summary>
    public Task ClickAsync(string name, bool descend = false) => Dispatcher.InvokeAsync(() =>
    {
        RenderedElement[] buttons = ReadElements(descend);
        RenderedElement button = buttons.Where(element => element.Name == "button" && element.AccessibleName == name)
            .ShouldHaveSingleItem($"one button is named '{name}'; the buttons are: {string.Join(" | ", buttons.Where(static e => e.Name == "button").Select(static e => e.AccessibleName))}");
        ulong handler = button.ClickHandler.ShouldNotBeNull($"the button '{name}' has an onclick handler");
        return DispatchEventAsync(handler, fieldInfo: null, new MouseEventArgs());
    });

    protected override void HandleException(Exception exception) => ExceptionDispatchInfo.Capture(exception).Throw();

    protected override Task UpdateDisplayAsync(in RenderBatch renderBatch)
    {
        var edits = new List<string>();
        for (int d = 0; d < renderBatch.UpdatedComponents.Count; d++)
        {
            RenderTreeDiff diff = renderBatch.UpdatedComponents.Array[d];
            for (int e = 0; e < diff.Edits.Count; e++)
            {
                RenderTreeEdit edit = diff.Edits.Array[diff.Edits.Offset + e];
                edits.Add(Describe(edit, renderBatch.ReferenceFrames));
            }
        }

        _batches.Enqueue(edits);
        return Task.CompletedTask;
    }

    private RenderedElement[] ReadElements(bool descend)
    {
        var elements = new List<RenderedElement>();
        ReadElements(_root.ShouldNotBeNull("render a component first"), descend, elements);
        return [.. elements];
    }

    private void ReadElements(int componentId, bool descend, List<RenderedElement> elements)
    {
        ArrayRange<RenderTreeFrame> frames = GetCurrentRenderTreeFrames(componentId);
        for (int i = 0; i < frames.Count; i++)
        {
            ref RenderTreeFrame frame = ref frames.Array[i];
            if (descend && frame.FrameType == RenderTreeFrameType.Component)
            {
                ReadElements(frame.ComponentId, descend, elements);
                continue;
            }

            if (frame.FrameType != RenderTreeFrameType.Element)
            {
                continue;
            }

            var attributes = new Dictionary<string, string>(StringComparer.Ordinal);
            ulong? click = null;
            string? reference = null;
            int end = i + frame.ElementSubtreeLength;
            int next = i + 1;
            for (; next < end && frames.Array[next].FrameType == RenderTreeFrameType.Attribute; next++)
            {
                ref RenderTreeFrame attribute = ref frames.Array[next];
                if (attribute.AttributeEventHandlerId != 0)
                {
                    if (attribute.AttributeName == "onclick")
                    {
                        click = attribute.AttributeEventHandlerId;
                    }
                }
                else
                {
                    // A flag (disabled) is the value true; a false one is no frame at all.
                    attributes[attribute.AttributeName] = attribute.AttributeValue as string ?? (attribute.AttributeValue is true ? string.Empty : attribute.AttributeValue?.ToString() ?? string.Empty);
                }
            }

            // The element's own reference capture follows its attributes; a descendant's is the descendant's.
            if (next < end && frames.Array[next].FrameType == RenderTreeFrameType.ElementReferenceCapture)
            {
                reference = frames.Array[next].ElementReferenceCaptureId;
            }

            var text = new System.Text.StringBuilder();
            for (int child = next; child < end; child++)
            {
                RenderTreeFrame content = frames.Array[child];
                if (content.FrameType == RenderTreeFrameType.Text)
                {
                    text.Append(content.TextContent);
                }
                else if (content.FrameType == RenderTreeFrameType.Markup)
                {
                    text.Append(content.MarkupContent);
                }
            }

            elements.Add(new RenderedElement(frame.ElementName, attributes, text.ToString(), click, reference));
        }
    }

    private static string Describe(RenderTreeEdit edit, ArrayRange<RenderTreeFrame> referenceFrames)
    {
        if (edit.Type is not (RenderTreeEditType.PrependFrame or RenderTreeEditType.UpdateText or RenderTreeEditType.SetAttribute))
        {
            return $"{edit.Type}@{edit.SiblingIndex}";
        }

        RenderTreeFrame frame = referenceFrames.Array[edit.ReferenceFrameIndex];
        string what = frame.FrameType switch
        {
            RenderTreeFrameType.Element => $"<{frame.ElementName}>",
            RenderTreeFrameType.Text => $"'{frame.TextContent}'",
            RenderTreeFrameType.Attribute => frame.AttributeName,
            _ => frame.FrameType.ToString(),
        };
        return $"{edit.Type}@{edit.SiblingIndex} {what}";
    }

    /// <summary>
    /// The browser's half of <c>FocusAsync</c>: the framework calls <c>Blazor._internal.domWrapper.focus</c> with the
    /// element's reference, and this records the reference's id. Any other call is a fact's mistake and fails.
    /// </summary>
    private sealed class FocusRecorder : IJSRuntime
    {
        private const string FocusCall = "Blazor._internal.domWrapper.focus";

        private readonly ConcurrentQueue<string> _focused = new();

        public FocusRecorder() => Context = new WebElementReferenceContext(this);

        public ElementReferenceContext Context { get; }

        public string? Last => _focused.LastOrDefault();

        public int Count => _focused.Count;

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) => Record<TValue>(identifier, args);

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args) => Record<TValue>(identifier, args);

        private ValueTask<TValue> Record<TValue>(string identifier, object?[]? args)
        {
            identifier.ShouldBe(FocusCall, "a page under the click renderer calls the browser only to move the focus");
            _focused.Enqueue(args.ShouldNotBeNull()[0].ShouldBeOfType<ElementReference>().Id);
            return ValueTask.FromResult<TValue>(default!);
        }
    }
}

/// <summary>
/// One element of a rendered component: its name, its attributes (a flag such as <c>disabled</c> has an empty value; a
/// handler is not an attribute here), the text inside it, its <c>onclick</c> handler when it has one, and the id of
/// the reference a component captured of it (<c>@ref</c>) when one did.
/// </summary>
internal sealed record RenderedElement(string Name, IReadOnlyDictionary<string, string> Attributes, string Text, ulong? ClickHandler, string? Reference = null)
{
    /// <summary>What a screen reader names the element by: its <c>aria-label</c>, else its text.</summary>
    public string AccessibleName => Attributes.TryGetValue("aria-label", out string? label) ? label : Text.Trim();

    public bool Has(string attribute) => Attributes.ContainsKey(attribute);

    public string? this[string attribute] => Attributes.TryGetValue(attribute, out string? value) ? value : null;

    /// <summary>The element as markup, for a failure's message: <c>&lt;button disabled&gt;Next&lt;/button&gt;</c>.</summary>
    public override string ToString()
        => $"<{Name}{string.Concat(Attributes.Select(static a => a.Value.Length == 0 ? $" {a.Key}" : $" {a.Key}=\"{a.Value}\""))}>{Text}</{Name}>";
}
#endif
