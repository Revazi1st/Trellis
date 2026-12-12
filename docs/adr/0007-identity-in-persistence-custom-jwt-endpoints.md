# ADR-0007: Identity in Persistence, custom JWT auth endpoints, permission-based authorization

- **Status**: accepted
- **Date**: 2026-07-15
- **Amended**: 2026-10-08 — account lockout, and why it stays visible (see *Amendment* below)
- **Amended**: 2026-10-11 — adding or swapping the token issuer is not a contained change (see *Amendment (2026-10-11)* below)
- **Amended**: 2026-10-18 — a missing user id never broke auditing; what it does to the audit columns now (see *Amendment (2026-10-18)* below)
- **Amended**: 2026-11-09 — the role-to-permission map is `Roles.Permissions`, not this record (see *Amendment (2026-11-09)* below)
- **Amended**: 2026-11-29 — a revoked refresh token has a marker of its own and is no longer taken for a replay (see *Amendment (2026-11-29): a revoked refresh token is not a consumed one* below)
- **Amended**: 2026-11-29 — the reason given against `MapIdentityApi` is corrected; the decision stands (see *Amendment (2026-11-29): the reason against `MapIdentityApi`* below)
<!--#if (IncludeUI) -->
- **Amended**: 2026-11-29 — the web UI keeps its session on the server behind a cookie; "demo-grade" no longer describes it (see *Amendment (2026-11-29): the web session* below)
<!--#endif -->
- **Amended**: 2026-11-29 — password change: the current password verified as at sign-in, every live refresh token revoked with the new password, a new pair for the caller (see *Amendment (2026-11-29): password change* below)
- **Amended**: 2026-12-06 — a session ends at the account's cut-off; a rotated token ends its epoch once (see *Amendment (2026-12-06): the session cut-off* below)
- **Amended**: 2026-12-12 — sign-in can take a second step; the count of failed passwords is no longer cleared before it (see *Amendment (2026-12-12): the second step* below)
- **Prior art**: [ASP.NET Core](https://github.com/dotnet/aspnetcore) Identity's `MapIdentityApi` by Microsoft (MIT): a refused password change answered as a 400 validation problem, not a 401 (the password-change amendment)
- **Prior art**: [Phoenix](https://github.com/phoenixframework/phoenix)'s `phx.gen.auth` by Chris McCord (MIT): every session of the user ended when the password changes, and the caller signed in again with a fresh token (the password-change amendment)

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

A revoked token now has its own marker, `RefreshTokens.RevokedAtUtc`. Rotation writes `ConsumedAtUtc`;
logout, sign-out everywhere and the revocation a replay causes write `RevokedAtUtc`; each in one
conditional `UPDATE`, only where both are still null, so a row carries one at most and nothing marks a
rotated token revoked. Only a consumed token presented again is a replay (security event 1107), every
time it is presented, and it revokes whatever is live then. A revoked one is refused with the same 401,
noted (event 1108), and revokes nothing. The answer to the caller does not say which it was.

- **Why a column, and not deleting the row or expiring it.** A deleted or expired-looking row cannot be
  told from a token that never existed or ran out: "someone still holds a token its owner gave up" would
  leave no trace, and nothing could later show a user their sessions.
- **Why no revocation marks a rotated token.** The owner's copy of a token someone else rotated is what
  exposes a stolen chain, so no path may turn it into a plain refusal. Logout is anonymous: marking a
  rotated token there would let whoever holds one copy log it out. A sign-out everywhere or a replay's
  revocation that marked it would hand the same power to whoever holds a stolen live token: sent twice
  at once, it is rotated by one request and a replay in the other, whose revocation misses the successor
  not saved yet; the owner's copy, presented later, would be refused as revoked, and the stolen chain
  would go on unseen.
- **What it does not close.** A refresh in flight while a revocation runs keeps its new token: the
  revocation marks the rows that exist, and the new one is saved when its request commits. Whoever
  rotates a stolen token without pause sits in that window for much of every request, so a sign-out
  everywhere is not proof that such a chain ended. And a copy of a token rotated before a sign-out
  everywhere is still a replay when it turns up, until its row is swept (`Retention:DeadRefreshTokenAge`),
  so it revokes the sessions started since. Both are named in `docs/threat-model.md` (*Known gaps*) and
  close together, by a per-user cut-off on the instant a chain signed in; the second must not be closed
  by marking rotated tokens revoked, for the reason above.
- **A database deployed before this change** adds the column with a migration of its own
  (`docs/upgrading.md`, step 5). Tokens revoked before it stay marked as consumed, so each is a replay
  when it turns up, until its row is swept.

Fitness: `AuthSecurityTests` (a revoked token is refused and revokes nothing; a pair stored after a
revocation survives the old tokens; one marker per row; a logout leaves a rotated token a replay; a
stolen token sent twice at once is still exposed by its owner's copy; the two gaps pinned: a token
rotated before a sign-out everywhere is still a replay, a rotation in flight keeps its new token),
`AuthFlowTests` (over HTTP: a logged-out token and one revoked by a sign-out everywhere refused without
a replay, a token rotated before the sign-out everywhere still one, and the two events),
`DataRetentionJanitorTests` (ADR-0027's amendment on revoked tokens).

## Amendment (2026-11-29): the reason against `MapIdentityApi`

The Decision says `MapIdentityApi` "issues opaque bearer tokens with no room for permission claims".
That reason is wrong. Identity's bearer-token handler protects the whole `ClaimsPrincipal` into the
token, and with roles registered its claims factory adds the role claims, so a permission claim would
travel in such a token as it does in ours. The decision stands, on the differences that are real:

- **A token anyone holding the key can validate.** Ours is a signed JWT with one pinned algorithm
  (ADR-0021, decision 5). Identity's bearer token is read with the Data Protection keys of the
  application that issued it, so a second service, or a web host in another process, could not check one
  without sharing a key ring.
- **Single-use refresh tokens with replay detection, and sign-out everywhere**: rotation on every
  refresh, a consumed token presented again revoking every token of the user (`IRefreshTokenStore`),
  and `auth/revoke-all`.
- **Our problem contract.** Every auth failure is an RFC 9457 problem with a stable code (ADR-0024).
- **Each use case closed, limited and logged on its own**: registration closed unless configured, the
  rate-limit policy on the two endpoints that take a guessable credential (ADR-0021, decision 3), the
  security events.

"Hides the flow" stands as written: the use cases in `Features/Auth` are read, changed and tested like
every other use case.

<!--#if (IncludeUI) -->

## Amendment (2026-11-29): the web session

The last consequence above called the Blazor UI's sign-in "demo-grade (a bearer token held per circuit)"
and named "BFF/cookies" as the production shape. UI.Web now has that shape, in the small.

**What it is.** The API is unchanged and stays JWT-only. UI.Web is a confidential client of it: it signs
a user in with `POST /auth/login`, keeps the access and the refresh token on its own side, in memory, as
one session, and gives the browser a cookie that holds that session's id, protected with Data
Protection: `HttpOnly`, `SameSite=Lax`, host-only, with no lifetime of its own, and `Secure` everywhere
but on a Development host reached over plain HTTP, so that any browser keeps a session during local work
(`WebHostTests` holds the flag on a Production host). The tokens never reach the browser. A reload, a
new tab, a refused reconnect and a resumed circuit read the cookie and find the session; before, each of
them started signed out.

**Why not the framework's cookie authentication.** The web host authenticates nobody: the API does, and
every authorization decision is the API's on the access token, or a component's on its claims. A cookie
authentication scheme would make the request's user "authenticated" with no person behind it, bind
every antiforgery token to it (so that a sign-in page left open in a second tab fails its post), reuse
a session key when a signed-in browser signs in again, and carry a second expiry clock. So the cookie is
the host's own (`Authentication/SessionCookie.cs`), a few lines over Data Protection, and the request's
user carries the session id on an identity that is *not* authenticated: the one channel by which a
circuit learns its session, and one on which an endpoint `[Authorize]` fails closed (ADR-0015's amendment
of the same date).

**What a single-use refresh token asks of it.** A refresh token presented twice revokes every token of
the user (`IRefreshTokenStore`). Once every circuit of a browser shares one pair, two of them must never
rotate it at the same moment, and a closing circuit must never revoke or forget it. So the rotation lock
moved from the circuit to the session (`ITokenStore.LockAsync`), and `RevokeSessionOnCircuitClose` is
gone. A session ends by sign-out (every open tab at once, the refresh token revoked), by the API
refusing its refresh token, after 7 idle days or 30 days in all (`Session:IdleTimeoutHours`,
`Session:AbsoluteLifetimeDays`), or when the browser starts another.

**Sign-in.** A circuit cannot write a cookie. The sign-in page calls the API in its circuit as before;
the pair is parked on the server under a ticket that works once and for a minute, and a hidden form of
the host posts the ticket with an antiforgery token to `POST /session/start`, which mints a new session
id every time, writes the cookie and redirects. A page asked for with a live session is rendered by its
circuit alone, so no HTTP response carries anything of a signed-in user.

**What it does not do.** Sessions live in the web host's memory: a restart signs everybody out, and the
host is one instance. A shared store needs a lock across instances, or a session id on the API's refresh
tokens so that a replay revokes one session and not all of a user's: a decision of its own. The cookie
has no `__Host-` prefix by default (`Session:CookieName` sets one). The ceiling of ten sign-ins a minute
per web host stands (ADR-0021).

**What holds it.** `WebHostTests` and `WebSessionTests` (the cookie's flags, the antiforgery
requirement, one refresh per session, sign-out reaching every circuit, the same-origin rule, the return
address), `docs/threat-model.md`, and the browser tests where the solution has them.
<!--#endif -->

## Amendment (2026-11-29): password change

A signed-in user changes their own password with `POST /auth/change-password`: the current password and
the new one in, a new token pair out.

- **The current password is the proof, checked exactly as at sign-in.** Identity's
  `ChangePasswordAsync` verifies it but neither checks lockout nor counts a failure, so on its own the
  endpoint would give anyone holding a stolen access token unlimited guesses at the password. The use
  case runs sign-in's sequence around it: a locked account is refused first (403
  `Auth.AccountLockedOut`), a wrong password counts toward lockout, a right one resets the count. The
  endpoint also takes the strict rate limit, which for a signed-in caller is per user (ADR-0021,
  decision 3 as amended: three endpoints carry it now, where the amendment on `MapIdentityApi` counted
  two).
- **A wrong current password is a 400, not a 401.** `Auth.CurrentPasswordIncorrect` is a validation
  error on the field `currentPassword`. A 401 from an endpoint that accepted the caller's bearer token
  tells a client to refresh and try again (every 401 carries `WWW-Authenticate: Bearer`); the token is
  fine, what was typed is not. A new password that breaks a password rule is `Auth.PasswordRejected` on
  `newPassword`, with the sentences registration answers for the same rules, and "The new password
  cannot be used." for a rule that has none. The rules themselves are Identity's (`PasswordOptions` and
  any registered password validator): one policy for registration and for change.
- **The password and the sessions change together.** The new hash, the new security stamp and the
  revocation of every live refresh token of the user commit in one transaction (`IdentityService`, as
  registration creates an account with its role). A password changed because it leaked must not leave
  the leak signed in, so every refresh token that is live when the change commits is revoked with it. One
  window stays open: a refresh, or a sign-in with the old password, that is in flight at that instant
  saves its token after the revocation ran (`docs/threat-model.md`, *Known gaps*).
- **The caller gets a new pair** and stays signed in; every other session whose token was revoked ends
  at its next refresh with a plain 401 (the amendment on revoked tokens is what makes it plain; a refresh
  or a sign-in in flight at that instant is the named gap). A copy of a token rotated before the change
  is still a replay when it turns up, and revokes the pair the change issued: the amendment on revoked
  tokens says why no revocation marks a rotated token, and the threat model names the gap. Access tokens
  issued before the change stay valid until they expire: nothing checks an access token against a store
  (`docs/threat-model.md`, *Known gaps*).
- **Not done here.** No e-mail tells the account's owner: the outbox takes events from aggregates, the
  Identity user is deliberately not one (it would be tenant-filtered, ADR-0022), and without a reset
  flow a notice has nothing to tell its reader to do; security event 1109 records every change. The
  password rules are unchanged (a minimum length of 8 and Identity's composition defaults, no blocklist),
  which current guidance advises against (NIST SP 800-63B-4, 3.1.1.2; OWASP ASVS 5.0, 6.2.5): a decision
  about registration, not about this use case.
- **Step-up.** A later change that asks for a recent or stronger sign-in before a sensitive action is
  an endpoint filter on this endpoint and on `auth/revoke-all`, ahead of the handler, so that a stale
  sign-in is refused before any password is checked. The pair issued here is a fresh sign-in by
  password and by nothing else: it asserts no second factor the caller's earlier token carried, and
  must not satisfy a step-up that asks for one.

<!--#if (IncludeUI) -->
**In the web UI** the page `/account/password` posts through a typed client that carries the bearer and
no `Idempotency-Key` (a keyed answer is stored for replay, and this one is a token pair). On success it
hands the new pair to `ISessionHost.StartSessionAsync`, the path a sign-in takes: the browser gets a new
session id for its new credentials, and its other tabs go to sign-in. The tab that asked belongs to the
session the hand-over replaces, so it stops following that session before the form posts. That path is
now open to a caller other than sign-in, so the web host bounds how many sessions one user holds
(`Session:MaxSessionsPerUser`; ADR-0021's amendment on change-password).

<!--#endif -->
Guidance read for this: OWASP ASVS 5.0 (6.2.3, 7.2.4, 7.4.3) and NIST SP 800-63B-4. Fitness:
`PasswordChangeTests`, `AuthFlowTests`, `EndpointMetadataTests`, `AuthRateLimitTests`.

## Amendment (2026-12-06): the session cut-off

The amendment on revoked tokens left two things open and named them: a refresh in flight escaped a
revocation, and a rotated token stayed a replay trigger after a sign-out everywhere. Both are closed by
ADR-0034, and what that amendment says of a rotated token changes in one respect.

- **Still true**: a row carries one marker at most; a revoked token presented is a plain refusal
  (event 1108); a rotated token presented is the stolen-token signal every time (event 1107); a logout
  writes nothing on a rotated token; every refusal is the same 401.
- **No longer true**: that a replay "revokes whatever is live then", each time, and the paragraph *What
  it does not close*. A replay moves the account's session epoch when its token belongs to the current
  one, and that ends every chain of the epoch, saved yet or not. Presented again, the same token belongs
  to an earlier epoch: it is logged, and it ends nothing. So a copy of a rotated token signs its user out
  once, and never after a later cut-off. A token saved after the epoch moved (the successor of a
  rotation that was in flight, or a sign-in that read the account before a password change committed)
  carries the epoch it began under and is refused at its first refresh (event 1113, or 1108 when the
  cut-off's marking saw it). What the amendment on `MapIdentityApi` says of a consumed token presented
  again ("revoking every token of the user") is true of its first presentation in the current epoch.
- **Sign-out everywhere and a password change** move the epoch first and mark the live tokens revoked
  second; the pair a password change answers begins at the new epoch. A sign-out everywhere is event
  1114, written once the move has run, whether or not the caller stays; a password change writes it
  beside 1109 after each commit the database acknowledges: a commit whose acknowledgement was lost
  leaves one pair for the two moves it and its retry made, and a change whose commit was never
  acknowledged stands without either (ADR-0034).
- **What the password-change amendment left open is closed with it**: a refresh or a sign-in in flight
  when a change commits no longer keeps its token, and a copy of a token rotated before the change, when
  it turns up, is logged and no longer revokes the pair the change issued. Access tokens issued before
  the change still work until they expire, except at the endpoints under step-up, which compare the
  token's `session_epoch` with the account's. Its *Step-up* paragraph is what ADR-0034 decides: an
  endpoint filter on `auth/change-password` and `auth/revoke-all`, decided before the handler runs, and
  a pair issued by a password change that records the password alone.

`IRefreshTokenStore.ConsumeAsync` answers the origin of the token it consumed, and the new token is
stored with it: the handler never asks the account for its epoch. Fitness: the facts that pinned the
two gaps, turned round (`AuthSecurityTests.A_rotation_in_flight_when_a_revocation_runs_does_not_outlive_it`,
`AuthSecurityTests.A_token_rotated_before_a_sign_out_everywhere_is_a_replay_that_ends_nothing_afterwards`,
`AuthFlowTests.RevokeAll_ThenATokenRotatedBeforeItIsPresented_IsAReplayThatEndsNothing`,
`AuthFlowTests.ChangePassword_ThenATokenRotatedBeforeItIsPresented_IsAReplayThatEndsNothing`), and
`AuthSecurityTests.A_rotated_token_whose_replay_found_nothing_live_is_a_replay_again_once_its_successor_is_saved`,
which holds the attack that marking rotated tokens revoked would open.

## Amendment (2026-12-12): the second step

The lockout amendment said a successful sign-in resets the counter. For an account with an
authenticator "successful" now means both steps: a correct password no longer clears the count before
the code, and a wrong code or recovery code is a failed sign-in like a wrong password, counted before it
is checked (ADR-0034's amendment on the authenticator). The lockout amendment's "5 failed passwords" is
therefore five failed sign-in attempts, passwords or second-factor attempts, and the problem
`Auth.AccountLockedOut` says "after too many failed sign-in attempts".

Identity's token providers and `SignInManager` stay unregistered: the reason against `MapIdentityApi`
stands, and the second factor does not change it.
