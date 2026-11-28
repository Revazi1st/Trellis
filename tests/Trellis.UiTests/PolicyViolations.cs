using Microsoft.Playwright;

namespace Trellis.UiTests;

/// <summary>
/// What the browser refused under the page's Content-Security-Policy. A listener for the browser's own
/// securitypolicyviolation event, installed on a context before any page script runs, keeps each one;
/// the proof step reads and empties the list. The policy itself is never switched off for a test.
/// </summary>
internal static class PolicyViolations
{
    private const string Collect = """
        (() => {
          window.__policyViolations = [];
          document.addEventListener('securitypolicyviolation', e => window.__policyViolations.push(
            `${e.effectiveDirective} refused ${e.blockedURI || 'inline'} at ${e.sourceFile || e.documentURI}:${e.lineNumber}`));
        })()
        """;

    private const string ReadAndEmpty = """
        (() => {
          const seen = window.__policyViolations;
          window.__policyViolations = [];
          return seen ?? ['no collector on this page: a proof page comes from ProofBrowser.NewPageAsync'];
        })()
        """;

    internal static Task CollectOnAsync(IBrowserContext context) => context.AddInitScriptAsync(Collect);

    internal static Task<string[]> ReadAsync(IPage page) => page.EvaluateAsync<string[]>(ReadAndEmpty);
}
