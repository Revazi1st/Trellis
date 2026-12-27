---
name: upgrade-template
description: Adopt a later version of the template this project was generated from, as docs/upgrading.md describes: read the marker and the changelog between the versions, regenerate with the same name and options into a scratch directory, diff, take, merge or keep each file, settle the schema, run the gates and replace the marker last. Use when you choose to move the project to a newer template version.
argument-hint: "<version>, the number without the tag's v, e.g. 0.2.0"
disable-model-invocation: true
---

# Upgrade to a later template version

`docs/upgrading.md` is the procedure and its reasons; this is its checklist, run with
`/upgrade-template <version>` and never on the agent's own initiative. The target is `$ARGUMENTS`; with
none given, ask for it. Work on a branch from a clean working tree, and keep the scratch directory
until the upgrade is merged. It needs the `dotnet` CLI on the host or in the dev container:
`scripts/dotnet.sh` mounts only the repository, and the scratch tree lives outside it.

- [ ] **Read the marker**, .trellis\-template.json at the repository root: the template's package,
      short name and version, the repository its changelog lives in, the name you gave and every option.
      ```bash
      jq -r '.template.package, .template.shortName, .template.version, .template.repository, .name' .*-template.json
      grep -E '"(package|shortName|version|repository|name)"' .*-template.json   # without jq
      ```
      A version of `0.0.0-source` was generated from a source checkout: diff against the template
      commit you used, not a package. No marker (a project older than 0.1.0): the tree tells the options
      (`docs/upgrading.md`, step 1). Stop when `$ARGUMENTS` is not newer than the marker's version.
- [ ] **Read the changelog** between the versions: every section after the marker's version up to
      `$ARGUMENTS`, from the marker's repository (its release notes carry the same sections).
      ```bash
      curl -fsSL <repository>/raw/v$ARGUMENTS/CHANGELOG.md | sed -n '/^## \[$ARGUMENTS\]/,/^## \[<version>\]/p'
      ```
      Write down every upgrade note (the value to give a new option, drain the outbox first, regenerate a
      migration, a renamed token): the options, schema and deploy boxes act on them.
- [ ] **Install the target and list its options**, in a scratch directory outside the repository and a
      private hive, which leaves the templates you have installed as they are.
      ```bash
      mktemp -d   # prints the scratch directory, <scratch> below
      dotnet new install <package>@$ARGUMENTS --debug:custom-hive <scratch>/hive
      dotnet new <shortName> --help --debug:custom-hive <scratch>/hive
      ```
      Compare the template's options there with the marker's `options` (`--skip-restore` only skips the
      NuGet restore and is not recorded). An option the target has and the marker does not name never
      takes the target's default silently: give it the value the changelog's upgrade note names, and
      when none does, stop and ask. Without a marker, the options the tree told you stand in for it.
- [ ] **Build the flags** from `options`, every one, defaults included: these are the marker's flags.
      An option left out of the command takes that version's default, and the diff fills with another
      option's files.
      ```bash
      jq -r '.options | to_entries | map("--\(.key) \(.value)") | join(" ")' .*-template.json
      sed -n '/"options"/,/}/s/^[[:space:]]*"\([^"]*\)":[[:space:]]*"\{0,1\}\([^",{}][^",{}]*\)"\{0,1\},\{0,1\}[[:space:]]*$/--\1 \2/p' .*-template.json | paste -sd' ' -   # without jq
      ```
      The target's flags are the marker's, plus the value of each option the marker lacks, minus an
      option the target no longer lists (`dotnet new` refuses it: read in the changelog what replaced
      it, and ask when it does not say). An option you turn on while upgrading
      (`--use-multitenancy true`) changes its target flag here, and the schema box below then applies.
- [ ] **Generate the target and the baseline into the scratch directory**, with the marker's short name
      and the same name. The baseline is the marker's own version, generated again: what differs between
      it and your tree is what you changed. It goes into a second private hive (two versions of one
      package cannot share one).
      ```bash
      dotnet new <shortName> -n <name> -o <scratch>/<name> <target flags> --skip-restore true --debug:custom-hive <scratch>/hive
      dotnet new install <package>@<version> --debug:custom-hive <scratch>/hive-old
      dotnet new <shortName> -n <name> -o <scratch>/old/<name> <marker flags> --skip-restore true --debug:custom-hive <scratch>/hive-old
      ```
      Same name and same options, or the diff drowns in renames and conditional content; the baseline
      takes the marker's flags as recorded, without a new option or one you turn on while upgrading. A
      marker of `0.0.0-source`: install the baseline from a checkout of the template commit you
      generated from, `dotnet new install <checkout> --debug:custom-hive <scratch>/hive-old`.
- [ ] **Diff twice** from the repository root: the baseline against your tree lists what you changed,
      your tree against the target what the upgrade changes.
      ```bash
      git diff --no-index --name-status <scratch>/old/<name> . | grep -Ev '\./(\.git|artifacts)/'
      git diff --no-index --name-status . <scratch>/<name> | grep -Ev '\./(\.git|artifacts)/'
      git diff --no-index <path> <scratch>/<name>/<path>   # one file
      ```
      Exit code 1 only means the trees differ. A line's `<path>` is what follows its `./`,
      `<scratch>/old/<name>/` or `<scratch>/<name>/` prefix. In the first list `M` is a file you changed,
      `A` one you added and `D` a template file you deleted; a file it leaves out is one you never
      touched. In the second, `A` is new in the target, and `D` a file the target lacks: yours when the
      first list adds it, otherwise one the template deleted. The grep drops `.git/` and `artifacts/`;
      other ignored output (`.idea/`, `TestResults/`, a `*.local.json`) shows as added and is not the
      template's: skip it. Three things differ on every generation and stay yours: the development
      signing key in the API's `appsettings.Development.json`, the AppHost's ports in
      `Properties/launchSettings.json` and the dashboard URLs `docs/development.md` names from them.
- [ ] **Take, merge, keep** by the table in `docs/upgrading.md` (step 4); commit the takes first, then
      merge file by file:
      - take the template's side: `scripts/`, and every file the first list leaves out (copy the
        target's file, or delete it when the template deleted it);
      - merge by hand: `.claude/` (the rules describe your code, and you may have adapted a skill or an
        agent), `docs/adr/` and `docs/INDEX.md` (the template's ADRs, 0001–0099, arrive as new files or
        dated amendments; yours start at 0100), `AGENTS.md`, `docs/*.md`, the workflows, your feature
        slices and their `docs/features/*.md`, your `.csproj` and `Directory.Packages.props` additions,
        `appsettings*.json` values, your endpoints and DI;
      - keep yours: `Migrations/` (never overwritten; the edit hook asks before any edit there),
        `CHANGELOG.md` and `README.md`.

      [`./scripts/check-adr-links.sh` fails on two ADRs sharing a number or one missing from
      `docs/INDEX.md`; `MigrationDriftTests` fails when the migrations no longer match the model.]
- [ ] **Settle the schema** (`docs/upgrading.md`, step 5) when the new version changes the persistence
      model or you turned on a schema-affecting option. No deployed database: regenerate the initial
      migration (`env -u TRELLIS_DESIGNTIME_DB ./scripts/ef.sh migrations remove --force --project src/Infrastructure/Trellis.Persistence`,
      then `./scripts/ef.sh migrations add InitialCreate --project src/Infrastructure/Trellis.Persistence`;
      with the variable unset no database answers, and one that did and had applied the old
      `InitialCreate` would see it reverted, every table dropped: `docs/development.md`).
      A deployed database: add a migration on top
      (`./scripts/ef.sh migrations add <Name> --project src/Infrastructure/Trellis.Persistence`) and
      never regenerate `InitialCreate`, which the database's `__EFMigrationsHistory` already records
      (the `add-migration` skill) [`MigrationDriftTests` fails while the model and the migrations
      disagree]. A `Migrations/` that differs only because the template now ships the multi-tenant
      initial migration under its own id is not a model change: keep yours and apply nothing
      (`MigrationDriftTests` stays green).
- [ ] **Run the gates**: `./scripts/dotnet.sh build Trellis.slnx -c Release`,
      `./scripts/dotnet.sh test Trellis.slnx`, `./scripts/check-adr-links.sh` (a new template ADR needs
      its line in `docs/INDEX.md`, above *Project decisions*, or the check fails) and
      `./scripts/check-docs-drift.sh --working-tree`; `/finish-change` runs them all in CI's order.
- [ ] **Replace the marker last**, once everything above is merged by hand and green, with the new
      tree's copy, so it records the version you now match; it goes in the upgrade's last commit.
      ```bash
      cp <scratch>/<name>/.*-template.json .
      ```
- [ ] **Deploy** only after the upgrade notes' preconditions (`docs/upgrading.md`, step 6): when a note
      asks, drain the outbox (no pending `OutboxMessages` rows) and let in-flight idempotent requests
      finish before switching versions.
