using System.Text.RegularExpressions;
using Shouldly;
using Xunit;

namespace Trellis.ArchitectureTests;

/// <summary>
/// The license ceilings (ADR-0011) are written in three places that must name the same package ids: the list
/// the build enforces (<c>LicenseCeilingPackageIds</c> in <c>Directory.Build.props</c>), the LICENSE CEILINGS
/// comment in <c>Directory.Packages.props</c> that gives each id its reason, and Dependabot's ignore list. An id
/// in the list and nowhere else is a ban nobody can read the reason for; one in the comment and not the list is
/// a ban the build never enforces; one missing from Dependabot is an update the bot proposes anyway. A package
/// the policy admits for tests only is held to the one test project that may reference it (<see cref="TestOnlyPackages"/>).
/// </summary>
public sealed partial class LicenseCeilingTests
{
    /// <summary>The comment's line that ends the ceilings the build enforces: what follows is a version ceiling it cannot.</summary>
    private const string VersionOnlyMarker = "A version ceiling the build cannot enforce";

    /// <summary>The kinds of file that can carry a package reference.</summary>
    private static readonly string[] ReferenceCarryingExtensions = [".props", ".targets", ".csproj"];

    /// <summary>
    /// Packages ADR-0011's amendment of 2026-11-28 admits for tests only, by id prefix: the one project that
    /// may reference each, and why. A rule, not a list of exceptions: a solution generated without that
    /// project holds no reference at all, and passes.
    /// </summary>
    private static readonly Dictionary<string, (string Project, string Reason)> TestOnlyPackages = new(StringComparer.Ordinal)
    {
        ["Deque.AxeCore."] = ("tests/Trellis.UiTests/Trellis.UiTests.csproj",
            "axe-core (MPL-2.0, inside Deque.AxeCore.Commons) scans the pages of the browser proof; unmodified, and in no product's output"),
    };

    [Fact]
    public void The_license_ceilings_name_the_same_ids_in_the_build_the_comment_and_Dependabot()
    {
        string root = RepositorySource.Root.FullName;
        var sources = new CeilingSources(
            File.ReadAllText(Path.Combine(root, "Directory.Build.props")),
            File.ReadAllText(Path.Combine(root, "Directory.Packages.props")),
            File.ReadAllText(Path.Combine(root, ".github", "dependabot.yml")));

        EnforcedIds(sources.BuildProps).ShouldNotBeEmpty("no LicenseCeilingPackageIds in Directory.Build.props; is the repository root right?");
        sources.PackagesProps.ShouldContain(VersionOnlyMarker, Case.Sensitive,
            "the LICENSE CEILINGS comment no longer has the line that ends the enforced ceilings; keep the line or change the test with it");
        Mismatches(sources).ShouldBeEmpty(
            "an id goes into LicenseCeilingPackageIds (Directory.Build.props), the LICENSE CEILINGS comment with its reason "
            + "(Directory.Packages.props) and Dependabot's ignore list (.github/dependabot.yml) in one change (.claude/rules/dependencies.md)");
    }

    /// <summary>
    /// Positive control for the ceilings check, which expects zero mismatches: three small sources that agree,
    /// and the same sources with one id left out of one of them. A version ceiling below the marker line is the
    /// comment's own and owes the build nothing.
    /// </summary>
    [Theory]
    [InlineData("", false)]
    [InlineData("build", true)]
    [InlineData("comment", true)]
    [InlineData("dependabot", true)]
    public void The_ceiling_check_flags_an_id_missing_from_any_of_the_three(string droppedFrom, bool flagged)
    {
        string buildProps = droppedFrom == "build"
            ? "<LicenseCeilingPackageIds>Alpha.Core</LicenseCeilingPackageIds>"
            : "<LicenseCeilingPackageIds>Alpha.Core;Beta</LicenseCeilingPackageIds>";
        string comment = "<!-- LICENSE CEILINGS\n"
            + "  • Alpha.Core >= 2.0.0 (Alpha Ltd, commercial) — something free\n"
            + (droppedFrom == "comment" ? string.Empty : "  • Beta, any version (Beta LLC, proprietary) — something else\n")
            + $"  {VersionOnlyMarker}, because the id stays allowed below it:\n"
            + "  • Gamma >= 3.0.0 (a fee agreement in the package)\n"
            + "-->";
        string dependabot = "    ignore:\n"
            + "      - dependency-name: \"Alpha.Core\"\n"
            + (droppedFrom == "dependabot" ? string.Empty : "      - dependency-name: \"Beta\"\n")
            + "      - dependency-name: \"Gamma.*\"\n"
            + "        update-types: [\"version-update:semver-major\"]\n";

        (Mismatches(new CeilingSources(buildProps, comment, dependabot)).Count > 0).ShouldBe(flagged);
    }

    [Fact]
    public void A_test_only_package_is_referenced_by_its_test_project_alone()
    {
        SourceFile[] files = [.. ReferenceCarryingFiles()];

        files.ShouldNotBeEmpty("no *.props, *.targets or *.csproj at the root or under src/, tools/ and tests/; is the repository root right?");
        files.ShouldContain(static file => file.RelativePath == "Directory.Packages.props",
            "Directory.Packages.props, where every package version is declared, is not among the files read");
        files.ShouldContain(static file => file.RelativePath.StartsWith("tests/", StringComparison.Ordinal) && file.RelativePath.EndsWith(".csproj", StringComparison.Ordinal),
            "no *.csproj under tests/ among the files read, though the project that holds this fact is one: the listing of src/, tools/ and tests/ is broken");
        files.SelectMany(static file => TestOnlyReferencesIn(file.RelativePath, file.Code)).ShouldBeEmpty(
            "a package admitted for tests only is referenced by the one test project its row names, never from src/, tools/ "
            + "or another test project, and never as a GlobalPackageReference (ADR-0011, amendment of 2026-11-28)");
    }

    /// <summary>
    /// Positive control for the test-only check, which expects no reference: the one project a row names passes, a
    /// reference from any other project or a <c>Directory.Build.props</c> is flagged, a global reference is flagged
    /// wherever it is written, and a <c>PackageVersion</c> is no reference.
    /// </summary>
    [Theory]
    [InlineData("tests/Trellis.UiTests/Trellis.UiTests.csproj", """<PackageReference Include="Deque.AxeCore.Playwright" />""", false)]
    [InlineData("src/Presentation/UI/Trellis.UI.Web/Trellis.UI.Web.csproj", """<PackageReference Include="Deque.AxeCore.Playwright" />""", true)]
    [InlineData("tests/Trellis.ApiTests/Trellis.ApiTests.csproj", """<PackageReference Include="Deque.AxeCore.Commons" />""", true)]
    [InlineData("tests/Trellis.ApiTests/Trellis.ApiTests.csproj", """<PackageReference Include="deque.axecore.commons" />""", true)]
    [InlineData("tests/Directory.Build.props", """<PackageReference Include="Deque.AxeCore.Playwright" />""", true)]
    [InlineData("Directory.Packages.props", """<GlobalPackageReference Include="Deque.AxeCore.Playwright" Version="4.14.0" />""", true)]
    [InlineData("Directory.Packages.props", """<PackageVersion Include="Deque.AxeCore.Playwright" Version="4.14.0" />""", false)]
    [InlineData("tests/Trellis.UiTests/Trellis.UiTests.csproj", """<PackageReference Include="Microsoft.Playwright" />""", false)]
    public void The_test_only_check_flags_a_reference_from_any_other_project(string path, string xml, bool flagged)
        => TestOnlyReferencesIn(path, xml).Any().ShouldBe(flagged);

    private sealed record CeilingSources(string BuildProps, string PackagesProps, string Dependabot);

    private static List<string> Mismatches(CeilingSources sources)
    {
        HashSet<string> enforced = new(EnforcedIds(sources.BuildProps), StringComparer.Ordinal);
        string comment = CeilingsComment(sources.PackagesProps);
        HashSet<string> reasoned = new(ReasonedIds(comment), StringComparer.Ordinal);
        HashSet<string> ignored = new(IgnoredIds(sources.Dependabot), StringComparer.Ordinal);

        return
        [
            .. enforced.Where(id => !NamesId(comment, id)).Order(StringComparer.Ordinal)
                .Select(static id => $"{id}: in LicenseCeilingPackageIds, but the LICENSE CEILINGS comment gives no reason for it"),
            .. reasoned.Except(enforced, StringComparer.Ordinal).Order(StringComparer.Ordinal)
                .Select(static id => $"{id}: the LICENSE CEILINGS comment refuses it, but LicenseCeilingPackageIds does not, so the build lets it in"),
            .. enforced.Except(ignored, StringComparer.Ordinal).Order(StringComparer.Ordinal)
                .Select(static id => $"{id}: in LicenseCeilingPackageIds, but Dependabot's ignore list does not name it"),
            .. ignored.Except(enforced, StringComparer.Ordinal).Order(StringComparer.Ordinal)
                .Select(static id => $"{id}: Dependabot ignores every version of it, but LicenseCeilingPackageIds does not list it"),
        ];
    }

    private static IEnumerable<string> EnforcedIds(string buildProps)
        => EnforcedList().Matches(buildProps)
            .SelectMany(static match => match.Groups["ids"].Value.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));

    /// <summary>The LICENSE CEILINGS comment, from its title to the end of the XML comment it opens.</summary>
    private static string CeilingsComment(string packagesProps)
    {
        int start = packagesProps.IndexOf("LICENSE CEILINGS", StringComparison.Ordinal);
        if (start < 0)
        {
            return string.Empty;
        }

        int end = packagesProps.IndexOf("-->", start, StringComparison.Ordinal);
        return packagesProps[start..(end < 0 ? packagesProps.Length : end)];
    }

    /// <summary>
    /// The ids the comment's bullets refuse above <see cref="VersionOnlyMarker"/>: each bullet's names before its
    /// parenthesis, comma-separated, a version ceiling or "any version" after a name dropped.
    /// </summary>
    private static IEnumerable<string> ReasonedIds(string comment)
    {
        int marker = comment.IndexOf(VersionOnlyMarker, StringComparison.Ordinal);
        string enforcedPart = marker < 0 ? comment : comment[..marker];
        return Bullet().Matches(enforcedPart)
            .SelectMany(static match => match.Groups["names"].Value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .Select(static name => name.Split(' ', 2)[0])
            .Where(static name => PackageId().IsMatch(name));
    }

    /// <summary>Dependabot's whole-package ignores: a <c>dependency-name</c> entry with no <c>update-types</c> under it.</summary>
    private static IEnumerable<string> IgnoredIds(string dependabot)
        => WholeIgnore().Matches(dependabot.ReplaceLineEndings("\n")).Select(static match => match.Groups["id"].Value);

    /// <summary>
    /// Every file that can carry a package reference: the <c>*.props</c> and <c>*.targets</c> at the root and
    /// under <c>src/</c>, <c>tools/</c> and <c>tests/</c>, and every <c>*.csproj</c> under them, XML comments stripped.
    /// </summary>
    private static IEnumerable<SourceFile> ReferenceCarryingFiles()
        => RepositorySource.Root.EnumerateFiles().Select(static file => (RelativePath: file.Name, FullPath: file.FullName))
            .Concat(RepositorySource.FilesUnder("src", "tools", "tests"))
            .Where(static file => ReferenceCarryingExtensions.Contains(Path.GetExtension(file.RelativePath), StringComparer.Ordinal))
            .Select(static file => new SourceFile(file.RelativePath, RepositorySource.StripXmlComments(File.ReadAllText(file.FullPath))));

    /// <summary>
    /// Where <paramref name="xml"/> references a package <see cref="TestOnlyPackages"/> admits for tests only: a
    /// <c>PackageReference</c> in any file but its row's project (a <c>Directory.Build.props</c> included), and a
    /// <c>GlobalPackageReference</c> in any file. A <c>PackageVersion</c> is no reference. NuGet ids ignore case,
    /// so the prefix does too.
    /// </summary>
    private static IEnumerable<string> TestOnlyReferencesIn(string relativePath, string xml)
    {
        foreach (Match reference in PackageReference().Matches(xml))
        {
            string id = reference.Groups["id"].Value;
            bool global = reference.Groups["global"].Success;
            foreach (KeyValuePair<string, (string Project, string Reason)> row in TestOnlyPackages)
            {
                if (!id.StartsWith(row.Key, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (global)
                {
                    yield return $"{relativePath}: {id} is a GlobalPackageReference, which puts it into every project; only {row.Value.Project} may reference it ({row.Value.Reason})";
                }
                else if (!string.Equals(relativePath, row.Value.Project, StringComparison.Ordinal))
                {
                    yield return $"{relativePath}: references {id}; only {row.Value.Project} may ({row.Value.Reason})";
                }
            }
        }
    }

    private static bool NamesId(string comment, string id)
        => Regex.IsMatch(comment, $@"(?<![\w.]){Regex.Escape(id)}(?![\w.])", RegexOptions.None, TimeSpan.FromSeconds(1));

    [GeneratedRegex(@"<LicenseCeilingPackageIds>(?<ids>[^<]*)</LicenseCeilingPackageIds>", RegexOptions.None, matchTimeoutMilliseconds: 1000)]
    private static partial Regex EnforcedList();

    [GeneratedRegex(@"^[ \t]*•[ \t]*(?<names>[^(\n]+?)[ \t]*\(", RegexOptions.Multiline, matchTimeoutMilliseconds: 1000)]
    private static partial Regex Bullet();

    [GeneratedRegex(@"^[A-Z][A-Za-z0-9]*(?:\.[A-Z][A-Za-z0-9]*)*$", RegexOptions.None, matchTimeoutMilliseconds: 1000)]
    private static partial Regex PackageId();

    /// <summary>A package reference, global or not, by its <c>Include</c>, whatever attributes come before it.</summary>
    [GeneratedRegex(@"<(?<global>Global)?PackageReference\s(?:[^>]*\s)?Include\s*=\s*""(?<id>[^""]+)""", RegexOptions.None, matchTimeoutMilliseconds: 1000)]
    private static partial Regex PackageReference();

    [GeneratedRegex(@"^[ \t]*-[ \t]*dependency-name:[ \t]*""(?<id>[^""*]+)""[ \t]*\n(?![ \t]*update-types:)", RegexOptions.Multiline, matchTimeoutMilliseconds: 1000)]
    private static partial Regex WholeIgnore();
}
