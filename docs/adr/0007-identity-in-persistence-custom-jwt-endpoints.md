# ADR-0007: Identity in Persistence, custom JWT auth endpoints, permission-based authorization

- **Status**: accepted
- **Date**: 2026-07-15
- **Amended**: 2026-10-08 — account lockout, and why it stays visible (see *Amendment* below)
- **Amended**: 2026-10-11 — adding or swapping the token issuer is not a contained change (see *Amendment (2026-10-11)* below)
- **Amended**: 2026-10-18 — a missing user id never broke auditing; what it does to the audit columns now (see *Amendment (2026-10-18)* below)
- **Amended**: 2026-11-09 — the role-to-permission map is `Roles.Permissions`, not this record (see *Amendment (2026-11-09)* below)
- **Amended**: 2026-11-29 — a revoked refresh token has a marker of its own and is no longer taken for a replay (see *Amendment (2026-11-29): a revoked refresh token is not a consumed one* below)

## Context

The template needs authentication and authorization that is self-contained (no external IdP dependency), works across the API and both UI heads, and stays legible. Two sub-decisions: where Identity lives given the Infrastructure ∥ Persistence split (ADR-0002), and whether to use ASP.NET Core Identity's built-in `MapIdentityApi` endpoints.

## Decision

**Identity lives in Persistence.** `ApplicationUser : IdentityUser<Guid>`, `AppDbContext : IdentityDbContext<ApplicationUser, IdentityRole<Guid>, Guid>`, the `IIdentityService` implementation, and the rotating `RefreshToken` store all sit in `Trellis.Persistence/Identity`. Identity is a persistence-backed subsystem (it owns tables and queries), so this keeps Infrastructure and Persistence cleanly parallel — the strongest justification for the split.

**Token *minting* lives in Infrastructure.** `JwtTokenProvider` (`ITokenProvider`) turns an `AuthenticatedUser` into a signed JWT and opaque refresh token — pure token concerns, no persistence — matching the peer arrangement.

**Custom auth endpoints, not `MapIdentityApi`.** `Features/Auth` has hand-written register/login/refresh use cases. `MapIdentityApi` issues opaque bearer tokens with no room for permission claims and hides the flow; our JWTs embed the user's permissions as `permission` claims so authorization is a local, stateless check.

**Permission-based authorization.** Endpoints declare `RequirePermission(Permissions.Invoices.Write)`. A `PermissionPolicyProvider` materializes a policy per permission on demand (no up-front registration); a `PermissionAuthorizationHandler` checks the claim. Permissions are granted to roles as claims and seeded by the MigrationService (Administrator = all; Member = invoices:read). Refresh tokens are single-use (rotated on every refresh, only their SHA-256 hash persisted).

## Consequences

- Auth is self-contained: no external IdP, stateless authorization, works for API and both UI heads.
- The permission catalogue (`Permissions`) is the single authorization vocabulary shared by endpoints, seeding, and tokens.
- Bootstrap admin credentials come from the `Seed` configuration section (dev defaults documented, overridable per environment).
- Keycloak/OIDC remains a future toggle (its Aspire integration is still preview) — the `CurrentUser`/permission seam makes swapping the issuer a contained change.
  *(Corrected 2026-10-11: it is not contained; see the amendment below.)*
- Blazor circuit auth is demo-grade (a bearer token held per circuit); production guidance is BFF/cookies (ADR-0015).

## Amendment (2026-10-08): account lockout

The decision above left Identity's lockout columns as dead schema: per-account brute force was
throttled only by the per-source rate limit, which a distributed guesser does not trip. Identity's
lockout is now on (`Lockout.AllowedForNewUsers`, 5 failed passwords, 15 minutes; a successful login
resets the counter), checked before the password, and it **stays visible**: a locked account answers
403 `Auth.AccountLockedOut` whatever password is supplied, and the UI shows the problem's `detail`
instead of "wrong password".

- **Why not collapse it into the 401.** Hiding the lockout would leave a legitimate user retrying a
  correct password against a locked account with no way to know why, and support with no signal. A
  403 never confirms a password (lockout is checked first); that it confirms an account exists is an
  accepted risk, recorded in `docs/threat-model.md`.
- **The timing oracle is closed separately.** An unknown e-mail and a wrong password both answer
  401 `Auth.InvalidCredentials` and both spend one password-hash verification (`DummyPasswordHash`
  for the unknown address), so neither the answer nor its latency tells them apart.
- **Every outcome is a security event** (`SecurityEventLog`, events 1101–1104: failed sign-in,
  failed sign-in for an unknown account with the e-mail masked, lockout tripped, sign-in rejected
  while locked), carrying the user id, never a password or an e-mail as typed.
- Per-source throttling stays the API's `auth` rate-limit policy (ADR-0021); lockout is the
  per-account layer. Fitness: `AuthSecurityTests` (thresholds, reset), `AuthFlowTests` (4 × 401 →
  403 → 403, the timing oracle through a counting hasher, the events through a capturing logger).

## Amendment (2026-10-11): an external issuer is not a contained change

The consequence above called swapping the issuer "a contained change" behind the `CurrentUser` and
permission seam. Tracing what a second bearer scheme touches shows it is not:

- the permission policies name no scheme, so tokens from two issuers need a policy scheme that forwards by
  issuer before any policy can see them;
- the problem-details challenge, the forbidden body and, with multi-tenancy, the fail-closed tenant check
  are events of the local scheme only, and each scheme needs them;
- the HS256 algorithm pin belongs to the tokens this API mints, and a provider's scheme validates its own
  asymmetric keys;
- `ICurrentUser.UserId` is a `Guid` read from `NameIdentifier`, which a provider's `sub` rarely is, so
  external principals need a claims transformation to a local user, or auditing, ownership and the
  idempotency key's per-user scope all break;
  *(Corrected 2026-10-18: auditing did not read the id; see the amendment below.)*
- the Blazor UI signs in by posting a password, so external users need an authorization-code flow or a
  backend-for-frontend, which is a new package.

The decision stands: the template stays self-contained, with no external IdP. `docs/features/auth.md`
(*Adding an external identity provider*) is the checklist for a project that adds one, and a toggle that
did it for every generated project would be a new ADR.

## Amendment (2026-10-18): what a missing user id does to auditing

The 2026-10-11 amendment counted auditing among what breaks when an external principal has no
`ICurrentUser.UserId`. It did not break: `AuditingInterceptor` stamped `ICurrentUser.UserName` and never
read the id. It reads the id now, because the audit columns hold the acting user's id instead of their
e-mail (ADR-0027's amendment of the same date), and falls back to the name only for a caller without
one, which is how the migration job's `SystemCurrentUser` stamps `system`. An external principal without
the claims transformation is therefore stamped with its token's name claim, or with nothing when it has
none: an audit trail that cannot be joined to a user, not a failure. Ownership and the idempotency key's
per-user scope break as stated. `docs/features/auth.md` (*Adding an external identity provider*) says
the same.

## Amendment (2026-11-09): the role map is the code's

### Why

The Decision says the MigrationService seeds "Member = invoices:read". That was the reference slice's
whole map, and it stops being true the moment a feature grants Member another read permission (a
`Customer` feature's `customers:read`, say). An accepted record only takes amendments, so such a change
is right and leaves the record wrong.

### Decision

- **The role-to-permission map is `Roles.Permissions`** (`Application/Authorization/Permissions.cs`),
  which the MigrationService and the test hosts seed from: Administrator holds every permission
  (`Permissions.All`), Member the read permissions. "Member = invoices:read" in the Decision is the
  reference slice's instance of that, not a limit.
- **Granting a feature's permission needs no edit here**: the `add-feature` skill grants it to a role in
  `Roles.Permissions`, and `EndpointMetadataTests` pins which permission each endpoint requires.

### Consequences

- A feature that adds a read permission for Member leaves this record true.

## Amendment (2026-11-29): a revoked refresh token is not a consumed one

Rotation, logout and sign-out everywhere all stamped one column, `ConsumedAtUtc`, and the replay rule
reads that column: a token found with it set, presented again, revokes every token of its user. So a
logged-out token that turned up later, or any old token of a user who had signed out everywhere, counted
as a replay and revoked the sessions the user had started since. The threat model listed it as a gap.

A revoked token now has its own marker, `RefreshTokens.RevokedAtUtc`, and a refused token's row is read
for it first. Rotation writes `ConsumedAtUtc`. Logout writes `RevokedAtUtc` on the token it is given,
unless that token was rotated already. Sign-out everywhere and the revocation a replay causes write it
on every token of the user that does not carry it yet, the rotated ones included. A revoked token
presented again is refused with the same 401, noted (security event 1108), and revokes nothing; a
rotated token not revoked since is a replay (event 1107), and the revocation it causes marks it too. So
a token revoked on purpose or by a replay is refused without revoking anything again, and a rotated
token is a replay once. The answer to the caller does not say which it was.

- **Why a column, and not deleting the row or expiring it.** A deleted or expired-looking row cannot be
  told from a token that never existed or ran out: "someone still holds a token its owner gave up" would
  leave no trace, and nothing could later show a user their sessions.
- **Why a revocation marks the rotated tokens too.** A user signs out everywhere because a token may
  have leaked: an old copy of a token rotated before that must not sign them out of the session they
  start next, and a replay ends a stolen chain once, not for as long as its row is kept
  (`Retention:DeadRefreshTokenAge`).
- **Why a logout does not.** Logout is anonymous: whoever holds a token may revoke it. A token already
  rotated stays a replay, or whoever stole and rotated it first could log the copy out and so keep its
  owner's next presentation of it from revoking the stolen chain.
- **What it does not close.** A refresh in flight while a revocation runs keeps its new token
  (`docs/threat-model.md`, *Known gaps*): the revocation marks the rows that exist, and the new one is
  saved when its request commits. Whoever rotates a stolen token without pause sits in that window for
  much of every request, so a sign-out everywhere is not proof that such a chain ended.
- **A database deployed before this change** adds the column with a migration of its own
  (`docs/upgrading.md`, step 5). Tokens revoked before it carry only `ConsumedAtUtc`: the first of a
  user's presented again counts as a replay, once, and a sign-out everywhere after the upgrade retires
  them all.

Fitness: `AuthSecurityTests` (a revoked token is refused and revokes nothing; a pair stored after a
revocation survives the old tokens; a replay revokes once; a token rotated before a revocation is no
replay afterwards; a logout leaves a rotated token a replay; a rotation in flight keeps its new token),
`AuthFlowTests` (the same over HTTP, and the two events), `DataRetentionJanitorTests` (ADR-0027's
amendment on revoked tokens).
