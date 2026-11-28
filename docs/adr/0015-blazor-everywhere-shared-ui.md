# ADR-0015: Shared render-mode-agnostic UI component library

- **Status**: accepted
- **Date**: 2026-07-15
<!--#if (IncludeUI) -->
- **Amended**: 2026-11-29 — two seams (`ITokenStore` with a lock, `ISessionHost`); the component-level guard's reason; "demo-grade" superseded (see *Amendment (2026-11-29)* below)
<!--#endif -->

## Context

The Presentation layer needs a web UI. Blazor was chosen partly so the UI could be a reusable component library rather than markup welded to one host — keeping the door open to additional heads (e.g. a .NET MAUI Blazor Hybrid mobile app) without reimplementing screens.

## Decision

`Trellis.UI.Common` is a Razor Class Library holding all pages, components, the typed API client (over `Api.Contracts`), the client-side auth state, and shared styling. It is consumed by **`UI.Web`**, a Blazor Web App (InteractiveServer).

To stay reusable, `UI.Common` is kept **render-mode-agnostic**:

- Uses **no host-specific APIs** — only `Microsoft.AspNetCore.Components.*` and `HttpClient`.
- Puts host differences behind seams: **`ITokenStore`** (UI.Web = per-circuit in-memory) and the API base address, both supplied by the host.
- Guards protected pages at the **component level** (`ProtectedPage` base + `AuthenticationStateProvider`), not with endpoint `[Authorize]` — endpoint authorization would try to challenge a server auth scheme that client-token auth doesn't have (ADR-0007).

A MAUI mobile head is **not** part of the template (it needs the `maui` workload + platform SDKs, and can't build in the containerized flow — ADR-0008). The render-mode-agnostic discipline is cheap insurance that keeps it addable later.

## Consequences

- Screens are written once in a reusable library; the web host is thin.
- The render-mode-agnostic constraint is a real discipline (a candidate arch/analyzer check for host-only namespaces in `UI.Common`).
- Blazor Server auth here is demo-grade (per-circuit token); production guidance is BFF/cookies (ADR-0007).

<!--#if (IncludeUI) -->

## Amendment (2026-11-29): two seams, and why the guard stays in the component

**The seams.** The Decision names `ITokenStore` "(UI.Web = per-circuit in-memory)". UI.Web's store is
now a circuit's view of a session the host keeps for the browser (ADR-0007's amendment on the web
session), and the seam grew to what that needs, still with no host-specific API in this library:

- `ITokenStore.LockAsync`: the one place this library rotates a pair or forgets it at a sign-out. A host
  may also drop a pair by itself when its session runs out, without the lock; a rotation in flight then
  stores nothing. A pair may be shared (every circuit of one browser session), and a refresh token is
  single-use, so the lock belongs to whoever knows who shares the pair: the host. `TokenGate` is the lock
  a host hands out.
- `ISessionHost`: what "start a session with this pair and go there" and "end it and go to sign-in"
  mean. In a browser the first ends in a form post, because only an HTTP response can write a cookie; in
  a process that holds its own tokens it is "store, announce, navigate", which is the default
  `AddSharedUi` registers (`InProcessSessionHost`).

A device host (the MAUI head this record keeps addable) supplies an `ITokenStore` over the platform's
secure storage, with one `TokenGate`, and nothing else. The cookie, the session store, the form with its
endpoint and the same-origin rule are UI.Web's and never reach this library.

**The guard.** The Decision's reason for guarding in the component was that endpoint authorization
"would try to challenge a server auth scheme that client-token auth doesn't have". UI.Web has a cookie
now, and the rule stands on two reasons that replace that one. The library is render-mode-agnostic, and
a device host has no endpoint to guard. And the cookie names a session without authenticating anyone
(the request's user is deliberately not authenticated), so an endpoint `[Authorize]` would refuse every
user. `UiConventionTests` still refuses one, and refuses a page or a layout that holds the token pair
itself instead of going through `ISessionHost`.

**The last consequence** ("demo-grade (per-circuit token)") no longer describes UI.Web: ADR-0007's
amendment on the web session says what the session is and what it still does not do.

<!--#endif -->
