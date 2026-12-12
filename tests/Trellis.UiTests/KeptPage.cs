using Microsoft.Playwright;
using Shouldly;
using Xunit;

namespace Trellis.UiTests;

/// <summary>
/// The proof step a kept page goes through, shared by <see cref="DesignSystemProofTests"/> (both its files) and
/// <see cref="AccountFlowTests"/>: the picture, what the policy refused, the axe result, then the checks. A page kept
/// here needs the policy collector on its context (<see cref="PolicyViolations.CollectOnAsync"/>).
/// </summary>
internal static class KeptPage
{
    /// <summary>
    /// The proof step every kept page goes through. Saves the full page as <paramref name="name"/>.png in
    /// <see cref="UiTestEnvironment.ScreenshotRoot"/>, reads what the browser refused under the host's
    /// Content-Security-Policy, scans the page with axe and writes the whole result beside the picture as
    /// <paramref name="name"/>.axe.json; only then it fails the page: on an error instead of its content, a
    /// sideways scroll, anything refused, or a rule axe decides and the page breaks. The picture and the
    /// result come first, so a failing page is in the artifact too.
    /// </summary>
    public static async Task KeepAndCheckAsync(IPage page, string name, string what)
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        Directory.CreateDirectory(UiTestEnvironment.ScreenshotRoot);
        string file = Path.Combine(UiTestEnvironment.ScreenshotRoot, $"{name}.png");
        await page.ScreenshotAsync(new() { Path = file, FullPage = true });

        // Read before the scan, so nothing the scanner does is taken for the page's own; and after it, so
        // nothing the scanner does is carried to the next page kept on this one.
        string[] refused = await PolicyViolations.ReadAsync(page);
        string report = Path.ChangeExtension(file, ".axe.json");
        Accessibility.Scan scan = await Accessibility.ScanAsync(page, report, cancellationToken);
        string[] refusedDuringTheScan = await PolicyViolations.ReadAsync(page);

        int alerts = await page.Locator("p.error[role='alert']").CountAsync();
        alerts.ShouldBe(0, $"{what} shows an error instead of its content (see {file})");
        bool fits = await page.EvaluateAsync<bool>(
            "document.documentElement.scrollWidth <= document.documentElement.clientWidth");
        fits.ShouldBeTrue($"{what} scrolls sideways: something on it is wider than the window (see {file})");
        refused.ShouldBeEmpty($"{what}: the browser refused something under the host's Content-Security-Policy (see {file})");
        refusedDuringTheScan.ShouldBeEmpty($"{what}: the accessibility scan itself wrote something the policy refuses; the page is not at fault (see {report})");
        scan.RulesPassed.ShouldBeGreaterThan(0, $"{what}: axe passed no rule, so the scan checked nothing (see {report})");
        scan.Violations.ShouldBeEmpty($"{what} breaks accessibility rules axe decides ({string.Join(", ", Accessibility.Tags)}); the whole result is {report}, the picture {file}");
    }
}
