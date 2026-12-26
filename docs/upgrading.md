# Upgrading a generated project

`dotnet new` takes a snapshot: nothing updates a generated project afterwards. Adopting a later
template version is a regenerate-and-diff exercise, not a package bump. The `upgrade-template` skill
walks through the steps below with you: `/upgrade-template <version>` in Claude Code, and only then.

## 1. Find what you generated from

The marker at the repository root, .trellis\-template.json, records it when the project is
generated: the template package (`template.package`), its `dotnet new` short name
(`template.shortName`), its version (`template.version`), where its changelog lives
(`template.repository`), the name you gave (`name`) and every option, keyed by its flag
(`options`, e.g. `"include-ui": true`). Keep the file and leave it unedited; it changes only when
you finish an upgrade (step 4).

A `template.version` of `0.0.0-source` means the project was generated from a source checkout of
the template, not a released package: diff against the template commit you used instead. A project
generated before the marker existed (pre-0.1.0 snapshots) has none; its tree tells you the options:
`src/Presentation/UI/` exists ⇒ `--include-ui true`, a `tests/*.UiTests` project ⇒
`--include-ui-tests true`, `SystemTenantContext.cs` ⇒ `--use-multitenancy true`, a Redis package
reference ⇒ `--use-redis true`, a Serilog one ⇒ `--use-serilog true`.

## 2. Read the changelog

The template's `CHANGELOG.md` and release notes live in the repository `template.repository` names
(a generated project's own `CHANGELOG.md` starts empty and is yours). Read every section after
`template.version` up to the target: behaviour changes and security fixes are called out there, and
some entries carry upgrade notes of their own (the value to give a new option, drain the outbox first,
regenerate a migration).

## 3. Regenerate into a scratch directory and diff

Install the target version of `template.package` into a private hive, which leaves the templates you
have installed as they are, and list the options it takes:

```bash
dotnet new install <template.package>@<new-version> --debug:custom-hive /tmp/next-hive
dotnet new <template.shortName> --help --debug:custom-hive /tmp/next-hive
```

A template option the target lists and the marker does not name would take the target's default
without a word. Never let it: give it the value the changelog's upgrade note (step 2) names, and
when no note names one, stop and ask. (`--skip-restore` only skips the NuGet restore and is not
recorded in the marker: it is not such an option.) Without a marker, the options you read from the
tree (step 1) stand in for it.

Then generate with the marker's short name, the **same** name, **every** option from the marker that
the target still lists, one `--<key> <value>` per entry, and the value of each option the marker lacks.
`dotnet new` refuses an option the target no longer has: leave it out here, and read in the changelog
what replaced it:

```bash
dotnet new <template.shortName> -n <name> -o /tmp/next --include-ui true --use-redis false … --debug:custom-hive /tmp/next-hive
git diff --no-index . /tmp/next
```

Same name, same options: otherwise the diff drowns in renames and conditional-content noise.
`jq -r '.options | to_entries | map("--\(.key) \(.value)") | join(" ")'` over the marker prints the
marker's flags.

## 4. Apply: take, merge, keep

| Take the template's side | Merge by hand | Keep yours |
|---|---|---|
| `scripts/` (template-owned tooling, no project edits expected) | `.claude/`: the rules describe your code, the skills and agents are procedures you may have adapted, and `remove-feature` has you edit both | `Migrations/`: **never overwrite**, your migration history is project-specific (see below) |
| Files you never touched: the baseline diff below leaves them out (copy the new tree's file, or delete yours when the template deleted it) | `docs/adr/` and `docs/INDEX.md`: the template's ADRs are numbered 0001–0099 and arrive as new files or dated amendments (CI accepts the amendments an upgrade appends); yours start at 0100 (the `new-adr` skill), so the two never collide | `CHANGELOG.md`, `README.md`: the project's own |
| The marker, last: replace it with the new tree's copy once the upgrade is merged and green, so it records the version you now match | `AGENTS.md`, `docs/*.md`, workflows: template prose and settings you may have edited | |
| | Your feature slices (`Features/*` beyond the shipped Invoices/Auth) and their `docs/features/*.md` | |
| | `.csproj` / `Directory.Packages.props` additions, `appsettings*.json` values, endpoints and DI you added | |

Which files you never touched is a question for the version you generated from, not the target:
a diff between your tree and `/tmp/next` cannot tell your edit from the template's, or a file you
added from one the template deleted. Generate the marker's own version the same way, with its
options as recorded and none of the new ones, into a second directory and from a second hive (two
versions of one package cannot share one), and diff it against your tree:

```bash
dotnet new install <template.package>@<template.version> --debug:custom-hive /tmp/prev-hive
dotnet new <template.shortName> -n <name> -o /tmp/prev --include-ui true --use-redis false … --debug:custom-hive /tmp/prev-hive
git diff --no-index --name-status /tmp/prev . | grep -Ev '\./(\.git|artifacts)/'
```

`M` is a file you changed, `A` one you added and `D` a template file you deleted; a file the list
leaves out is one you never touched, and one that `/tmp/prev` has and `/tmp/next` lacks is one the
template deleted. The API's development signing key, the AppHost's ports and the dashboard URLs in
`docs/development.md` differ on every generation and stay yours. For a `0.0.0-source` marker,
install from a checkout of the template commit you used (`dotnet new install <checkout> …`).

Commit the wholesale takes first, then work through the merge column file by file.

## 5. Schema-affecting changes

If the new version changes the persistence model, or you enable a schema-affecting option while
upgrading (`--use-multitenancy` adds `TenantId` columns to every aggregate table, `OutboxMessages`
and `AspNetUsers`):

- **No deployed database yet**: keep the pre-release convention: regenerate the initial
  migration (`env -u TRELLIS_DESIGNTIME_DB ./scripts/ef.sh migrations remove --force` +
  `migrations add InitialCreate`). `--force` removes the files when no database answers the
  command's check, and first reverts the migration on a database it reaches that applied it
  (`InitialCreate`'s `Down` drops every table); with `TRELLIS_DESIGNTIME_DB` unset none answers
  (`docs/development.md`).
- **Deployed database**: add a new migration on top
  (`./scripts/ef.sh migrations add <Name> --project src/Infrastructure/Trellis.Persistence`)
  and never regenerate `InitialCreate`: the database's `__EFMigrationsHistory` already records
  the old one, and a rewritten history cannot be applied to it.

Either way, finish with `./scripts/dotnet.sh test Trellis.slnx`: the migration-drift guard
(`HasPendingModelChanges`) fails if the model and the migrations disagree.

A solution created with `--use-multitenancy` from version 0.2.0 or earlier regenerated its initial
migration when it was created; later versions ship that migration ready. The scratch tree's
`Migrations/` then holds the template's initial migration, under another id than yours. Keep yours, as
step 4 says: your database's `__EFMigrationsHistory` records your id, and another id is not a model
change, so by itself it leaves nothing to apply. A model change the new version brings is the case
above.

## 6. Deploying the upgrade

Read the changelog's upgrade notes before the first deploy, not after: a change to how the outbox
credits its handlers or to a bookkeeping table's shape is safe on an empty outbox and an empty
idempotency table, and only there. Drain the outbox (no pending `OutboxMessages` rows) and let
in-flight idempotent requests finish before switching versions when a note asks for it.

<!--#if (IncludeUI) -->
## 7. Renames in the UI's stylesheet

A project that customised the 0.1.x `app.css` carries two token renames into the design system that
replaced it ([design-system.md](design-system.md)): `--fg` became `--ink` and `--border` became
`--line`, and every colour moved from the `:root` and `prefers-color-scheme` blocks into one
`light-dark(#light, #dark)` pair in `tokens.css`. Move your values there, keep the names, and let
`DesignSystemTests` tell you which pair needs a different value.

Two classes were renamed when the pages moved onto the system's components: `.notice` became
`.callout success` and `.error-panel` became `.callout danger`. A page or a rule of yours that uses
either takes the new classes; `DesignSystemTests` names a class that has lost its rule.
<!--#endif -->

## Versions and support

What the solution is pinned to is in its own files: the SDK in `global.json`, with its `rollForward`
policy, the target framework in `Directory.Build.props`, and every package version in
`Directory.Packages.props`. The solution targets .NET 10, which Microsoft supports as a
long-term-support release; Microsoft's
[.NET support policy](https://dotnet.microsoft.com/platform/support/policy/dotnet-core) has the dates.
After generation these pins are the project's own. Dependabot proposes updates to the SDK and the
packages, and holds back the majors of the packages numbered after .NET, because a new .NET major is a
migration made by hand ([development.md](development.md#bumping-the-sdk)).

Template versions follow Semantic Versioning: a breaking change to generated output or to an option's
meaning raises the major number, or the minor number while the version is below 1.0; a new option or
feature raises the minor number, and a fix the patch number.

The template is released from one branch, `main`, so a fix arrives in the next version and no older
version is patched. A generated project gets the fix by adopting that version, as the steps above
describe.

The template's changelog (step 2) lists a change that fixes or hardens security in generated output
under a *Security* heading in its version's section. Read those entries first.
<!--#if (TemplateSource) -->

In the template's repository, the README follows `main`, while the package and the website document
the latest release; [CHANGELOG.md](../CHANGELOG.md) says what each release holds. How often a version
is cut is in the release runbook ([releasing.md](releasing.md#cadence)).
<!--#endif -->
