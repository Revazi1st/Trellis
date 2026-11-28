using Deque.AxeCore.Commons;
using Deque.AxeCore.Playwright;
using Microsoft.Playwright;

namespace Trellis.UiTests;

/// <summary>
/// The accessibility scan of the design system's proof: axe-core, run in the page as it stands, held to the
/// WCAG 2.0, 2.1 and 2.2 rules at levels A and AA that a machine can decide. What axe cannot decide it
/// reports as incomplete, which is kept in the result file and never fails; landmarks, a single h1 and
/// heading order are outside these rule sets, and no rule measures a hairline's contrast.
/// </summary>
internal static class Accessibility
{
    /// <summary>The rule sets, as axe-core tags them.</summary>
    internal static readonly string[] Tags = ["wcag2a", "wcag2aa", "wcag21aa", "wcag22aa"];

    /// <summary>Rules switched off, each with its reason. Empty on purpose: a violation is fixed, never silenced.</summary>
    internal static readonly Dictionary<string, string> DisabledRules = new(StringComparer.Ordinal);

    /// <summary>RunAxe takes no cancellation token and an evaluation has no limit of its own.</summary>
    private static readonly TimeSpan ScanLimit = TimeSpan.FromSeconds(60);

    /// <summary>What a scan found: the violated rules' ids, each violation as text, how many rules passed, the undecided rules' ids.</summary>
    internal sealed record Scan(IReadOnlyList<string> RuleIds, IReadOnlyList<string> Violations, int RulesPassed, IReadOnlyList<string> Incomplete);

    /// <summary>
    /// The options of every scan: only the rules <see cref="Tags"/> select, the full detail of violations and
    /// undecided rules (passed and inapplicable rules are still listed, with one element each), and each rule
    /// of <see cref="DisabledRules"/> off.
    /// </summary>
    internal static AxeRunOptions Options() => new()
    {
        RunOnly = new RunOnlyOptions { Type = "tag", Values = [.. Tags] },
        ResultTypes = [ResultType.Violations, ResultType.Incomplete],
        Rules = DisabledRules.Count == 0
            ? null
            : DisabledRules.Keys.ToDictionary(static rule => rule, static _ => new RuleOptions { Enabled = false }, StringComparer.Ordinal),
    };

    /// <summary>Scans the page, writes the whole result to <paramref name="reportFile"/>, then hands back what it found.</summary>
    internal static async Task<Scan> ScanAsync(IPage page, string reportFile, CancellationToken cancellationToken)
    {
        AxeResult result;
        try
        {
            result = await page.RunAxe(Options(), arraySelectors: true).WaitAsync(ScanLimit, cancellationToken);
        }
        catch (TimeoutException timedOut)
        {
            throw new TimeoutException($"axe did not finish scanning {page.Url} within {ScanLimit.TotalSeconds:0} s", timedOut);
        }

        await File.WriteAllTextAsync(reportFile, result.ToString(), cancellationToken);

        AxeResultItem[] violations = result.Violations ?? [];
        return new Scan(
            [.. violations.Select(static violation => violation.Id)],
            Describe(violations),
            (result.Passes ?? []).Length,
            [.. (result.Incomplete ?? []).Select(static undecided => undecided.Id)]);
    }

    /// <summary>One entry per violation; see the pinned text in UiTestConfigurationTests.</summary>
    internal static IReadOnlyList<string> Describe(IEnumerable<AxeResultItem>? violations)
        => [.. (violations ?? []).Where(static violation => violation is not null).Select(static violation => string.Join('\n', Lines(violation)))];

    /// <summary>
    /// <c>id (impact): help</c>, the help address, then a line per element: its selector, and the distinct
    /// messages of its checks after a colon when they have any. A missing list or selector reads as empty.
    /// </summary>
    private static IEnumerable<string> Lines(AxeResultItem violation)
    {
        yield return $"{violation.Id} ({violation.Impact}): {violation.Help}";
        yield return $"  {violation.HelpUrl}";
        foreach (AxeResultNode node in (violation.Nodes ?? []).Where(static node => node is not null))
        {
            string target = node.Target?.ToString() ?? string.Empty;
            string[] messages =
            [
                .. (node.Any ?? []).Concat(node.All ?? []).Concat(node.None ?? [])
                    .Select(static check => check?.Message)
                    .OfType<string>()
                    .Where(static message => message.Length > 0)
                    .Distinct(StringComparer.Ordinal),
            ];
            yield return messages.Length == 0 ? $"  {target}" : $"  {target}: {string.Join("; ", messages)}";
        }
    }
}
