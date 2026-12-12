# Contributing to Trellis

Thanks for helping improve Trellis. This is both a working solution and a
`dotnet new` template, so changes should keep the reference solution green and
the template instantiable.

A question, or an idea you want to try out before writing code? Start a thread in
[GitHub Discussions](https://github.com/Revazi1st/Trellis/discussions) (Q&A or Ideas); issues are for
bugs and feature requests.

## Getting started

With a local .NET 10 SDK:

```bash
dotnet build Trellis.slnx -c Release      # CI builds Release, where warnings are errors
dotnet test  Trellis.slnx                 # from the repository root: global.json selects the test platform
dotnet format Trellis.slnx
```

No local SDK? Everything except the Aspire orchestration runs through the SDK container:

```bash
docker build -t trellis-sdk:10.0 scripts/sdk-image   # one-time
./scripts/dotnet.sh build Trellis.slnx -c Release
./scripts/dotnet.sh test  Trellis.slnx
```

With a local SDK you can also `aspire run` the full app. See
[docs/development.md](docs/development.md).

## Before opening a PR

- `dotnet build Trellis.slnx -c Release` and `dotnet test Trellis.slnx` are green.
- `dotnet format --verify-no-changes` is clean.
- After an endpoint or contract change, `docs/api/openapi.v1.json` is regenerated
  (`UPDATE_OPENAPI_SNAPSHOT=1 dotnet test tests/Trellis.ApiTests`).
- New/changed features update their doc under `docs/features/` (`scripts/check-docs-drift.sh main`
  runs the CI check locally) and, if you made a load-bearing decision, add an ADR numbered below
  0100 (`docs/adr/`, see the `new-adr` skill). An accepted ADR is never edited, only amended at its
  end (`scripts/check-adr-history.sh main` runs CI's check locally; the `adr-rewrite` label skips it).
- A change to the pitch (`eng/readme/pitch.md`), an option's description, an endpoint or its
  permission, a port, a skill or a reviewer, or an install command runs
  `./scripts/check-readme-sync.sh`, which names each copy in the README, the package README or the
  site to update.
- A user-visible change gets a line under `## [Unreleased]` in [CHANGELOG.md](CHANGELOG.md), written
  for the people who generate projects from the template.
- A change that copies or adapts someone else's work (an idea, a pattern, a layout, text or code)
  adds a line to the README's [Credits](README.md#credits) in the same PR: project, author, license
  and what was taken. Projects we only compared against get no line. Verbatim MIT or BSD material
  also brings its copyright and permission notice into a `THIRD-PARTY-NOTICES.md`, listed beside
  `LICENSE` under `copyOnly` in `.template.config/template.json` so the rename never rewrites it.
- Follow the layer conventions in `.claude/rules/` and the boundaries in
  `AGENTS.md`. In particular: dependencies point inward, failures are `Result`s
  (not exceptions), migrations are generated (never hand-edited), and **no
  commercially-licensed packages** (see the ceilings in `Directory.Packages.props`).

## Testing the template

The repository builds and tests itself, but a change can still break the projects the template
generates: a conditional block, a renamed file, a toggle's off-branch. Template CI
(`.github/workflows/template-ci.yml`) instantiates every toggle leg, gates the generated content,
builds the generated solutions, runs their own `ci.yml`'s format check and tests them (the Aspire
E2E that boots each generated AppHost included), and repeats the default leg on Windows (build and
the tests that need no Docker). Before pushing a change to `.template.config/`, a conditional block,
or anything a toggle touches, run the same legs on your machine (a local .NET SDK and a running
Docker):

```bash
./scripts/test-template.sh --list                # the legs, read from template-ci.yml's matrix
./scripts/test-template.sh no-ui all-options     # the legs your change touches
./scripts/test-template.sh                       # every leg (a few minutes each)
```

It runs `scripts/check-template-toggles.sh` (toggle wiring, directive placement, exclude globs),
packs the template once (the working tree as it is, untracked files included), installs the package
into a private hive (`--debug:custom-hive`, so your real template list stays untouched), and for each
leg instantiates it with the leg's flags, runs Template CI's content gate on what it generated
(`scripts/check-generated-content.sh`, whose header lists the checks: no file or folder named after
the template, no unprocessed directive or `TRELLIS_` token, no maintainer-only script named in a
shipped file, one initial migration with the leg's tenant columns, no file that never ships), runs
`scripts/ef.sh`'s first-migration command on the unbuilt tree (the default leg and the legs with
multi-tenancy, where it also proves that the shipped migration matches the model), builds Release,
runs the generated `ci.yml`'s format check (`dotnet format --verify-no-changes`) and then the tests
on the legs Template CI tests and, when you set `RUN_UI_TESTS=1`, the browser tests of the leg that
has them (it needs `pwsh`, installs Chromium and starts the generated AppHost three times), as Template
CI's instantiate job does; a failed step ends its leg. It prints a table of results and exits 1 on
any failure, keeping the logs and the generated solutions in the folder it names.
Because it packs, the legs get the package's content, as an install from nuget.org does, where
Template CI's instantiate job installs the source folder; the two exclude lists that decide those
contents (`TemplateContentExclude` in the pack project, `sources[0].exclude` in `template.json`) are
kept in step by hand. `RUN_ASPIRE_E2E=0` skips the Aspire E2E. The rest runs only in Template CI:
on each leg the generated project's own link, hook and doctor checks, actionlint over its workflows
and the step that reads it for the template's name and its consumer files (with the loop over the
files that must not ship); the Windows leg; and the pack job's checks of the package. The content
gate runs alone on any generated folder (`./scripts/check-generated-content.sh <folder> <name>
[flags]`), and `--self-test` plants each defect it looks for, as CI's *Content gate self-test* does.
The `add-toggle` skill covers adding a toggle; `docs/releasing.md` covers releasing.

A change to the persistence model, and an EF Core bump, regenerate both initial migrations the
template ships: `./scripts/regenerate-initial-migrations.sh` (it needs a local SDK and `jq`, and
contacts no database). Until both are regenerated, `MigrationSnapshotTests` fails after an EF Core
bump, and after a model change both models share when only one set was regenerated;
`MigrationDriftTests` fails while the default set lags the model. The repository's tests build no
multi-tenant model: the legs with multi-tenancy compare it with its set, and so does the script's
`--check`, which fails while a committed set is not what the script generates (Template CI's pack job
runs it).

## The website

The documentation website (<https://revazi1st.github.io/Trellis/>) lives in `site/`: Astro and
Starlight, rendering the files under `docs/` in place, so `docs/` stays the content and there is
nothing to copy or sync. Run it with Node 22: `cd site && npm ci && npm run dev`, then open
<http://localhost:4321/Trellis/>. Its build is a check: a pull request that touches a file the build reads
builds it (the comment above the *Compare with the base branch* step of `.github/workflows/site.yml`
lists them), and a link or an `#anchor` that points nowhere fails it (`npm run build` runs the same check
locally). [site/README.md](site/README.md) says what the build does to a doc and how the site is
deployed; it never ships in a generated project.

## Commit style

[AGENTS.md](AGENTS.md) (*Boundaries*, **Commits**) states the commit style for people and agents alike,
and ships with every generated project: Conventional Commits, `type(scope): subject` in the imperative,
each commit green and self-contained (Dependabot's are `build(deps):`, set in `.github/dependabot.yml`).
In a Claude Code session the `git commit` hook asks when a subject does not fit (`docs/development.md`,
*Agent hooks*).

## Reporting security issues

Do not open a public issue for vulnerabilities — see [SECURITY.md](SECURITY.md).
