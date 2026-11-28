# ADR-0029: Central package management, transitive pinning, grouped Dependabot updates

- **Status**: accepted
- **Date**: 2026-10-08
- **Amended**: 2026-10-11 — Dependabot's patch and minor pull requests merge on their own behind a week of cooldown and the required checks (see *Amendment (2026-10-11)* below)
- **Amended**: 2026-10-18 — the packages numbered after .NET and the SDK image get no major updates from Dependabot: the next .NET is one migration made on purpose (see *Amendment (2026-10-18)* below)
- **Amended**: 2026-10-25 — an npm update never merges on its own (see *Amendment (2026-10-25)* below)
- **Amended**: 2026-11-28 — the accessibility scanner's packages move in a Dependabot group of their own (see *Amendment (2026-11-28)* below)

## Context

A solution of nearly twenty projects that reference overlapping packages drifts when each project states
its own versions: two projects resolve different versions of one library, an upgrade is a hunt
through csproj files, and a vulnerable transitive package hides behind the package that pulls it in.
Bots make it worse when they move one package of a family that only works in lock-step: the
Microsoft.Extensions, ASP.NET Core, EF Core and Aspire packages share version floors, and the
xunit.v3 and Microsoft.Testing.Platform packages share a runtime contract.

## Decision

- **Central package management.** `Directory.Packages.props` holds every version
  (`ManagePackageVersionsCentrally`); csproj files carry `PackageReference` without versions. Analyzers
  every project needs are `GlobalPackageReference`s there (SonarAnalyzer.CSharp, Meziantou.Analyzer,
  build-time only).
- **Transitive pinning on** (`CentralPackageTransitivePinningEnabled`). A `PackageVersion` also pins
  the package where it arrives transitively, which is how a vulnerable transitive is patched without
  waiting for its parent (the `Microsoft.OpenApi` entry is the worked example). The price: a pin
  below a transitive requirement is a hard NU1109 downgrade error, so families move together.
- **The license ceilings live in the same file** (ADR-0011), and the build enforces them over the
  resolved graph.
- **NuGetAudit audits the whole graph** (`NuGetAuditMode` `all`, `NuGetAuditLevel` `low`), and Release
  and CI builds treat its warnings as errors; `docs/development.md` ("Vulnerable packages") is the
  playbook: upgrade, else pin the transitive with the advisory in a comment, else suppress one advisory
  with its reason.
- **Dependabot groups what must move together** (`.github/dependabot.yml`): one `microsoft` group for
  ASP.NET Core, EF Core (with the `dotnet-ef` local tool), Microsoft.Extensions, IdentityModel,
  OpenApi, Aspire and Npgsql; one for OpenTelemetry; one `test` group for xunit, Microsoft.Testing,
  Playwright and the test libraries; all GitHub Actions in one weekly PR (SHA pins with version
  comments); the SDK in `global.json` without major versions; the SDK image, the compose images and
  the dev-container features. The ceiling packages are on its ignore list. *(Amended 2026-10-18: the
  packages numbered after .NET and the SDK image take no major versions from it either; see below.)*

## Consequences

- One file answers "which version of X do we run", and an upgrade is one line plus whatever the
  group drags along.
- A Dependabot PR is a coherent change that builds, rather than a fragment that fails restore; the
  groups are coarse on purpose and their PRs deserve a real review.
- A transitive pin is a debt with a reason: delete it once the parent depends on a fixed version.
- A new package family that shares floors with an existing group joins that group in
  `dependabot.yml` in the same change that adds it (adding a package is an ask-first change,
  `AGENTS.md`).

## Amendment (2026-10-11): bumps that merge on their own

Routine bumps no longer wait for a person. `.github/workflows/dependabot-auto-merge.yml` enables
GitHub's auto-merge on Dependabot's patch and minor pull requests once every required check on
`main` is green; `dependabot.yml` holds each new version back for a week (`cooldown`) so a yanked or
compromised release is usually gone before a pull request exists. A major, or a group containing
one, a .NET SDK bump and the GitHub Actions group still wait for review. The workflow acts only
when the repository allows auto-merge and a ruleset requires status checks on the base branch; the
one-time setup and the two consequences (no push run for a token-made merge, hence the nightly CI
and Template CI runs on `main`; each weekly pull request tested against the `main` of its moment) are in
`docs/releasing.md`. The licence check of ADR-0011 covers the listed package ids only, so the
release runbook now starts with a read of the bumps that merged since the last tag.

## Amendment (2026-10-18): the next .NET major is not a Dependabot update

The packages numbered after .NET (10.x on .NET 10: `Microsoft.AspNetCore.*`,
`Microsoft.EntityFrameworkCore*`, `Microsoft.Extensions.*`, the Npgsql EF Core provider and
`dotnet-ef`, and outside the `microsoft` group `Asp.Versioning.Http` and `Serilog.AspNetCore`) take
their next major only with the next .NET, which also moves the SDK in `global.json`, the target
framework and the SDK image. `dependabot.yml` therefore ignores their major updates and the SDK
image's, as it already ignored the SDK's; their patch and minor updates arrive as before. Proposed
anyway, one such major would turn the `microsoft` group's weekly pull request into a major that
waits for review (the amendment above) and hold back the patches that otherwise merge on their own.
Moving to a new .NET is one change made on purpose (`docs/development.md`, "Bumping the SDK"), never
a pull request that appears by itself. The packages that number their own majors (Aspire,
IdentityModel, Microsoft.OpenApi, MessagePack, OpenTelemetry, the `test` group) still get major
pull requests, which wait for review. A package numbered after .NET that joins
`Directory.Packages.props` gets its major ignore in the same change, unless an existing pattern
already covers it.

## Amendment (2026-10-25): npm updates wait for a person

`dependabot-auto-merge.yml` leaves every npm update (Dependabot's `npm_and_yarn` ecosystem) to a person,
beside a major, a .NET SDK bump and the GitHub Actions group: a JavaScript toolchain can change a build
in ways the required checks do not show, and one rule for the whole ecosystem needs no list of packages.
<!--#if (TemplateSource) -->
In the template's repository the npm packages are the documentation site's (ADR-0031): Astro and
Starlight are 0.x releases whose internals the site's build leans on.
<!--#endif -->

## Amendment (2026-11-28): a group for the accessibility scanner

`dependabot.yml` gains an `axe` group for `Deque.AxeCore.*`, apart from `test`. Their one floor on a
test library is `Microsoft.Playwright` (1.20.2 or later, far below the pin), so a floor is not why
they have a group; the reason is what a bump carries. Their minor is axe-core's minor, which can add
rules, so a bump can turn the browser proof red on a page nobody changed. Alone in its pull request it
waits there, red, until someone fixes the page, and the weekly `test` pull request keeps merging. Where
the browser tests' job is a required check, such a bump never merges on its own while it is red; where
it is not and auto-merge is set up, `dependabot-auto-merge.yml` merges it on the checks that are
required, red proof or not: name the browser tests' job among the required checks in a project that
keeps them. If a release ever asks for a newer `Microsoft.Playwright` than the pin, restore does not
say so: the browser tests reference `Microsoft.Playwright` themselves, and a direct reference is taken
at its central pin without a message (NU1109 is for a pin the project does not reference itself). The
compiler refuses the tests in that pull request instead, with CS1705 (the scanner's assembly asks for
a newer `Microsoft.Playwright` than the one referenced), and the `test` group's bump goes first.
