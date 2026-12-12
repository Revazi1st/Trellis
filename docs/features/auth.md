# Feature: Auth

Identity, JWT access tokens, rotating refresh tokens, and permission-based authorization (ADR-0007:
Identity lives in Persistence; the API maps custom endpoints — no `MapIdentityApi`).

## Application (`src/Core/Trellis.Application/Features/Auth/`)

Slices: `Login`, `Register`, `RefreshToken`, `Logout`, `RevokeSessions`, `ChangePassword`,
`Reauthenticate`, `SetUpTwoFactor`, `ConfirmTwoFactor`, `RegenerateRecoveryCodes`, `DisableTwoFactor` —
command + `internal sealed` handler each — and `GetStepUpStatus` and `GetTwoFactorStatus`, queries.
`TokenIssuer` mints the access+refresh pair (shared by login, refresh, password change and
re-authentication) with the origin its caller passes; `StepUpPolicy` beside it decides what a session
satisfies (*Recent authentication (step-up)*). Ports:
`IIdentityService`, `ITokenProvider`, `IRefreshTokenStore` (`Abstractions/`).

## Behavior

- **Access tokens**: HMAC-SHA256 JWTs carrying `sub`, email and one `permission` claim per effective
  permission (union across roles). Short-lived (`Authentication:AccessTokenMinutes`, default 15).
  The signing key is validated at API startup — boot fails if it is missing or under 32 chars.
  `dotnet new` writes a fresh random Development key into each generated project's
  `appsettings.Development.json` (`dev-only-` + 64 hex characters); every other environment
  supplies its own.
  Validation accepts HS256 only (`ValidAlgorithms`): a token naming another algorithm is rejected.
  Each access token also says when, how and under which epoch its chain signed in: `auth_time` (in
  seconds; absent when the chain's sign-in instant is not known), `amr` (always an array: `pwd` for a
  password) and `session_epoch` (ADR-0034). `ICurrentUser.Session` reads them whatever the inbound claim
  map renamed them to (`amr` arrives as `http://schemas.microsoft.com/claims/authnmethodsreferences`),
  and the step-up check below is what reads that.
- **Refresh tokens**: opaque 256-bit values; only their SHA-256 hash is stored (`RefreshTokens`
  table, FK → `AspNetUsers` with cascade delete). **Single-use rotation**: consuming is one atomic
  conditional `UPDATE`, so a concurrent double-spend loses. **The session cut-off** (ADR-0034): every
  account has a session epoch (`AspNetUsers.SessionEpoch`, a counter), and every refresh token carries
  the epoch its chain began under, with the instant and the methods of that sign-in
  (`RefreshTokens.SessionEpoch`, `AuthenticatedAtUtc`, `AuthMethods`). A sign-in writes the epoch it
  read with the password hash; a rotation copies all three from the token it consumed, so a refresh
  makes a session neither newer nor stronger. The consuming `UPDATE` matches only a token whose epoch is
  the account's: moving the epoch ends every chain that began before, whether its newest token was saved
  before the move or after it. A sign-out everywhere, a password change and a detected replay move it,
  in one statement; then the tokens left live below the new epoch are marked revoked, for the record. A
  sign-out everywhere and a replay record their cut-off once the move has run, whether or not the caller
  stays: the marking and the event no longer take the caller's cancellation token. A database fault
  between the move and the event leaves the cut-off in force with the request's 500 as its only trace.
  A password change records its cut-off after each commit the database acknowledges (*Security
  events*, below). **Replay detection**: presenting a token that was
  already *consumed* (rotated) is the stolen-token signal, security event 1107, every time it is
  presented, until the retention sweep removes its row. The first presentation in the current epoch
  moves the epoch, which ends every session of the user (OAuth security BCP), a refresh in flight
  included; presented again, or after any later cut-off, it belongs to an earlier epoch: it is logged
  and ends nothing, so a copy of a rotated token signs its user out once. **Revoked is not consumed**: a
  logout and a cut-off mark a token `RevokedAtUtc`, a marker of its own, so a revoked token presented
  again is refused, written as event 1108, and ends nothing. A row carries one of the two markers at
  most, and no path marks a rotated token revoked: the owner's copy of a token rotated by someone else
  is what exposes a stolen chain, and whoever stole it must not be able to turn that copy into a plain
  refusal. A newly minted token is saved by the login/refresh command's unit of work — the store never
  commits on its own — so a command that fails after minting leaves no orphan row. Every refresh
  failure before minting answers the same 401 `Auth.InvalidRefreshToken`, a user deleted since
  included, so the answer never says which (`MapOnFailure` ahead of the issuing step in
  `RefreshTokenCommandHandler`). What a presented token does besides:

| The presented token is | What happens | Logged |
| --- | --- | --- |
| live, of the account's epoch | consumed; a new pair with the token's origin | nothing |
| consumed (rotated before), of the account's epoch | the epoch moves; every live token of the user is marked revoked | 1107, Warning, `EndedSessions` true |
| consumed, of an earlier epoch | the epoch stays; a token of an earlier epoch still unmarked (a successor saved late) is marked revoked | 1107, Warning, `EndedSessions` false |
| revoked | nothing | 1108, Information |
| unmarked and unexpired, of an earlier epoch (the successor of a rotation in flight when the epoch moved, or a sign-in saved after it) | nothing | 1113, Warning |
| expired and unmarked, or unknown | nothing | nothing |

- **Account lockout**: 5 failed sign-in attempts, wrong passwords or second-factor attempts, lock the
  account for 15 minutes (`Auth.AccountLockedOut` → 403). A successful sign-in resets the counter (for an
  account with an authenticator, its second step does, never the password alone: *Two-factor sign-in*),
  and so does a re-authentication (on such an account, by its code or recovery code) and a password
  change on an account without an authenticator; a wrong password at either counts like a failed sign-in
  (*Password change*, *Recent authentication (step-up)*). This is per-account
  defense; the `auth` rate-limit policy (10/min per user/IP) is the per-source layer.
  Login answers 401 `Auth.InvalidCredentials` for an unknown e-mail and a wrong password alike,
  spending the same password-hash work on both (`DummyPasswordHash`), so neither the answer nor
  its timing tells them apart. A locked account answers 403 `Auth.AccountLockedOut` whatever
  password is supplied (lockout is checked first, so a 403 never confirms a password); that it
  confirms the account exists is an accepted risk (docs/threat-model.md). An e-mail Identity's lookup
  cannot normalise (one holding U+FFFE, which .NET's Unicode normalisation refuses) is an unknown
  account too, with the same answer, hash work and 1102 event, never a 500: `IdentityService` asks the
  lookup's normaliser first.
- **Registration** is governed by `Registration:Mode` (`RegistrationOptions`, validated at boot):
  `Closed` — the default, and the value in `appsettings.json` — answers 403
  `Auth.RegistrationClosed` and creates nothing; `Open` lets anyone create a Member account.
  `appsettings.Development.json` sets `Open`; anywhere else, opt in with `Registration__Mode=Open`
  only once anyone on the network may read what a Member can. `RegisterCommandHandler` is the one
  place an account is created, so everything that comes with one sits behind this check.
- **Input limits**: validators reject a missing e-mail, password or refresh token, an e-mail over
  254 characters (`EmailAddress.MaxLength`, which also fits Identity's 256-character columns, so an
  accepted address can always be stored), a password over 128 (login, registration and both passwords
  of a change alike), a new password under 8 and a refresh token over 512 (issued tokens are 43) with
  400, before Identity, the password hasher or the token hash run.
- **Security events** (`SecurityEventLog`, `[LoggerMessage]`, written by `IdentityService` and `RefreshTokenStore`): 1101
  `LoginFailed` (Information, user id), 1102 `LoginFailedUnknownAccount` (Information, masked
  e-mail such as `j***@example.com`, every line ending and every other control character in it a space:
  sign-in checks no e-mail format, so a line break typed into the address stays on the 1102 line instead of
  starting a forged one, and an escape sequence never reaches a terminal), 1103 `AccountLockedOut` (Warning,
  user id — the counter just tripped), 1104 `LoginRejectedLockedOut` (Information, user id), 1105
  `FailedSignInNotCounted` and 1106 `FailedSignInCountNotReset` (Warning, user id and Identity error
  codes — the lockout counter's writes report failure as an `IdentityResult`, never discarded). 1107
  `RefreshTokenReplayDetected` (Warning, user id, how many outstanding tokens the replay marked revoked,
  and `EndedSessions`: true when it moved the epoch and so ended every session of the user, false when an
  earlier cut-off had ended them already; a count of 0 with true still ended a chain whose next token was
  not saved yet, and the same token presented again is a 1107 again; a rotated token comes back when it
  was stolen, when a client lost the answer to its refresh and retried, or when the server retried a
  consume whose acknowledgement the connection lost, which signs the user out everywhere), 1108
  `RevokedRefreshTokenPresented` (Information, user id: a token its owner gave up, or one a cut-off
  marked, was presented, which a browser signed out elsewhere does in normal use), 1113
  `RefreshTokenOfAnEndedSessionPresented` (Warning, user id: an unmarked token of an earlier epoch was
  presented, which a client holds only after a race with a cut-off (saved after the cut-off marked the
  others), after a fault between the move of a sign-out everywhere or a replay and its marking, when an
  instance of a version before the session cut-off stored it while both versions ran, or after an
  operator moved the epoch by hand) and 1114 `SessionsEnded` (Information, user id, the new epoch and
  how many tokens were marked revoked: a cut-off made on purpose, by a sign-out everywhere, a password
  change or a second factor added or removed). Two-factor sign-in writes 1115 `SecondFactorFailed`
  (Warning, user id and whether the proof was checked; message "Second factor failed for user {UserId}
  (checked: {Checked})"), which reads two ways: "checked: True" is a wrong code or recovery code after a
  correct password, so whoever typed it has the password; "checked: False" is an attempt refused
  unchecked because another attempt on the account was being counted at that instant, a burst, which is
  an attack or a client that sends twice. Then 1116 `RecoveryCodeRedeemed` (Information, user id and how
  many codes are left), 1117 `TwoFactorEnabled`, 1118 `TwoFactorDisabled` and 1119
  `RecoveryCodesRegenerated` (Information, user id), and 1120 `TwoFactorCodeReplayed` (Warning, user id:
  a correct code for a step already accepted, so someone saw a code). After a statement the database ran but whose acknowledgement was lost, which the server then
  sends again, 1107's flag and the counts of 1107 and 1114 can understate: false, or a count of 0, for a
  presentation or a cut-off that did end and mark sessions. A password change writes 1109
  `PasswordChanged` (Information, user id and how many refresh tokens it revoked) and 1114 after
  each commit of its transaction the database acknowledges, so a change that rolls back writes neither.
  When a commit's acknowledgement is lost, the retried attempt moves the epoch again and writes one pair
  for both moves, with the last epoch and only what it marked; a change whose commit was never
  acknowledged (the caller went away before the retry, or the retries ran out) stands without 1109 or
  1114. An attempt
  retried after its commit was acknowledged moves the epoch again and writes both again, with what the
  retry revoked, so two pairs of lines can be one change. It also writes 1110
  `PasswordChangeWrongCurrentPassword` (Information, user id: a wrong current password), 1111
  `PasswordChangeRejectedLockedOut` (Information, user id) and 1112 `PasswordChangeNotSaved` (Warning,
  user id and Identity's error codes: Identity refused the update, the 500 below), and 1103, 1105 and
  1106 when its wrong passwords lock the account or the count cannot be written.
  Never a password, current or new, never the e-mail as typed, never a token, a code, a recovery code or
  an authenticator key.
- **The caller on every signal**: right after authentication, `UserTelemetryMiddleware` (Api.Common)
  puts the signed-in caller's user id in the log scope (`CallerUserId`; not `UserId`, which the security
  events above use for the account an event is about) and on the request span (`enduser.id`), so the
  outcome line of a rejected command names the account, and so does the request span of a 403 from a
  missing permission, which writes no log line at the shipped levels (ASP.NET Core logs the failure at
  Information under `Microsoft.AspNetCore`, held at Warning outside Development). The id only, never the
  e-mail; a request without a valid access token (a sign-in, a registration) carries neither.
  `docs/deployment.md` lists both in its *Telemetry reference*.
- **Logout** revokes the presented refresh token (idempotent, anonymous — possession of the token is
  the authorization; the token is marked revoked, not consumed, so it never trips replay detection, when
  it is revoked or when it turns up later; a token already rotated is left as it is, a replay still, so
  whoever holds one copy of it cannot log it out to keep the other copy from exposing the chain it was
  rotated into). **Revoke-all** signs the caller out everywhere, the session that asks included: it
  answers 204 and issues nothing. It moves the account's epoch, which ends every chain that began
  before, a refresh in flight included, then marks the live tokens revoked (event 1114). A token rotated
  before it, turning up later, is a 1107 that ends nothing. It asks for a recent sign-in (*Recent
  authentication (step-up)*, below), and the access tokens issued before it work until they expire,
  except at the endpoints under step-up.
- **Password change** (`POST /auth/change-password`): a signed-in user sends the current and the new
  password and gets a new token pair. The current password is verified as at sign-in: a locked account
  answers 403 `Auth.AccountLockedOut` whatever is supplied, a wrong one answers 400
  `Auth.CurrentPasswordIncorrect` on `currentPassword` and counts toward lockout (the fifth locks the
  account), a right one resets the count on an account without an authenticator; on one with an
  authenticator it gives nothing back, a changed password included: only a second factor does. A new password that breaks one of Identity's password rules
  answers 400 `Auth.PasswordRejected` on `newPassword` with one fixed sentence per rule, the sentences a
  registration answers ("The new password cannot be used." for a rule a project's own password validator
  adds); the current password is checked first, so the rules are told only to someone who knows it. On
  success the new hash, a new security stamp and the cut-off (the account's epoch moved, then every live
  refresh token of the user marked revoked) commit in one transaction
  (`IdentityService.ChangePasswordAsync`), and then the new pair is issued at the new epoch, as a sign-in
  by password: the caller stays signed in, and every other session ends at its next refresh with 401
  `Auth.InvalidRefreshToken`, a refresh or a sign-in with the old password in flight at that instant
  included (its token carries the old epoch: event 1113 when it is presented, or 1108 when the
  cut-off's marking saw it). A copy of a token rotated before the change, turning up, is a 1107 that
  ends nothing: the pair the change issued goes on.
  **Access tokens issued before the change stay valid until they expire** (`AccessTokenMinutes`, 15 by
  default), except at the endpoints under step-up, which compare the token's `session_epoch` with the
  account's; nothing else checks an access token against a store. The endpoint is under step-up itself,
  asking for a recent sign-in with the second factor of an account that has one and nothing more of one
  that has none, since
  the request carries the current password (*Recent authentication (step-up)*). Nobody is e-mailed. An
  account row that changed under the request (a sign-in counting a failure at the same moment) answers
  409 `Concurrency.Conflict` and changes nothing; Identity refusing the update for any other reason is
  500 `Auth.PasswordChangeFailed`, its error codes in event 1112. A commit whose acknowledgement the
  connection loses is not taken for a wrong password: only after an earlier attempt reached its commit,
  a retry of the execution strategy whose current password no longer matches and whose new password is
  the one in force counts nothing, moves the epoch again and returns a pair issued at the epoch that
  last move answered (a token stored between the two commits is ended too); a retry after a fault before
  any commit is answered as a first attempt is.
- **Tenant (multi-tenancy toggle)**: every user has exactly one `TenantId` (`AspNetUsers`, required,
  indexed), minted into the access token as the `tenant` claim (`ITenantContext.ClaimType`); the API
  trusts only that claim — no header — and rejects a token without it (401, `invalid_token`).
  Self-registration provisions a fresh tenant (a GUID) for the registrant, where `Registration:Mode`
  allows registration at all; the seeded admin and the Development demo data belong to
  `Seed:TenantId` (`default`). ADR-0022.
- **Seeding**: the MigrationService seeds roles/permissions always, the admin user always, and demo
  invoices only in Development. The local-dev admin is `admin@example.com` / `Admin123!`
  (`Seed__AdminEmail` / `Seed__AdminPassword`; with multi-tenancy, `Seed__TenantId` names the
  admin's — and the demo data's — tenant, default `default`). Outside Development it refuses to
  seed the well-known default admin password — set `Seed__AdminPassword`. The `Seed` section is
  validated at boot, and every Identity call in the seed (`IdentitySeed`, in Persistence) is
  checked: a password Identity rejects fails the run (exit 1) with every Identity error named. A
  rerun converges — missing roles and permission claims are added, an admin without its role gets
  it back, an existing admin's password is left alone.
- **Registration is one transaction**: the account and its Member role are created together inside
  the execution strategy's transaction. If the role cannot be assigned the account is rolled back —
  a reported failure answers 500 `Auth.RegistrationFailed`, nothing is created, and the e-mail can
  register again (no role-less account that signs in with no permissions). Two registrations of one
  e-mail racing each other are decided by the unique user-name index: the loser gets the same 409
  `Auth.EmailAlreadyInUse` as a sequential duplicate (ADR-0018, amendment of 2026-10-11). A password or
  e-mail Identity refuses answers 400 `Auth.RegistrationRejected` with one fixed sentence per Identity
  error code — never Identity's own text, which repeats the e-mail. So does an e-mail its lookup cannot
  normalise, refused before the lookup with the sentence an e-mail Identity refuses gets
  (`RegistrationErrors.EmailRejected`).

### Two-factor sign-in

An account can add an authenticator app as a second factor (TOTP, RFC 6238: six digits, 30 seconds),
with ten recovery codes for a lost phone (ADR-0034, its amendment on the authenticator). Sign-in is the
same request sent twice (`LoginRequest`'s `twoFactorCode` or `recoveryCode`); nothing half-signed-in is
kept between the two:

| The account has an authenticator, and the request carries | `auth/login` (anonymous) | `auth/reauthenticate` (signed in) |
|---|---|---|
| a correct password, no second factor | 401 `Auth.SecondFactorRequired` | 400 `Auth.TwoFactorCodeRequired` at `twoFactorCode` |
| a correct password, a wrong or replayed code or recovery code | 401 `Auth.SecondFactorIncorrect` (counted) | 400 `Auth.TwoFactorCodeIncorrect` at the member sent (counted) |
| a correct password and a correct second factor | 200, the pair | 200, the pair |
| both members | 400 from the validator, each naming the other | the same |
| a wrong password, whatever else | 401 `Auth.InvalidCredentials`, counted | 400 `Auth.CurrentPasswordIncorrect` at `password`, counted |

An account without an authenticator ignores both members.

- **The count.** An attempt at the second step is counted toward the lockout before its code or recovery
  code is checked, and checked only if the count was saved, so attempts sent at the same instant buy one
  check between them (the others are event 1115 with "checked: False"). A correct second factor gives the
  count back, and a correct password alone never does while the factor is pending. The fifth attempt is
  checked too, and a right code there signs in.
- **A code.** A code is good for its 30-second step and one either side, read from the host's
  `TimeProvider`. Each step is accepted once, through one conditional statement on the authenticator's
  last accepted step, so a code seen and sent again is refused, counted and written as event 1120. Of
  codes sent at the same instant, those that lose the race to count the attempt are not checked at all:
  each is refused as a wrong code, adds no strike and is written as event 1115 (`checked: False`); one
  that was counted and lost only the step to another is a replay, 1120.
- **Recovery codes.** Turning the authenticator on answers ten recovery codes, five groups of five
  characters (117 bits), shown once and stored only as SHA-256 hashes. Each works once, in place of a code
  from the app, at sign-in or at re-authentication; event 1116 says how many are left. A new set
  (`two-factor/recovery-codes`, with the password) replaces every code left, and switching the factor off
  removes them.
- **Turning it on and off.** `two-factor/setup` answers a key (base32, shown in groups of four) and an
  `otpauth:` address an authenticator app opens; the key is pending until `two-factor/confirm` sends a
  code from the app and the account's password. A wrong code there is 400 `Auth.TwoFactorCodeIncorrect`
  at `code`, not counted (the key is not a factor yet); a wrong password is 400
  `Auth.CurrentPasswordIncorrect` at `password`, counted. A confirmation moves the session cut-off: every
  other session ends and the answer carries a new pair with the ten codes. `two-factor/disable` answers 204
  and ends every session, the caller's included; the user signs in again with the password alone. The
  key is stored encrypted under `Authentication:SecondFactor:ProtectionKeys` (AES-256-GCM, bound to its
  user; `docs/deployment.md`) and is never answered again once confirmed. A confirmation, a new set of codes or a switch-off
  whose account changed after its password was checked (a password change, an operator's reset) answers 409
  `Concurrency.Conflict`, also when the server retries it after a fault at its commit; if an earlier commit
  of that request had already stood, what it did stands (the factor on, the codes replaced or the factor off),
  and a new set of codes needs the new password.
- **Requiring a second factor for a role** (`Authentication:SecondFactor:RequiredForRoles`, empty by
  default). For a user of a listed role, a session that did not sign in with a second factor is minted
  with no permission and the claim `second_factor_required`, at sign-in and at every refresh. Such a user
  can reach their own account and nothing else: the step-up status, re-authentication, the password
  change, sign-out everywhere and the five two-factor endpoints; every endpoint with a permission answers
  403. Enrolling answers a pair with both proofs, and the permissions are back. The rule keeps a session
  without a factor from working, not from binding one: until such a user has enrolled, the password alone
  enrols. To require it of administrators, set `Authentication__SecondFactor__RequiredForRoles__0=Administrator`;
  the seeded administrator then enrols at its first sign-in. A role that is not in `Roles.Permissions`
  (names are case-sensitive) stops the API at boot.
- **A lost authenticator with no code left** is reset by an operator (`docs/deployment.md`, *Resetting a
  user's second factor*): nothing here proves who is asking.

### Recent authentication (step-up)

A change to the account's credentials or sessions asks for more than a valid token: a recent sign-in,
with the second factor on an account that has one; where the request already carries the password (the
password change), it asks for this only on an account that has a second factor.
Recent is `Authentication:StepUpMinutes` (10; 1 to 1440), counted from the sign-in the session began
with: a refresh does not renew it. An account that has a second factor must have signed in with it
(Identity's `TwoFactorEnabled`, which confirming an authenticator sets: *Two-factor sign-in*).

| Endpoint | Asks for |
| --- | --- |
| `POST /auth/revoke-all` | a recent sign-in |
| `POST /auth/change-password` | nothing more on an account without a second factor (the request carries the current password); a recent sign-in with the factor on an account that has one |
| `POST /auth/two-factor/setup` | a recent sign-in |
| `POST /auth/two-factor/confirm` | a recent sign-in (the request also carries the password) |
| `POST /auth/two-factor/recovery-codes` | a recent sign-in, with the factor (the request also carries the password) |
| `POST /auth/two-factor/disable` | a recent sign-in, with the factor |
| `GET /auth/step-up` | nothing more |

Each of them refuses an access token issued before the account's last cut-off (its `session_epoch` is
not the account's, or it carries none): 401 `Auth.Unauthenticated` with `WWW-Authenticate: Bearer error="invalid_token"`,
as a rejected token gets. A request that falls short of the table is answered 401
`Auth.StepUpRequired` with
`WWW-Authenticate: Bearer error="insufficient_user_authentication", error_description="A more recent sign-in is required", max_age="600"`
(RFC 9470; the description is "A sign-in with a second factor is required" when the factor is what is
missing, and `max_age` is the window in seconds). The check is an endpoint filter: it reads the
account once per call (its epoch and whether it has a second factor), and it runs after
authentication, authorization and the rate limiter and before the handler, so a stale sign-in costs no
lockout strike. A refresh would not help, since the instant is inherited: the client sends the password
again to `POST /auth/reauthenticate` and uses the pair it gets, a new session signed in now.
Re-authentication verifies the password as sign-in does, for the caller's own account (and, on an account
with an authenticator, the code or recovery code beside it, *Two-factor sign-in*): a locked account
is 403 `Auth.AccountLockedOut`, a wrong password counts toward lockout and is 400
`Auth.CurrentPasswordIncorrect` at the field `password` (the bearer was valid, so not a 401), a right
one resets the count, and events 1101, 1103 and 1104 are written as at sign-in. It takes the `auth` rate
limit, per user; it is not under step-up and does not compare the token's epoch, since a password is a
full proof; and it does not end the session the caller held: a client that replaces that session sends
its refresh token to `POST /auth/logout`. `GET /auth/step-up` answers what the caller's session
satisfies (`recentSignIn`, `secondFactorIfEnrolled`), the window in seconds (`maxAgeSeconds`) and the
ways the account can step up (`factors`: `["password"]`, or `["totp"]` for an account with an
authenticator, meaning the password and a code), so a client can ask before it shows a form
rather than read the access token itself; it and the filter decide through the same `StepUpPolicy`. The
access token carries what the check reads: `auth_time`, `amr` (`pwd` for a password; RFC 8176's `otp`,
`swk` and `mfa` are mapped too, for a second factor) and `session_epoch`.

The pair a password change answers is a sign-in by password: it does not satisfy a request for a
second factor.

To put another endpoint under it: `.RequireStepUp()` after its authorization
(`.RequireStepUp(StepUpRequirement.SecondFactorIfEnrolled)` when its request carries the password), and
a row in `EndpointMetadataTests.StepUpEndpoints`, which `Step_up_endpoints_are_exactly_the_table` holds
to the routing table both ways. `GET /auth/step-up` carries the filter's first check alone
(`.RequireCurrentSession()`), and is a row of that table too.

An access token issued before the account ended its sessions is refused by these endpoints, and by
these alone; everywhere else it works until it expires. A project that needs every request checked
reads the account's epoch in `OnTokenValidated` (`AuthenticationExtensions`) and compares it with the
`session_epoch` claim: one query per request.

## API (`src/Presentation/Api/Trellis.Api/Features/Auth/`)

| Method | Route | Auth |
|---|---|---|
| POST | `/api/v1/auth/register` | anonymous, `auth` rate limit, `Registration:Mode` |
| POST | `/api/v1/auth/login` | anonymous, `auth` rate limit |
| POST | `/api/v1/auth/refresh` | anonymous, global rate limit |
| POST | `/api/v1/auth/logout` | anonymous, global rate limit |
| POST | `/api/v1/auth/revoke-all` | authenticated, step-up: a recent sign-in |
| POST | `/api/v1/auth/change-password` | authenticated, `auth` rate limit (per user), step-up: a recent sign-in with the second factor, on an account that has one |
| POST | `/api/v1/auth/reauthenticate` | authenticated, `auth` rate limit (per user) |
| GET | `/api/v1/auth/step-up` | authenticated, a token of the account's current epoch |
| GET | `/api/v1/auth/two-factor` | authenticated |
| POST | `/api/v1/auth/two-factor/setup` | authenticated, step-up |
| POST | `/api/v1/auth/two-factor/confirm` | authenticated, `auth` rate limit (per user), step-up; body `code` and `password` |
| POST | `/api/v1/auth/two-factor/recovery-codes` | authenticated, `auth` rate limit (per user), step-up; body `password` |
| POST | `/api/v1/auth/two-factor/disable` | authenticated, step-up |

The strict `auth` policy guards the endpoints that take a guessable credential (register, login, the
current password of change-password, the password of reauthenticate, and the code and password of
two-factor confirm and recovery-codes, where the caller is signed in and the limit is therefore per user); refresh and logout take an unguessable token and sit under the
global per-client limiter only, so a shared source such as the Blazor Server host never turns silent
refreshes into 429s (ADR-0021). Every other endpoint on the versioned group requires authentication by
default; these four are the whole anonymous allowlist (`EndpointMetadataTests`). Each remaining
endpoint but the nine of `EndpointMetadataTests.AuthenticatedOnly` (`revoke-all`, `change-password`,
`reauthenticate`, `step-up` and the five two-factor endpoints, which act on the caller's own account)
requires exactly one
permission, pinned row by row in `EndpointMetadataTests.ExpectedPermissions` (a write declared with
`invoices:read` fails the build), and proved on the wire with clients that
`ApiFactory.CreateClientWithPermissions(...)` mints through the host's own `ITokenProvider`: the one
permission gets the endpoint's own answer, every other permission a 403. In the OpenAPI document each
operation's `operationId` is its endpoint class (`Register`, `Login`, `Refresh`, `Logout`,
`RevokeSessions`, `ChangePassword`, `Reauthenticate`, `GetStepUpStatus`, `GetTwoFactorStatus`,
`SetUpTwoFactor`, `ConfirmTwoFactor`, `RegenerateRecoveryCodes`, `DisableTwoFactor`), the 400/429/500 problem
responses (401/403 on the four signed-in operations) are declared by shape, and the Result statuses an
anonymous operation's shape cannot imply are declared on the endpoint with a bare `.Produces(status)`:
login 401/403, register 403/409, refresh 401 — each with the `ProblemResponse` body (ADR-0025,
`OpenApiDocumentTests.Anonymous_auth_operations_declare_their_result_statuses`). `change-password`
declares its 409 the same way, since it has no route id to imply one.

Contracts in `Api.Contracts/Auth/AuthContracts.cs`. Errors flow as RFC 9457 problem details whose
`code` is the identifier below (ADR-0024): `Auth.InvalidCredentials` 401, `Auth.AccountLockedOut` 403,
`Auth.InvalidRefreshToken` 401, `Auth.EmailAlreadyInUse` 409, `Auth.RegistrationClosed` 403,
`Auth.RegistrationRejected` 400, `Auth.RegistrationFailed` 500, `Auth.CurrentPasswordIncorrect` 400,
`Auth.PasswordRejected` 400, `Auth.PasswordChangeFailed` 500, `Auth.StepUpRequired` 401 (with RFC
9470's challenge, *Recent authentication (step-up)*), `Auth.SecondFactorRequired` and
`Auth.SecondFactorIncorrect` 401, `Auth.TwoFactorCodeRequired` and `Auth.TwoFactorCodeIncorrect` 400 at a
field, `Auth.TwoFactorAlreadyEnabled`, `Auth.TwoFactorNotSetUp` and `Auth.TwoFactorNotEnabled` 409,
`Auth.SecondFactorUnreadable` 500 (*Two-factor sign-in*), and 400
`Validation.General` with `errors[]` (`{field, code, description}`, e.g. `email` / `Validation.NotEmpty`)
for input that fails a validator. The host's own rejections use the same vocabulary:
`Auth.Unauthenticated` (the bearer challenge, 401), `Auth.Forbidden` (403), `RateLimit.Exceeded` (429).

## Protecting an endpoint

Every endpoint on the versioned group already requires a signed-in caller; what you add says who else is
let through. `reports:read` below is a placeholder for a permission of yours: a constant in
`Permissions`, listed in `Permissions.All` and granted to a role in `Roles.Permissions` (the seeding and
the test hosts read that map), with its row in `EndpointMetadataTests.ExpectedPermissions`.

1. **One permission, the default.** `.RequirePermission(Permissions.Reports.Read)` admits a caller whose
   token carries `reports:read`. No token, or one that fails validation: **401** `Auth.Unauthenticated`
   with `WWW-Authenticate: Bearer` (`error="invalid_token"` when a token was presented). A valid token
   without the permission: **403** `Auth.Forbidden`.
2. **Signed in is the whole requirement**, for an action on the caller's own account that changes no
   credential and no session (`reauthenticate`): no permission call, and a row in
   `EndpointMetadataTests.AuthenticatedOnly`, because the test otherwise reads a missing
   `RequirePermission` as a mistake. Rejected: the same 401.
3. **Signed in recently**, for an action that changes the caller's own credentials, factors or sessions
   (`revoke-all`, `change-password`): the row in `AuthenticatedOnly` as above, plus `.RequireStepUp()`
   and a row in `EndpointMetadataTests.StepUpEndpoints`; an endpoint whose request already carries the
   password asks with `StepUpRequirement.SecondFactorIfEnrolled`. Rejected: **401**
   `Auth.StepUpRequired` with RFC 9470's challenge, or **401** `Auth.Unauthenticated` with
   `error="invalid_token"` for an access token from before the account's cut-off (*Recent
   authentication (step-up)*).
4. **Anonymous**, for an endpoint that must work without a token: `.AllowAnonymous()` and a row in
   `EndpointMetadataTests.AnonymousAllowlist`, reviewed together. Nobody is refused by authorization; an
   endpoint that takes a guessable credential adds
   `.RequireRateLimiting(ApiHardeningExtensions.AuthRateLimitPolicy)`, and a source past its ten
   attempts a minute gets **429** `RateLimit.Exceeded` with `Retry-After`.
5. **A permission plus a further condition** (office hours, a claim from another system): register a
   named policy in the API host
   (`builder.Services.AddAuthorizationBuilder().AddPolicy("ReportsDuringOfficeHours", …)`) and stack it
   beside the permission, `.RequirePermission(Permissions.Reports.Read).RequireAuthorization("ReportsDuringOfficeHours")`.
   Both must pass; a caller who fails either gets **403** `Auth.Forbidden`. A named policy never stands in
   for the permission: `EndpointMetadataTests` wants exactly one catalogued permission per endpoint, and a
   name outside `Permissions.All` is an ordinary policy, not a permission any role is granted.
6. **This record, not only this kind of record.** A permission says what a caller may do to reports, not
   to which report; a per-record rule is the recipe below, and a caller who fails it gets **404**, the
   same answer as for a record that does not exist.

### Ownership: a record only its owner may see

Permissions are per endpoint; a rule per record (the owner, a team) is the feature's own, and it is
what OWASP lists first among API risks when it is missing.

- **The owner is a domain fact.** The aggregate stores an `OwnerId`, the `ICurrentUser.UserId` the
  handler passes to `Create`. Never authorize on the audit `CreatedBy`: it is bookkeeping text stamped by
  Persistence (`AuditingInterceptor`), the acting user's id for a signed-in caller but a name for one
  without an id (`system` for the migration job), and the domain never sees it.
- **Enforce it where rows are found.** A specification (`ReportSpecs.OwnedBy(ownerId, id)`) or the
  repository's load filters by owner, so a non-owner's read and write both find nothing and answer the
  aggregate's own `NotFound`, exactly as the `"SoftDeleted"` filter hides a deleted invoice. Answer 403 instead
  only where the record's existence is not itself sensitive.
- **Mind the read cache.** The cache-aside endpoint (`GetInvoice` is the model) answers a hit without
  running the handler, so an owner check inside the handler never runs on a hit. An owner-scoped read
  puts the owner in its `CacheKeys` key (and its writes evict that key) or is not cached at all.
- **Seeing everything is its own endpoint**, with its own permission and an unscoped specification, not a
  flag on the owner-scoped one.
- **Test it with two users.** Two clients from `ApiFactory.CreateClientWithPermissions(...)` are two
  users: the second reads and writes the first's record and gets 404, before and after the record is
  cached.

Invoices are deliberately not owner-scoped: an invoice belongs to the business, every Member may read it,
and the reference slice keeps it that way.

## Adding an external identity provider

The API signs and checks its own tokens (ADR-0007). Putting an OpenID Connect provider (Entra ID,
Keycloak, Auth0) in front of it, beside the local sign-in or instead of it, is not one more
`AddJwtBearer`; a second bearer scheme breaks in these places, so go through them all:

- **Pick the scheme by issuer.** The permission policies name no authentication scheme
  (`PermissionPolicyProvider` builds them from `RequireAuthenticatedUser` and the permission alone), so
  they authenticate with the default scheme. Register the provider's scheme
  (`AddJwtBearer("External", …)` with its `Authority` and `Audience`) and make the default a policy scheme
  (`AddPolicyScheme`) whose `ForwardDefaultSelector` reads the token's `iss` and forwards to the local
  `JwtBearerDefaults.AuthenticationScheme` or to `External`.
- **Give every scheme the same events.** `AddApiAuthentication` wires the problem-details challenge
  (`OnChallenge`, which also writes `WWW-Authenticate`) and the forbidden body (`OnForbidden`) on the
  local scheme only; without them the external scheme's rejections reach clients as the status-code
  pages' generic `Http.Unauthorized` and `Http.Forbidden` problems, not `Auth.Unauthenticated` and
  `Auth.Forbidden`.
<!--#if (UseMultitenancy) -->
- **Keep the tenant check on the new scheme.** With multi-tenancy the local scheme's `OnTokenValidated`
  fails a token without a `tenant` claim (ADR-0022); the external scheme needs it too, or such a token
  reads system-scoped rows instead of being refused.
<!--#endif -->
- **Do not carry the HS256 pin over.** `ValidAlgorithms = [SecurityAlgorithms.HmacSha256]` describes the
  tokens this API mints. The external scheme validates against the provider's published keys with
  `ValidAlgorithms` set to its asymmetric algorithm (RS256, ES256), never a symmetric one.
- **Translate the provider's claims into this API's.** Turn off `MapInboundClaims` on that scheme and add
  an `IClaimsTransformation` that finds the local user for the token's `iss` and `sub` and adds a
  `ClaimTypes.NameIdentifier` holding that user's `Guid`, plus one `permission` claim per permission
  (from the provider's roles or the local user's). `CurrentUser` reads `NameIdentifier` as a `Guid`; a
  provider's `sub` is rarely one, and without the mapping `ICurrentUser.UserId` is null for every external
  caller, which breaks ownership, puts them all in the idempotency filter's single `anonymous`
  partition, stamps the audit columns with the token's name claim (nothing, without one) instead of a
  user id, and leaves their log lines and request spans without `CallerUserId` and `enduser.id`.
- **Leave out what the provider owns.** Registration, the lockout and refresh tokens belong to the local
  sign-in; an external user gets none of them.
<!--#if (IncludeUI) -->
- **UI.Web needs a sign-in of its own.** The Blazor pages post a password to `/auth/login`; an external
  user signs in through an OpenID Connect authorization-code flow, whose handler is a new package: ask
  first. The web host already keeps a session for the browser (*UI*, below), which is where such a flow
  hands over what it obtained: its callback is an HTTP request, so it starts the session the way
  `POST /session/start` does (`Authentication/SessionEndpoints.cs`), not through
  `ISessionHost.StartSessionAsync`, which needs a circuit.
<!--#endif -->
- **Test the scheme without the provider**: sign an RS256 token with a key the test generates, point the
  external scheme's issuer and signing key at it, and assert a permission policy's 200 and 403 and the
  401 problem body.

## UI

`Login.razor` signs in and `Register.razor` creates a Member account via `IAuthApiClient`;
`TokenAuthenticationStateProvider` (UI.Common) checks `exp` and transparently rotates through
`/auth/refresh` (30 s before expiry) so the session outlives the access token. Only a 401 from refresh
ends the session; a 429, a 5xx or an unreachable API keeps the stored pair, holds off the next attempt
for 5 s and keeps the user signed in (ADR-0021).

**Where the session lives.** In the web host: not in the browser, and not in the circuit. After a
successful `/auth/login` the page hands the pair to `ISessionHost.StartSessionAsync`. UI.Web parks it
under a ticket that works once and for a minute, and posts a hidden form of its shell
(`Authentication/SessionForm.razor`, with an antiforgery token) to `POST /session/start`, which starts
the session under a new random id, writes the session cookie (`web-session`: that id, protected;
`HttpOnly`, `SameSite=Lax`, and `Secure` everywhere but on a Development host reached over plain HTTP)
and redirects to the page the user wanted. The pages also set the framework's antiforgery cookie
(`.AspNetCore.Antiforgery.*`: `HttpOnly`, `SameSite=Strict`, `Secure` over HTTPS), which that form post
needs. A refused start (no valid antiforgery token, a body that is not a form it can read, or a ticket
that is unknown, used or older than a minute) returns the browser to the sign-in page and says nothing;
event 1403 is its trace. A sign-in whose form the browser never loads (a connection that dropped after
the API's answer) ends at the circuit's call timeout, a minute by default, in the layout's error panel,
whose Retry gives a fresh sign-in form. The web UI needs cookies: a browser that refuses them returns to sign-in after
every attempt. Once the session has started, every page load, tab and circuit of that browser finds it
through the cookie (`SessionAuthenticationStateProvider`, `SessionTokenStore`), so a reload keeps the
user signed in. A page asked for with a live session is rendered by its circuit, not into the HTTP
response. Every circuit of a session shares one pair and rotates it through one lock
(`ITokenStore.LockAsync`): a refresh token is single-use, and the API answers a second presentation by
revoking every token of the user. A rotation and a sign-out act on the session whose lock they entered,
also when the circuit reconnects under another cookie (or none) meanwhile. A session ends after 7 days
without use or 30 days in all (`Session:IdleTimeoutHours`, `Session:AbsoluteLifetimeDays`), and with the
web host's process, since it is kept in memory (with the UI: `docs/deployment.md`, *The web session*).

Signing out (`ISessionHost.EndSessionAsync`) ends the session for every open tab at once, then revokes
the refresh token with `POST /auth/logout` (`IAuthApiClient.LogoutAsync`, best-effort: if the API cannot
be reached the token simply expires), then loads the sign-in page, which deletes the cookie. Closing a
tab ends nothing. An open protected page reacts to the session ending (a sign-out in any tab, a sign-in
in the same browser, a rejected refresh, an expiry) by going to `login?returnUrl=<the page>`, and the
sign-in returns there afterwards. Only a plain relative path inside the app is honoured
(`LoginRedirect`), at the page and again at the endpoint, so neither the query string nor the form is an
open redirect. A sign-in always starts a new session and ends the one the browser held (`Replaced`),
revoking its refresh token, so a tab still open on the old session goes to sign-in. That tab is signed in
again by its next page load, which sends the new cookie; the sign-in page does not send a signed-in user
on, so after a reload follow a link. Signing in there a second time starts another session and sends the
first tab to sign-in. The web host answers no request that names another origin, the circuit's WebSocket
included (`UseSameOrigin`).

`ChangePassword.razor` (`/account/password`, through "Account" in the top bar and the account's summary) changes the signed-in user's
password through `IAccountApiClient`, which carries the bearer and, because its answer is a token pair,
no `Idempotency-Key`. The form asks for the current password, the new one and the new one again (no
reset flow exists, so a mistyped password would lock its owner out); a wrong current password and a
refused new one appear under their own inputs, and a second press while a change is at the API sends
nothing. On success the page hands the new pair to `ISessionHost.StartSessionAsync`, as sign-in does: the
browser gets a new session, lands on the page again and reads "Password changed." (the `changed=1` in that
address only adds the sentence, for a signed-in user). The tab that changed it stops following its old
session before the form posts, so it is not sent to sign-in on its way; its other tabs go to sign-in, and
a reload brings them back. Other browsers and devices go on until their access token expires, then meet
the sign-in page, one whose refresh or sign-in was in flight at that instant included; a copy of a
token rotated before the change, turning up, is a replay the API logs, and it leaves the pair this
browser was given alone (*Refresh tokens*, above). A change that got no answer, or a 5xx, may still
have been saved: the page then adds that the password may have been changed, and to sign in with the new
one if the current one no longer works. A change that stood but whose hand-over failed (the browser
could not load the form's script, or did not answer in time) says so in the alert, "Your password was
changed, but this browser could not be signed in again. Sign out, then sign in with the new password.",
empties the form and frees the button: a press that sent the old password again would count toward
lockout, and the emptied form refuses it before the API is asked. The web host keeps at most
`Session:MaxSessionsPerUser` (10) sessions for one user and ends the least recently used beyond that.
The current-password field is the page's only proof that the person at the keyboard owns the account.

The web host writes four numbered log events, all at Information and none with a session id, a token or
anything a caller typed: 1401 session started, 1402 session ended (`Reason`: `Closed`, `Replaced`,
`Displaced`, `Idle` or `Expired`), 1403 session start refused (`Antiforgery` or `Ticket`), 1404 a request that names another
origin refused; and one Warning without an id, with the exception, when a circuit throws as it is told
that its session ended (`WebSession.End`: the other circuits are told all the same). `Closed` is a sign-out or a refresh token the API refused alike: a refused token is told
apart at the API (security event 1107 for a replay, 1108 for a revoked token, 1113 for one saved after
a cut-off marked the others), not here.

The clients show what the API said rather than a guess: the lockout 403, a password-policy 400 and
the register 409 display the problem's `detail`, a 429 says how long to wait (`Retry-After`), a 5xx
or an unreachable API reads "The service is unavailable right now", and a wrong password reads as
the server's invalid-credentials sentence. A call that gets no usable answer — no response, a
timeout, an open circuit, an unreadable body — is the service-unavailable sentence too, never an
exception (`ApiCall`). The seeded-admin hint on the sign-in page renders only when the host enables
`UiOptions.ShowDevelopmentHints` (UI.Web: in Development).

<!--#if (IncludeUI) -->
**Two-factor sign-in in the web UI.** The sign-in page asks for the second factor in place: after a right
password it shows "Authenticator code" (or "Recovery code", one press away) and sends the same request
again with it; a wrong password at that step goes back to the first. `Account.razor` (`/account`, "Account"
in the top bar) sums up the account (the password, two-factor sign-in on or off, the recovery codes left)
and holds "Sign out everywhere". `TwoFactor.razor` (`/account/two-factor`) sets the authenticator up (the
key as text in groups of four and as an "Open in an authenticator app" link, then a code and the
password), shows the ten recovery codes once, with "I have saved them", makes a new set, and turns the
factor off; each change asks to be confirmed on the page itself. A form that needs a recent sign-in asks
before it is shown (`StepUpGate`): the prompt takes the password, and a code or a recovery code on an
account with an authenticator, under a heading at the level the page gives (`HeadingLevel`: an `h3` in
the account page's Sessions section); confirming starts a new session, so the page loads again. A session whose
role requires a second factor it has not got is taken to `/account/two-factor` from every other page. The
pair `confirm` answers reaches the session host only when the user presses "I have saved them", so the
codes stay on screen until then; the new session opens at `account/two-factor?on=1`, which says
"Two-factor sign-in turned on." once, as a notification, after its first render reaches the browser
(the change-password page's model). A new set says "Recovery codes replaced." as it is shown. A device host's `ISessionHost` takes the same calls. A step or a
confirmation that replaces the button the user pressed takes the focus to what replaced it (`Focus`,
Services/, over `ElementReference.FocusAsync`): the sign-in's second step to its field, described by its
instruction, and Back to the e-mail; the setup to its code field, described by the instruction and the
key; the recovery codes to their heading; "New recovery codes" to the password it asks for, "Turn off"
to Cancel, and a cancelled confirmation back to the button that opened it; a gate the page calls again
(`Require()`) to its password field, under the alert "Confirm it's you to continue.". A page opened
afresh moves nothing: the host's navigation focus stands.

The pages are built from the design system's documented components ([design-system.md](../design-system.md)): the form, its hint and its one alert are its classes, and none of them writes a colour or a style of its own.
<!--#endif -->

Auth rejections are RFC 9457 everywhere: JwtBearer challenges (401) and forbidden (403) responses
carry problem-details bodies, and rate-limited requests get a 429 problem with `Retry-After` — all
written by `IProblemDetailsService` (`ProblemCatalog` + `WriteProblemAsync`), so they carry `code`,
`type`, `traceId` and `correlationId` like every other problem (ADR-0024).
Every 401 carries `WWW-Authenticate: Bearer`: the challenge's (`error="invalid_token"` when a presented
token was rejected) and the ones a Result produces, a wrong password or a rejected refresh token (the
problem-details enrichment adds it). The step-up filter sets its own, `error="invalid_token"` for a
token from before the account's cut-off and `error="insufficient_user_authentication"` with `max_age`
for a sign-in that is not recent or not strong enough, and the enrichment keeps it. Every `/auth/`
response is `Cache-Control: no-store`, whatever the endpoint sets, as is every other `/api/` response
unless its endpoint chose its own (ADR-0021 amendment).

## Tests

`Application.UnitTests/Auth` (login/refresh/register/logout/revoke-all handlers with faked ports, a
sign-in beginning its chain with what the port verified, a refresh handing on the consumed token's
origin and never the account's epoch, the change-password and re-authentication handlers' attribution
of each error to its field, `StepUpPolicy` cell by cell, the validators, and the convention that every
command with string input has a validator) ·
`IntegrationTests/PasswordChangeTests` (the lockout sequence around a change, the reset, a refused new
password changing nothing, the change and the revocation as one transaction, a concurrent update as a
conflict, one error per kind of Identity refusal) and `LockoutBookkeepingTests` (a count Identity cannot
write or reset, at sign-in and at a change: events 1105 and 1106) ·
`IntegrationTests/AuthSecurityTests` (lockout thresholds + reset, replay revocation, revoke
idempotency with the first instant kept, a revoked token refused without a replay, a pair stored after
a revocation surviving the old tokens, one marker per row, a revocation or a replay touching only its
own user, an expired token neither a replay nor revoked, a logout leaving a rotated token a replay, and
the session cut-off: a rotation in flight when a revocation runs not outliving it, a token rotated
before a sign-out everywhere a replay that ends nothing afterwards, a replay ending its epoch once, a
stolen token sent twice at once ending its chain before the owner's copy turns up and that copy still
a replay, the holder unable to spend the replay while its own refresh is in flight, a chain saved with
an epoch the account has left refused, a stale account row saved by Identity never lowering the
cut-off, a rotation answering the origin its token was stored with, a cut-off whose caller goes away
still recorded; sign-in reading the epoch with the password, re-authentication's lockout bookkeeping —
real Identity + PostgreSQL) · `IntegrationTests/DataRetentionJanitorTests` (a dead refresh token swept by
the earliest of its consumed, revoked and expiry instants) · `ApiTests/InProcess/AuthRateLimitTests`
(login 429 with `Retry-After`, refresh chains and twelve sessions through one host never throttled,
change-password limited per user) ·
`EndpointMetadataTests` (anonymous allowlist, each endpoint's one permission and its wire-level 403,
challenge header, algorithm pin, the credential endpoints, the step-up endpoints exactly the table, no
stored answer under `auth/`) ·
`ApiTests/InProcess/StepUpTests` (a fresh sign-in passing; one older than the window asked again with
the challenge, and nothing ended; a refresh not renewing a sign-in; re-authentication satisfying it, a
wrong password a 400 at its field that counts, the limit per user; an account with a second factor
asked for it, without a lockout strike; the pair a password change issues a sign-in by password alone;
an access token from before a cut-off refused under step-up and nowhere else; the status saying what
the filter would) · `CurrentUserSessionTests` (no Docker: `amr` and `auth_time` read under both
names, a token without `session_epoch` a session of nothing) ·
`ApiTests/InProcess/AuthFlowTests` (open and closed registration, an unknown mode failing the
boot; rotation, replay killing the family, logout twice, revoke-all; a session started after a
revoke-all, or beside a logout, surviving the old token, and a token rotated before the revoke-all a
replay that ends nothing; a stolen live token sent twice at once, and a sign-out everywhere raced with
a refresh, twenty trials each, never keeping the chain; the replay and revoked-token events; lockout
4×401 → 403 → 403 with its security events; equal hash work for an unknown e-mail; an e-mail holding
U+FFFE an unknown account at sign-in and a 400 at registration; refresh-token expiry on an
adjustable clock; 400 for missing fields; password change: a new pair, the old password dead, every
other session ended without a replay, a token rotated before the change a replay that ends nothing,
400 at the field and the fifth locking, the events) ·
`ApiTests/Ui` (client-side: failure sentences, transport failures as results, refresh tolerance and
hold-off, bearer attachment, sign-out revoking the refresh token, two circuits that share a pair
refreshing once, the return-URL guard, protected pages leaving when the session ends, the
development-only sign-in hint; and the web host's session, `WebHostTests` and `WebSessionTests`: the
cookie's flags, the antiforgery requirement and the one-time ticket, a new id at every start, a page
left to its circuit, sign-out reaching every circuit, the same-origin rule, the idle and absolute
limits, the bound on one user's sessions, the asking circuit not told when its own hand-over replaces
its session; the account client's bearer and missing key; the change-password page and form, one
change at a time and the sentence after a lost answer; `LoginPageTests` (the second step in place, one
sign-in for two presses, the focus on each step's field), `StepUpGateTests` (a gate called again asks an
account with an authenticator for its code, says why and takes the focus), `AccountPagesTests` (each page's title and one `h1`, the key,
the password at "Turn on", the pair handed over only after the codes are saved, the notifications after
turning on and after new codes, the focus after each part that replaces the pressed button), `ProtectedPageTests` (a session that owes a factor
taken to enrolment); fake handlers, no browser) ·
`UiTests/PasswordChangeFlowTests` (with the browser tests: a change in a browser on an account the test
registers, a new session cookie, the other tab sent to sign-in) · `UiTests/AccountFlowTests` (run alone
with `UI_TESTS_ACCOUNT_RUN=1`: an account it registers takes an authenticator, signs in with a code and
a recovery code, makes new codes and turns it off, its pages kept and scanned) ·
`IntegrationTests/TotpTests` and `SecondFactorProtectorTests` (no Docker: RFC 6238's and RFC 4648's
vectors; the key's envelope) · `IntegrationTests/TwoFactorTests` (a code accepted once and in its
window, codes and recovery codes sent at once, the count before the check, the factor on only after the
password and a correct code, new codes only with the password, switching off, an unreadable secret, the
operator's reset as `docs/deployment.md` prints it) · `ApiTests/InProcess/TwoFactorFlowTests` (sign-in
in two requests, re-authentication's fields, a role that requires a factor, the settings asking for the
factor, a stolen fresh session unable to add one, the pair of an enrolment, wrong codes sent at once) ·
`OpenApiDocumentTests` (every signed-in operation that answers a pair or recovery codes takes the
password) ·
`ApiTests/InProcess/TenantIsolationTests` (multi-tenancy toggle, all-options leg: the token carries
the tenant claim, a token without it is 401, `X-Tenant-Id` never overrides the claim).

> When you change this feature's behavior, update this file, and docs/threat-model.md when the
> change is security-relevant (the CI docs-drift check enforces both for auth code).
