# ADR-0034: Authentication factors and recent authentication

- **Status**: accepted
- **Date**: 2026-12-06
- **Amended**: 2026-12-12 — an authenticator app as a second factor, recovery codes, and a role that requires a factor (see *Amendment (2026-12-12): the authenticator* below)
- **Prior art**: [Phoenix](https://github.com/phoenixframework/phoenix) by Chris McCord (MIT): asking for a recent sign-in before a sensitive change ("sudo mode", its `require_sudo_mode` plug) and carrying the instant of authentication into every renewed session token (its `build_session_token`), both from its `phx.gen.auth` generator

## Context

A refresh token said who its user was and nothing else: not when that user last proved it, not how,
and not whether the account had ended its sessions since. Three things followed. A rotation that was in
flight when a sign-out everywhere ran saved its new token afterwards and went on. A copy of a rotated
token could sign its user out again for as long as its row was kept, also after a sign-out everywhere
or a password change. And nothing could ask "did this user sign in recently, and with what" before a
change to the account itself. A first attempt to end the second by marking rotated tokens revoked let
the holder of a stolen token send it twice at once and keep the chain unseen; it was withdrawn
(ADR-0007, the amendment on revoked tokens).

## Decision

1. **Every account has a session epoch, a counter, and every refresh token carries the epoch its chain
   began under.** A token is honoured only while its epoch is the account's. A sign-out everywhere, a
   password change and a detected replay move the epoch by one, in one statement, before any token is
   marked. A chain that began before is over, whether its newest token was saved before or after the
   move.
2. **A chain's origin is inherited, never renewed.** The epoch, the instant of authentication and the
   methods are written when a credential is verified, and a rotation copies them from the token it
   consumed. A refresh makes a session neither newer nor stronger.
3. **A rotated token presented again is the stolen-token signal every time** (security event 1107,
   which says whether it ended the user's sessions). It ends the epoch it belongs to, once; presented
   again after that, or after any other cut-off, it is still logged and ends nothing. No path marks a
   rotated token revoked.
4. **The access token says when, how and under which epoch**: `auth_time`, `amr` (RFC 8176 values:
   `pwd`, `otp`, `swk`, `mfa`) and `session_epoch`.
5. **An endpoint that changes the account's credentials or sessions asks for a recent sign-in**:
   `RequireStepUp()`. Recent is `Authentication:StepUpMinutes` (10), counted from the sign-in the chain
   began with. An account that has a second factor must have used it; an endpoint whose request already
   carries the password (the password change) asks for that factor alone. The refusal is a 401 with the
   challenge RFC 9470 defines (`insufficient_user_authentication`, `max_age`) and the code
   `Auth.StepUpRequired`; `POST auth/reauthenticate` takes the password again and answers a fresh pair,
   and `GET auth/step-up` says what the caller's session satisfies. Under step-up, and at
   `GET auth/step-up`, an access token from before the account's cut-off is refused too.
6. **Only a verified credential mints an instant.** The pair a password change answers is a sign-in by
   password and by nothing else.

## Consequences

- A sign-out everywhere ends a refresh in flight; a replay ends the chain it exposes even when that
  chain's next token was not saved yet; an old copy of a rotated token cannot touch a session that
  began after a cut-off. A thief who sends a stolen token twice at once ends the chain it stole.
- The cut-off reads no clock: instances whose clocks differ agree on it. The instant is used for
  recency alone, where a difference of seconds moves the window by seconds.
- Every refresh reads the account's epoch inside its one statement. An access token is compared with
  it only under step-up: elsewhere one issued before a cut-off works until it expires
  (`Authentication:AccessTokenMinutes`).
- The account's epoch is moved by `RefreshTokenStore`'s two statements, the cut-off's and the replay's.
  Identity saves the whole user row, so the column is kept out of that save: a stale copy of the row
  can never put an old epoch back.
- A sign-out everywhere and a replay record their cut-off (1114, 1107) once the move has run, whether
  or not the caller stays; a database fault between the move and its event leaves it in force and
  unrecorded. A password change records its cut-off (1114, beside 1109) after each commit the database
  acknowledges, so a change that rolls back leaves no event. When a commit's acknowledgement is lost,
  the retried attempt moves the epoch again and writes one pair for both moves, with the last epoch and
  only what it marked; a change whose commit was never acknowledged (the caller went away before the
  retry, or the retries ran out) stands without 1109 or 1114.
- A database deployed before this change starts every account and every token at epoch 0, so the
  upgrade ends no session; a token written before it carries no instant, so its chain is asked to sign
  in again the first time it calls an endpoint that asks for a recent sign-in (a sign-out everywhere);
  before its first refresh, an access token from before the deployment is refused under step-up as one
  from before a cut-off.
- A client that reads only the status of a 401 cannot tell a step-up refusal from an expired token; the
  challenge and the problem's code say which.

Guidance read for this: RFC 9470 (sections 3 and 6.1), RFC 8176, RFC 9068 (2.2.1), OWASP ASVS 5.0
(7.4.1, 7.5.1) and the OWASP Multifactor Authentication Cheat Sheet. Fitness: `AuthSecurityTests` (the
in-flight rotation, the replay that ends its epoch once, the stolen token sent twice, the stale account
row, a cut-off whose caller goes away), `AuthFlowTests` (the same races over HTTP, twenty trials each),
`StepUpTests`, `EndpointMetadataTests.Step_up_endpoints_are_exactly_the_table`.

## Alternatives / Revisit when

- **A "not before" instant per user**, compared with each token's own issue time, as Keycloak does: a
  successor minted after the cut-off passes, and instants from several clocks have ties to rule on.
- **Marking rotated tokens revoked on a revocation**: withdrawn, above.
- **Identity's security stamp as the epoch**: unordered, and moved by changes that are not a cut-off.
- **Checking the epoch on every request**: one read per request to shorten the access token's
  lifetime; `OnTokenValidated` is where a project that needs it adds the read.
- Revisit when a list of sessions is wanted ("sign out this device"): that needs a chain id, which the
  origin has room for.

## Amendment (2026-12-12): the authenticator

Prior art: [Laravel Fortify](https://github.com/laravel/fortify) (Laravel, MIT): an authenticator that
is on only after a confirmed code, and its secret encrypted at rest. ASP.NET Core (Microsoft, MIT): the
sign-in that takes the code in the same request (`MapIdentityApi`), and the `otpauth` address format of
its Blazor template.

1. **The second factor is a TOTP authenticator (RFC 6238: SHA-1, six digits, 30 seconds), verified by
   this project's code.** Identity's provider accepts five steps, accepts a code again for as long as
   it stays in that window, and reads the system clock; here a code is good for its step and one either
   side, a step is accepted once (the last accepted step is a column, moved by one conditional
   statement), and the clock is the host's `TimeProvider`.
2. **The secret is encrypted with a key from configuration** (`Authentication:SecondFactor:ProtectionKeys`:
   AES-256-GCM, the user's id as associated data; the first key protects, every key reads). Not Data
   Protection: the API has no key ring that survives a container, and losing one would lose every
   enrolment.
3. **Enrolment is two requests under step-up**: a key is shown; the factor is on after the account's
   password and a correct code, in one request. Ten recovery codes of 117 bits are shown once and stored
   as SHA-256 hashes; each works once.
4. **Sign-in is the same request twice.** A correct password for an account with an authenticator
   answers 401 `Auth.SecondFactorRequired`; the same request with a code or a recovery code answers the
   pair. Nothing half-signed-in exists between the two. An attempt at the second step is counted toward
   the lockout before it is checked, and a correct password no longer clears the count before the code.
5. **A factor added or removed moves the session epoch.** Adding answers a new pair; removing answers
   nothing, and the user signs in again.
6. **`Authentication:SecondFactor:RequiredForRoles`**: for a user of a listed role, a session without a
   second factor is minted with no permission. Such a user can enrol and do nothing else.
7. **A request that creates something a later sign-in accepts carries the account's password in its
   body** (the confirmation, a new set of recovery codes): a stolen session, however fresh, creates
   nothing. Requests that take a factor away ask for step-up alone.

The enrolment key is shown as text and as an `otpauth:` link, not as a QR code: nothing here can prove
a hand-written encoder without a decoder. No notice is sent when a factor changes: the numbered events
1115 to 1120 are the record. A user who lost the authenticator and every code is reset by an operator
(`docs/deployment.md`). The one write of the epoch outside the store is the operator's reset in
`docs/deployment.md`, the same increment.

Fitness: `TotpTests` (RFC 6238's vectors), `TwoFactorTests` (a code once, the window, two at once, the
lockout count), `TwoFactorFlowTests`, `SecondFactorProtectorTests`, `OpenApiDocumentTests`.
