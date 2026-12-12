# Docs Index

Agent entry point — read only what the task needs.

## Guides (humans & agents)
- [overview.md](overview.md) — what the solution contains, capability by capability, each with its doc and its decision; making it yours
- [architecture.md](architecture.md) — the rings, the dependency flow, the key patterns, a request stage by stage, domain versus integration events and what each delivery step guarantees, shipping `Api.Contracts` as a package, scheduled use cases
- [development.md](development.md) — prerequisites, commands, running the app, the testing map (what each project proves, the shared `tests/TestSupport/` files, running part of the suite, which helper for which goal: `InvoiceFactory`, the drivers, `ShouldBeSuccess()`), when the build fails (RSLT001, CS9057), when a request fails, vulnerable packages, bumping the SDK, the agent hooks (what each decides, adding one, turning them off), the gates beyond the tests
<!--#if (IncludeUI) -->
- [design-system.md](design-system.md) — the UI's tokens in two themes, the components the pages are built from, the contrast and voice rules, the tests that hold them, re-skinning, the themes and the theme switch, mocks
<!--#endif -->
- [deployment.md](deployment.md) — a one-host quick start (images, `aspire publish`, `.env`, `docker compose up`, the first probe), container images (tags, an SBOM), what `aspire publish` produces and what to add, edge TLS + forwarded headers, the migration job, required production config, probes, OTLP and trace sampling, the telemetry reference (every source, meter, instrument, attribute and log event id, test-checked), outbox and idempotency runbooks
- [upgrading.md](upgrading.md) — adopting a newer template version: regenerate, diff, merge; versions and support
- [switching-database.md](switching-database.md) — moving to another relational engine: the places that are specific to PostgreSQL (the C# files among them on a list a test holds), the SQL Server equivalent where one is known, what is blocked or not verified, the behaviour to prove again, an order of work
- [faq.md](faq.md) — short answers with their sources: the database, the packages that are refused, the sample feature, changing an option, template versions
- [features/invoices.md](features/invoices.md) — the canonical "copy me" vertical slice
- [features/auth.md](features/auth.md) — Identity + JWT, refresh rotation/revocation and the session cut-off, permissions, lockout, password change, step-up, two-factor sign-in with an authenticator app and recovery codes
- [features/exchange-rates.md](features/exchange-rates.md) — the reference outbound HTTP integration (typed client, per-client resilience, cached probe)
- [features/outbox.md](features/outbox.md) — the outbox operations: the backlog, the dead letters (never a payload) and the re-drive of one, under `outbox:operate`
- [threat-model.md](threat-model.md) — assets, mitigations that exist today, known gaps to decide before production
- [api/openapi.v1.json](api/openapi.v1.json) — the committed OpenAPI contract, regenerated with `UPDATE_OPENAPI_SNAPSHOT=1` and checked against the served document on every test run (ADR-0025)
<!--#if (TemplateSource) -->
- [releasing.md](releasing.md) — releasing the template package: the cadence, an agent dry run before a minor release, CHANGELOG section, dry run, tag, nuget.org trusted publishing, recovery
<!--#endif -->

## Layer rules (`.claude/rules/`, loaded when you touch a file their glob matches)
- [api.md](../.claude/rules/api.md) — `src/Presentation/Api/**/*.cs`: one endpoint per use case, problem details, secure by default, rate limits, step-up, idempotency, caching, paging, OpenAPI
- [application.md](../.claude/rules/application.md) — `src/Core/Trellis.Application/**/*.cs`: slices, handlers, validators, ports, event handlers, one aggregate per command, multi-aggregate commands, handler failures and idempotency keys, per-record authorization, telemetry names, the pipeline
- [dependencies.md](../.claude/rules/dependencies.md) — `Directory.Packages.props`, `Directory.Build.props`, `global.json`, `.github/dependabot.yml`, `scripts/sdk-image/**`, `.config/dotnet-tools.json`: asking before a package, the license ceilings and the two targets that enforce them, central versions and Dependabot groups, the order to answer a NuGetAudit advisory in, bumping the SDK, a .NET major as a migration
- [domain.md](../.claude/rules/domain.md) — `src/Core/Trellis.Domain/**/*.cs`: aggregates, lifecycle rules, value objects and what they guarantee, IDs, events, specifications, choosing an `ErrorType`
- [infrastructure.md](../.claude/rules/infrastructure.md) — `src/Infrastructure/Trellis.Infrastructure/**/*.cs`: adapters, options, outbound HTTP, e-mail
- [persistence.md](../.claude/rules/persistence.md) — `src/Infrastructure/Trellis.Persistence/**/*.cs`: EF configurations, the dialect, interceptors, tenancy, outbox, retention, options, migrations, Identity
- [sharedkernel.md](../.claude/rules/sharedkernel.md) — `src/Core/Trellis.SharedKernel/**/*.cs`: Result and errors, CQRS contracts, the decorator pipeline, cancellation filters, the unit of work, the `TimeSpan` limit attribute
- [tests.md](../.claude/rules/tests.md) — `tests/**/*.cs`: the stack, test names, the shared test support (`tests/TestSupport/`: `ShouldBeSuccess()`, `InvoiceFactory`) and RSLT001 over tests, arranging through the drivers (`InvoiceDriver`, `InvoiceHttpDriver`) and the switchable `TestCurrentUser`, each test project's conventions (one folder per use case, the validator boundary tests), the fitness suites and their positive controls, the fixture contract and helpers, the test database, the OpenAPI snapshot
- [tools.md](../.claude/rules/tools.md) — `tools/**/*.{cs,csproj}`, `.github/**/*.{yml,yaml}`, `docker-compose.yml`: AppHost, MigrationService, the RSLT001 analyzer, CI supply-chain gates
<!--#if (IncludeUI) -->
- [ui.md](../.claude/rules/ui.md) — `src/Presentation/UI/**/*.{cs,razor,css,js}`: typed clients and `ApiCall`, problem display, forms, session lifetime, protected pages, accessibility, the design system, the host shell
<!--#endif -->
<!--#if (TemplateSource) -->
- [site.md](../.claude/rules/site.md) — `site/**` (template repository only, ADR-0031): the Lattice visual language and its design system, the owner's rules for the two themes, how a site change is proven before it merges
<!--#endif -->

## Skills (`.claude/skills/`, step-by-step recipes; invoke one by name, e.g. `/add-feature`)
- [add-feature](../.claude/skills/add-feature/SKILL.md) — a new aggregate or use case, copied from the Invoices slice from the Domain outward; a checklist that starts from the feature doc, names the test behind each enforced box, and lists the shapes the slice does not show (ownership, several aggregates, unique keys, timers, keyset paging)
- [add-integration](../.claude/skills/add-integration/SKILL.md) — a call to a third-party HTTP API, copied from ExchangeRates: port, validated options, typed client, per-client resilience, a cheap cached health probe, tests, docs; and receiving the provider's webhooks (signature, deduplication on its event id)
- [add-migration](../.claude/skills/add-migration/SKILL.md) — an EF Core migration generated with the containerized `dotnet-ef`, never hand-edited
<!--#if (TemplateSource) -->
- [add-toggle](../.claude/skills/add-toggle/SKILL.md) — a new template toggle wired through template config, slnx/csproj conditionals, C# blocks, CI and docs (maintainers only)
<!--#endif -->
- [finish-change](../.claude/skills/finish-change/SKILL.md) — a change that is done, before it is committed, pushed or opened as a pull request: format, the Release build, the tests narrowed then whole, the OpenAPI snapshot, the drift and link checks, the CHANGELOG line and the reviewers it needs, each with the CI job that fails without it; `/finish-change commit` also commits, `/finish-change pr` opens the pull request from its template
- [new-adr](../.claude/skills/new-adr/SKILL.md) — record an architecture decision: the next number in the right range (0100 and up for the project's own), the index line, an optional *Alternatives / Revisit when* section, dated amendments instead of edits
- [remove-feature](../.claude/skills/remove-feature/SKILL.md) — delete the Invoices reference slice from the Domain outward once your own first feature exists
- [run-app](../.claude/skills/run-app/SKILL.md) — run the full stack with `aspire run` (needs a local SDK) or as sibling containers without one, and verify it end to end
- [upgrade-template](../.claude/skills/upgrade-template/SKILL.md) — adopt a later template version (`/upgrade-template <version>`; it runs only when you ask): the marker, the changelog between the versions, the target regenerated with the same name and options, take, merge or keep, the schema, the gates, the marker last

## Reviewers (`.claude/agents/`, read-only; the AGENTS.md routing says which one a change needs)
- [code-reviewer](../.claude/agents/code-reviewer.md) — any change under `src/`: correctness (a `catch` that swallows included), the conventions of the layers touched, whether the change is tested at all, the feature doc, the OpenAPI snapshot and the CHANGELOG line it owes
- [architecture-guard](../.claude/agents/architecture-guard.md) — a change that adds a project, a reference or a package, or crosses a layer: the dependency flow, the Infrastructure ∥ Persistence peer rule, each layer's purity, the licence ceilings, a new project anchored in `ArchitectureRules.cs`
- [test-reviewer](../.claude/agents/test-reviewer.md) — a change that adds or changes a test or fixes a bug: the tier, a bug fix's test failing without the fix for the expected reason, `ShouldBeSuccess()`, factories and drivers, time without sleeping, names, fixtures, positive controls, the narrowed run
- [security-reviewer](../.claude/agents/security-reviewer.md) — a change to authentication, identity, hardening or the Auth feature, or to who may call an endpoint: the allowlists and permissions, tokens, the session cut-off, step-up and the second factor, credential rate limits, what reaches a log or a problem, secrets, the hardening defaults, checked against `docs/threat-model.md`
<!--#if (IncludeUI) -->
- [ui-reviewer](../.claude/agents/ui-reviewer.md) — a change under `src/Presentation/UI/` (a page, a layout, a form, a stylesheet): the design system, `ui.md`, accessibility, voice, both themes and two widths, in a browser through the `playwright` MCP server when one is running
<!--#endif -->

Each opens with what it owns, what it leaves to another reviewer and how they overlap, so a change read by several gets each point once. Their findings are claims to check against the code before acting on them.

## Hooks (`.claude/hooks/`, run by Claude Code from `.claude/settings.json`)
- [guard-edits.sh](../.claude/hooks/guard-edits.sh) — `PreToolUse` on `Edit|Write`: asks the person before an edit under `Migrations/` or of `docs/api/openapi.v1.json` (the reason names the regenerate command), a new `.csproj`, or an edit that adds a package (`Directory.Packages.props`, a `.csproj`) or a `<Project>` to the `.slnx`; silent otherwise
- [guard-commit.sh](../.claude/hooks/guard-commit.sh) — `PreToolUse` on `Bash`, for a `git commit`: denies when gitleaks, if installed, finds a secret in the staged changes; asks when the subject is not `type(scope): subject`
- [stop-tests.sh](../.claude/hooks/stop-tests.sh) — `Stop`: blocks the stop once when the session changed `.cs` or `.razor` code under `src/` or `tools/` and ran no `dotnet test`
- [docs-drift.sh](../.claude/hooks/docs-drift.sh) — `PostToolUse` on `Edit|Write`: runs `scripts/check-docs-drift.sh --working-tree` and, when code changed without the doc that describes it (or a feature doc lacks a heading the `add-feature` skill names), adds a reminder to the agent's context, once per session for a given report; a non-blocking reminder (CI's docs-drift job is the guarantee)

They share the helpers in `common.sh`; `scripts/check-hooks.sh` is their self-test, run by CI, and `docs/development.md` (*Agent hooks*) says how to add one or turn them off.

## MCP servers and optional plugins
`.mcp.json` declares four servers for the project; an interactive Claude Code session asks before it uses them (a headless `claude -p` run loads them without asking).
- `microsoft-learn` — a .NET, ASP.NET Core, EF Core or Aspire API question: read the member's documentation before guessing its name, its overloads or its behaviour
- `context7` — the current documentation of a third-party package Microsoft Learn does not cover; works without a key, and a `CONTEXT7_API_KEY` in the environment raises its limits
- `playwright` — look at the running app in a browser (navigate, resize, read the accessibility tree, take a screenshot) instead of guessing what a page shows
- `aspire` — the running AppHost's resources and their state, console and structured logs, traces, and a resource's start, stop or restart, instead of scraping the terminal (the `run-app` skill); it runs as `aspire agent mcp`, so it needs the Aspire CLI 13.5 or later on `PATH` and an `aspire run` in progress under the working directory

Optional plugins: the `dotnet/skills` marketplace offers .NET plugins a collaborator may install for themselves (`claude plugin marketplace add dotnet/skills`, then choose from `/plugin`); this repository enables none. `dotnet` gives the agent a Roslyn language server with C#, refactoring and MSBuild skills, and needs a local .NET SDK. `dotnet-test` adds test-writing and test-quality agents with skills for running, filtering and measuring tests. `dotnet-data` adds EF Core query optimisation and data-driven ASP.NET Core scaffolding. Where a plugin's advice and a rule here disagree, the rule here wins.

## Template decisions (docs/adr/, 0001–0099)

Numbered by the template and updated by template upgrades; record your own from 0100 (the `new-adr` skill).

- [0001](adr/0001-record-architecture-decisions.md) — record ADRs
- [0002](adr/0002-infrastructure-persistence-split.md) — Infrastructure ∥ Persistence peer projects
- [0003](adr/0003-hand-rolled-cqrs.md) — hand-rolled CQRS handlers + decorator pipeline (no mediator)
- [0004](adr/0004-result-over-exceptions.md) — Result pattern over exceptions; ProblemDetails mapping
- [0005](adr/0005-hand-rolled-strongly-typed-ids.md) — hand-rolled strongly-typed IDs (Vogen alternative)
- [0006](adr/0006-ef-complex-types-and-interceptors.md) — EF 10 complex types for value objects + SaveChanges interceptors (in-transaction event dispatch superseded by 0018)
- [0007](adr/0007-identity-in-persistence-custom-jwt-endpoints.md) — Identity in Persistence; custom JWT auth; permission-based authz
- [0008](adr/0008-containerized-sdk-and-aspire-orchestration.md) — containerized SDK for build/test; Aspire run + E2E need local SDK or CI
- [0009](adr/0009-test-stack.md) — test pyramid + architecture-fitness tests; free-for-commercial libraries
- [0010](adr/0010-slnx-conditional-templating.md) — conditional projects in the .slnx template (XML-comment conditionals work in .NET 10)
- [0011](adr/0011-license-ceiling-policy.md) — license-ceiling policy for encumbered packages
- [0012](adr/0012-presentation-structure-common-libraries.md) — Presentation split into Api and UI, each with a Common library
- [0013](adr/0013-api-contracts-public-surface.md) — Api.Contracts as the API's public surface
- [0014](adr/0014-ai-documentation-architecture.md) — AI documentation architecture
- [0015](adr/0015-blazor-everywhere-shared-ui.md) — shared render-mode-agnostic Razor Class Library for the Blazor UI
- [0016](adr/0016-ring-grouped-folders.md) — ring-grouped source folders (Core / Infrastructure / Presentation / Shared)
- [0017](adr/0017-hand-rolled-specifications.md) — hand-rolled Specification<T>, Domain stays dependency-free
- [0018](adr/0018-transactional-outbox-and-idempotency.md) — transactional outbox for domain events (supersedes 0006's dispatch interceptor) + command idempotency (v2 amendment: reserve in the unit of work, replay the stored response)
- [0019](adr/0019-multitenancy-toggle.md) — multi-tenancy as an opt-in template toggle
- [0020](adr/0020-outbound-http-integrations.md) — outbound HTTP integrations: typed client, per-client resilience, validated options
- [0021](adr/0021-api-hardening-defaults.md) — API hardening defaults: deny-by-default group + allowlist test, forwarded-header trust never widens, rate limits by credential type, headers, limits
- [0022](adr/0022-tenant-on-the-principal.md) — tenant on the principal: membership on the user, claim-only resolution (no header), fail-closed tokens, convention-based scoping of every aggregate root
- [0023](adr/0023-outbox-lease-and-checkpoints.md) — outbox processor semantics: lease-based claim with dispatch outside the transaction, per-handler checkpoints, token-keyed cancellation, validated `Outbox` options, backlog gauges, SQL re-drive runbook (amended: re-drive through the API)
- [0024](adr/0024-problem-details-v2.md) — problem details v2: `code`/`type`/`correlationId`/`instance` on every problem, human titles, `errors[]` of `{field, code, description}`, one writer (`CustomResults` + `ProblemCatalog`/`WriteProblemAsync`), status-code pages, malformed requests as 400 problems
- [0025](adr/0025-openapi-truth.md) — OpenAPI truth: one generated document per API version (transformers, no versioning-OpenAPI package), `operationId` = endpoint class, problem responses by shape from the Contracts schema, conditional GET and paging declared as served, typed status/money/version, snapshot-gated committed document
- [0026](adr/0026-read-caching.md) — read caching: HybridCache cache-aside in the endpoint, keys only from the scoped `CacheKeys` service (tenant-scoped under multi-tenancy), L1 30 s / L2 5 min as the staleness bound, post-commit eviction, misses never pinned
- [0027](adr/0027-data-retention.md) — data retention for the bookkeeping tables: `DataRetentionJanitor`, validated `Retention` windows, set-based sweeps that never touch pending outbox rows; business data out of scope
- [0028](adr/0028-use-case-telemetry.md) — use-case telemetry: one outcome line per invocation with the level by outcome class, one span with outcome tags, `Trellis.*` subscription by prefix, enforced instrument and attribute names
- [0029](adr/0029-central-package-management.md) — central package management with transitive pinning, NuGetAudit on the whole graph, Dependabot groups for the families that must move together
- [0030](adr/0030-discarded-result-analyzer.md) — a discarded Result fails the build: the in-repository RSLT001 analyzer (`tools/Trellis.Analyzers`), loaded into every project, what it reports and exempts, the Roslyn version ceiling
<!--#if (TemplateSource) -->
- [0031](adr/0031-documentation-site.md) — the documentation website (template repository only): Astro + Starlight in `site/` rendering `docs/` in place, conditionals as labelled asides, every link validated, no third-party request, deployed from the release tag, a preview with a banner
<!--#endif -->
<!--#if (IncludeUI) -->
- [0032](adr/0032-ui-design-system.md) — a design system for the UI: two files (tokens and components), role names, one `light-dark()` pair per colour, the existing classes as the components, the doc as the source of names held by tests both ways, the starting palette
<!--#endif -->
- [0033](adr/0033-postgresql-system-of-record.md) — PostgreSQL is the system of record and the one engine: what ties the solution to it, what stands in the way of each other engine, the rule that engine-specific code has named homes, held by a test (`PostgresDialect`, the test database, a `long` version), a document store only as an outbox-fed read model
- [0034](adr/0034-authentication-factors.md) — authentication factors and recent authentication: a per-user session epoch every refresh token carries (a sign-out everywhere, a password change and a replay end every chain that began before, a refresh in flight included), a chain's origin inherited on rotation, `auth_time`/`amr`/`session_epoch` in the access token, step-up (`RequireStepUp()`, RFC 9470's 401, `auth/reauthenticate`); amended for the authenticator app and recovery codes

## Project decisions (docs/adr/, 0100 and up)

None yet: the first decision this project records takes number 0100.
