# Learning guide

Start with the [repository layout](architecture.md#repository-layout) and [dependency diagram](architecture.md#how-this-compares-with-clean-architecture). Then trace one offer from the form to PostgreSQL. At each step, ask whether the code is handling user input, coordinating a use case, enforcing a business rule or storing data.

For developers who know C# and Angular and want to understand this code base. Every topic names the problem, the place in this repository, the trade-off and an exercise. Reference documentation is in [architecture.md](architecture.md) and [concurrency.md](concurrency.md).

Read these files first:

1. [`TenderDetails.razor`](../src/LogisticsTenderDemo/Components/Pages/TenderDetails.razor): a page with lifecycle, events and child components
2. [`OfferList.razor.cs`](../src/LogisticsTenderDemo/Components/Shared/OfferList.razor.cs): parameters, loading and live updates
3. [`AppComponent.cs`](../src/LogisticsTenderDemo/Components/AppComponent.cs): how pages read, write and report errors
4. [`OfferService.cs`](../src/LogisticsTenderDemo/Services/OfferService.cs): queries, transactions and concurrency
5. [`Contract.cs`](../src/LogisticsTenderDemo.Core/Contract.cs): the state machine
6. [`Program.cs`](../src/LogisticsTenderDemo/Program.cs): how everything is connected

Contents: [1 Render modes](#1-render-modes) · [2 Components](#2-components-and-lifecycle) · [3 One click, end to end](#3-one-click-end-to-end) · [4 DI, circuit and DbContext](#4-di-lifetime-circuit-and-dbcontext) · [5 Angular and Blazor](#5-angular-and-blazor) · [6 Domain](#6-domain-rules-and-state-machines) · [7 Concurrency](#7-transactions-and-concurrency) · [8 Adapter and idempotency](#8-adapter-and-idempotency) · [9 EF Core](#9-ef-core-tracking-and-projection) · [10 Security](#10-security) · [11 .NET versions](#11-net-6-to-net-10) · [12 Docker](#12-docker-and-compose) · [13 Kubernetes](#13-kubernetes) · [14 Cloud](#14-azure-locally-and-in-the-cloud) · [15 Service design](#15-application-services) · [16 Testing](#16-unit-tests-and-integration-tests) · [17 Monitoring](#17-monitoring) · [18 Debugging exercises](#18-debugging-exercises) · [19 Self-check](#19-self-check)

---

## 1. Render modes

| Mode | Where C# runs | Good for | Price |
|---|---|---|---|
| Static SSR | Server, once per request | Reading, forms that post | No `@onclick` |
| Interactive Server | Server, for as long as the page is open | Internal tools, direct access to services | Connection and memory per user, every click is a round trip |
| Interactive WebAssembly | Browser | Offline, many users | Download size, needs an API, code is visible to users |
| Interactive Auto | Server first, WebAssembly on later visits | Fast start and later independence | Every component must work in both places |

This app uses the first two. [`Home.razor`](../src/LogisticsTenderDemo/Components/Pages/Home.razor) has no events and stays static. [`Tenders.razor`](../src/LogisticsTenderDemo/Components/Pages/Tenders.razor) has `@rendermode InteractiveServer`. [`Login.razor`](../src/LogisticsTenderDemo/Components/Pages/Login.razor) must be static: a cookie is an HTTP response header, and a circuit has no HTTP response.

**Prerendering.** An interactive page is first rendered to HTML, then rendered again in the circuit. So `OnInitializedAsync` runs **twice**. Reads are harmless there, writes are a bug.

Prerendering has a second trap: the page is visible *before* the circuit is connected. A click then does nothing, and a form is posted by the browser itself, which ends with "400 Bad Request". `AppComponent.ButtonsDisabled` keeps buttons disabled until `RendererInfo.IsInteractive` is true.

**Exercise.** Write a log line in `Tenders.OnInitializedAsync` and load the page: it appears twice. Change the render mode to `@(new InteractiveServerRenderMode(prerender: false))` and compare. What does the user see while the page loads now?

Docs: [Blazor render modes](https://learn.microsoft.com/aspnet/core/blazor/components/render-modes)

## 2. Components and lifecycle

```mermaid
flowchart TD
    A[SetParametersAsync] --> B["OnInitialized(Async): once per instance"]
    B --> C["OnParametersSet(Async): after every parent render"]
    C --> D[Render]
    D --> E["OnAfterRender(Async): browser DOM exists"]
    D -->|event or new parameters| C
    D --> F[Dispose]
```

**Data goes down, events go up.**

```razor
<OfferCard @key="offer.Id" Offer="offer" OnSelect="OnAward" />   @* parent: OfferList.razor *@

[Parameter, EditorRequired] public OfferDto Offer { get; set; }  // child: OfferCard.razor
[Parameter] public EventCallback<OfferDto> OnSelect { get; set; }
```

`EventCallback` also renders the component that handles the event. A plain `Action` does not.

**`OnParametersSetAsync`, not `OnInitializedAsync`, for route IDs.** When a parent passes a new ID, Blazor keeps the child instance and changes only the parameter, so `OnInitialized` does not run again. `OfferList` and `TenderDetails` compare the new ID with the loaded one and reload only if it changed. A detail worth knowing: this app sets the render mode per page, and there a link from one tender to another creates a *new* page instance. With a global render mode, the page instance is reused. `OnParametersSetAsync` is correct in both cases.

**`@key`** connects a rendered element to an item. Without it, Blazor matches by position, and after sorting a component could keep the state of a different item.

**`StateHasChanged`** is not needed after an event handler, because Blazor renders automatically. It is needed when something outside Blazor starts the work. `OfferList.OnTenderChanged` is called from another user's thread, so it uses `InvokeAsync` first.

**Inline or split.** `TenderList.razor` keeps its code in the same file. `OfferList` uses `.razor` plus `.razor.cs`, because it has more logic. Both compile to one class.

**Forms.** `EditForm` with `DataAnnotationsValidator` checks the attributes of `OfferInput`. `@bind-Value` keeps input and property in sync. The service checks the rules again, because it cannot trust its caller.

**Reads, writes and double clicks.** [`AppComponent`](../src/LogisticsTenderDemo/Components/AppComponent.cs) handles them in one place.

- `ChangeAsync` runs a write and then a refresh, and reports both separately. Imagine one `try` around both: the offer is saved, the refresh fails, the page says "failed", and the user submits the offer again.
- `LoadAsync` separates *reading* from *applying*. Between the two, it checks whether a newer load has started. A component has one thread at a time, but every `await` lets another event in.
- `Busy` is set before the first `await`, so a second click returns at once.

**What could go wrong:** code after an `await` that uses a parameter or a field assumes that nothing has changed. In a circuit, that is never certain.

**Disposal.** A page can disappear while a query runs. `AppComponent.Dispose` unsubscribes and cancels the token. Blazor does not stop the running method, so results after disposal must be harmless.

**Debugging a component.** Set a breakpoint in the handler, as in any C# code. Check in this order: Does the browser show an open WebSocket `_blazor` in the network tab? Is `@rendermode` there? Is the parameter what you expect? Is the exception in the server log?

**Exercise.** Remove `@key` from `OfferList.razor`. Add a text box to `OfferCard` (`<input @bind="_note" />`), type into one card and change the sort order. Explain what you see, then put the key back.

Docs: [Component lifecycle](https://learn.microsoft.com/aspnet/core/blazor/components/lifecycle)

## 3. One click, end to end

What happens when the buyer presses **Award**:

```mermaid
sequenceDiagram
    participant B as Browser
    participant C as Circuit (TenderDetails)
    participant S as OfferService
    participant D as PostgreSQL
    participant O as Other open pages
    B->>C: click over SignalR
    C->>C: OfferCard.OnSelect, OfferList.OnAward, ChangeAsync
    C->>S: AwardAsync(actor, offerId)
    S->>D: read offer and tender
    S->>S: Tender.Award checks the rules
    S->>D: BEGIN, UPDATE tender WHERE xmin = old, UPDATE offer, INSERT audit, COMMIT
    alt somebody was faster
        D-->>S: unique index violation or 0 rows updated
        S-->>C: ConflictException
    else saved
        S->>O: TenderChangeNotifier.Publish(tenderId)
    end
    C->>D: read the current state again
    C-->>B: only the changed DOM parts
```

Files in this order: `OfferCard.razor`, `OfferList.razor`, `TenderDetails.razor` (`AwardAsync`), `AppComponent.ChangeAsync`, `OfferService.AwardAsync`, `Tender.Award`, `DbContextExtensions.SaveOrConflictAsync`.

**Exercise.** Start natively and set a breakpoint in each file. Then set `Microsoft.EntityFrameworkCore.Database.Command` to `Information` in `appsettings.Development.json` and find the `UPDATE` with `xmin` in its `WHERE`.

## 4. DI lifetime, circuit and DbContext

A **circuit** is the server-side state of one open page: component instances, scoped services and the last rendered output. SignalR carries events up and DOM changes down. If the process stops, the circuit is gone.

| Lifetime | In a web API | In Interactive Server |
|---|---|---|
| Singleton | One for the process | The same: **shared by all users** |
| Scoped | One per HTTP request | One per **circuit**, often for hours |
| Transient | New every time | The same |

A scoped `DbContext` is normal in an API. In a circuit it would live too long and would be used by overlapping events. So services inject a factory:

```csharp
// API habit                                    // This project
class OfferService(AppDbContext db)             class OfferService(IDbContextFactory<AppDbContext> dbFactory)
                                                await using var db = await dbFactory.CreateDbContextAsync(ct);
```

`TenderChangeNotifier` is a singleton. It may hold event subscriptions but never user data. Pages must unsubscribe in `Dispose`, or the singleton keeps dead pages in memory.

**Exercise.** On a branch, inject `AppDbContext` into `TenderService` instead of the factory. Call `ListAsync` and `GetDashboardAsync` at the same time with `Task.WhenAll`. Which exception do you get, and why?

Docs: [Blazor with EF Core](https://learn.microsoft.com/aspnet/core/blazor/blazor-ef-core)

## 5. Angular and Blazor

This is a comparison for understanding. There is no Angular code in this repository. The examples use Angular 22 (June 2026).

| Angular | Blazor | Same idea? |
|---|---|---|
| Standalone component | `.razor` component | Yes |
| `input()` / `input.required()` | `[Parameter]` / `[EditorRequired]` | Yes. `[EditorRequired]` is only a build warning. |
| `output()` | `EventCallback<T>` | Yes |
| `@if`, `@for (...; track id)` | `@if`, `@foreach` with `@key` | Yes |
| `signal()`, `computed()` | Field, C# property | Partly: Blazor does not track reads |
| `effect()` | **No direct match** | Lifecycle methods and event handlers do this work |
| `OnPush`, zoneless | `ShouldRender` | Partly: see below |
| RxJS | `async`/`await`, `IAsyncEnumerable`, events | **No one-to-one match** |
| Route guard | `[Authorize]` | Similar, but enforced on the server |
| `inject(Service)` | `@inject` or constructor | Yes, with different lifetimes |

**NgModule and standalone (old and new).**

```ts
@NgModule({ declarations: [OfferCard], imports: [CommonModule] }) export class OfferModule {}  // legacy

@Component({ selector: 'offer-card', imports: [OfferBadge], template: `...` })                 // current
export class OfferCard {}
```

Standalone is the default since v19, and the Angular team recommends it for new code. Blazor has no modules: a component is visible when its namespace is imported, see `_Imports.razor`.

**Control flow.** `*ngIf` and `*ngFor` are deprecated since v20. Use the built-in blocks.

```html
<offer-card *ngFor="let o of offers; trackBy: byId" [offer]="o" />          <!-- legacy -->
@for (o of offers(); track o.id) { <offer-card [offer]="o" /> }             <!-- current -->
```

```razor
@foreach (var o in offers) { <OfferCard @key="o.Id" Offer="o" /> }          @* Blazor *@
```

**Signals, RxJS and inputs.**

```ts
export class OfferList {
  offers = input.required<Offer[]>();                       // legacy style: @Input() offers
  selected = output<Offer>();                               // legacy style: @Output() + EventEmitter
  sort = signal<'price' | 'days'>('price');
  sorted = computed(() => [...this.offers()].sort(by(this.sort())));  // cached, recalculated when needed
  log = effect(() => console.log(this.sorted().length));    // side effects only, not for copying state
}
```

Signals hold a *current value*. RxJS describes *events over time*, with operators such as `debounceTime` and `switchMap`. They work together through `toSignal` and `toObservable`. Decorator inputs remain supported.

`AppComponent.LoadAsync` solves the `switchMap` problem by hand: `_loadNumber` ignores a slow answer, or a late error, of an old request.

**Change detection.** Since v21, new Angular apps run without Zone.js ("zoneless"). Since v22, components without a setting use `OnPush`, and the old behaviour is called `Eager`. Angular re-checks a view when a signal in its template changes. Blazor re-renders a component after its own events and when its parent passes parameters. No value is tracked. `ShouldRender` can skip a render, but you rarely need it.

**Forms.** Angular has template-driven forms, reactive forms, and Signal Forms (introduced in v21 as experimental, stable in v22). `EditForm` is closest to template-driven forms: a model, two-way binding and validators.

> **Angular Signals and SignalR have nothing in common except the name.** Signals are reactive values inside the browser. SignalR is a network connection between browser and server. Blazor Server sends clicks and DOM changes through SignalR.

**Exercise.** Write `OfferCard` and `OfferList` in an Angular playground from memory. Then list three things that Blazor does on the server and Angular does in the browser.

Docs: [components](https://angular.dev/guide/components), [control flow](https://angular.dev/guide/templates/control-flow), [signals](https://angular.dev/guide/signals), [zoneless](https://angular.dev/guide/zoneless), [Signal Forms](https://angular.dev/guide/forms/signals/overview), [RxJS interop](https://angular.dev/ecosystem/rxjs-interop), [NgModules](https://angular.dev/guide/ngmodules/overview)

## 6. Domain rules and state machines

```mermaid
stateDiagram-v2
    state Tender {
        [*] --> Draft
        Draft --> Open: deadline in the future
        Open --> Closed
        Open --> Awarded: select winner
        Closed --> Awarded: select winner
    }
    state Contract {
        [*] --> Draft_
        Draft_ --> Approved
        Approved --> SignaturePending: attempt 1
        SignaturePending --> Signed
        SignaturePending --> Failed
        Failed --> SignaturePending: retry, new request ID
    }
```

Setters are private, so `tender.Status = ...` does not compile outside the class. Every change goes through a method such as `Award`, and `CanMove` is one table that a test can check completely.

Rules exist at three levels, each for a different reason: the form gives quick feedback, the domain decides, and the database protects against races and direct SQL.

**Trade-off.** Rich entities need more code than public setters. They pay off when an invalid state would be expensive.

**Exercise.** Add the status `Cancelled` for tenders, reachable from `Draft` and `Open`. Start with the test in `TenderRulesTests.cs`. You also need a migration. Why?

## 7. Transactions and concurrency

**Problem.** Two buyers press *Award* for different offers at the same moment. Both read `Open`, both write. Without protection, the last one wins silently.

**Optimistic concurrency.** PostgreSQL stores a hidden version `xmin` in every row. EF Core adds it to the update: `UPDATE ... WHERE "Id" = @id AND xmin = @old`. Zero changed rows means that somebody was faster. `SaveOrConflictAsync` turns this into a message for the user.

**Database rule.** The partial unique index `UX_Offers_OneWinnerPerTender` allows one row with `IsWinner = true` per tender, whatever the code does. If two buyers choose *different* offers, this index stops the second one. If both choose the *same* offer, the index has no objection, and the `xmin` check on the tender finds the conflict. `Two_awards_based_on_the_same_state_produce_one_winner_and_one_conflict` tests both cases.

**Row locks, where a version is not enough.** Submitting an offer only inserts a row. The tender row does not change, so `xmin` cannot notice that it was closed in between. `SubmitAsync` therefore reads the tender with `FOR SHARE`: offers can still arrive in parallel, but closing waits.

**Trade-off.** Optimistic checks cost nothing when there is no conflict, and the loser has to try again. Locks avoid the retry but make others wait, so keep them short and never hold one during a network call.

**Exercise.** Remove `FOR SHARE` from `OfferService.SubmitAsync` and run the integration tests. One test fails. How does its `BeforeSave` interceptor hit exactly the critical moment, and how does the test know that closing really waits? Then write the same kind of test for awarding during a submission.

## 8. Adapter and idempotency

`ISignatureProvider` (the port) describes what the application needs. `FakeSignatureProvider` (the adapter) fulfils it. A real adapter would translate to an HTTP API, and `ContractService` would not change.

**Starting a signature** has three steps, in this order:

1. Save `SignaturePending` and a new request ID, then commit.
2. Call the provider with an idempotency key. No transaction is open.
3. Later, receive an event with the result.

What if step 2 fails? `SendAsync` logs the cause and throws a `ProviderUnavailableException` that tells the user what is saved. The request ID is already stored, so *Send request again* repeats **the same** request. The provider can recognise the key and does not start a second signature.

**Receiving events.** Providers often deliver "at least once", so duplicates are normal. `HandleSignatureEventAsync` stores the event ID and changes the state **in one transaction**.

| Event | Result |
|---|---|
| New ID, current request | State changes |
| Known ID, same content | Ignored as a duplicate |
| Known ID, different content | Conflict |
| New ID, old request | Rejected |

**Through a queue.** With Service Bus configured, the button puts the event on a queue instead of calling the handler. [`SignatureEventConsumer`](../src/LogisticsTenderDemo/Integrations/SignatureEventConsumer.cs) passes it to the same `HandleSignatureEventAsync`, so the table above still decides. Service Bus also delivers at least once: a duplicate is completed without effect, a rejected event goes to the dead-letter queue, and an unexpected error abandons the message for another try.

**Fake and real.** The fake never times out, sends no network traffic, and is triggered by a button. A real integration also needs webhook signature checks, timeouts with limited retries, an outbox so that "saved but not sent" repairs itself, a reconciliation job for lost events, and legal and privacy review. Nothing here is a legally valid signature.

**Exercise.** Write a second adapter that throws in half of all calls and register it in `Program.cs`. Use the app until a call fails, and recover with *Send request again*.

## 9. EF Core: tracking and projection

```csharp
// Reading for display: only the needed columns, nothing tracked (TenderService.Project)
db.Tenders.AsNoTracking().Select(t => new TenderDto(t.Id, t.Title, ...))

// Reading to change: tracked entity, EF Core writes the difference (TenderService.ChangeStatusAsync)
var tender = await db.Tenders.SingleOrDefaultAsync(t => t.Id == id, ct);
tender.Close();
await db.SaveChangesAsync(ct);
```

The offer count is a subquery in the same statement. Loading each tender's offers in a loop would be the "N+1" problem. A projection to a DTO is never tracked, so `AsNoTracking` is mostly a clear signal for the reader here.

`numeric(12,2)` stores money exactly, `double` would not. `timestamp with time zone` accepts only UTC values from Npgsql, which prevents a whole class of bugs.

`InMemory` is not used for tests: it has no transactions, unique indexes or `xmin`, so exactly the interesting tests would prove nothing.

**Exercise.** Add an optional status filter to `TenderService.ListAsync` and look at the SQL. Then add paging. Why does paging need a stable order?

## 10. Security

The [security guide](security.md) shows every place where access is checked.

Compare [local and Keycloak login](keycloak.md). Put breakpoints in `DemoAccounts.SignIn`, `KeycloakLogin.ResolveAccount` and `DemoAccounts.ToActor`. Which method runs only during local login? Which runs only after the external provider authenticates the user? Follow the resulting actor into `OffersVisibleTo` and check why two different authentication paths produce the same SQL filter.

- **Authentication** answers "who are you?": the cookie middleware. **Authorization** answers "may you do this?": `RequireBuyer` for actions and `OffersVisibleTo` for data.
- **Identity comes from the server.** `Actor` is built from the encrypted cookie (`DemoAccounts.ToActor`). `OfferInput` has no carrier field that somebody could change.
- **Hiding a button is not authorization.** `AuthorizeView` makes the page friendly. `actor.RequireBuyer()` in the service protects the data.
- **Resource checks.** `OffersVisibleTo(actor)` filters in SQL for pages and API alike. Somebody else's contract is "not found", so its existence is not revealed.
- **Antiforgery.** The demo password form and the application's logout POST require antiforgery tokens. Keycloak sign-in starts with a browser redirect. The OIDC handler uses state, correlation and nonce checks. Its temporary cookies use `SameSite=Lax` in this local setup. The resulting application cookie is `SameSite=Strict` and `HttpOnly` in both modes.
- **Open redirect.** Both the demo form in `Login.razor` and the Keycloak challenge in `Program.cs` validate the return URL with `RedirectHttpResult.IsLocalUrl`. A value such as `//example.org` would send the browser to another site, so the app falls back to `/`.
- **Logs** contain IDs and status names. They contain no prices, passwords or connection strings.

**Exercise.** Remove the filter in `OffersVisibleTo` and run the integration tests. Which tests fail? Is there a place in the UI that no test covers?

## 11. .NET 6 to .NET 10

| Feature | Since | Here |
|---|---|---|
| Minimal hosting and Minimal API | .NET 6 | `Program.cs`, `TenderApi.cs` |
| Nullable reference types, records | C# 8, C# 9 | Everywhere, `Models.cs` |
| Route groups | .NET 7 | `TenderApi.cs` |
| `ExecuteUpdate`, `ExecuteDelete` | EF Core 7 | Not used: they skip the domain rules and the audit entry |
| Primary constructors, collection expressions | C# 12 (.NET 8) | All services |
| `IExceptionHandler`, `TimeProvider` | .NET 8 | `ApiExceptionHandler.cs`, all services |
| Blazor Web App with render modes per page | .NET 8 | `Components/` |
| Keyed DI | .NET 8 | Not used: there is only one provider |
| Built-in OpenAPI, `Guid.CreateVersion7` | .NET 9 | `/openapi/v1.json` in Development |
| Constructor injection in components | .NET 9 | `OfferList.razor.cs` |
| `401` instead of a login redirect for API endpoints | .NET 10 | Checked in `AccessTests.cs` |
| `IsLocalUrl`, `WebApplicationFactory.UseKestrel` | .NET 10 | `Login.razor`, the browser test |
| Named query filters | EF Core 10 | Not used: the filter here depends on the caller and should be visible |

Short examples of features that are **not** in the code:

```csharp
// EF Core 7: one SQL statement, no entities loaded
await db.Tenders.Where(t => t.DeadlineUtc < now).ExecuteDeleteAsync(ct);

// .NET 8: two implementations of one interface
services.AddKeyedSingleton<ISignatureProvider, FakeSignatureProvider>("fake");
class ContractService([FromKeyedServices("fake")] ISignatureProvider provider);

// EF Core 10: switch off one of several filters
modelBuilder.Entity<Tender>().HasQueryFilter("NotDeleted", t => !t.IsDeleted);
db.Tenders.IgnoreQueryFilters(["NotDeleted"]);

// C# 14: "field" is the compiler-generated backing field
public string Title { get; set => field = value.Trim(); }

// C# 14: extension property
extension(Tender tender) { public bool IsFinal => tender.Status == TenderStatus.Awarded; }
```

**Newer than this project.** .NET 11 with C# 15 was released in November 2026. C# 15 adds, for example, union types and closed hierarchies, which would suit `SignatureEventResult`. .NET 10 is the LTS version, supported until November 2028, so it stays the target.

**Exercise.** Write a minimal `Program.cs` from an empty file: one service, one endpoint, one health check. Use the documentation, but no template.

Docs: [.NET 10](https://learn.microsoft.com/dotnet/core/whats-new/dotnet-10/overview), [C# 14](https://learn.microsoft.com/dotnet/csharp/whats-new/csharp-14), [EF Core 10](https://learn.microsoft.com/ef/core/what-is-new/ef-core-10.0/whatsnew), [C# 15](https://learn.microsoft.com/dotnet/csharp/whats-new/csharp-15)

## 12. Docker and Compose

- An **image** is a read-only package. A **container** is a running process created from it. Deleting a container deletes everything inside it that is not in a volume.
- **Multi-stage build** ([`Dockerfile`](../Dockerfile)): the first stage has the SDK and compiles. The final stage has only the runtime and the output, and runs as user 1654.
- **Layer cache.** Project files are copied and restored before the source code. A code change does not download packages again.
- **Network.** Compose services find each other by name, so the database is `db:5432`. `localhost` inside a container means the container itself.
- **Volume.** `db-data` survives `docker compose down`. `down -v` deletes it.
- **Order** ([`compose.yaml`](../compose.yaml)): database healthy → `migrate` succeeds → `web` starts.

**Exercise.** Change the password in `ConnectionStrings__Default` in `compose.yaml` to a wrong value and run `docker compose up -d`. What does `docker compose ps -a` show for `migrate` and `web`, and where is the reason?

## 13. Kubernetes

| Object | In this project |
|---|---|
| Pod | One running instance of a container. It can be replaced at any time. |
| Deployment `web` | Keeps one web pod running and replaces it for a new version |
| StatefulSet `db` | Like a Deployment, but with a stable name (`db-0`) and its own volume |
| Service | A stable DNS name in front of changing pods |
| Job `db-migrate-TAG` | Runs once until it succeeds. It cannot be edited, so the tag is part of the name. |
| PVC `data-db-0` | The request for storage. The cluster's storage class creates the volume. |
| ConfigMap, Secret | Settings and passwords. A Secret is only base64-encoded unless the cluster encrypts it. |

**Probes** ([`web.yaml`](../deploy/k8s/base/web/web.yaml)). *Startup* gives the app time to start. *Liveness* asks "is the process alive?" and restarts the pod if not. *Readiness* asks "can it serve users?" and only stops traffic. Liveness must not check the database: an outage would restart healthy pods and make things worse.

**Local images.** The cluster does not automatically see images on your machine. Rancher Desktop with moby shares one engine with the cluster. With containerd, build into the namespace `k8s.io`. Minikube has its own engine, so the image must be loaded. `imagePullPolicy: Never` makes a mistake visible immediately.

**Deployment order.** Namespace and Secret → database ready → migration Job complete → web. If each web pod migrated on startup, two pods could do it at the same time, and a failed migration would appear as a crash loop.

**Port-forward** is a tunnel from your machine to one pod, through the Kubernetes API. It also carries WebSockets, which Blazor needs. It ends when the pod is replaced, and sometimes when a browser drops a connection, so the `forward` command of the scripts reconnects.

**Scaling out Blazor Server.** A circuit is memory in one pod. With two replicas you need session affinity, shared Data Protection keys (they are already in the database) and a plan for users whose pod stops. Redis does not move circuits. See [Scaling out](architecture.md#scaling-out).

**Exercise.** Run `kubectl --context rancher-desktop -n logistics-demo delete pod db-0` while the app is open. Watch the pods, `/health/live` and `/health/ready`. Which pod restarts and which one only becomes "not ready"? Is the data still there?

## 14. Azure, locally and in the cloud

**Problem.** Cloud services are hard to develop against: every test needs an account, costs money and leaves resources behind.

**Here.** Two workflow steps use Azure services, and both run on one machine with emulators ([azure.md](azure.md)):

- [`BlobContractArchive`](../src/LogisticsTenderDemo/Integrations/BlobContractArchive.cs) stores a copy of each signed contract. Azurite plays Blob Storage.
- [`SignatureEventQueue`](../src/LogisticsTenderDemo/Integrations/SignatureEventQueue.cs) and [`SignatureEventConsumer`](../src/LogisticsTenderDemo/Integrations/SignatureEventConsumer.cs) carry provider events through a queue. The Service Bus emulator plays Service Bus.

[`AzureIntegrations`](../src/LogisticsTenderDemo/Integrations/AzureIntegrations.cs) registers each adapter only when its setting exists. A connection string points to an emulator; an endpoint without a key makes `DefaultAzureCredential` sign in, in Azure with a managed identity. The services never see the difference. If you know Angular, think of an `InjectionToken` that is provided only in some environments.

**Trade-off.** Emulators are not Azure. Azurite accepts a development key, while the real storage account accepts only Azure AD, so a missing role assignment shows up only in Azure. Keep the [Bicep templates](../deploy/azure) next to the code so the roles are reviewed with it.

**Before you deploy.** Set a budget and an alert **before** creating the first resource, put everything in one resource group, and delete the group after the exercise. Alerts arrive with a delay and do not stop anything. Typical forgotten costs are databases, logs and public IP addresses.

**Exercise.** Start the stack from [azure.md](azure.md#local-emulators), sign a contract and open the archive copy in Azure Storage Explorer. Then look up the monthly price of every resource in [main.bicep](../deploy/azure/main.bicep) in the Azure pricing calculator, without creating anything.

## 15. Application services

**Problem.** Somebody has to load entities, check permissions, call the domain, save, log and inform other pages. In a component this code would be tied to the UI. In an entity it would be tied to the database.

**Here.** Every writing method in `Services/` has the same steps: check the role → create a context → load → call **one** domain method → save with an audit entry → after the commit, log and publish. `TenderService.ChangeStatusAsync` is the shortest example. Read it next to `Tender.Close`: the service knows *how* to save, and the entity knows *whether* the change is allowed.

**The order matters.** `ContractService.HandleSignatureEventAsync` has an open transaction. `SaveTransitionAsync` therefore must not log "moved to Signed", because the commit can still fail. `AnnounceTransition` does that afterwards.

**Alternatives.** A mediator with one handler per command gives more structure in large teams and more files everywhere. A repository interface would hide projections and locks, and those are the interesting part here.

**Exercise.** Add "withdraw my offer" for carriers: a domain rule, a service method with a lock, a button and tests. Which existing method is the best template, and why is `xmin` alone not enough?

## 16. Unit tests and integration tests

| Question | Test | Example |
|---|---|---|
| Is the rule right? | Unit test, milliseconds | `TenderRulesTests` |
| Does the component react correctly? | bUnit with a fake service | `OfferComponentTests` |
| Does the database really refuse it? | Integration test | `ConcurrencyTests` |
| What does the user see when part of it fails? | bUnit on real services | `PageTests` |
| Do browser, cookie and circuit work together? | Browser test | `TenderToSignatureTests` |
| Does it work against the cloud service's API? | Integration test with an emulator | `ArchiveTests` (Azurite), `ServiceBusTests` |

**Controlling time.** Asynchronous tests need a decision about *when* something happens. `TaskCompletionSource` lets a test complete request 2 before request 1 (`OfferList_shows_the_newest_of_two_overlapping_refreshes`). `Task.Delay` only makes that likely. See [testing.md](testing.md) for the database version of this idea.

**Trade-off.** Integration tests are slower and need Docker. A fake database would be fast and wrong.

**Exercise.** In `AppComponent.LoadAsync`, remove the comparison of the load numbers. Predict which tests fail before you run them.

## 17. Monitoring

| Signal | Question | Here |
|---|---|---|
| Health | Should this instance get traffic? | `/health/live`, `/health/ready` |
| Log | What happened to this contract? | Structured messages with IDs and a trace ID |
| Metric | Does it happen more often than usual? | `WorkflowMetrics` |
| Trace | Where was the time spent? | Spans of `WorkflowMetrics.ActivitySource`, Blazor, ASP.NET Core and Npgsql, shown in Jaeger |

All signals leave the process over OTLP when the [observability stack](observability.md) runs. Most counters have no tags. `logistics.signature.events` has one tag, `signature.outcome`, with exactly two values. `logistics.signature.queue.messages` has `message.result` with four. A tag with a tender ID would create one time series per tender and make the monitoring system slow and expensive. IDs belong on spans and in logs.

**Exercise.** Write a counter for rejected offers with one tag `reason` that can have only two values. Why is this tag acceptable?

## 18. Debugging exercises

Work on a branch, and undo the change afterwards.

**1. The list that does not change.** In `OfferList.razor.cs`, move the loading from `OnParametersSetAsync` to `OnInitializedAsync`. Run the component tests. Which tests fail, and what would a user see?
<details><summary>Hint</summary>The parent changes <code>TenderId</code>, but the child instance stays. <code>OnInitializedAsync</code> does not run again.</details>

**2. The useless message.** In `DbContextExtensions.cs`, delete the first `catch` block (`DbUpdateConcurrencyException`). Run the integration tests. Which exception arrives instead, and which text would the user see? Why does the award test with two *different* offers still pass?
<details><summary>Hint</summary>Follow the exception to <code>AppComponent.TryAsync</code>. The data is still safe. With different offers, the unique index reports the conflict, and that is the second <code>catch</code>.</details>

**3. Alive but not ready.** Start Compose and run `docker compose stop db`. Compare `/health/live`, `/health/ready`, `docker compose ps` and the log of `web`. Why does the container keep running? Start the database again and watch what happens.
<details><summary>Hint</summary>Live does not check the database. Docker marks the container as unhealthy but does not restart it.</details>

**4. The lie in the log.** In `ContractService.HandleSignatureEventAsync`, move `AnnounceTransition` above the commit. Which test fails? Describe what a support engineer would conclude from that log.
<details><summary>Hint</summary>Search the test for <code>FailingCommit</code>.</details>

**5. The silent page.** Remove `notifier.Publish(tenderId)` from `ContractService.CreateDraftAsync`. Open one tender in two browsers and create the contract in the first. What does the second one offer, and what happens on a click?
<details><summary>Hint</summary>The data stays correct because of a unique index. Only the page is wrong until the click.</details>

**6. The second copy.** In `BlobContractArchive.StoreAsync`, remove the `IfNoneMatch = ETag.All` condition. Run `ArchiveTests`. Which test fails, and why could a repeated archive run change a signed contract's copy without it?
<details><summary>Hint</summary><code>Archive_copy_is_never_overwritten</code>. Without the condition an upload replaces an existing blob. The worker uploads before it saves the name, so a crash in between leads to a second upload.</details>

## 19. Self-check

You understand this code base if you can write these parts yourself:

1. A component with a parameter, an `EventCallback` and a loading state
2. An `EditForm` with validation and double-submit protection
3. A service method that loads, checks, changes and saves with `IDbContextFactory`
4. A concurrency token, the matching exception handling, and a test with two contexts
5. A state transition with a test for every invalid case
6. A LINQ projection to a DTO, and an explanation of its SQL
7. A Minimal API endpoint with authorization and ProblemDetails
8. A multi-stage Dockerfile and a Compose file with a database health check
