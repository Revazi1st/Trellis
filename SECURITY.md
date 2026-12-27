# Security Policy

## Reporting a vulnerability

Please **do not** open a public issue for security vulnerabilities. Instead, use
[GitHub's private vulnerability reporting](https://github.com/Revazi1st/Trellis/security/advisories/new)
(Security → Report a vulnerability). That is the only channel: it keeps the report private between
you and the maintainers until a fix ships.

We aim to acknowledge reports within a few business days and to ship a fix or
mitigation promptly, crediting reporters who wish to be named.

## Supported versions

Only the latest version gets fixes: the template is released from one branch, `main`, so a fix
arrives in the next version and no older version is patched.

## Scope & hardening notes

Trellis ships auth and infrastructure defaults intended as a **starting point**;
review these before production:

- **JWT signing key** — `Authentication:SigningKey` must be a strong secret supplied
  per environment (never the sample dev value). Rotate regularly.
- **Seeded admin** — the `Seed:Admin*` credentials are dev-only; override or disable
  seeding in production.
- **The web UI's session** is kept in the web host's memory, on one instance, behind a
  `Secure`, `HttpOnly` cookie that names it (ADR-0007's amendment on the web session; the
  cookie drops `Secure` only on a Development host reached over plain HTTP): a restart of
  the web host signs everybody out, and the cookie has no `__Host-` prefix unless you set
  one. `docs/threat-model.md` lists both under *Known gaps*, and `docs/deployment.md`,
  *The web session*, says what a deployment owes it.
- **Health endpoints** return only overall status; if you add detailed checks, secure
  the endpoints.
- **Dependency hygiene** — NuGet audit runs on the full graph; the license-ceiling
  policy (ADR-0011) blocks known-encumbered packages.
- **Threat model** — `docs/threat-model.md` lists what the template defends against, the
  defaults that keep a gap closed, and the decisions left to each project.

Projects generated from the template do not inherit this policy: their security contact is
their own to define.
