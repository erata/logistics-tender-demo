# Architecture decisions

Short records: context, decision, consequence. The scope is a local case study with few users, with optional Azure services. [architecture.md](architecture.md) shows how the parts work together.

## ADR-1: Interactive Server, enabled per page

**Context.** Blazor offers static SSR, Interactive Server, WebAssembly and Auto.
**Decision.** Interactive Server for pages with events (`Tenders.razor`, `TenderDetails.razor`, `ContractPage.razor`). Static SSR for `Home.razor` and `Login.razor`. Login *must* be static, because a cookie needs an HTTP response.
**Consequence.** Components call services directly, with no API layer and no second set of client models. The price is a permanent connection and server memory for every open page, and no offline use.

## ADR-2: Modular monolith with two projects

**Context.** Awarding a tender changes the tender, the winning offer and the audit history in one transaction. Splitting those writes across independently owned databases would introduce partial failure and recovery work.

**Decision.** Keep two production projects. `LogisticsTenderDemo.Core` owns the domain rules. `LogisticsTenderDemo` hosts the UI, API, services and persistence. Group files by responsibility so a developer can find all routes, mappings or operational commands in one place. A feature change may touch several folders. The [award example](architecture.md#changing-an-award-rule) shows the trade-off.

**Alternatives considered**

- **Separate Application and Infrastructure assemblies.** Stronger dependency checks would require moving EF queries and locking behind application-owned interfaces. The current workflows benefit from keeping transaction boundaries visible in the service methods.
- **Generic repository.** EF Core already tracks the changes saved together. A common CRUD interface would still need special operations for filtered projections, row locks and conflict handling.
- **Mediator.** A direct call from a page to a named service method keeps the call path short. A mediator would become useful if many commands needed the same validation, authorization or logging pipeline.
- **Feature folders.** Grouping files under Tenders, Offers and Contracts could reduce navigation as each workflow grows. Shared queries and cross-feature transactions would still need explicit ownership.

**When to revisit.** If a worker needs the same use cases without the web host, first identify their dependencies on EF Core, notifications and provider adapters. Extract the shared operations and define narrow interfaces where implementations need to vary. Moving the service files alone would leave those dependencies in place.

## ADR-3: `IDbContextFactory`, one context per operation

**Context.** In Interactive Server a DI scope lives as long as the circuit. A scoped `DbContext` would live for hours, keep stale tracked entities, and fail when two events overlap, because it is not thread-safe.
**Decision.** Every service method creates and disposes its own context. Lists use projections and `AsNoTracking`.
**Consequence.** No tracked state survives between two clicks. The database is the only source of truth.

## ADR-4: Migrations run as a separate step

**Decision.** The image has a `migrate` command. Native scripts, the Compose `migrate` service and the Kubernetes Job all use it. The web app never migrates on startup. `/health/ready` fails while a migration is missing.
**Consequence.** A failed migration stops the rollout before the new web version starts. During a real rolling update, old and new code would overlap, so schema changes would have to be backward compatible. Here the Deployment uses `Recreate`.

## ADR-5: Explicit state machines and optimistic concurrency

**Decision.** `Tender.CanMove` and `Contract.CanMove` list every allowed transition. PostgreSQL's `xmin` is the concurrency token. A partial unique index allows only one winner per tender.
**Exceptions with row locks.** Two places need more than `xmin`:
- Submitting an offer takes `FOR SHARE` on the tender. The insert does not change the tender row, so `xmin` alone would not notice a tender that closes at the same moment.
- A signature event takes `FOR UPDATE` on the contract. A parallel duplicate then waits and is recognised as a duplicate instead of failing with a conflict.

**Consequence.** The second user gets a clear conflict message. Nothing is overwritten silently. The rules depend on PostgreSQL features, so another database would need different mechanisms. All races and their tests are listed in [concurrency.md](concurrency.md).

## ADR-6: Signature provider behind an interface, simulated only

**Decision.** `ISignatureProvider` is the port and `FakeSignatureProvider` the adapter. The request ID is committed before the provider is called, and no transaction is open during the call. Results arrive as events with a unique ID, stored in the same transaction as the state change. There is no public callback endpoint.
**Known gap.** If the process stops between "saved" and "sent", the contract stays `SignaturePending`. The user can press *Send request again*, which uses the same request ID and idempotency key. A real integration would automate this with an outbox table and a background worker, plus a reconciliation job that asks the provider for the state of old pending requests.

## ADR-7: Cookie login with fixed demo accounts

The original decision below still applies to the default mode. The [optional Keycloak profile](keycloak.md) moves credential validation to an external process without changing the application services. The host selects exactly one login path at startup. Separate cookie schemes keep a demo session from granting access in OIDC mode.

**Decision.** Three accounts (one buyer, two carriers) share one password that is generated locally. Services check role and ownership on the server. The carrier name comes from the cookie, never from the form.
**Why not ASP.NET Core Identity.** Registration, password reset and user tables would add many files that have nothing to do with the workflow.
**Consequence.** Local use only. There is no lockout, no password change and no HTTPS. Data Protection keys are stored unencrypted in the same database, so logins survive restarts; a real system would encrypt them.

## ADR-8: Local Kubernetes with one web replica

**Decision.** One image for all environments, plain Kustomize manifests, access through `port-forward`, image pull policy `Never`. Scripts need an explicit context and accept only known local names with a loopback or private API address.
**Why one replica.** A circuit lives in the memory of one pod. More replicas would need session affinity so that reconnects reach the same pod, and users on a stopped pod would still lose their page state. A Redis backplane distributes SignalR hub messages. It does **not** move circuits. `TenderChangeNotifier` is also in-process and would need a message channel such as PostgreSQL `LISTEN/NOTIFY`.

## ADR-9: Smoke check inside the application image

**Decision.** `dotnet LogisticsTenderDemo.dll smoke` runs the same end-to-end check in every environment. It refuses to run unless `Demo__SmokeEnabled=true`.
**Consequence.** One check instead of one per shell. Test code is part of the image, which is acceptable for a demo but not for a product. The workflow steps call the services and do not click in a browser.

## ADR-10: The result of a write does not depend on the read after it

**Context.** Pages reload after every change. A failed reload was reported as a failed change, which invited users to submit an offer twice. It also replaced the real reason when the change itself was rejected. Notifications that arrived during an own change were ignored and could be lost.
**Decision.** `AppComponent` has separate paths and messages for changes and loads. Every load has a number, and only the newest one may change the page. Notifications always start a load. After a failed load, changes on that page are disabled until a refresh succeeds: the database check protects the current state, but cannot know that the user decided on an old list.
**Consequence.** A page may read twice after its own change. A state management library was not needed.

## ADR-11: One notification for a tender, its offers and its contract

**Decision.** `TenderChangeNotifier` carries only a tender ID. `ContractService` publishes the tender of the contract after each commit, and pages reload what they show.
**Why not one event per change type.** Pages would have to know which events matter to them. A reload from the database is always correct.
**Consequence.** Some pages reload although nothing changed for them. With few users this is cheap.

## ADR-12: The deadline limits offers, not the status

**Decision.** A tender stays `Open` after its deadline until the buyer closes or awards it. `Tender.AcceptsOffers` is the one rule for domain and page. See [business-workflows.md](business-workflows.md#the-submission-deadline).
**Consequence.** No background job is needed. Lists show such a tender as `Open` next to its past deadline.

## ADR-13: OpenTelemetry over OTLP, export only when configured

**Decision.** The app registers OpenTelemetry for traces, metrics and logs and exports over OTLP to a collector when `OTEL_EXPORTER_OTLP_ENDPOINT` is set. The collector forwards metrics to Prometheus, traces to Jaeger and logs to Loki. The app has no `/metrics` endpoint.
**Alternatives.** A Prometheus scrape endpoint in the app covers metrics only and needs a pre-release exporter package. Exporting straight to each backend would put three addresses and their failure handling into the app.
**Consequence.** One protocol and one address for the app, and the backends can change without a code change. The local stack has one more container. Without the variable nothing is exported, so tests and the default Compose stack behave as before. See [observability.md](observability.md).

## ADR-14: Azure services behind configuration, emulators locally

**Decision.** Signed contracts are archived to Azure Blob Storage and signature events can go through an Azure Service Bus queue. Both are switched on by configuration only: a connection string to Azurite and the Service Bus emulator locally, an endpoint with a managed identity in Azure. The archive is written by a background worker after the signature, create-only, and its blob name is then saved on the contract.
**Alternatives.** Uploading inside the signature transaction is impossible, because a blob cannot join it, and would make the signature depend on storage. An outbox table would give exactly-once handover to the queue, but is more code than this demo needs; the queue path relies on the existing idempotent handler instead. A file-system archive or an in-process channel would hide the behaviour of the real services.
**Consequence.** The same code runs against emulators and Azure, and the tests use Azurite through Testcontainers. Without configuration the app behaves as before. A contract can be signed and not yet archived for up to one worker interval, which the contract page shows. The Service Bus emulator needs a license acceptance, so its tests are opt-in. See [azure.md](azure.md).
