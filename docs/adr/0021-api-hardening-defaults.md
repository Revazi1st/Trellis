# ADR-0021: API hardening defaults

- **Status**: accepted
- **Date**: 2026-10-07
- **Amended**: 2026-10-11 — decision 6: `Cache-Control: no-store` on every `/api/` response unless the endpoint sets its own; decision 4 reaches the 401s a Result produces; decision 1's test pins each endpoint's permission (see *Amendment (2026-10-11)* below)
<!--#if (IncludeUI) -->
- **Amended**: 2026-11-28 — the web host's Content-Security-Policy is recorded, and it gains `style-src 'self'` (see *Amendment (2026-11-28)* below)
- **Amended**: 2026-11-29 — the web host answers no request that names another origin; the sign-in ceiling stands under the cookie session (see *Amendment (2026-11-29): the web host's same-origin rule* below)
- **Prior art**: the Blazor Web App project template of [ASP.NET Core](https://github.com/dotnet/aspnetcore) by Microsoft (MIT): the reconnect dialog as a static `<dialog>` under the id Blazor looks for, and the steps of its script, rewritten (the 2026-11-28 amendment)
<!--#endif -->
- **Amended**: 2026-11-29 — decision 3: change-password is a third credential endpoint, limited per user; decision 1: it is the second authenticated-only endpoint (see *Amendment (2026-11-29): change-password takes the `auth` limit, per user* below)
- **Amended**: 2026-12-06 — decision 3: re-authentication takes the `auth` limit, per user; decision 1: two more authenticated-only endpoints; a step-up refusal is a 401 with its own challenge (see *Amendment (2026-12-06): step-up* below)
- **Amended**: 2026-12-12 — the second step of a sign-in spends the same budget; `two-factor/confirm` and `two-factor/recovery-codes` take the `auth` limit (see *Amendment (2026-12-12): the second step of a sign-in* below)
- **Prior art**: [react-starter-kit](https://github.com/laravel/react-starter-kit) by Laravel (MIT, as its `composer.json` declares): a rate limit on the password update keyed by the signed-in user (the change-password amendment)

## Context

The API host shipped with sound pieces (JWT bearer, permission policies, two rate limiters, CORS,
forwarded-header support) that were each opt-in or quietly bypassable:

- The versioned `/api/v{version}` group required nothing. Every endpoint had to remember
  `.RequirePermission(...)`; a copied slice that forgot shipped public, while the OpenAPI transformer
  documented it as bearer-secured because it keyed on the *absence* of `AllowAnonymous`.
- Aspire's publishers set `ASPNETCORE_FORWARDEDHEADERS_ENABLED=true`. The WebHost then clears both
  trusted-proxy lists before `AddApiHardening` adds configured entries, and `ForwardedHeadersMiddleware`
  skips the proxy check when both lists are empty: published output honoured `X-Forwarded-For` from
  anyone, so a caller could pick its own rate-limit partition (unlimited login attempts). The API also
  ran the middleware a second time on top of the WebHost's own pass.
- A Blazor Server host relays every user's calls from one socket. With `/auth/refresh` under the strict
  10/min `auth` policy, roughly ten active sessions turned silent refreshes into 429s.
- `/health` and `/alive` shared the global limiter, so probes could be answered 429 under load.
- The custom 401 challenge dropped `WWW-Authenticate`; any HMAC algorithm the token header named was
  accepted; no security headers; token responses were cacheable; Kestrel's ~28.6 MB body default
  applied to a JSON API whose largest request is under a kilobyte.
- `PermissionPolicyProvider` turned *any* policy name into a permission requirement, so a typo became a
  permission nobody holds: a silent, undiagnosable 403.
- Every in-process test client shared one anonymous rate-limit partition (TestServer reports no remote
  address), so fixtures drained a common 10/min auth bucket.

## Decision

**1. Deny-by-default at the API boundary.** `MapVersionedApiGroup` calls `.RequireAuthorization()`.
There is **no fallback policy**: probes and API docs are mapped on the host, outside the group, by
construction; a fallback policy would need exemptions for them and would silently govern whatever a
consumer maps on the host later. Endpoints that must be reachable without a token call
`.AllowAnonymous()` (which wins over group metadata) and are enumerated in
`EndpointMetadataTests.AnonymousAllowlist`: `auth/register`, `auth/login`, `auth/refresh`,
`auth/logout`. The OpenAPI security transformer keys on "has `IAuthorizeData` and no `IAllowAnonymous`".
`EndpointMetadataTests` reads the routing table and fails the build when an endpoint is neither
anonymous nor authorized, when the anonymous set differs from the allowlist, when a non-anonymous
endpoint lacks a catalogued permission (only `auth/revoke-all` is authenticated-only), when a non-GET
endpoint outside `auth/` lacks `RequireIdempotency()`, or when an endpoint lacks a summary or a
description. Group-level authentication alone would mask a forgotten `RequirePermission` as "signed in
is enough"; the test is what catches it. This is ADR-0014's layering applied to security conventions:
the rule lives in `.claude/rules/api.md`, the guarantee lives in a test.

**2. Forwarded-header trust never widens.** `X-Forwarded-For`/`-Proto` are honoured only from
`ForwardedHeaders:KnownProxies` / `ForwardedHeaders:KnownNetworks`. A `PostConfigure` restores
loopback-only trust (`::1`, `127.0.0.1`) whenever both lists end up empty, which is exactly the
`ASPNETCORE_FORWARDEDHEADERS_ENABLED` path, and `UseApiHardening` logs one startup warning naming
`ForwardedHeaders__KnownNetworks__0` / `ForwardedHeaders__KnownProxies__0`. It never fails the boot
(publish output must still start) and never degrades to trust-everyone. When the WebHost's startup
filter already runs the middleware, `UseApiHardening` does not run it again: a second pass would
consume one more, possibly client-written, `X-Forwarded-For` entry. Application hosts (UI.Web) do not
forward client addresses to the API, and the template never adds them to `KnownNetworks`.

**3. Rate limits follow what the endpoint accepts.** The `auth` policy (10/min per user, else per
client address) guards endpoints that accept a **guessable** credential: `/auth/login`,
`/auth/register`. Endpoints that accept an **unguessable** token (`/auth/refresh`, `/auth/logout`) sit
under the global limiter only (100/min per source): throttling a 256-bit random value per source buys
nothing, and replay already revokes the token family. `/health` and `/alive` are exempt from rate
limiting (`.DisableRateLimiting()`): a throttled probe reads as an unhealthy instance. They are not
`.ShortCircuit()`ed, because routing runs implicitly at the front of the pipeline and short-circuiting
would also skip the correlation-id and exception-handling middleware.

**The per-web-host login ceiling is deliberate.** A Blazor Server host signs every user in from one
address, so it gets 10 logins per minute in total. That is the credential-guessing control working as
designed, not a defect to tune: the ceiling stays fixed (it is a security control, not a tunable).
Refreshes are no longer affected (rule 3), and the UI treats only a 401 on refresh as the end of a
session. A deployment that needs more has two paths: configure the web host's network in
`KnownNetworks` **and** add a forwarding handler to the UI's API client yourself (a deliberate,
per-environment widening of trust), or move to the BFF shape ADR-0007 names as the production path.

**4. RFC 6750 challenge.** The 401 problem response carries `WWW-Authenticate: Bearer`, or
`Bearer error="invalid_token"` when a presented token was rejected, so clients can tell "refresh" from
"sign in".

**5. One signing algorithm.** `TokenValidationParameters.ValidAlgorithms = [HS256]`, the only
algorithm `JwtTokenProvider` mints. A token naming any other algorithm is rejected, even when signed
with the right key.

**6. Security headers.** `SecurityHeadersMiddleware` (in `UseApiHardening`) sets
`X-Content-Type-Options: nosniff`, `Referrer-Policy: no-referrer`, `X-Frame-Options: DENY` and
`Content-Security-Policy: frame-ancestors 'none'` on every response, including problem documents, and
`Cache-Control: no-store` on every `/api/{version}/auth/` response. The CSP is limited to
`frame-ancestors` so the development-only Scalar page keeps working. *(Amended 2026-10-11: every
`/api/` response is `no-store` unless its endpoint set its own; see below.)*

**7. Request-size limits.** `AddApiHardening` sets Kestrel's `MaxRequestBodySize` to 1 MB and
`MaxRequestHeadersTotalSize` to 32 KB, configurable through Kestrel's own keys
(`Kestrel:Limits:MaxRequestBodySize`, `Kestrel:Limits:MaxRequestHeadersTotalSize`). A larger body is
answered 413.

**8. Permissions are a closed catalogue.** `PermissionPolicyProvider` synthesizes policies only for
names in `Permissions.All` (built once, `AllowsCachingPolicies = true`); any other name falls back to
the default provider, so ordinary named policies work and a typo is an unknown policy. ADR-0007's
"policy per permission on demand" now means "per *catalogued* permission".
`RequirePermission` throws at startup for a name outside the catalogue.

**9. Each test client is its own rate-limit partition.** `ApiFactory` gives every client a distinct
simulated remote address through an outermost test startup filter, so fixtures stop sharing the auth
bucket and tests can model "many users behind one host" explicitly (`CreateClientFrom`).

## Consequences

- Forgetting authorization on a new endpoint is a red build, not a public endpoint. Adding an anonymous
  endpoint is a reviewed two-line change (the endpoint and the allowlist entry).
- The deny-by-default group means every non-anonymous endpoint runs with an authenticated principal,
  which is what lets per-request context (the tenant, ADR-0022) come from the principal.
- Security events name an account by user id; a failed sign-in for an address that matches no account
  has no user id, so event 1102 logs the masked e-mail (first character plus domain, `j***@example.com`),
  enough to spot a run against one domain, and never the full address or the password.
- `aspire publish` output boots safely with no proxy configured; it rate-limits the ingress address
  until the operator sets `ForwardedHeaders__KnownNetworks__0`, and the startup log says so.
- `/auth/refresh` and `/auth/logout` responses can no longer be 429 because of other users' logins.
- Requests over 1 MB are refused at the server. A feature that legitimately uploads more raises the
  limit for its endpoint (`[RequestSizeLimit]` / `IHttpMaxRequestBodySizeFeature`), not globally.
- A new permission is a new constant in `Permissions` (and a role grant); a misspelt one stops the boot.
- The committed OpenAPI document does not change for the shipped endpoints (ADR-0013): the transformer
  reasons from declarations now, and the declarations already matched.

## Amendment (2026-10-11): `no-store` on every API response by default; every 401 names its scheme

**Decision 6 widens from the auth endpoints to the whole API.** `no-store` covered only
`/api/{version}/auth/`, so an invoice, the list of overdue invoices, and the 403 or 404 that says
whether an id exists could sit in a browser's disk cache or a shared proxy, which is what OWASP's
REST cheat sheet and ASVS ask an API serving per-user data to prevent. `SecurityHeadersMiddleware` now
sets `Cache-Control: no-store` on every response under `/api/`, problem documents included (it writes
when the response starts, so the exception handler's 500 and the challenge 401 are covered too),
**unless the endpoint already set a `Cache-Control` of its own**: an endpoint that wants a browser to
keep and revalidate its representation says so (`private, no-cache` with its `ETag`, say). The auth
endpoints stay `no-store` whatever they set, because a token pair must never be cached. Responses
outside `/api/` (the probes, which write their own `no-cache`; the development-only OpenAPI document
and Scalar page) are left alone. A conditional GET still works for a client that keeps the `ETag`
itself, which is what pollers do; only a browser's automatic revalidation needs the endpoint to opt in.
The reference conditional GET, `GET /invoices/{id}`, is the endpoint that does: its 200 and its 304 set
`private, no-cache` (the browser may keep the invoice, a shared cache may not, and every use is
revalidated with the `ETag`), and its 404 sets nothing, so it stays `no-store`.

**Decision 4 reaches the 401s a Result produces.** The JWT challenge always carried
`WWW-Authenticate`, but a 401 written through `CustomResults` (login's `Auth.InvalidCredentials`,
refresh's `Auth.InvalidRefreshToken`) had none, although RFC 9110 §15.5.2 requires the header on every
401. The problem-details enrichment (ADR-0024) now adds `WWW-Authenticate: Bearer` to a 401 whose
writer set none; the challenge's own value, with `error="invalid_token"`, is kept.

**Decision 1's test pins which permission, not only that there is one.** "A non-anonymous endpoint
lacks a catalogued permission" passed a write declared with `invoices:read`: everyone allowed to look
could then pay or void. `EndpointMetadataTests.ExpectedPermissions` names the one permission each
permissioned endpoint requires, beside `AnonymousAllowlist`, and the test fails when an endpoint
declares another, more than one, or has no row, and when a row outlives its endpoint. A wire-level
theory beside it sends each endpoint a client holding only that permission (the endpoint's own answer)
and one holding every other permission (403). `ApiFactory.CreateClientWithPermissions(...)` mints those
tokens through the host's `ITokenProvider`, so they are shaped exactly like a sign-in's; the two
hand-built minters stay, because they build invalid tokens on purpose (a foreign algorithm, a missing
tenant).

<!--#if (IncludeUI) -->

## Amendment (2026-11-28): the web host's Content-Security-Policy, and its `style-src`

Decision 6 is the API's header set. The web host (UI.Web) has sent one of its own since 0.1.0 and no
decision recorded it; this is that record.

**The policy.** `Program.cs` sets, when each response starts and in every environment,
`Content-Security-Policy: script-src 'self'; style-src 'self'; object-src 'none'; base-uri 'self'; form-action 'self'; frame-ancestors 'none'`,
with `X-Frame-Options: DENY`, `X-Content-Type-Options: nosniff` and `Referrer-Policy: same-origin`
(not the API's `no-referrer`, so the app's own POSTs keep their `Origin`). It names no `default-src`:
image, font, media and connection sources, and what a page may embed in a frame, are not restricted;
adding one is a decision of its own, since the `data:` icon and the circuit's WebSocket would each need
a source.

**`style-src` is new.** Until this amendment the policy had no `style-src`, so every style source was
allowed, inline included. The reason was one element: when a circuit's connection drops,
`blazor.web.js` builds a reconnect overlay and gives it an inline `<style>`. It does that only when the
page has no element with the id `components-reconnect-modal`, and UI.Web never carried one; with one, it
sets a state class on it, writes the countdown into it and dispatches an event on it (the event is new
in .NET 10, and is what lets a closed `<dialog>` be opened from a script file), and writes no style.
UI.Web now carries that element (`Components/Layout/ReconnectModal.razor`, styled from `app.css`, opened
and closed by the script beside it), on every page and outside the interactive root, so the overlay is
never built and the directive can close. The application's own markup needed nothing: no page, layout,
C# file or script of the UI writes a style.

**What holds it.** `WebHostTests` pins the four headers on a Production host, on a page, the error page
and two static files, and the same policy on a Development host, the one the browser tests drive; a
check beside it refuses a policy whose `style-src` is missing, repeated, names anything but `'self'`, or
is overridden by `style-src-elem` or `style-src-attr`; the same class holds the dialog and its script to
the page. `UiConventionTests` refuses a style written outside a stylesheet in the UI's `.razor`, C# and
script files, and `<Virtualize>` (and `QuickGrid` with `Virtualize`), which writes `style` attributes
until .NET 11. Where the solution has the browser tests, the proof checks that each page it keeps signed
out was served under that policy, its step fails a page on which the browser refused anything under it,
two cases bring the dialog up by closing the connection, and a scan refuses a test that switches the
policy off.

**Development.** The policy is the same there, on purpose: the browser tests drive a Development host,
and a policy relaxed for Development would leave the production one unproved in a browser. Two
conveniences are lost: the developer exception page renders without its inline styles (its inline
script was already refused), and under `dotnet watch` the browser-refresh script's compile-error
overlay and its hot-reload mark lose theirs; CSS hot reload itself swaps a `<link>` and keeps working.

**When something needs an inline style.** Fix the source first: a class in `app.css`, or a value set
through an element's `style` property from script, which the policy allows. If a framework component
writes a `style` attribute that cannot be avoided, the next step is `style-src-attr` with
`'unsafe-hashes'` and the hash of that one value; then, for computed values only, `style-src-attr
'unsafe-inline'`, with style elements still held to `'self'`. Each step is a dated amendment here, an
entry with its reason in the check's table of admitted sources, and a changed row in
`docs/threat-model.md`. The directive is never dropped again.

<!--#endif -->

<!--#if (IncludeUI) -->

## Amendment (2026-11-29): the web host's same-origin rule, and the sign-in ceiling under a cookie session

**The rule.** UI.Web keeps each browser's session behind a cookie (ADR-0007's amendment on the web
session), so a request a browser makes on another site's behalf matters where it did not. The host
answers 403 to any request whose `Origin` header names an origin that is not the request's own scheme,
host and port (`UseSameOrigin`, ahead of everything that reads a cookie). `Origin: null` and a repeated
header count as another origin. A request without the header passes: a browser sends one on every
cross-origin request that could borrow the cookie's authority (a form post, a fetch, a WebSocket
handshake). The circuit's negotiate request and its WebSocket are under the rule, since CORS does not
apply to a WebSocket, and so is the one endpoint that writes the cookie, which also requires an
antiforgery token. The cookie is `SameSite=Lax`, so a cross-site subrequest carries none in the first
place; the rule is what holds against another origin of the same site. No GET on the host changes state.

**Behind a proxy.** The comparison uses the scheme and the host the request arrives with. The scheme is
the forwarded one; the host is right when the proxy passes the browser's `Host` on. A proxy that
rewrites it turns every post and every circuit into a 403: list the public origin in
`Session:PublicOrigins` (`docs/deployment.md`, *The web session*). `Session:PublicOrigins` does not stand
in for `X-Forwarded-Proto`: without the forwarded scheme the web host takes `http://<host>` for its own
origin, sends no `Strict-Transport-Security` and sets its antiforgery cookie without `Secure`; fix the
proxy.

**The ceiling stands.** Decision 3 named "the BFF shape" as one of two ways past the per-web-host
ceiling of ten sign-ins a minute. The cookie session is that shape in the small, and it does not lift
the ceiling: the web host still signs every user in from its own address. What changed is how often a
sign-in is needed: a reload, a new tab and a refused reconnect each used to cost one. Refreshes and
logouts from the web host remain calls without a caller's identity from one address, under the global
limit of 100 a minute.

**What holds it.** `WebSessionTests`: another origin on the negotiate request, the session endpoint and
a page; the check's own rows; every endpoint that changes state requiring an antiforgery token.

<!--#endif -->

## Amendment (2026-11-29): change-password takes the `auth` limit, per user

Decision 3 lists the endpoints that accept a guessable credential as `/auth/login` and
`/auth/register`. `/auth/change-password` is a third: its current password is as guessable as a
sign-in's. It carries the same policy, and because its caller is signed in the policy's partition is the
user (decision 3: "10/min per user, else per client address"): ten attempts a minute per account, beside
the lockout's five, and none of them spent from a web host's ten sign-ins. The partition follows the
request, not the endpoint: a sign-in or a registration sent with a valid access token is counted against
that token's user instead of its address, so it spends that user's ten, and each account a caller holds
is ten more such attempts a minute from one address (the threat model's *Known gaps*; closing it keys the
policy's anonymous endpoints by address only). Decision 1 says only
`auth/revoke-all` is authenticated-only. `auth/change-password` is the second row of
`EndpointMetadataTests.AuthenticatedOnly`, for the same reason: it acts on the caller's own account, so
signed in is the whole requirement. `EndpointMetadataTests` holds the set of endpoints under the policy
to exactly these three, and `AuthRateLimitTests` the partition.

<!--#if (IncludeUI) -->
**The web host bounds sessions per user.** Starting a web session was reachable only through a sign-in,
which the API limits to ten a minute per web host. A password change also ends in a new session, and is
limited per user. So the host itself keeps at most `Session:MaxSessionsPerUser` (10) sessions for one
user and ends the least recently used when one more starts: what it holds in memory is bounded by the
number of accounts (which a caller can raise where registration is open: the threat model has the
arithmetic), whatever issued the pairs. `WebSessionTests` holds it.
<!--#endif -->

## Amendment (2026-12-06): step-up

Decision 3's list of endpoints under the strict `auth` limit gains `POST auth/reauthenticate`: it takes
a password (ADR-0034). Its caller is signed in, so the limit is counted per user and never against a web
host's shared sign-in budget. `EndpointMetadataTests` holds the set under the policy to four endpoints
now: login, register, change-password and reauthenticate. The partition still follows the request, so
the gap the change-password amendment named, a sign-in or a registration sent with a valid access token
counted per user, stays open.

Decision 1's parenthesis no longer holds: `auth/reauthenticate` and `auth/step-up` are
authenticated-only too, and the list is `EndpointMetadataTests.AuthenticatedOnly`. Nor does "signed in
is the whole requirement", which the change-password amendment said of that endpoint: `auth/revoke-all`
asks for a recent sign-in and `auth/change-password` for one with the second factor on an account that
has a second factor (and for nothing more on one that has none), both through an endpoint filter
(`RequireStepUp()`), which is not a permission, so both stay in `AuthenticatedOnly`.

The amendment that made every 401 name its scheme said a 401 from a `Result` gets the plain `Bearer`
challenge. One 401 now sets its own: a request that needs a more recent sign-in is answered
`Bearer error="insufficient_user_authentication"` with `max_age` (RFC 9470), because a client that
refreshed and sent the request again would get the same answer. At those endpoints, and at
`GET auth/step-up`, an access token from before the account's cut-off is answered with
`Bearer error="invalid_token"`, as a rejected token is under decision 4. The endpoints that ask are a
table in `EndpointMetadataTests` (`StepUpEndpoints`); an endpoint that changes the caller's own
credentials or sessions joins it.

## Amendment (2026-12-12): the second step of a sign-in

Decision 3's list gains `POST auth/two-factor/confirm` (a guessable code, per user) and
`POST auth/two-factor/recovery-codes` (the account's password, per user): both carry a credential in
their body and take the `auth` limit. The five two-factor endpoints are authenticated-only (decision 1).
The second step of a sign-in is the same request as the first, so an account with an authenticator
spends two of its caller's ten sign-ins a minute, which a web host shares among its users.
