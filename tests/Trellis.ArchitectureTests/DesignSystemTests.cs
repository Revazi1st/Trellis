#if (IncludeUI)
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Shouldly;
using Xunit;

namespace Trellis.ArchitectureTests;

/// <summary>
/// The design system of the UI (docs/design-system.md, ADR-0032) held to its rules, by source scan over
/// the Razor and CSS files under <c>src/Presentation/UI</c>, the token file and the design doc:
/// <list type="bullet">
/// <item>only <c>tokens.css</c> writes a colour; a page carries classes, never a style attribute or block;</item>
/// <item>every colour token is one <c>light-dark(#light, #dark)</c> pair, and the <c>data-theme</c> blocks
/// set nothing but <c>color-scheme</c>;</item>
/// <item>text passes WCAG AA on the grounds it sits on, and every <c>--on-x</c> on its fill, in both schemes;</item>
/// <item>every class a page uses has a rule, every rule has its subsection in the doc, and the doc names
/// no class the stylesheet lacks;</item>
/// <item>every <c>var(--x)</c> a stylesheet reads is declared;</item>
/// <item>no stylesheet under the UI moves: no animation, no transition, no <c>@keyframes</c>;</item>
/// <item>no stylesheet takes the focus ring off a control: the one outline removed is the page heading's that
/// FocusOnNavigate focuses, <c>h1[tabindex="-1"]:focus-visible</c> in <c>app.css</c>;</item>
/// <item>the doc's token tables and the token file name the same tokens;</item>
/// <item>the token export (<c>scripts/export-design-tokens.sh</c>) writes every token in the file's order,
/// a colour as its light and dark value, with the Role cell of its row in the doc, and stops rather than
/// write a value it would cut short.</item>
/// </list>
/// Each fact has a positive control below it: a scan that passes a clean codebase and a broken check
/// alike proves nothing. The UI folder is found by shape, <c>src/Presentation/UI/*.UI.Common/wwwroot</c>,
/// so the tests read the same in the template and in a generated project.
/// </summary>
public sealed partial class DesignSystemTests
{
    private const string UiDirectory = "src/Presentation/UI";
    private const string TokenFileName = "tokens.css";
    private const string StylesheetName = "app.css";
    private const string Light = "light";
    private const string Dark = "dark";
    private const string TokensHeading = "## Tokens";
    private const string ComponentsHeading = "## Components";
    private const double TextFloor = 4.5;
    private const double RingFloor = 3.0;
    private const string ExportScript = "scripts/export-design-tokens.sh";
    private const int ExportTimeoutSeconds = 30;
    private const string WindowsSkipReason = "the export is a POSIX shell script; the Windows leg skips it";

    /// <summary>
    /// The one rule that may remove an outline: the page heading FocusOnNavigate (the host's Routes.razor)
    /// focuses after a navigation so that a screen reader announces the new page. The framework marks the
    /// element focusable by script only (<c>tabindex="-1"</c>) before it focuses it; a heading is announced,
    /// not operated, so it shows no ring, and every control keeps the system's.
    /// </summary>
    private const string HeadingFocusedByNavigation = "h1[tabindex=\"-1\"]:focus-visible";

    private static readonly string DesignDocument = Path.Combine("docs", "design-system.md");

    /// <summary>What ends the text before a rule's <c>{</c>: the end of the rule or declaration before it, or an enclosing block's start.</summary>
    private static readonly char[] RuleBoundaries = ['{', '}', ';'];

    /// <summary>
    /// Files under the UI that may write a colour outside the token file, keyed by repository-relative
    /// path, each with its reason. Empty on purpose: a colour is a token so that both schemes and the
    /// contrast facts see it. Adding an entry is a design-system decision: say why in the value.
    /// </summary>
    private static readonly Dictionary<string, string> LiteralColourAllowlist = new(StringComparer.Ordinal);

    private static readonly string[] Schemes = [Light, Dark];

    /// <summary>Text tokens that must pass <see cref="TextFloor"/> on <c>--bg</c> and <c>--surface</c>.</summary>
    private static readonly string[] TextTokens = ["ink", "muted", "accent", "danger", "success", "warning"];

    /// <summary>The text tokens that are also fills, so each has an <c>--on-x</c> for the text on it.</summary>
    private static readonly string[] FillTokens = ["accent", "danger", "success", "warning"];

    private static readonly string[] Grounds = ["bg", "surface"];

    private static readonly Lazy<DirectoryInfo> WwwRoot = new(FindWwwRoot);

    private static readonly Lazy<List<SourceFile>> UiFiles = new(() => [.. RepositorySource.RazorAndCssFiles(UiDirectory)]);

    private static readonly Lazy<SourceFile> TokenFile = new(() => FileUnderWwwRoot(TokenFileName));

    private static readonly Lazy<SourceFile> Stylesheet = new(() => FileUnderWwwRoot(StylesheetName));

    private static readonly Lazy<string[]> DocumentLines = new(() => File.ReadAllLines(Path.Combine(RepositorySource.Root.FullName, DesignDocument)));

    private static readonly Lazy<TokenSheet> Tokens = new(() => TokenSheet.Parse(TokenFile.Value.Code));

    [Fact]
    public void Only_the_token_file_writes_a_colour()
    {
        List<SourceFile> files = [.. UiFiles.Value.Where(static file => !ReferenceEquals(file, TokenFile.Value))];
        files.ShouldNotBeEmpty($"the scan found no .razor or .css file under {UiDirectory}; is the repository root right?");

        List<string> violations = [.. files
            .Where(static file => !LiteralColourAllowlist.ContainsKey(file.RelativePath))
            .SelectMany(static file => LiteralColoursIn(file.Code, IsCss(file.RelativePath))
                .Select(hit => $"{file.RelativePath}:{file.LineOf(hit.Index)}: {hit.Text}"))];

        violations.ShouldBeEmpty(
            $"write the colour as a token pair in {TokenFileName} and read it with var(--…); a page carries classes, never a style attribute "
            + "or a <style> block (docs/design-system.md). A deliberate exception goes on LiteralColourAllowlist with its reason");
    }

    /// <summary>
    /// Positive control for the colour scan, which expects zero hits: a hex, a colour function or a named
    /// colour in a stylesheet, and a style attribute or block in a page, are found; a token, a tint of two
    /// tokens, an id selector, a CSS escape and an HTML entity are not.
    /// </summary>
    [Theory]
    [InlineData(".a { color: #fff; }", ".css", true)]
    [InlineData(".a { color: #4f46e5; }", ".css", true)]
    [InlineData(".a { background: rgb(1 2 3); }", ".css", true)]
    [InlineData(".a { color: oklch(60% 0.1 150); }", ".css", true)]
    [InlineData(".a { color: white; }", ".css", true)]
    [InlineData(".a { border-color: RebeccaPurple; }", ".css", true)]
    [InlineData(".a { color: var(--ink); }", ".css", false)]
    [InlineData(".a { border-color: var(--danger); }", ".css", false)]
    [InlineData("#blazor-error-ui { display: none; }", ".css", false)]
    [InlineData(".back::before { content: \"\\2190\\00a0\"; }", ".css", false)]
    [InlineData(".a { background: color-mix(in srgb, var(--accent) 12%, var(--surface)); }", ".css", false)]
    [InlineData("<p style=\"color: red\">x</p>", ".razor", true)]
    [InlineData("<style>.a { }</style>", ".razor", true)]
    [InlineData("<span class=\"swatch\">#4f46e5</span>", ".razor", true)]
    [InlineData("<p class=\"error\" role=\"alert\">@_error</p>", ".razor", false)]
    [InlineData("<a href=\"#main\">Skip</a>", ".razor", false)]
    [InlineData("<span>&#8592; back</span>", ".razor", false)]
    [InlineData("<p>The ink is white on the dark fill.</p>", ".razor", false)]
    public void The_scan_flags_a_literal_colour_and_lets_a_token_through(string source, string extension, bool flagged)
        => LiteralColoursIn(source, IsCss(extension)).Any().ShouldBe(flagged);

    [Fact]
    public void Every_colour_token_is_written_once_for_both_schemes()
    {
        TokenSheet sheet = Tokens.Value;

        sheet.Declarations.ShouldNotBeEmpty($"no --token declared under :root in {TokenFileName}");
        sheet.Colours.ShouldNotBeEmpty($"no light-dark() colour token found in {TokenFileName}; has the shape changed?");
        sheet.Problems.ShouldBeEmpty(
            "every colour in tokens.css is one `--name: light-dark(#rrggbb, #rrggbb);` under :root, declared once; "
            + ":root sets `color-scheme: light dark`, and the two [data-theme] blocks set nothing but color-scheme");
    }

    /// <summary>
    /// Positive control for the token-shape check: the pair in six-digit hex passes; a shorthand, a single
    /// value, a var() or a third value, and any other colour notation, are refused; a token with no colour
    /// in it (a length, a border) is not a colour token and passes.
    /// </summary>
    [Theory]
    [InlineData("light-dark(#ffffff, #000000)", true)]
    [InlineData("light-dark(#FFFFFF,#000000)", true)]
    [InlineData("light-dark(#fff, #000)", false)]
    [InlineData("#ffffff", false)]
    [InlineData("light-dark(#ffffff, var(--y))", false)]
    [InlineData("light-dark(#ffffff, #000000, #111111)", false)]
    [InlineData("rgb(0 0 0)", false)]
    [InlineData("light-dark(white, black)", false)]
    [InlineData("1px solid var(--line)", true)]
    [InlineData("0.875rem", true)]
    public void The_scan_flags_a_colour_token_written_any_other_way(string value, bool accepted)
        => TokenSheet.IsWellFormedValue(value).ShouldBe(accepted);

    [Fact]
    public void The_scan_flags_a_token_declared_twice_a_theme_block_that_sets_a_value_and_a_media_block()
    {
        TokenSheet sheet = TokenSheet.Parse(
            ":root { color-scheme: light dark; --bg: light-dark(#ffffff, #000000); --bg: light-dark(#fafafa, #000000); }\n"
            + ":root[data-theme=\"light\"] { color-scheme: light; --bg: light-dark(#ffffff, #000000); }\n"
            + "@media (prefers-color-scheme: dark) { :root { --ink: light-dark(#000000, #ffffff); } }");

        sheet.Problems.ShouldContain(static p => p.Contains("--bg is declared 2 times", StringComparison.Ordinal));
        sheet.Problems.ShouldContain(static p => p.Contains("[data-theme=\"light\"] sets --bg", StringComparison.Ordinal));
        sheet.Problems.ShouldContain(static p => p.StartsWith("@media", StringComparison.Ordinal));
        sheet.Problems.ShouldContain(static p => p.Contains("[data-theme=\"dark\"]", StringComparison.Ordinal));
        sheet.Declarations.ShouldNotContain(static d => string.Equals(d.Name, "ink", StringComparison.Ordinal), "a nested block's declarations are not root tokens");
    }

    [Fact]
    public void Text_passes_AA_on_its_grounds_and_every_on_token_on_its_fill()
    {
        List<string> violations = ContrastViolations(Tokens.Value.Colours);

        violations.ShouldBeEmpty(
            $"move the value in {TokenFileName} until the pair passes (WCAG AA: {Floor(TextFloor)}:1 for text, {Floor(RingFloor)}:1 for the accent as a ring or a border); "
            + "the rule stays. A light accent used as text on a light ground is the usual failure");
    }

    /// <summary>
    /// Positive control for the contrast fact: a lime accent on a light ground (the dark scheme's accent
    /// written into the light one) is reported by name, scheme and ratio, and a missing token is reported
    /// rather than skipped.
    /// </summary>
    [Fact]
    public void The_contrast_check_flags_a_pair_below_its_floor_and_a_missing_token()
    {
        Dictionary<string, ColourPair> planted = new(Tokens.Value.Colours, StringComparer.Ordinal)
        {
            ["accent"] = new("#8fd16a", "#8fd16a"),
        };
        planted.Remove("on-warning");

        List<string> violations = ContrastViolations(planted);

        violations.ShouldContain(static v => v.StartsWith("--accent on --surface (light): 1.83", StringComparison.Ordinal));
        violations.ShouldContain(static v => v.StartsWith("--accent on --bg (light): 1.7", StringComparison.Ordinal));
        violations.ShouldContain(static v => v.StartsWith("--on-accent on --accent (light): 1.83", StringComparison.Ordinal));
        violations.ShouldContain(static v => v.StartsWith("--on-warning is missing", StringComparison.Ordinal));
        violations.ShouldNotContain(static v => v.Contains("(dark)", StringComparison.Ordinal), "the dark scheme was left as shipped");
    }

    [Theory]
    [InlineData("#000000", "#ffffff", 21.0)]
    [InlineData("#ffffff", "#ffffff", 1.0)]
    [InlineData("#777777", "#ffffff", 4.48)]
    [InlineData("#ffffff", "#4f46e5", 6.29)]
    [InlineData("#0e2415", "#8fd16a", 8.97)]
    public void The_contrast_arithmetic_is_WCAG_2(string a, string b, double expected)
        => Wcag.Contrast(a, b).ShouldBe(expected, 0.005);

    [Fact]
    public void Every_class_a_page_uses_has_a_rule_and_every_rule_is_documented()
    {
        List<(SourceFile File, int Index, string Class)> used = [.. UiFiles.Value
            .Where(static file => !IsCss(file.RelativePath))
            .SelectMany(static file => StaticClassesIn(file.Code).Select(hit => (file, hit.Index, hit.Text)))];
        HashSet<string> styled = new(ClassesSelectedIn(Stylesheet.Value.Code), StringComparer.Ordinal);
        List<(int Line, string Class)> documented = [.. SectionLines(ComponentsHeading)
            .SelectMany(static line => ClassesNamedIn(line.Text).Select(name => (line.Number, name)))];

        used.ShouldNotBeEmpty("the scan found no class attribute in any .razor file; has the markup changed?");
        styled.ShouldNotBeEmpty($"the scan found no class selector in {StylesheetName}");
        documented.ShouldNotBeEmpty($"no `.class` named under '{ComponentsHeading}' in {DesignDocument}");

        HashSet<string> documentedNames = new(documented.Select(static d => d.Class), StringComparer.Ordinal);
        List<string> violations =
        [
            .. used.Where(u => !styled.Contains(u.Class))
                .Select(u => $"{u.File.RelativePath}:{u.File.LineOf(u.Index)}: class \"{u.Class}\" has no rule in {StylesheetName}"),
            .. styled.Where(s => !documentedNames.Contains(s)).Order(StringComparer.Ordinal)
                .Select(s => $"{StylesheetName} styles .{s}, which has no subsection under '{ComponentsHeading}' in {DesignDocument}"),
            .. documented.Where(d => !styled.Contains(d.Class))
                .Select(d => $"{DesignDocument}:{d.Line}: names .{d.Class}, which {StylesheetName} does not style"),
        ];

        violations.ShouldBeEmpty(
            "a page is built from the documented components: a new class is a component with its rule in app.css and its "
            + "subsection in the doc's Components section (`.name` in backticks), and a dropped rule leaves the doc with it");
    }

    /// <summary>Positive controls for the class scan's three readers: the page side, the stylesheet side and the doc side.</summary>
    [Theory]
    [InlineData("<a href=\"x\" class=\"filter\">All</a>", "filter")]
    [InlineData("<div class=\"filters label\">", "filters,label")]
    [InlineData("<td class=\"@css\">", "")]
    [InlineData("<td class=\"@(right ? \"num\" : null)\">", "")]
    [InlineData("<NavLink href=\"invoices\" class=\"back\" Match=\"NavLinkMatch.All\">Back</NavLink>", "back")]
    public void The_page_reader_takes_static_class_values_only(string razor, string expected)
        => string.Join(',', StaticClassesIn(razor).Select(static hit => hit.Text)).ShouldBe(expected);

    [Theory]
    [InlineData(".grid th, .grid td { color: var(--x); }", "grid")]
    [InlineData(".filter[aria-current] { }", "filter")]
    [InlineData("input[aria-invalid=\"true\"] { }", "")]
    [InlineData("#blazor-error-ui .reload { }", "reload")]
    [InlineData(".nav-link.active { }", "nav-link,active")]
    [InlineData(".a { margin: .5rem; }", "a")]
    [InlineData(".a { margin: .5rem } .b { }", "a,b")]
    [InlineData("@media (min-width: 50rem) { .b { } }", "b")]
    public void The_stylesheet_reader_takes_classes_from_selectors_only(string css, string expected)
        => string.Join(',', ClassesSelectedIn(css).Distinct(StringComparer.Ordinal)).ShouldBe(expected);

    [Theory]
    [InlineData("`.filter[aria-current]` is the current one", "filter")]
    [InlineData("`.nav-link.active` is underlined", "nav-link,active")]
    [InlineData("`#blazor-error-ui .reload` reloads", "reload")]
    [InlineData("linked from `tokens.css` and `app.css`", "")]
    [InlineData("`input[aria-invalid=\"true\"]` turns the hairline red", "")]
    [InlineData("```html", "")]
    public void The_doc_reader_takes_classes_from_selector_spans_only(string line, string expected)
        => string.Join(',', ClassesNamedIn(line)).ShouldBe(expected);

    [Fact]
    public void Every_variable_a_stylesheet_reads_is_declared()
    {
        HashSet<string> declared = new(Tokens.Value.Declarations.Select(static d => d.Name), StringComparer.Ordinal);
        declared.UnionWith(DeclaredVariablesIn(Stylesheet.Value.Code));

        List<string> violations = [.. UndeclaredVariablesIn(Stylesheet.Value, declared).Concat(UndeclaredVariablesIn(TokenFile.Value, declared))];

        violations.ShouldBeEmpty($"a var(--x) nothing declares falls back to nothing in the browser; declare the token in {TokenFileName} or the alias in the rule");
    }

    [Fact]
    public void The_scan_flags_a_variable_nothing_declares()
    {
        var sheet = new SourceFile("app.css", ".a { --tone: var(--danger); color: var(--inkk); border: var(--tone); }");
        HashSet<string> declared = new(["danger", "ink"], StringComparer.Ordinal);
        declared.UnionWith(DeclaredVariablesIn(sheet.Code));

        UndeclaredVariablesIn(sheet, declared).ShouldBe(["app.css:1: var(--inkk)"]);
    }

    [Fact]
    public void Nothing_in_the_stylesheets_moves()
    {
        List<SourceFile> sheets = [.. UiFiles.Value.Where(static file => IsCss(file.RelativePath))];
        sheets.ShouldNotBeEmpty($"the scan found no stylesheet under {UiDirectory}; is the repository root right?");
        List<string> violations = [.. sheets
            .SelectMany(static sheet => MotionIn(sheet.Code).Select(hit => $"{sheet.RelativePath}:{sheet.LineOf(hit.Index)}: {hit.Text}"))];

        violations.ShouldBeEmpty(
            "nothing moves (docs/design-system.md, Scales and rules): a state changes at once, so a picture of a state is the state and "
            + "nothing is read mid-fade. Show the state with a class and its rule, without an animation, a transition or @keyframes");
    }

    /// <summary>
    /// Positive control for the motion scan: an animation, a transition (by its shorthand or a longhand, its
    /// name in any case, as CSS reads it) and a keyframes block are found; an opacity and a display, which
    /// change at once, are not.
    /// </summary>
    [Theory]
    [InlineData(".a { animation: fade 1s; }", true)]
    [InlineData(".a { transition-duration: .2s; }", true)]
    [InlineData(".a { TRANSITION: all .2s; }", true)]
    [InlineData("@keyframes fade { from { opacity: 0; } }", true)]
    [InlineData("button:disabled { opacity: .6; }", false)]
    [InlineData(".reconnect-wait { display: none; }", false)]
    public void The_scan_flags_an_animation_a_transition_and_keyframes(string css, bool flagged)
        => MotionIn(css).Any().ShouldBe(flagged);

    [Fact]
    public void Only_the_heading_navigation_focuses_drops_the_focus_ring()
    {
        List<SourceFile> sheets = [.. UiFiles.Value.Where(static file => IsCss(file.RelativePath))];
        sheets.ShouldNotBeEmpty($"the scan found no stylesheet under {UiDirectory}; is the repository root right?");

        List<string> violations = FocusRingViolations(sheets, Stylesheet.Value.RelativePath);

        violations.ShouldBeEmpty(
            "the focus ring shows a keyboard user which control acts next, so no rule takes it off one (docs/design-system.md, Focus). The one "
            + $"outline a stylesheet removes is `{HeadingFocusedByNavigation} {{ outline: none; }}` in {StylesheetName}: the page heading "
            + "FocusOnNavigate focuses after a navigation is announced, not operated");
    }

    /// <summary>
    /// Positive control for the focus-ring fact: the shipped shape passes; a second removal, on a control, is
    /// reported by file, line and rule; and a heading rule that is missing, written twice, written without the
    /// attribute or written in another stylesheet is reported too.
    /// </summary>
    [Fact]
    public void The_scan_flags_an_outline_removed_from_a_control_and_a_missing_heading_rule()
    {
        const string App = "ui/app.css";
        const string Ring = ":focus-visible { outline: var(--focus-ring); outline-offset: var(--focus-offset); }\n";
        const string Heading = "h1[tabindex=\"-1\"]:focus-visible { outline: none; }\n";
        const string Missing = $"{App} has no `h1[tabindex=\"-1\"]:focus-visible {{ outline: none; }}`";
        const string TokenPath = "ui/tokens.css";
        var tokens = new SourceFile(TokenPath, ":root { --focus-ring: 2px solid var(--accent); --focus-offset: 2px; }\n");

        FocusRingViolations([tokens, new SourceFile(App, Ring + Heading)], App).ShouldBeEmpty("the shipped shape");
        FocusRingViolations([tokens, new SourceFile(App, Ring + Heading + "button:focus-visible { outline: none; }\n")], App)
            .ShouldBe([$"{App}:3: button:focus-visible {{ outline: none }} takes the focus ring off what it selects"]);
        FocusRingViolations([tokens, new SourceFile(App, Ring + Heading + Heading)], App)
            .ShouldHaveSingleItem().ShouldStartWith($"{App} removes the heading's outline 2 times");

        string missing = FocusRingViolations([tokens, new SourceFile(App, Ring)], App).ShouldHaveSingleItem();
        missing.ShouldStartWith(Missing);
        FocusRingViolations([tokens, new SourceFile(App, Ring + "h1:focus-visible { outline: 0; }\n")], App)
            .ShouldBe([$"{App}:2: h1:focus-visible {{ outline: 0 }} takes the focus ring off what it selects", missing]);
        FocusRingViolations([new SourceFile(TokenPath, Heading), new SourceFile(App, Ring)], App)
            .ShouldBe([$"{TokenPath}:1: h1[tabindex=\"-1\"]:focus-visible {{ outline: none }} takes the focus ring off what it selects", missing]);
    }

    /// <summary>
    /// Positive control for the outline reader: <c>outline</c> with <c>none</c> or a zero width in its value
    /// (under <c>!important</c> and inside an at-rule too), <c>outline-style: none</c> and a zero
    /// <c>outline-width</c> are found, and so are <c>initial</c> and <c>unset</c> on any of them and on
    /// <c>all</c>, each with the selector of its rule; the system's ring, an offset, <c>all: revert</c>, a
    /// transparent ring (which forced colours still paint), a width that is not zero, a custom property and a
    /// class named for an outline are not.
    /// </summary>
    [Theory]
    [InlineData("button:focus-visible { outline: none; }", "button:focus-visible { outline: none }")]
    [InlineData(".a:focus { outline: 0; }", ".a:focus { outline: 0 }")]
    [InlineData(".a:focus{outline:0px}", ".a:focus { outline:0px }")]
    [InlineData(".a:focus { outline: none !important; }", ".a:focus { outline: none !important }")]
    [InlineData(".a:focus { outline-style: none; }", ".a:focus { outline-style: none }")]
    [InlineData(".a:focus { outline-width: 0.0rem; }", ".a:focus { outline-width: 0.0rem }")]
    [InlineData("@media (forced-colors: none) { .b { color: var(--ink); } .a:focus { outline: none; } }", ".a:focus { outline: none }")]
    [InlineData(".a:focus { outline: unset; }", ".a:focus { outline: unset }")]
    [InlineData(".a:focus { outline-style: initial; }", ".a:focus { outline-style: initial }")]
    [InlineData("button.bare { all: unset; }", "button.bare { all: unset }")]
    [InlineData(".a { all: revert; }", "")]
    [InlineData(".all:hover { color: var(--ink); }", "")]
    [InlineData("h1[tabindex=\"-1\"]:focus-visible { outline: none; }", "h1[tabindex=\"-1\"]:focus-visible { outline: none }")]
    [InlineData(":focus-visible { outline: var(--focus-ring); outline-offset: var(--focus-offset); }", "")]
    [InlineData(".a { outline-offset: 0; }", "")]
    [InlineData(".a:focus { outline: 2px solid transparent; }", "")]
    [InlineData(".a:focus { outline-width: 10px; }", "")]
    [InlineData(".a { --outline: none; }", "")]
    [InlineData(".outline:focus-visible, [data-outline=\"none\"] { color: var(--ink); }", "")]
    public void The_outline_reader_takes_each_declaration_that_removes_an_outline_with_its_selector(string css, string expected)
        => string.Join(" | ", OutlineRemovalsIn(css).Select(static r => $"{r.Selector} {{ {r.Declaration} }}")).ShouldBe(expected);

    [Fact]
    public void The_design_doc_and_the_token_file_name_the_same_tokens()
    {
        HashSet<string> inFile = new(Tokens.Value.Declarations.Select(static d => d.Name), StringComparer.Ordinal);
        HashSet<string> inTables = new(SectionLines(TokensHeading).SelectMany(static line => TokenNamesIn(line.Text)), StringComparer.Ordinal);
        List<(int Line, string Name)> anywhere = [.. DocumentLines.Value
            .Select(static (text, index) => (Number: index + 1, Text: text))
            .SelectMany(static line => TokenNamesIn(line.Text).Select(name => (line.Number, name)))];

        inTables.ShouldNotBeEmpty($"no `--token` found under '{TokensHeading}' in {DesignDocument}");

        List<string> violations =
        [
            .. NamesOnOneSideOnly(inTables, inFile),
            .. anywhere.Where(a => !inFile.Contains(a.Name)).Select(a => $"{DesignDocument}:{a.Line}: --{a.Name} is not declared in {TokenFileName}"),
        ];

        violations.ShouldBeEmpty($"the Tokens tables of {DesignDocument} and {TokenFileName} name the same tokens: a token is added, renamed or removed in both");
    }

    [Theory]
    [InlineData("| `--bg` | the page | `body` |", "bg")]
    [InlineData("`--on-accent` and `--space-2`", "on-accent,space-2")]
    [InlineData("a token pair with its `--on-*`", "")]
    [InlineData("`var(--ink)` reads it", "")]
    public void The_doc_reader_takes_whole_token_spans_only(string line, string expected)
        => string.Join(',', TokenNamesIn(line)).ShouldBe(expected);

    [Fact]
    public void The_scan_flags_a_token_named_on_one_side_only()
        => NamesOnOneSideOnly(new HashSet<string>(["bg", "fg"], StringComparer.Ordinal), new HashSet<string>(["bg", "ink"], StringComparer.Ordinal))
            .ShouldBe([$"--fg is in the Tokens tables of {DesignDocument} but not in {TokenFileName}", $"--ink is in {TokenFileName} but not in the Tokens tables of {DesignDocument}"]);

    [Fact]
    public async Task The_token_export_names_every_token_with_both_values()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), WindowsSkipReason);

        ExportRun run = await RunExportAsync();
        run.ExitCode.ShouldBe(0, $"{ExportScript} failed: {run.Errors}");

        List<ExportedToken> exported = ExportedTokens(run.Output);
        TokenSheet sheet = Tokens.Value;
        Dictionary<string, string> roles = RoleCells(SectionLines(TokensHeading));
        roles.ShouldNotBeEmpty($"no `--token` row with a Role cell under '{TokensHeading}' in {DesignDocument}");

        exported.Select(static token => token.Name).ShouldBe(
            sheet.Declarations.Select(static d => "--" + d.Name),
            $"{ExportScript} writes one object per token {TokenFileName} declares under :root, in the file's order");

        List<string> violations = ExportMismatches(sheet, exported, roles);

        violations.ShouldBeEmpty(
            $"{ExportScript} writes each colour in {TokenFileName} as its light and dark value, any other value as written with its "
            + $"whitespace collapsed, and the usage from the Role cell of the token's row in {DesignDocument}");
    }

    /// <summary>
    /// Positive control for the export: a planted token file and doc give exactly this JSON. A colour is its
    /// pair in lower case, however it is spaced; any other value is the string as written, a quote and a
    /// backslash escaped and a value over two lines on one; a comment, a theme block and another rule add
    /// nothing; a token with no row in the Tokens tables, or a row only below them, has an empty usage.
    /// </summary>
    [Fact]
    public async Task The_token_export_writes_each_value_as_written_and_escapes_it()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), WindowsSkipReason);

        const string plantedTokens = """
            /* A planted token file. */
            :root {
              color-scheme: light dark;
              --ink: light-dark(#111111, #eeeeee);
              --line: light-dark(#D8E3DA,#21321E);
              /* --ghost: 1px; is prose */
              --space-1: 0.25rem;
              --font-sans: system-ui, -apple-system, "Segoe UI", sans-serif;
              --glyph: "\2190";
              --hairline: 1px
                solid var(--line);
            }

            :root[data-theme="dark"] { color-scheme: dark; }
            .card { --local: 1px; }
            """;
        const string plantedDocument = """
            # Design system

            ## Tokens

            | Token | Role | Used by |
            |---|---|---|
            | `--ink` | Text | `body` |
            | `--font-sans` | the "system" face, \ on every platform | `body` |

            ## Components

            | `--space-1` | below the Tokens tables, so not its role | |
            """;
        const string expected = """
            [
              {
                "name": "--ink",
                "value": {
                  "light": "#111111",
                  "dark": "#eeeeee"
                },
                "usage": "Text"
              },
              {
                "name": "--line",
                "value": {
                  "light": "#d8e3da",
                  "dark": "#21321e"
                },
                "usage": ""
              },
              {
                "name": "--space-1",
                "value": "0.25rem",
                "usage": ""
              },
              {
                "name": "--font-sans",
                "value": "system-ui, -apple-system, \"Segoe UI\", sans-serif",
                "usage": "the \"system\" face, \\ on every platform"
              },
              {
                "name": "--glyph",
                "value": "\"\\2190\"",
                "usage": ""
              },
              {
                "name": "--hairline",
                "value": "1px solid var(--line)",
                "usage": ""
              }
            ]
            """;

        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        DirectoryInfo planted = Directory.CreateTempSubdirectory("design-tokens-");
        try
        {
            string tokens = Path.Combine(planted.FullName, TokenFileName);
            string document = Path.Combine(planted.FullName, "design-system.md");
            await File.WriteAllTextAsync(tokens, plantedTokens, cancellationToken);
            await File.WriteAllTextAsync(document, plantedDocument, cancellationToken);

            ExportRun run = await RunExportAsync("--tokens", tokens, "--doc", document);

            run.ExitCode.ShouldBe(0, $"{ExportScript} failed: {run.Errors}");
            run.Output.ShouldBe(expected.ReplaceLineEndings("\n") + "\n");
            ExportedTokens(run.Output).ShouldContain(
                static token => string.Equals(token.Value, "system-ui, -apple-system, \"Segoe UI\", sans-serif", StringComparison.Ordinal),
                "the quotes in a value survive as JSON a parser reads back");
        }
        finally
        {
            planted.Delete(recursive: true);
        }
    }

    /// <summary>
    /// Positive control for the export's one limit: a <c>;</c> inside quotes or parentheses would end a value early,
    /// and a brace inside quotes would end or open a block, so the script stops with exit 2 and names what it would
    /// have cut short, rather than write a shorter value or drop the tokens after it; <c>-o</c> leaves no file.
    /// </summary>
    [Theory]
    [InlineData("--icon: url(\"data:image/svg+xml;utf8,<svg/>\");", "--icon:")]
    [InlineData("--mask: url(data:image/svg+xml;utf8,<svg/>);", "--mask:")]
    [InlineData("--quoted: \"a;b\";", "--quoted:")]
    [InlineData("--closing: \"}\";", "--closing:")]
    [InlineData("--opening: \"{\";", "braces do not balance")]
    public async Task The_token_export_stops_rather_than_cut_a_value_short(string declaration, string named)
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), WindowsSkipReason);

        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        DirectoryInfo planted = Directory.CreateTempSubdirectory("design-tokens-");
        try
        {
            string tokens = Path.Combine(planted.FullName, TokenFileName);
            string json = Path.Combine(planted.FullName, "tokens.json");
            await File.WriteAllTextAsync(tokens, $":root {{\n  color-scheme: light dark;\n  {declaration}\n  --after: 1rem;\n}}\n", cancellationToken);

            ExportRun run = await RunExportAsync("--tokens", tokens, "-o", json);

            run.ExitCode.ShouldBe(2, $"{ExportScript} stops at {declaration} rather than cut the value short");
            run.Errors.ShouldContain(named);
            run.Output.ShouldBeEmpty();
            File.Exists(json).ShouldBeFalse($"{ExportScript} left a file behind after stopping at {declaration}");
        }
        finally
        {
            planted.Delete(recursive: true);
        }
    }

    /// <summary>
    /// Positive control for the export fact's check: a colour with a wrong value, a colour exported as a string, a
    /// string exported as a colour, a string that differs from the declaration and a usage that differs from the
    /// Role cell are each reported by name; a value the export collapsed onto one line is not.
    /// </summary>
    [Fact]
    public void The_export_check_flags_a_wrong_colour_a_wrong_string_and_a_wrong_usage()
    {
        TokenSheet sheet = TokenSheet.Parse(
            ":root { color-scheme: light dark; --ink: light-dark(#111111, #eeeeee); --line: light-dark(#222222, #dddddd); "
            + "--space-1: 0.25rem; --radius: 4px; --stack: system-ui,\n    sans-serif; }");
        List<ExportedToken> exported =
        [
            new("--ink", null, new ColourPair("#111111", "#eeeeef"), "Text"),
            new("--line", "light-dark(#222222, #dddddd)", null, ""),
            new("--space-1", "0.25 rem", null, ""),
            new("--radius", null, new ColourPair("#000000", "#ffffff"), ""),
            new("--stack", "system-ui, sans-serif", null, "Body"),
        ];
        Dictionary<string, string> roles = new(StringComparer.Ordinal) { ["ink"] = "Body", ["stack"] = "Body" };

        ExportMismatches(sheet, exported, roles).ShouldBe(
        [
            $"--ink: exported light #111111, dark #eeeeef, but {TokenFileName} has light #111111, dark #eeeeee",
            $"--ink: exported usage \"Text\", but its Role cell in {DesignDocument} is \"Body\"",
            $"--line: exported \"light-dark(#222222, #dddddd)\", but {TokenFileName} has light #222222, dark #dddddd",
            $"--space-1: exported \"0.25 rem\", but {TokenFileName} has \"0.25rem\"",
            $"--radius: exported light #000000, dark #ffffff, but {TokenFileName} has \"4px\"",
        ]);
    }

    [Theory]
    [InlineData("a=Text", "| Token | Role | Used by |", "|---|---|---|", "| `--a` | Text | `body` |")]
    [InlineData("a=Text", "| Token | Used by | Role |", "|---|---|---|", "| `--a` | `body` | Text |")]
    [InlineData("a=first,b=", "| `--a` | first |", "| `--a` | second |", "| `--b` |")]
    [InlineData("", "| `--a` and `--b` | Text |", "| `--a` (old) | Text |", "| `var(--a)` | Text |")]
    public void The_role_reader_takes_the_column_headed_Role(string expected, params string[] lines)
        => string.Join(',', RoleCells(lines.Select(static (text, index) => (index + 1, text)))
                .OrderBy(static role => role.Key, StringComparer.Ordinal)
                .Select(static role => $"{role.Key}={role.Value}"))
            .ShouldBe(expected);

    private static DirectoryInfo FindWwwRoot()
    {
        var ui = new DirectoryInfo(Path.Combine(RepositorySource.Root.FullName, UiDirectory));
        List<DirectoryInfo> candidates = ui.Exists
            ? [.. ui.EnumerateDirectories("*.UI.Common").Select(static d => new DirectoryInfo(Path.Combine(d.FullName, "wwwroot"))).Where(static d => d.Exists)]
            : [];

        return candidates.Count == 1
            ? candidates[0]
            : throw new InvalidOperationException($"expected one {UiDirectory}/*.UI.Common/wwwroot, found {candidates.Count}");
    }

    private static SourceFile FileUnderWwwRoot(string name)
    {
        string relative = Path.GetRelativePath(RepositorySource.Root.FullName, Path.Combine(WwwRoot.Value.FullName, name)).Replace('\\', '/');
        return UiFiles.Value.SingleOrDefault(file => string.Equals(file.RelativePath, relative, StringComparison.Ordinal))
               ?? throw new InvalidOperationException($"{relative} is missing");
    }

    private static bool IsCss(string path) => path.EndsWith(".css", StringComparison.OrdinalIgnoreCase);

    private static string Floor(double floor) => floor.ToString("0.0", CultureInfo.InvariantCulture);

    /// <summary>Every literal colour, and in a page every style attribute or block, with where it starts.</summary>
    private static IEnumerable<Hit> LiteralColoursIn(string code, bool css)
    {
        IEnumerable<Hit> hits = HexColour().Matches(code).Concat(ColourFunction().Matches(code)).Select(static m => new Hit(m.Index, m.Value));
        hits = css
            ? hits.Concat(DeclarationValue().Matches(code)
                .Select(static m => (Value: m.Groups["value"], Name: NamedColour().Match(m.Groups["value"].Value)))
                .Where(static v => v.Name.Success)
                .Select(static v => new Hit(v.Value.Index + v.Name.Index, v.Name.Value)))
            : hits.Concat(InlineStyle().Matches(code).Concat(StyleElement().Matches(code)).Select(static m => new Hit(m.Index, m.Value)));

        return hits.OrderBy(static hit => hit.Index);
    }

    /// <summary>
    /// The contrast pairs the design doc requires, each below its floor reported by token, ground, scheme and
    /// ratio; a token the pairs need and the file lacks is reported once, by name.
    /// </summary>
    private static List<string> ContrastViolations(IReadOnlyDictionary<string, ColourPair> colours)
    {
        List<string> violations = [.. TextTokens.Concat(Grounds).Append("surface-2").Concat(FillTokens.Select(static fill => "on-" + fill))
            .Where(name => !colours.ContainsKey(name))
            .Select(name => $"--{name} is missing: the design doc names it, and every fill has the token for the text on it")];

        foreach (string scheme in Schemes)
        {
            foreach (string text in TextTokens)
            {
                foreach (string ground in Grounds)
                {
                    Check(text, ground, TextFloor);
                }
            }

            Check("ink", "surface-2", TextFloor);
            Check("accent", "bg", RingFloor);
            Check("accent", "surface", RingFloor);

            // The fills a project adds are checked by name too: every --on-x against its --x.
            foreach (string fill in colours.Keys.Where(static name => name.StartsWith("on-", StringComparison.Ordinal)).Select(static name => name[3..]).Order(StringComparer.Ordinal))
            {
                Check("on-" + fill, fill, TextFloor);
            }

            void Check(string text, string ground, double floor)
            {
                if (!colours.TryGetValue(text, out ColourPair? textPair) || !colours.TryGetValue(ground, out ColourPair? groundPair))
                {
                    return;   // reported above, once
                }

                double ratio = Wcag.Contrast(textPair.Of(scheme), groundPair.Of(scheme));
                if (ratio < floor)
                {
                    violations.Add(string.Create(CultureInfo.InvariantCulture,
                        $"--{text} on --{ground} ({scheme}): {ratio:0.00}, the floor is {floor:0.0} ({textPair.Of(scheme)} on {groundPair.Of(scheme)})"));
                }
            }
        }

        return violations;
    }

    /// <summary>The static class names a page writes: every <c>class="a b"</c> whose value holds no Razor expression.</summary>
    private static IEnumerable<Hit> StaticClassesIn(string razor)
        => StaticClassAttribute().Matches(razor)
            .SelectMany(static m => m.Groups["classes"].Value
                .Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(name => new Hit(m.Groups["classes"].Index, name)));

    /// <summary>The class names a stylesheet selects: every <c>.name</c> in the text before a <c>{</c>, never inside a declaration.</summary>
    private static IEnumerable<string> ClassesSelectedIn(string css)
        => SelectorPrelude().Matches(css)
            .SelectMany(static m => SelectorClass().Matches(m.Groups["prelude"].Value).Select(static c => c.Groups["name"].Value));

    /// <summary>
    /// The class names a doc line names in a selector span: a code span that starts with <c>.</c> or <c>#</c>,
    /// or holds a descendant <c> .</c>, yields each of its classes; <c>`tokens.css`</c> is a file, not a class.
    /// </summary>
    private static IEnumerable<string> ClassesNamedIn(string line)
        => CodeSpan().Matches(line)
            .Select(static m => m.Groups["code"].Value)
            .Where(static span => span.StartsWith('.') || span.StartsWith('#') || span.Contains(" .", StringComparison.Ordinal))
            .SelectMany(static span => SelectorClass().Matches(span).Select(static c => c.Groups["name"].Value));

    /// <summary>The token names a doc line names as whole code spans: <c>`--bg`</c>, never <c>`var(--bg)`</c> or <c>`--on-*`</c>.</summary>
    private static IEnumerable<string> TokenNamesIn(string line)
        => CodeSpan().Matches(line)
            .Select(static m => m.Groups["code"].Value)
            .Where(static span => WholeToken().IsMatch(span))
            .Select(static span => span[2..]);

    /// <summary>Every animation or transition declaration and every <c>@keyframes</c> block, with where it starts.</summary>
    private static IEnumerable<Hit> MotionIn(string css)
        => Motion().Matches(css).Select(static m => new Hit(m.Index, m.Value)).OrderBy(static hit => hit.Index);

    /// <summary>
    /// Every declaration in <paramref name="sheets"/> that removes an outline but the heading rule in
    /// <paramref name="stylesheet"/>, as <c>path:line: selector { declaration }</c>; then the heading rule
    /// itself when <paramref name="stylesheet"/> does not write it exactly once.
    /// </summary>
    private static List<string> FocusRingViolations(IEnumerable<SourceFile> sheets, string stylesheet)
    {
        List<(SourceFile Sheet, OutlineRemoval Removal)> removals = [.. sheets.SelectMany(static sheet => OutlineRemovalsIn(sheet.Code).Select(removal => (sheet, removal)))];
        bool IsTheHeadingRule((SourceFile Sheet, OutlineRemoval Removal) found)
            => string.Equals(found.Sheet.RelativePath, stylesheet, StringComparison.Ordinal)
               && string.Equals(found.Removal.Selector, HeadingFocusedByNavigation, StringComparison.Ordinal);

        List<string> violations = [.. removals.Where(found => !IsTheHeadingRule(found))
            .Select(static found => $"{found.Sheet.RelativePath}:{found.Sheet.LineOf(found.Removal.Index)}: {found.Removal.Selector} {{ {found.Removal.Declaration} }} takes the focus ring off what it selects")];

        int headingRules = removals.Count(IsTheHeadingRule);
        if (headingRules == 0)
        {
            violations.Add($"{stylesheet} has no `{HeadingFocusedByNavigation} {{ outline: none; }}`: the page heading FocusOnNavigate focuses after a navigation is drawn in the focus ring, like a selected field");
        }
        else if (headingRules > 1)
        {
            violations.Add(string.Create(CultureInfo.InvariantCulture, $"{stylesheet} removes the heading's outline {headingRules} times; the rule is written once"));
        }

        return violations;
    }

    /// <summary>
    /// Every declaration that removes an outline, with the selector of the rule it sits in: <c>outline</c> with
    /// <c>none</c> or a zero width in its value, <c>outline-style: none</c> and a zero <c>outline-width</c>; and
    /// the keywords that compute to no outline: <c>initial</c> or <c>unset</c> on <c>outline</c> or
    /// <c>outline-style</c>, and on <c>all</c>, the usual reset of a bare button.
    /// </summary>
    private static IEnumerable<OutlineRemoval> OutlineRemovalsIn(string css)
        => OutlineDeclaration().Matches(css)
            .Where(static m => RemovesTheOutline(m.Groups["all"].Success, m.Groups["longhand"].Value, m.Groups["value"].Value))
            .Select(m => new OutlineRemoval(m.Index, SelectorOf(css, m.Index), Collapsed(m.Value)));

    private static bool RemovesTheOutline(bool all, string longhand, string value)
    {
        string[] words = WhiteSpaceRun().Split(value.Replace('!', ' ').Trim());
        bool reset = words.Contains("initial", StringComparer.OrdinalIgnoreCase) || words.Contains("unset", StringComparer.OrdinalIgnoreCase);
        if (all)
        {
            return reset;
        }

        bool none = reset || words.Contains("none", StringComparer.OrdinalIgnoreCase);
        bool zero = words.Any(static word => ZeroLength().IsMatch(word));
        if (string.Equals(longhand, "-style", StringComparison.OrdinalIgnoreCase))
        {
            return none;
        }

        return string.Equals(longhand, "-width", StringComparison.OrdinalIgnoreCase) ? zero : none || zero;
    }

    /// <summary>The selector of the innermost rule around <paramref name="index"/>, its white space collapsed.</summary>
    private static string SelectorOf(string css, int index)
    {
        int open = css.LastIndexOf('{', index);
        if (open < 0)
        {
            return string.Empty;
        }

        int start = open == 0 ? 0 : css.LastIndexOfAny(RuleBoundaries, open - 1) + 1;
        return Collapsed(css[start..open]);
    }

    private static IEnumerable<string> DeclaredVariablesIn(string css)
        => VariableDeclaration().Matches(css).Select(static m => m.Groups["name"].Value);

    private static IEnumerable<string> UndeclaredVariablesIn(SourceFile sheet, HashSet<string> declared)
        => VariableRead().Matches(sheet.Code)
            .Where(m => !declared.Contains(m.Groups["name"].Value))
            .Select(m => $"{sheet.RelativePath}:{sheet.LineOf(m.Index)}: {m.Value})");

    private static IEnumerable<string> NamesOnOneSideOnly(HashSet<string> inTables, HashSet<string> inFile)
        => inTables.Where(name => !inFile.Contains(name)).Order(StringComparer.Ordinal)
            .Select(name => $"--{name} is in the Tokens tables of {DesignDocument} but not in {TokenFileName}")
            .Concat(inFile.Where(name => !inTables.Contains(name)).Order(StringComparer.Ordinal)
                .Select(name => $"--{name} is in {TokenFileName} but not in the Tokens tables of {DesignDocument}"));

    /// <summary>
    /// Runs the export with <c>/bin/sh</c> from the repository root, as a shell on Linux or macOS does, and
    /// hands back its exit code, its standard output and its standard error.
    /// </summary>
    private static async Task<ExportRun> RunExportAsync(params string[] arguments)
    {
        var start = new ProcessStartInfo("/bin/sh")
        {
            WorkingDirectory = RepositorySource.Root.FullName,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            UseShellExecute = false,
        };
        start.ArgumentList.Add(ExportScript);
        foreach (string argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        using Process process = Process.Start(start) ?? throw new InvalidOperationException($"/bin/sh did not start {ExportScript}");
        Task<string> output = process.StandardOutput.ReadToEndAsync(cancellationToken);
        Task<string> errors = process.StandardError.ReadToEndAsync(cancellationToken);
        try
        {
            await process.WaitForExitAsync(cancellationToken).WaitAsync(TimeSpan.FromSeconds(ExportTimeoutSeconds), cancellationToken);
        }
        catch (TimeoutException timeout)
        {
            process.Kill(entireProcessTree: true);
            throw new TimeoutException($"{ExportScript} did not finish in {ExportTimeoutSeconds} s", timeout);
        }

        return new ExportRun(process.ExitCode, await output, await errors);
    }

    /// <summary>The export's objects: each name with its value (a string, or a colour's pair) and its usage.</summary>
    private static List<ExportedToken> ExportedTokens(string json)
    {
        using JsonDocument document = JsonDocument.Parse(json);
        return [.. document.RootElement.EnumerateArray().Select(static token =>
        {
            JsonElement value = token.GetProperty("value");
            bool isPair = value.ValueKind == JsonValueKind.Object;
            return new ExportedToken(
                token.GetProperty("name").GetString() ?? string.Empty,
                isPair ? null : value.GetString(),
                isPair ? new ColourPair(value.GetProperty(Light).GetString() ?? string.Empty, value.GetProperty(Dark).GetString() ?? string.Empty) : null,
                token.GetProperty("usage").GetString() ?? string.Empty);
        })];
    }

    /// <summary>
    /// The Role cell of each token's row in the given doc lines, by token name: the row whose first cell is
    /// one whole <c>`--name`</c> span, the column a header row heads <c>Role</c> (the second until one does),
    /// the first row of a name winning. The export reads the same cells.
    /// </summary>
    private static Dictionary<string, string> RoleCells(IEnumerable<(int Number, string Text)> lines)
    {
        Dictionary<string, string> roles = new(StringComparer.Ordinal);
        int column = 1;
        foreach ((_, string text) in lines)
        {
            string row = text.Trim();
            if (!row.StartsWith('|'))
            {
                continue;
            }

            row = row[1..];
            string[] cells = [.. (row.EndsWith('|') ? row[..^1] : row).Split('|').Select(static cell => cell.Trim())];
            List<string> names = [.. TokenNamesIn(cells[0])];
            if (names.Count == 1 && string.Equals(cells[0], $"`--{names[0]}`", StringComparison.Ordinal))
            {
                roles.TryAdd(names[0], column < cells.Length ? cells[column] : string.Empty);
                continue;
            }

            int heading = Array.FindIndex(cells, static cell => string.Equals(cell, "Role", StringComparison.Ordinal));
            if (heading >= 0)
            {
                column = heading;
            }
        }

        return roles;
    }

    /// <summary>
    /// Each exported token held to the file and the doc, the names already matched in order: a colour's light
    /// and dark value equal to its pair, any other value equal to the declaration with its whitespace
    /// collapsed, and the usage equal to the Role cell of its row ("" without one).
    /// </summary>
    private static List<string> ExportMismatches(TokenSheet sheet, List<ExportedToken> exported, Dictionary<string, string> roles)
    {
        List<string> mismatches = [];
        foreach ((Declaration declared, ExportedToken token) in sheet.Declarations.Zip(exported))
        {
            string name = "--" + declared.Name;
            if (sheet.Colours.TryGetValue(declared.Name, out ColourPair? pair))
            {
                if (token.Colour != pair)
                {
                    mismatches.Add($"{name}: exported {Described(token)}, but {TokenFileName} has light {pair.LightValue}, dark {pair.DarkValue}");
                }
            }
            else if (!string.Equals(token.Value, Collapsed(declared.Value), StringComparison.Ordinal))
            {
                mismatches.Add($"{name}: exported {Described(token)}, but {TokenFileName} has \"{Collapsed(declared.Value)}\"");
            }

            string role = roles.GetValueOrDefault(declared.Name, string.Empty);
            if (!string.Equals(token.Usage, role, StringComparison.Ordinal))
            {
                mismatches.Add($"{name}: exported usage \"{token.Usage}\", but its Role cell in {DesignDocument} is \"{role}\"");
            }
        }

        return mismatches;
    }

    private static string Described(ExportedToken token)
        => token.Colour is { } pair ? $"light {pair.LightValue}, dark {pair.DarkValue}" : $"\"{token.Value}\"";

    private static string Collapsed(string value) => WhiteSpaceRun().Replace(value.Trim(), " ");

    /// <summary>The lines of one level-two section of the design doc, up to the next level-two heading, with their 1-based numbers.</summary>
    private static IEnumerable<(int Number, string Text)> SectionLines(string heading)
    {
        string[] lines = DocumentLines.Value;
        int start = Array.FindIndex(lines, line => string.Equals(line.Trim(), heading, StringComparison.Ordinal));
        if (start < 0)
        {
            return [];
        }

        return lines.Select(static (text, index) => (Number: index + 1, Text: text))
            .Skip(start + 1)
            .TakeWhile(static line => !SectionEnd().IsMatch(line.Text));
    }

    /// <summary>A hex colour; an HTML numeric entity (<c>&amp;#8592;</c>) is not one.</summary>
    [GeneratedRegex(@"(?<!&)#(?:[0-9a-fA-F]{8}|[0-9a-fA-F]{6}|[0-9a-fA-F]{3,4})\b", RegexOptions.None, matchTimeoutMilliseconds: 1000)]
    private static partial Regex HexColour();

    [GeneratedRegex(@"\b(?:rgba?|hsla?|hwb|lab|lch|oklab|oklch|color)\s*\(", RegexOptions.None, matchTimeoutMilliseconds: 1000)]
    private static partial Regex ColourFunction();

    /// <summary>A declaration's value: what follows a colon up to the next semicolon or brace.</summary>
    [GeneratedRegex(@":(?<value>[^;{}]*)", RegexOptions.None, matchTimeoutMilliseconds: 1000)]
    private static partial Regex DeclarationValue();

    /// <summary>The CSS named colours (transparent and currentcolor are keywords, not colours, and stay allowed).</summary>
    [GeneratedRegex(
        @"\b(?:aliceblue|antiquewhite|aqua|aquamarine|azure|beige|bisque|black|blanchedalmond|blue|blueviolet|brown|burlywood|cadetblue"
        + @"|chartreuse|chocolate|coral|cornflowerblue|cornsilk|crimson|cyan|darkblue|darkcyan|darkgoldenrod|darkgray|darkgreen|darkgrey"
        + @"|darkkhaki|darkmagenta|darkolivegreen|darkorange|darkorchid|darkred|darksalmon|darkseagreen|darkslateblue|darkslategray"
        + @"|darkslategrey|darkturquoise|darkviolet|deeppink|deepskyblue|dimgray|dimgrey|dodgerblue|firebrick|floralwhite|forestgreen"
        + @"|fuchsia|gainsboro|ghostwhite|gold|goldenrod|gray|green|greenyellow|grey|honeydew|hotpink|indianred|indigo|ivory|khaki"
        + @"|lavender|lavenderblush|lawngreen|lemonchiffon|lightblue|lightcoral|lightcyan|lightgoldenrodyellow|lightgray|lightgreen"
        + @"|lightgrey|lightpink|lightsalmon|lightseagreen|lightskyblue|lightslategray|lightslategrey|lightsteelblue|lightyellow|lime"
        + @"|limegreen|linen|magenta|maroon|mediumaquamarine|mediumblue|mediumorchid|mediumpurple|mediumseagreen|mediumslateblue"
        + @"|mediumspringgreen|mediumturquoise|mediumvioletred|midnightblue|mintcream|mistyrose|moccasin|navajowhite|navy|oldlace|olive"
        + @"|olivedrab|orange|orangered|orchid|palegoldenrod|palegreen|paleturquoise|palevioletred|papayawhip|peachpuff|peru|pink|plum"
        + @"|powderblue|purple|rebeccapurple|red|rosybrown|royalblue|saddlebrown|salmon|sandybrown|seagreen|seashell|sienna|silver|skyblue"
        + @"|slateblue|slategray|slategrey|snow|springgreen|steelblue|tan|teal|thistle|tomato|turquoise|violet|wheat|white|whitesmoke"
        + @"|yellow|yellowgreen)\b",
        RegexOptions.IgnoreCase, matchTimeoutMilliseconds: 1000)]
    private static partial Regex NamedColour();

    [GeneratedRegex(@"\bstyle\s*=", RegexOptions.None, matchTimeoutMilliseconds: 1000)]
    private static partial Regex InlineStyle();

    [GeneratedRegex(@"<style\b", RegexOptions.IgnoreCase, matchTimeoutMilliseconds: 1000)]
    private static partial Regex StyleElement();

    /// <summary>An animation or a transition declaration, shorthand or longhand, and a keyframes block, in any case.</summary>
    [GeneratedRegex(@"\banimation(?:-[a-z-]+)?\s*:|\btransition(?:-[a-z-]+)?\s*:|@keyframes\b", RegexOptions.IgnoreCase, matchTimeoutMilliseconds: 1000)]
    private static partial Regex Motion();

    /// <summary>
    /// An <c>outline</c>, <c>outline-style</c>, <c>outline-width</c> or <c>all</c> declaration and its value; a
    /// custom property (<c>--outline</c>), an attribute or a class named for one and <c>outline-offset</c> are not one.
    /// </summary>
    [GeneratedRegex(@"(?<![\w.#-])(?:outline(?<longhand>-style|-width)?|(?<all>all))\s*:\s*(?<value>[^;{}]*)", RegexOptions.IgnoreCase, matchTimeoutMilliseconds: 1000)]
    private static partial Regex OutlineDeclaration();

    /// <summary>A length that is zero: <c>0</c>, <c>0px</c>, <c>0.0rem</c>.</summary>
    [GeneratedRegex(@"^[+-]?0*\.?0+(?:[a-zA-Z]+)?$", RegexOptions.None, matchTimeoutMilliseconds: 1000)]
    private static partial Regex ZeroLength();

    /// <summary>A class attribute whose value is static: no <c>@</c> in it.</summary>
    [GeneratedRegex(@"\bclass\s*=\s*""(?<classes>[^""@]*)""", RegexOptions.None, matchTimeoutMilliseconds: 1000)]
    private static partial Regex StaticClassAttribute();

    /// <summary>The text before a <c>{</c>: a rule's selectors or an at-rule's prelude, never a declaration.</summary>
    [GeneratedRegex(@"(?<prelude>[^{};]+)\{", RegexOptions.None, matchTimeoutMilliseconds: 1000)]
    private static partial Regex SelectorPrelude();

    [GeneratedRegex(@"\.(?<name>[a-zA-Z_][\w-]*)", RegexOptions.None, matchTimeoutMilliseconds: 1000)]
    private static partial Regex SelectorClass();

    [GeneratedRegex(@"var\(\s*--(?<name>[a-zA-Z_][\w-]*)", RegexOptions.None, matchTimeoutMilliseconds: 1000)]
    private static partial Regex VariableRead();

    [GeneratedRegex(@"--(?<name>[a-zA-Z_][\w-]*)\s*:", RegexOptions.None, matchTimeoutMilliseconds: 1000)]
    private static partial Regex VariableDeclaration();

    [GeneratedRegex("`(?<code>[^`]+)`", RegexOptions.None, matchTimeoutMilliseconds: 1000)]
    private static partial Regex CodeSpan();

    [GeneratedRegex(@"^--[a-z][a-z0-9-]*$", RegexOptions.None, matchTimeoutMilliseconds: 1000)]
    private static partial Regex WholeToken();

    /// <summary>The next level-two heading ends a section.</summary>
    [GeneratedRegex(@"^##\s", RegexOptions.None, matchTimeoutMilliseconds: 1000)]
    private static partial Regex SectionEnd();

    [GeneratedRegex(@"\s+", RegexOptions.None, matchTimeoutMilliseconds: 1000)]
    private static partial Regex WhiteSpaceRun();

    private sealed record Hit(int Index, string Text);

    /// <summary>A declaration that removes an outline: where it starts, the selector of its rule and the declaration itself.</summary>
    private sealed record OutlineRemoval(int Index, string Selector, string Declaration);

    private sealed record ExportRun(int ExitCode, string Output, string Errors);

    /// <summary>One object of the export: <see cref="Value"/> for a token written as a string, <see cref="Colour"/> for a pair.</summary>
    private sealed record ExportedToken(string Name, string? Value, ColourPair? Colour, string Usage);

    /// <summary>A colour token's two values.</summary>
    private sealed record ColourPair(string LightValue, string DarkValue)
    {
        public string Of(string scheme) => string.Equals(scheme, Light, StringComparison.Ordinal) ? LightValue : DarkValue;
    }

    private sealed record Declaration(string Name, string Value);

    /// <summary>The token file read: its declarations, the colour pairs among them, and every departure from the shape.</summary>
    private sealed partial class TokenSheet
    {
        public List<Declaration> Declarations { get; } = [];

        public Dictionary<string, ColourPair> Colours { get; } = new(StringComparer.Ordinal);

        public List<string> Problems { get; } = [];

        public static TokenSheet Parse(string css)
        {
            var sheet = new TokenSheet();
            bool rootSetsScheme = false;
            HashSet<string> themeBlocks = new(StringComparer.Ordinal);

            foreach ((string prelude, string body) in Blocks(css))
            {
                Match theme = ThemeSelector().Match(prelude);
                if (body.Contains('{', StringComparison.Ordinal))
                {
                    sheet.Problems.Add($"{prelude}: a block inside a block; the token file is flat, every value under :root");
                }
                else if (string.Equals(prelude, ":root", StringComparison.Ordinal))
                {
                    rootSetsScheme |= ColourScheme().Matches(body).Any(static m => string.Equals(m.Groups["value"].Value.Trim(), "light dark", StringComparison.Ordinal));
                    foreach (Match declaration in TokenDeclaration().Matches(body))
                    {
                        string name = declaration.Groups["name"].Value;
                        string value = declaration.Groups["value"].Value.Trim();
                        sheet.Declarations.Add(new Declaration(name, value));

                        Match pair = LightDarkPair().Match(value);
                        if (pair.Success)
                        {
                            sheet.Colours[name] = new ColourPair("#" + pair.Groups[Light].Value.ToLowerInvariant(), "#" + pair.Groups[Dark].Value.ToLowerInvariant());
                        }
                        else if (!IsWellFormedValue(value))
                        {
                            sheet.Problems.Add($"--{name}: {value} is a colour written any other way than light-dark(#rrggbb, #rrggbb)");
                        }
                    }
                }
                else if (theme.Success)
                {
                    themeBlocks.Add(theme.Groups["scheme"].Value);
                    foreach (Match declaration in AnyDeclaration().Matches(body)
                                 .Where(static m => !string.Equals(m.Groups["property"].Value, "color-scheme", StringComparison.Ordinal)))
                    {
                        sheet.Problems.Add($"{prelude} sets {declaration.Groups["property"].Value}: a theme block sets only color-scheme; the values are light-dark() pairs under :root");
                    }
                }
                else
                {
                    sheet.Problems.Add($"{prelude}: a scheme is a light-dark() pair under :root, not another block");
                }
            }

            if (!rootSetsScheme)
            {
                sheet.Problems.Add(":root does not set `color-scheme: light dark`, so light-dark() has nothing to follow");
            }

            foreach (string scheme in Schemes.Where(scheme => !themeBlocks.Contains(scheme)))
            {
                sheet.Problems.Add($":root[data-theme=\"{scheme}\"] {{ color-scheme: {scheme}; }} is missing, so an attribute on <html> cannot hold that theme");
            }

            foreach (IGrouping<string, Declaration> twice in sheet.Declarations.GroupBy(static d => d.Name, StringComparer.Ordinal).Where(static g => g.Count() > 1))
            {
                sheet.Problems.Add(string.Create(CultureInfo.InvariantCulture, $"--{twice.Key} is declared {twice.Count()} times; a token is written once"));
            }

            return sheet;
        }

        /// <summary>A value with no colour in it, or exactly one <c>light-dark(#rrggbb, #rrggbb)</c>.</summary>
        public static bool IsWellFormedValue(string value)
            => LightDarkPair().IsMatch(value)
               || !(value.Contains('#', StringComparison.Ordinal)
                    || value.Contains("light-dark", StringComparison.Ordinal)
                    || ColourFunction().IsMatch(value)
                    || NamedColour().IsMatch(value));

        /// <summary>
        /// The top-level blocks of a stylesheet as (prelude, body), the body kept whole when it nests another
        /// block, so the caller can refuse it. A brace scan rather than a regex: a regex over <c>[^{}]</c> would
        /// read a block nested in an at-rule as a top-level one.
        /// </summary>
        private static IEnumerable<(string Prelude, string Body)> Blocks(string css)
        {
            var prelude = new StringBuilder();
            var body = new StringBuilder();
            int depth = 0;
            foreach (char c in css)
            {
                if (c == '{')
                {
                    if (depth > 0)
                    {
                        body.Append(c);
                    }

                    depth++;
                }
                else if (c == '}')
                {
                    depth = Math.Max(depth - 1, 0);
                    if (depth > 0)
                    {
                        body.Append(c);
                    }
                    else
                    {
                        yield return (prelude.ToString().Trim(), body.ToString());
                        prelude.Clear();
                        body.Clear();
                    }
                }
                else if (depth == 0)
                {
                    prelude.Append(c);
                }
                else
                {
                    body.Append(c);
                }
            }
        }

        [GeneratedRegex(@"^:root\[data-theme=""(?<scheme>light|dark)""\]$", RegexOptions.None, matchTimeoutMilliseconds: 1000)]
        private static partial Regex ThemeSelector();

        [GeneratedRegex(@"--(?<name>[a-zA-Z_][\w-]*)\s*:\s*(?<value>[^;]+);", RegexOptions.None, matchTimeoutMilliseconds: 1000)]
        private static partial Regex TokenDeclaration();

        [GeneratedRegex(@"(?<property>[a-zA-Z-]+)\s*:\s*(?<value>[^;]+);", RegexOptions.None, matchTimeoutMilliseconds: 1000)]
        private static partial Regex AnyDeclaration();

        [GeneratedRegex(@"\bcolor-scheme\s*:\s*(?<value>[^;]+);", RegexOptions.None, matchTimeoutMilliseconds: 1000)]
        private static partial Regex ColourScheme();

        [GeneratedRegex(@"^light-dark\(\s*#(?<light>[0-9a-fA-F]{6})\s*,\s*#(?<dark>[0-9a-fA-F]{6})\s*\)$", RegexOptions.None, matchTimeoutMilliseconds: 1000)]
        private static partial Regex LightDarkPair();
    }

    /// <summary>WCAG 2 relative luminance and contrast ratio (https://www.w3.org/TR/WCAG21/#dfn-relative-luminance).</summary>
    private static class Wcag
    {
        public static double Contrast(string a, string b)
        {
            double la = Luminance(a);
            double lb = Luminance(b);
            return (Math.Max(la, lb) + 0.05) / (Math.Min(la, lb) + 0.05);
        }

        private static double Luminance(string colour)
        {
            (int r, int g, int b) = Channels(colour);
            return (0.2126 * Linear(r)) + (0.7152 * Linear(g)) + (0.0722 * Linear(b));
        }

        private static double Linear(int channel)
        {
            double c = channel / 255.0;
            return c <= 0.04045 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
        }

        private static (int R, int G, int B) Channels(string colour)
            => (Channel(colour, 1), Channel(colour, 3), Channel(colour, 5));

        private static int Channel(string colour, int start)
            => int.Parse(colour.AsSpan(start, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
    }
}
#endif
