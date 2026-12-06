# Outbox operations

What an operator can see and do about the transactional outbox without opening the database: the
backlog, the dead letters, and the re-drive of one. The outbox itself (how events are written,
dispatched, retried and dead-lettered) is ADR-0018 and ADR-0023; the runbook is
[deployment.md](../deployment.md#outbox-operations). The operations are ADR-0023's amendment on
re-drive through an endpoint: what they do not do stays with the runbook's SQL.

## What it shows, and what it never shows

**The backlog** (`GET /api/v1/outbox`) is three numbers and the clock they were read at:

- **Pending**: the messages still to dispatch. A pending message is waiting for its first attempt,
  in back-off after a failure (its `Attempts` above zero), or held by a processor that is working on
  it right now (its lease): the table has one status for the three.
- **When the oldest pending message was raised** (`OldestPendingOccurredAtUtc`, null when nothing is
  pending), so its age tells whether the drain keeps up.
- **Dead-lettered**: the messages the processor gave up on. They wait for a person, and the janitor
  sweeps them after `Retention__DeadLetteredOutboxAge` (30 days by default).
- `AsOfUtc`: the API's clock when it read them. An age is counted from it, never from the caller's
  clock.

One grouped statement reads all three; a processed message counts nowhere.

**The dead letters** (`GET /api/v1/outbox/dead-letters?page=&pageSize=`) come oldest first (by when
the event was raised, then by id), twenty to a page by default, at most a hundred. Each has five
columns and its id: the event's type (its `[DomainEventName]`, `invoices.paid.v1`), when it was
raised, how many attempts failed, its last error, and a flag that says whether that error was cut
(`ErrorTruncated`).

**A payload is never returned.** The row's `Content` holds what the event held, and an event can
hold personal data: `InvoicePaidDomainEvent` carries the customer's e-mail address. The port's record
(`DeadLetter`) has no member for it, nor for the credited handlers, the trace context or, with
multi-tenancy, the tenant, so nothing above Persistence can hand one out.

**The error is returned, cut.** `Error` is the failure's message as thrown (the processor only
replaces what the database cannot store, `StorableText`), or the reason an unreadable row was
dead-lettered at once. It is cut at 2,000 characters in the database, and `ErrorTruncated` says when
it was longer. It can name infrastructure (a relay's host and port, a refused connection) and a
customer's e-mail address, masked: a receipt whose submission failed names its recipient as
`j***@example.com` (its first character and its domain). A handler that quotes a customer's data in
what it throws puts that data here: see the threat model's *Personal data in outbox rows*.

**Both reads scan the table.** The only index is the processor's, over pending rows. The table holds
three days of processed rows and thirty of dead letters by default, which a scan reads quickly; a
deployment whose dead letters number thousands adds an index for them (a `PostgresDialect` member and
a migration).

<!--#if (UseMultitenancy) -->
**With multi-tenancy** every read and the re-drive are the caller's tenant's rows only, by an explicit
condition on each statement (`OutboxOperations.Visible`): the `"Tenant"` filter covers aggregate roots,
and an outbox row is not one. A row written without a tenant is seen by no signed-in caller. So the
numbers here can differ from the `trellis.outbox.*` gauges, which count the whole table, the same
number from every replica.
<!--#endif -->

## Re-driving a dead letter

`POST /api/v1/outbox/dead-letters/{id}/redrive` does what the runbook's single-row statement does, as
a change the unit of work commits with the request's idempotency reservation:

| Column | What the re-drive writes |
|---|---|
| `Status` | pending |
| `Attempts` | 0: a fresh retry budget of `Outbox__MaxAttempts` |
| `Error` | cleared |
| `NextAttemptAtUtc` | now, by the application's clock, the one the processor compares with, so the message is due at once |
| `CompletedHandlers` (the per-handler checkpoints) | kept: a handler already credited for the message is not run again |
| `ProcessedAtUtc`, `Type`, `Content`, `OccurredAtUtc`, `TraceParent` and, with multi-tenancy, `TenantId` | untouched |

The row is read as a dead letter with that id, and the save is conditional on the `NextAttemptAtUtc`
it read, the row's concurrency token: nothing moves a dead letter but a re-drive, which stamps that
column, and the janitor, which deletes the row.

**Fix the cause first.** A re-drive is one more budget: a handler that still fails dead-letters the
message again after its retries, about 45 minutes later with the defaults. A row dead-lettered as
`poison` (its payload does not parse) or `unknown_type` (no event type carries its name) dies again
at the next poll, its attempts untouched, until a deployment fixes it.

**The retention clock is the event's.** The janitor sweeps a dead letter by when its event was
raised, not by when it died. A message re-driven on its twenty-ninth day that dies again is swept a
day later with the default window; one that succeeds is swept with the processed rows.

<!--#if (UseMultitenancy) -->
A re-driven message's handlers run as the message's tenant whoever re-drove it.
<!--#endif -->

The answers:

- **204**: the message is pending again, and the next poll takes it.
- **404** `Outbox.DeadLetterNotFound`, "No dead-lettered message has this id; it may already have been
  re-driven or removed.": no dead letter the caller may see has the id. The same answer for an id that
  never existed, a message pending or processed, one already re-driven, one swept, and, with
  multi-tenancy, another tenant's, so the answer says nothing about rows the caller may not see.
- **409** `Concurrency.Conflict`: two re-drives of one dead letter read it before either committed;
  the first commits and the second affects no row.
- **A repeat with the same `Idempotency-Key`** replays the stored 204; a repeat with another key, or
  none, finds no dead letter and is the 404.

## Who may

All three operations need `outbox:operate` (`Permissions.Outbox.Operate`), which is in
`Permissions.All`: the Administrator role holds it and Member does not. `EndpointMetadataTests` pins it
on each operation and proves that every other permission together is refused with 403
`Auth.Forbidden`.

- **A deployed database** needs no migration: the migration job grants each role its missing
  permission claims on every run (`IdentitySeed`), so the next deployment's job grants it.
- **An Administrator signed in before that deployment** gets the permission at their next token
  refresh, at most `Authentication__AccessTokenMinutes` (15) later: permissions are read when a token
  is minted. Until then the API answers 403.
- **Who holds it is decided before the job first runs with this version.** The job adds claims and
  never removes one, so once it has run, moving the permission off Administrator in
  `Roles.Permissions` changes nothing in the database: the Administrator role keeps `outbox:operate`
  until that claim's `AspNetRoleClaims` row is deleted, and a token already issued keeps it until it
  expires (`Authentication__AccessTokenMinutes`).

The trail of who re-drove what is two log lines under one correlation id: event 1310, Information,
"Re-drive requested for outbox message {MessageId} ({EventType})", written when the dead letter was
found and its change tracked, inside the request's scopes (`CorrelationId`, `CallerUserId`); then the
use case's outcome line, 1001 when it committed, 1002 for a lost race. A re-drive is an operation, not
a security event: the threat model's *The security-event log is partial* says so.

## Where the code lives

```text
src/Core/Trellis.Application/
    ├── Abstractions/IOutboxOperations.cs  the port, with OutboxBacklog and DeadLetter: no payload crosses it
    ├── Authorization/Permissions.cs       Permissions.Outbox.Operate
    └── Features/Outbox/
        ├── GetOutboxSummary/              query + handler: the backlog and the handler's clock
        ├── ListDeadLetters/               query + handler + validator (the paging bounds)
        ├── RedriveOutboxMessage/          command + handler; no validator for a route id
        └── OutboxOperationErrors.cs       Outbox.DeadLetterNotFound
src/Infrastructure/Trellis.Persistence/Outbox/
    ├── OutboxOperations.cs                the adapter: the reads, the tracked re-drive, event 1310
    └── OutboxSampleData.cs                the Development sample dead letter
src/Presentation/Api/Trellis.Api.Contracts/Outbox/
    └── OutboxContracts.cs                 OutboxSummaryDto, DeadLetterDto
src/Presentation/Api/Trellis.Api/Features/Outbox/
                                           one endpoint class per use case, tag Outbox
```

<!--#if (IncludeUI) -->
```text
src/Presentation/UI/Trellis.UI.Common/
    ├── Pages/Outbox.razor                 the page at /outbox
    └── Services/                          IOutboxApiClient over the contracts
```
<!--#endif -->

<!--#if (IncludeUI) -->
## The page

The **Outbox** page (`/outbox`) is for holders of `outbox:operate`: the top bar shows its link to them
only, and anyone else who opens the address is sent to the invoice list (`ProtectedPage`), as an
Administrator signed in before the permission existed is until their next token refresh. It opens with
"Loading…" as a status, then shows the three numbers: **Pending**, **Oldest pending** (the oldest
message's age at the API's clock in words: "none", "under a minute", or whole minutes, hours or days)
and **Dead-lettered**, in a danger pill when above zero. A read that fails is one alert in the
system's words instead.

With nothing dead it says "No dead letters." Otherwise a callout says what a re-drive costs ("Fix the
cause before you re-drive: …"), and a table lists the page's dead letters: the event, when it was
raised (UTC), its attempts and its error, "(cut)" after an error the API cut. The event and the error
cells wrap anywhere (`.long-text`, `docs/design-system.md`), so one unbroken run narrows the table
instead of widening the page; an error is shown as text, never as markup. The pager below it is the
invoice list's.

Each row has **Re-drive**, a button named for its message ("Re-drive the invoices.paid.v1 message of
2026-12-07 09:30 UTC"). It is one click, without a confirmation: a re-drive deletes no message and
runs no credited handler again (it clears the row's last error and attempt count, which event 1302
logged when the message died), a repeat finds no dead letter, and the callout says what it costs.
While a re-drive runs every Re-drive button and the pager are disabled, and a second press sends
nothing. A success says "Message re-driven." in the notification area and reads the numbers and the
page again. Each row is keyed by its message's id, so the re-driven row leaves the table with its
button, and focus returns to the browser's starting point. A 404 or a 409 is one alert with the
API's sentence above the table, and the page is read again, so a message someone else re-drove
leaves the table.

The page does not refresh by itself: the numbers are those of its last read.
<!--#endif -->

## The sample dead letter

In Development the migration job writes one dead letter, so the operations have something to show
under `aspire run`. `OutboxSampleData.EnsureDeadLetterAsync` (called by `MigrationWorker`'s
`SeedOutboxSampleAsync`, beside the demo invoices and only in Development) adds it unless it is there:
type `samples.retired-event.v1`, payload `{}`, no attempts, and the error the processor itself writes
for an event type no deployment knows (`Outbox.UnknownEventType`). It is a real kind of row: what an
`unknown_type` dead letter is after an event type was removed while rows were in flight.
<!--#if (UseMultitenancy) -->
With multi-tenancy it belongs to the seed tenant, the seeded administrator's.
<!--#endif -->

Re-drive it to see what `unknown_type` means: the row turns pending, and the next poll finds no event
type of that name and dead-letters it again at once, with event 1302 (Critical) in the log and the
`trellis.outbox.dead_lettered` counter's reason `unknown_type`. It is Development data only: no other environment seeds it, the janitor
removes it after the dead-letter window like any other, and the next Development run writes it again.
Deleting the invoices sample (`remove-feature`) keeps it.

## Tests

- `OutboxRetryTests` (Integration, PostgreSQL): the re-drive through the use case writes what the
  runbook's statement writes and does not send the credited receipt again; a pending, a processed or
  an unknown message cannot be re-driven; a second re-drive finds nothing and of two at once one wins;
  the backlog counts what waits and what died and dates the oldest; the dead letters come oldest first
  in pages with a long error cut at 2,000 characters; `DeadLetter` carries no payload; the sample dead
  letter is written once and dies again when re-driven.
- `OutboxApiTests` (API): the list never carries a payload on the wire; a re-drive answers 204 and the
  same `Idempotency-Key` replays it.
- `EndpointMetadataTests` (API): each operation admits `outbox:operate` alone and refuses every other
  permission; the re-drive requires idempotency.
<!--#if (UseMultitenancy) -->
- `TenancyTests` (Integration): an operator sees and re-drives only their own tenant's dead letters.
<!--#endif -->
<!--#if (IncludeUI) -->
- `OutboxPageTests` (the page, no browser): every state above, the busy guard, an error shown as text,
  the page and its link for holders of the permission only; `ClientRoutesTests` holds the client's
  three requests to the committed contract.
<!--#endif -->

## Endpoints

| Method | Route | Permission | Answers |
|---|---|---|---|
| GET | `/api/v1/outbox` | outbox:operate | 200 `OutboxSummaryDto` |
| GET | `/api/v1/outbox/dead-letters` | outbox:operate | 200 a page of `DeadLetterDto` |
| POST | `/api/v1/outbox/dead-letters/{id}/redrive` | outbox:operate | 204; 404 `Outbox.DeadLetterNotFound`; 409 `Concurrency.Conflict` |

> When you change these operations, update this file. The CI docs-drift check asks for it when
> `Features/Outbox/` (the use cases and the endpoints), `Api.Contracts/Outbox/`, the adapter
> (`OutboxOperations.cs`), the sample seed (`OutboxSampleData.cs`), the port (`IOutboxOperations.cs`)
> or, with the UI, the page changes.
