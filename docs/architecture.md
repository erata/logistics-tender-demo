# Architecture

The application is a **modular monolith organized by technical responsibility**. One ASP.NET Core host handles tenders, offers and contracts. These workflows share a database and ship together. The domain rules live in a separate .NET library. The [solution](../LogisticsTenderDemo.slnx) also contains three test projects.

The most useful example is awarding a tender. One buyer action changes the tender status, marks one offer as the winner and records the decision. Keeping those writes together lets PostgreSQL commit or roll back all three in one transaction. See [ADR-2](decisions.md#adr-2-modular-monolith-with-two-projects) for the alternatives.

## Repository layout

The tree shows the main entry points. Paths under the web host are relative to [src/LogisticsTenderDemo](../src/LogisticsTenderDemo).

```text
LogisticsTenderDemo.slnx
src/
  LogisticsTenderDemo.Core/            Domain library
  LogisticsTenderDemo/                 ASP.NET Core host
    Program.cs                         Service registration, middleware and routes
    Components/
      Layout/                          Shared page shell and navigation
      Pages/                           Routable screens
      Shared/                          Forms, lists, cards and status messages
      AppComponent.cs                  Shared read, write and cancellation behavior
    Api/                               Read-only HTTP endpoints and error responses
    Auth/                              Demo accounts, optional Keycloak login, conversion from claims to Actor
    Services/                          Use cases, DTOs, provider adapter and notifications
    Integrations/                      Azure Blob Storage archive and Service Bus queue (optional)
    Data/
      Migrations/                      EF Core schema history and model snapshot
      AppDbContext.cs                  Entity mappings, indexes and constraints
      DbContextExtensions.cs           Visibility queries and conflict handling
      DemoData.cs                      Synthetic seed data
    Observability/                     OpenTelemetry registration
    Operations/                        Command-line tasks and database readiness
    Properties/                        Local launch profiles
    wwwroot/                           Static assets
tests/
  LogisticsTenderDemo.Tests/           Domain and isolated component tests
  LogisticsTenderDemo.IntegrationTests/ PostgreSQL, HTTP, page and concurrency tests
  LogisticsTenderDemo.E2ETests/        Playwright workflow in Chrome
scripts/                               Local setup, deployment and smoke checks
deploy/k8s/base/                       Infrastructure, migration job and web manifests
deploy/keycloak/                       Realm import for the optional Keycloak login
deploy/observability/                  Collector, Prometheus, Grafana and their Kubernetes manifests
deploy/azure-local/                    Queue definition for the Service Bus emulator
deploy/azure/                          Bicep templates for Azure Container Apps
.github/workflows/                     CI checks
docs/                                  Decisions, workflows and verification evidence
```

For build issues, start with [global.json](../global.json) for the SDK, [Directory.Build.props](../Directory.Build.props) for shared compiler settings and [Directory.Packages.props](../Directory.Packages.props) for package versions. The [Dockerfile](../Dockerfile) builds the container image. [compose.yaml](../compose.yaml) connects the database, migration step and web host locally.

## How this compares with Clean Architecture

Two different questions matter here. A monolith describes what deploys together. Clean Architecture describes which code may depend on which other code. A single deployment can follow either strict or relaxed dependency rules.

| Responsibility | Where it lives | Boundary in this solution |
|---|---|---|
| Domain | [Core](../src/LogisticsTenderDemo.Core) | No project or package references. State transitions can run without a web host or database. |
| Application | [Services](../src/LogisticsTenderDemo/Services) | Services orchestrate use cases and directly reference EF Core and the concrete database context. |
| Infrastructure | [Data](../src/LogisticsTenderDemo/Data) and [FakeSignatureProvider](../src/LogisticsTenderDemo/Services/FakeSignatureProvider.cs) | Persistence and the signature adapter share the host assembly with the services. |
| Presentation | [Components](../src/LogisticsTenderDemo/Components) and [Api](../src/LogisticsTenderDemo/Api) | Blazor and HTTP endpoints call the same application services. |

The following arrows show **code dependencies**. The project reference from the host to Core is enforced by the build. Arrows between folders inside the host describe conventions that reviewers must check.

```mermaid
flowchart LR
    subgraph Host["LogisticsTenderDemo"]
        UI["Components"] --> S["Application services"]
        API["Api"] --> S
        S --> D["Data / AppDbContext"]
        F["FakeSignatureProvider"]
    end
    S --> EF["EF Core"]
    D --> EF
    S --> C["Core / domain rules"]
    D --> C
    S --> Port["Core / ISignatureProvider"]
    F --> Port
```

**Where dependency inversion is used.** [ContractService](../src/LogisticsTenderDemo/Services/ContractService.cs) requests `ISignatureProvider` from Core. [Program.cs](../src/LogisticsTenderDemo/Program.cs) registers the simulated implementation. A replacement provider can implement that contract while the signature state machine stays in Core.

**Where the design departs from strict Clean Architecture.** [OfferService](../src/LogisticsTenderDemo/Services/OfferService.cs) uses `IDbContextFactory<AppDbContext>` and PostgreSQL's `FOR SHARE` directly. A strictly independent application layer would own a persistence interface and leave its EF implementation in infrastructure. Here, reading the lock, checking the deadline and committing the offer in one method makes their ordering easy to review. The cost is that testing the actual write path requires PostgreSQL.

**How far the modularity goes.** Tender, offer and contract are business concepts with explicit behavior. They share one context and can query each other's data. There are no independently enforced business modules or separate bounded contexts. The domain model uses ideas from domain-driven design, especially keeping invariants next to the state they protect.

## Structure

| Part | Responsibility | Must not |
|---|---|---|
| `LogisticsTenderDemo.Core` | Entities, state machines, domain exceptions, the `ISignatureProvider` port | Reference EF Core, ASP.NET Core or any package |
| `Services/` | Load, check permissions, call the domain, save, log, notify | Contain UI logic |
| `Data/` | Mapping, constraints, migrations, visibility filters, conflict translation | Decide business rules |
| `Components/` | Show state, collect input, call services | Access the database or be the only place that checks a permission |
| `Api/` | Two read-only endpoints and the mapping from exceptions to ProblemDetails | Have its own access rules |
| `Operations/` | `migrate`, `healthcheck` and `smoke` commands, readiness check | Duplicate the business workflow's rules |

Rules exist at three levels, each for a different reason. Form attributes give quick feedback, the domain decides, and database constraints protect against races and direct SQL.

## Who calls the API

In this project, **Minimal API** means ASP.NET Core maps HTTP routes to handlers using `MapGroup` and `MapGet`. **Application services** are C# classes in the same process. They implement operations such as listing offers, awarding a tender and approving a contract. [Program.cs](../src/LogisticsTenderDemo/Program.cs) registers them with dependency injection.

| Caller | Path to the application service | Result |
|---|---|---|
| [Blazor offer list](../src/LogisticsTenderDemo/Components/Shared/OfferList.razor.cs) | A sort event travels over the Blazor circuit. The server component calls `IOfferService.ListAsync` directly. | Updated offer cards |
| [HTTP client](../src/LogisticsTenderDemo/LogisticsTenderDemo.http) or a signed-in browser | [TenderApi](../src/LogisticsTenderDemo/Api/TenderApi.cs) maps `GET /api/tenders/{id}/offers` to the same `IOfferService.ListAsync`. | JSON |
| [Tender details page](../src/LogisticsTenderDemo/Components/Pages/TenderDetails.razor) | The buyer clicks the award button. The component calls `IOfferService.AwardAsync`. | A persisted decision and refreshed page |

The other GET route, `/api/tenders`, calls `TenderService.ListAsync`. Neither route accepts writes. [SmokeCheck](../src/LogisticsTenderDemo/Operations/SmokeCheck.cs) exercises HTTP access against the running app. [AccessTests](../tests/LogisticsTenderDemo.IntegrationTests/AccessTests.cs) verifies anonymous responses, hidden drafts and carrier isolation. No external partner application is connected.

To see the distinction, open the browser's Network panel and filter for `/api/tenders`. Sort the offers in Blazor, then open the [JSON endpoint](../README.md#try-the-read-only-api) in that browser session. Only the second action should produce a matching GET request.

## Authentication and access control

The [security guide](security.md) traces the user from sign-in to role and ownership checks. Blazor gets the identity from the circuit's authentication state. The API gets it from the HTTP request. Both paths convert claims to the same `Actor` before calling application services.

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

## Changing an award rule

Suppose a buyer asks to **allow awards only after closing**. This is a hypothetical change. Today both `Open` and `Closed` can move to `Awarded`. Follow one rule through the repository:

1. **Specify the behavior.** In [TenderRulesTests](../tests/LogisticsTenderDemo.Tests/TenderRulesTests.cs), cover rejection while open and success after closing. Check that a rejected award leaves the offer unmarked.
2. **Change the rule once.** [Tender.CanMove](../src/LogisticsTenderDemo.Core/Tender.cs) defines the legal transitions. `Tender.Award` checks ownership of the offer and applies the transition before marking the winner.
3. **Reflect it in the page.** In [TenderDetails](../src/LogisticsTenderDemo/Components/Pages/TenderDetails.razor), have `CanAward` consult the transition rule and retain the buyer check. A hidden button alone cannot protect a write.
4. **Review persistence.** [OfferService.AwardAsync](../src/LogisticsTenderDemo/Services/OfferService.cs) still checks the buyer role and saves the winner, status and audit entry together. This rule uses existing states, so it needs no schema migration or new API endpoint.
5. **Update the scenarios.** Close the tender before competing awards in [ConcurrencyTests](../tests/LogisticsTenderDemo.IntegrationTests/ConcurrencyTests.cs). Reconsider the test that races an early award against closing. Update the [browser workflow](../tests/LogisticsTenderDemo.E2ETests/TenderToSignatureTests.cs) and [business rules](business-workflows.md) together.

## A write, end to end

This sequence follows a successful award. A service rejects an invalid transition before saving. After a conflict the initiating page still requests fresh data through the service.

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
    N->>O: Notify subscribers for this tender
    O->>S: Reload visible data
    S-->>P: Award saved
    P->>S: Refresh tender details
    S->>D: Query current state
    D-->>S: Rows
    S-->>P: Updated details or refresh error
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
- **Metrics.** [`WorkflowMetrics`](../src/LogisticsTenderDemo/Services/WorkflowMetrics.cs) counts submitted offers, awards, award conflicts, signature outcomes, failed signature requests and duplicate events, and measures the provider call. ASP.NET Core, Blazor, Npgsql and the runtime add their own metrics.
- **Traces.** Each workflow step has a span with its IDs, below the Blazor or HTTP span and above the SQL commands.

[TelemetrySetup](../src/LogisticsTenderDemo/Observability/TelemetrySetup.cs) registers OpenTelemetry for all three signals and exports over OTLP only when `OTEL_EXPORTER_OTLP_ENDPOINT` is set. The optional Compose and Kubernetes stack with collector, Prometheus, Jaeger, Loki, Grafana and alert rules is described in [observability.md](observability.md). Without it, `dotnet-counters monitor --name LogisticsTenderDemo --counters LogisticsTenderDemo.Workflow` still reads the counters.

## Azure integrations

Two optional adapters in [Integrations](../src/LogisticsTenderDemo/Integrations) connect the workflow to Azure. `BlobContractArchive` stores archive copies, and `ContractArchiveService` with its worker decides what to archive. `SignatureEventQueue` and `SignatureEventConsumer` carry signature events through Service Bus to the existing `ContractService.HandleSignatureEventAsync`. Services do not know whether a queue is in between. Each adapter is registered only when its setting is present, locally with emulators and in Azure with a managed identity. See [azure.md](azure.md) and [ADR-14](decisions.md#adr-14-azure-services-behind-configuration-emulators-locally).

## Scaling out

The database already protects the business rules across processes. A second web replica would still need:

1. **Session affinity**, so that a reconnecting browser reaches the pod with its circuit. If that pod stops, the page state is lost anyway.
2. **A distributed change notification**, for example PostgreSQL `LISTEN/NOTIFY`, behind `TenderChangeNotifier`. Without it, pages on the other replica show old data until the next reload. They still cannot save a conflicting change.
3. **Rolling updates** with backward-compatible migrations, because old and new code would run together.

Data Protection keys are already in the database, so every replica could read the login cookie. A Redis backplane would not help: it distributes hub messages, but does not move circuits.

## Before production

This is a local case study. A production system would need at least:

- HTTPS, secure cookies, a hardened identity provider with lockout, and encrypted Data Protection keys
- Database backups with a tested restore and a database user without schema permissions for the web app. The [Azure templates](azure.md#deploy-to-azure) already keep secrets in Key Vault and use a managed identity, but still use public endpoints instead of private networking.
- An outbox, limited retries, signed webhooks and reconciliation for a real signature provider, plus a legal review
- Durable, access-controlled telemetry storage, alert routing to an on-call rotation, and an alert for contracts that stay `SignaturePending` too long
- Idempotent offer submissions and paging
- Load tests, an accessibility audit, and a plan for more than one replica
