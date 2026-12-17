# Architecture decisions

Short records: context, decision, consequence. All decisions are for a small local learning project.

## ADR-1: Interactive Server, enabled per page

**Context.** Blazor offers static SSR, Interactive Server, WebAssembly and Auto.
**Decision.** Interactive Server for pages with events (`Tenders.razor`, `TenderDetails.razor`, `ContractPage.razor`). Static SSR for `Home.razor` and `Login.razor`. Login *must* be static, because a cookie needs an HTTP response.
**Consequence.** Components call services directly, with no API layer and no second set of client models. The price is a permanent connection and server memory for every open page, and no offline use.

## ADR-2: Modular monolith with two projects

**Decision.** `LogisticsTenderDemo.Core` has the rules and no package references. `LogisticsTenderDemo` has the UI, API, services and EF Core. There is no separate Infrastructure project, no mediator and no repository wrapper: `DbContext` already is a unit of work with repositories.
**Why not microservices.** Awarding changes a tender, an offer and the audit history together. In one database this is one transaction. Split into services, it would need sagas and compensation, with no benefit at this size.
**Consequence.** If a second UI or a worker appears, the service folder can move to its own project.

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

**Consequence.** The second user gets a clear conflict message. Nothing is overwritten silently.

## ADR-6: Signature provider behind an interface, simulated only

**Decision.** `ISignatureProvider` is the port and `FakeSignatureProvider` the adapter. The request ID is committed before the provider is called, and no transaction is open during the call. Results arrive as events with a unique ID, stored in the same transaction as the state change. There is no public callback endpoint.
**Known gap.** If the process stops between "saved" and "sent", the contract stays `SignaturePending`. The user can press *Send request again*, which uses the same request ID and idempotency key. A real integration would automate this with an outbox table and a background worker, plus a reconciliation job that asks the provider for the state of old pending requests.

## ADR-7: Cookie login with fixed demo accounts

**Decision.** Three accounts (one buyer, two carriers) share one password that is generated locally. Services check role and ownership on the server. The carrier name comes from the cookie, never from the form.
**Why not ASP.NET Core Identity.** Registration, password reset and user tables would add many files and teach little about this workflow.
**Consequence.** Local use only. There is no lockout, no password change and no HTTPS. Data Protection keys are stored unencrypted in the same database, so logins survive restarts; a real system would encrypt them.

## ADR-8: Local Kubernetes with one web replica

**Decision.** One image for all environments, plain Kustomize manifests, access through `port-forward`, image pull policy `Never`. Scripts need an explicit context and accept only known local names with a loopback or private API address.
**Why one replica.** A circuit lives in the memory of one pod. More replicas would need session affinity so that reconnects reach the same pod, and users on a stopped pod would still lose their page state. A Redis backplane distributes SignalR hub messages. It does **not** move circuits. `TenderChangeNotifier` is also in-process and would need a message channel such as PostgreSQL `LISTEN/NOTIFY`.

## ADR-9: Smoke check inside the application image

**Decision.** `dotnet LogisticsTenderDemo.dll smoke` runs the same end-to-end check in every environment. It refuses to run unless `Demo__SmokeEnabled=true`.
**Consequence.** One check instead of one per shell. Test code is part of the image, which is acceptable for a demo but not for a product. The workflow steps call the services and do not click in a browser.
