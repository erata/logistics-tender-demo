# Architecture

How the application is built and how a request moves through it. The reasons and alternatives behind each choice are in [decisions.md](decisions.md).

## Structure

| Part | Responsibility | Must not |
|---|---|---|
| `LogisticsTenderDemo.Core` | Entities, state machines, domain exceptions, the `ISignatureProvider` port | Reference EF Core, ASP.NET Core or any package |
| `Services/` | Load, check permissions, call the domain, save, log, notify | Contain UI logic |
| `Data/` | Mapping, constraints, migrations, visibility filters, conflict translation | Decide business rules |
| `Components/` | Show state, collect input, call services | Access the database or be the only place that checks a permission |
| `Api/` | Two read-only endpoints and the mapping from exceptions to ProblemDetails | Have its own access rules |
| `Operations/` | `migrate`, `healthcheck` and `smoke` commands, readiness check | |

Dependencies point inwards: `Components` and `Api` → `Services` → `Core`.

Rules exist at three levels, each for a different reason. Form attributes give quick feedback, the domain decides, and database constraints protect against races and direct SQL.

## The main choices

| Question | Short answer | Record |
|---|---|---|
| Why a modular monolith? | Awarding changes a tender, an offer and the audit history together. In one database that is one transaction. | [ADR-2](decisions.md#adr-2-modular-monolith-with-two-projects) |
| Why Interactive Server? | Few users, many forms and a database on the server side. WebAssembly would need an API only for the UI. | [ADR-1](decisions.md#adr-1-interactive-server-enabled-per-page) |
| Why do components call services directly? | They already run on the server. HTTP would add serialization and a second set of models, but no protection: the services check permissions in both cases. | [ADR-1](decisions.md#adr-1-interactive-server-enabled-per-page) |
| Why `IDbContextFactory`? | A DI scope lives as long as the circuit. A scoped context would hold old data and fail when two events overlap. | [ADR-3](decisions.md#adr-3-idbcontextfactory-one-context-per-operation) |
| Why PostgreSQL-specific mechanisms? | `xmin`, partial unique indexes and row locks enforce the rules where all processes meet. | [ADR-5](decisions.md#adr-5-explicit-state-machines-and-optimistic-concurrency) |
| Why save a signature request before the call? | A failed call can then be repeated with the same ID. The other order could lose a request that the provider already accepted. | [ADR-6](decisions.md#adr-6-signature-provider-behind-an-interface-simulated-only) |
| Why one web replica? | Circuits and the change notifier live in process memory. | [ADR-8](decisions.md#adr-8-local-kubernetes-with-one-web-replica) |

`ContractService` covers the contract and its signature. It was not split: both work on the same aggregate and share the transition, audit and notification code.

## A write, end to end

```mermaid
sequenceDiagram
    participant P as Page (AppComponent.ChangeAsync)
    participant S as Service
    participant D as PostgreSQL
    participant N as TenderChangeNotifier
    participant O as Other open pages
    P->>S: change(actor, ...)
    S->>S: check role, call the domain
    S->>D: save state and audit entry, commit
    S->>S: log and count the confirmed result
    S->>N: Publish(tenderId)
    N->>O: reload from the database
    S-->>P: saved, or DomainException
    P->>D: refresh, also after a failure
    P->>P: show the result of the change and of the refresh separately
```

Logging, counting and publishing happen after the commit. If the commit fails, there is no success message and no notification.

## Page state

`AppComponent` is the base class of every component that calls a service. It keeps two results apart:

- **`ActionError`**: why the last change was rejected. A failed refresh never replaces it.
- **`LoadError`**: why the newest read failed. If the page already shows data, the user sees a warning that it may be outdated. After an own change the warning says that the change was saved. Decisions such as an award are disabled until a refresh succeeds, and the warning has a button for it.

Reads can overlap, for example when a notification arrives during an own change. Every load gets a number, and only the newest one may change the page. This applies to data and to errors. A notification is never skipped, so a page may read twice after its own change. The second query is the price for not losing another user's change.

When a component is disposed, it unsubscribes first and then cancels its pending operations.

## Errors

| Exception | API | Page |
|---|---|---|
| `NotFoundException` | 404 | Message |
| `ForbiddenException` | 403 | Message |
| `ConflictException` | 409 | Message and current state |
| `RuleViolationException` | 422 | Message |
| `ProviderUnavailableException` | No endpoint calls the provider | Message with the next step, details in the log |
| Anything else | 500 without details | Generic message, details in the log |

## Observability

- **Logs** are structured and carry the trace ID that the response header `X-Correlation-ID` shows. They contain IDs and status names, but no prices, passwords or connection strings.
- **Health.** `/health/live` checks only the process. `/health/ready` also checks the database and its migrations.
- **Metrics.** [`WorkflowMetrics`](../src/LogisticsTenderDemo/Services/WorkflowMetrics.cs) counts submitted offers, awards, award conflicts, failed signature requests and duplicate events with the built-in `System.Diagnostics.Metrics`. No exporter is installed.

To read the counters locally: `dotnet-counters monitor --name LogisticsTenderDemo --counters LogisticsTenderDemo.Workflow`. In production, the OpenTelemetry SDK would export them after `AddMeter(WorkflowMetrics.MeterName)`, next to the metrics of ASP.NET Core and Npgsql. Useful alerts would be a rise in failed signature requests and contracts that stay `SignaturePending` for too long.

## Scaling out

The database already protects the business rules across processes. A second web replica would still need:

1. **Session affinity**, so that a reconnecting browser reaches the pod with its circuit. If that pod stops, the page state is lost anyway.
2. **A distributed change notification**, for example PostgreSQL `LISTEN/NOTIFY`, behind `TenderChangeNotifier`. Without it, pages on the other replica show old data until the next reload. They still cannot save a conflicting change.
3. **Rolling updates** with backward-compatible migrations, because old and new code would run together.

Data Protection keys are already in the database, so every replica could read the login cookie. A Redis backplane would not help: it distributes hub messages, but does not move circuits.

## Before production

This is a local case study. A production system would need at least:

- HTTPS, secure cookies, a real identity provider with lockout, and encrypted Data Protection keys
- Managed secrets, database backups with a tested restore, and a database user without schema permissions for the web app
- An outbox, limited retries, signed webhooks and reconciliation for a real signature provider, plus a legal review
- Exported logs, metrics and traces with alerts
- Idempotent offer submissions and paging
- Load tests, an accessibility audit, and a plan for more than one replica
