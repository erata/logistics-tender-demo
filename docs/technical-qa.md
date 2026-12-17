# Technical Q&A

Short answers about this code. Each answer names the file and symbol to open. This is a learning project, not a report about production experience.

Paths are relative to `src/LogisticsTenderDemo/` unless they start with `Core`, `deploy` or `tests`.

## Blazor

**1. Why Interactive Server and not WebAssembly?**
The app needs a database and has few users. On the server, components call services directly, so there is no API to design for the UI. The price is a permanent connection and server memory per open page.
→ `Components/Pages/Tenders.razor`, `@rendermode`

**2. What is a circuit?**
The server-side state of one open page: component instances, scoped services and the last rendered output. SignalR carries events up and DOM changes down. If the server process stops, the circuit is gone.
→ `Program.cs`, `AddInteractiveServerComponents`

**3. Why does `OnInitializedAsync` run twice?**
Once while the HTML is prerendered and once when the circuit starts. So the method may read, but must not write.
→ `Components/Pages/Tenders.razor`, `OnInitializedAsync`

**4. When do you use `OnParametersSetAsync`?**
When data depends on a parameter that can change while the component lives, such as the tender ID that a parent passes. It runs after every parent render, so the code compares the ID first.
→ `Components/Shared/OfferList.razor.cs`, `OnParametersSetAsync`

**5. What does `@key` do?**
It ties an element to an item instead of a position. After sorting, each card keeps its own state.
→ `Components/Shared/OfferList.razor`

**6. When do you need `StateHasChanged` and `InvokeAsync`?**
Only when something outside Blazor starts the work. Here, another user's change arrives on a different thread. `InvokeAsync` switches to the component's context, then `StateHasChanged` renders.
→ `Components/Shared/OfferList.razor.cs`, `OnTenderChanged`

**7. How do you prevent a double submit?**
A flag is set before the first `await`, and the button is disabled. The flag is the real protection, because a second click can arrive before the browser shows the disabled button. The state machine and unique indexes protect against repeated requests that pass the UI.
→ `Components/AppComponent.cs`, `RunAsync`

**8. Why is the login page static?**
A cookie is set with an HTTP response. An interactive component talks over a WebSocket and has no response to add a header to.
→ `Components/Pages/Login.razor`

## Data

**9. Why `IDbContextFactory`?**
A scope lives as long as the circuit. A scoped context would keep old data for hours and fail when two operations overlap. The factory gives every operation its own short-lived context.
→ `Services/TenderService.cs`, every method

**10. How do you prevent two winners?**
Three layers: `Tender.Award` checks the status, a partial unique index makes a second winner impossible in the database, and `xmin` detects any other parallel change, such as two clicks for the same offer.
→ `Services/OfferService.cs`, `AwardAsync`; `Data/AppDbContext.cs`

**11. What does the second buyer see?**
"Another offer was awarded at the same time." The page then reloads and shows the winner. Nothing is overwritten.
→ `Data/DbContextExtensions.cs`, `SaveOrConflictAsync`

**12. Why is there a lock in `SubmitAsync`?**
Inserting an offer does not change the tender row, so `xmin` cannot detect that the tender closes at the same time. `FOR SHARE` makes closing wait, but does not block other offers.
→ `Services/OfferService.cs`, `SubmitAsync`

**13. Why no repository layer?**
`DbSet` already is a repository and `DbContext` a unit of work. A wrapper would hide projections and transactions, which this project wants to show.
→ `docs/decisions.md`, ADR-2

**14. Why not test with EF InMemory?**
It has no transactions, constraints or `xmin`. The tests about conflicts would pass or fail for the wrong reasons. The tests use a real PostgreSQL container.
→ `tests/LogisticsTenderDemo.IntegrationTests/PostgresApp.cs`

**15. When would you use `ExecuteUpdate`?**
For bulk changes without business rules. Here it would skip `CanMove` and the audit entry, so it is not used.
→ `Core/Tender.cs`, `MoveTo`

## Architecture and workflow

**16. Why a monolith?**
An award changes three tables in one transaction. With separate services this becomes a distributed process with compensation. There is no team or load reason for that here.
→ `docs/decisions.md`, ADR-2

**17. Where are the business rules?**
In the entities. Attributes on input models only give quick feedback, and services coordinate loading, saving and permissions.
→ `Core/Tender.cs`, `Core/Contract.cs`

**18. What does the adapter pattern bring?**
The workflow depends on `ISignatureProvider`, not on a vendor. A test replaces it with a provider that fails once.
→ `Core/Signatures.cs`; `tests/…/WorkflowTests.cs`, `FlakyProvider`

**19. How is a repeated callback handled?**
The event ID is the primary key of a table. The event row and the state change are saved in one transaction. A parallel duplicate waits for the row lock, sees the stored event and is ignored.
→ `Services/ContractService.cs`, `HandleSignatureEventAsync`

**20. What if the provider call fails after saving?**
The contract stays `SignaturePending` with its request ID. The user can send the same request again with the same idempotency key. A real system would automate this with an outbox and reconciliation.
→ `Services/ContractService.cs`, `StartSignatureAsync` and `ResubmitSignatureAsync`

**21. Why not keep the transaction open during the call?**
A slow provider would hold a database connection and row locks, and a rollback could not undo the remote call anyway.
→ `Services/ContractService.cs`, `StartSignatureAsync`

**22. How is access controlled?**
The cookie gives the identity. Services check the role, and SQL filters check ownership. Pages and API share both. Hiding buttons is only for convenience.
→ `Core/Actor.cs`; `Data/DbContextExtensions.cs`, `OffersVisibleTo`

**23. How do errors reach the user?**
A `DomainException` has a message that is safe to show. Anything else is logged with a trace ID and shown as a generic text. The API returns ProblemDetails.
→ `Components/AppComponent.cs`; `Api/ApiExceptionHandler.cs`

## Deployment

**24. What is the difference between live and ready?**
Live: the process answers. Ready: the database answers and has all migrations. A failed live probe restarts the pod, a failed ready probe only stops traffic.
→ `Program.cs`; `Operations/DatabaseReadyCheck.cs`

**25. Who runs migrations?**
A separate step with the same image: a one-shot service in Compose, a Job in Kubernetes. The new web version starts only after success.
→ `Operations/Commands.cs`, `MigrateAsync`; `deploy/k8s/base/migrate/job.yaml`

**26. Why only one replica? Would Redis help?**
A circuit lives in the memory of one pod. A Redis backplane forwards hub messages, but does not move circuits. More replicas need session affinity and a reconnect strategy.
→ `deploy/k8s/base/web/web.yaml`; `docs/decisions.md`, ADR-8

**27. How are secrets handled?**
A script generates them into `.env` (ignored by git) or a Kubernetes Secret. The image and the repository contain none.
→ `scripts/init-env.sh`; `scripts/k8s.sh`, `ensure_secret`

**28. What is missing for production?**
HTTPS, a real identity provider, encrypted Data Protection keys, database backups, monitoring, paging, an outbox for the provider, and a concept for several replicas.
→ `README.md`, Known limits

## What you should be able to write without AI

1. A component with a parameter, an `EventCallback` and a loading state
2. An `EditForm` with validation and double-submit protection
3. A service method that loads, checks, changes and saves with `IDbContextFactory`
4. A concurrency token, the matching exception handling, and a test with two contexts
5. A state transition with a test for every invalid case
6. A LINQ projection to a DTO, and an explanation of its SQL
7. A Minimal API endpoint with authorization and ProblemDetails
8. A multi-stage Dockerfile and a Compose file with a database health check

## 10-minute live demo

Preparation: start the app, sign in as `buyer` in one browser and as `carrier-beta` in a second browser profile.

| Minute | Show | Say |
|---|---|---|
| 0–1 | Dashboard | Fictional data, static SSR, one process and one database |
| 1–2 | Create a tender with a past deadline, then a valid one, and open it | The form gives feedback, the domain decides |
| 2–4 | Submit an offer as the carrier while the buyer page is visible | Live update: notifier, `InvokeAsync`, SignalR. The carrier name comes from the login. |
| 4–5 | Sort and award | One transaction, `xmin`, partial unique index |
| 5–7 | Create a contract, approve, start, simulate failure, retry, simulate success | State machine, a new request ID per attempt |
| 7–8 | *Repeat last event* | Idempotency: the history does not grow |
| 8–9 | Open `OfferService.AwardAsync` and the parallel award test | How the conflict is proven |
| 9–10 | Restart the app and reload the page | The state is in PostgreSQL. Then name the known limits. |

## Debugging exercises

Work on a branch, and undo the change afterwards.

**1. The list that does not change.** In `OfferList.razor.cs`, move the loading from `OnParametersSetAsync` to `OnInitializedAsync`. Run the component tests. Which test fails, and what would a user see?
<details><summary>Hint</summary>The parent changes <code>TenderId</code>, but the child instance stays. <code>OnInitializedAsync</code> does not run again.</details>

**2. The useless message.** In `DbContextExtensions.cs`, delete the first `catch` block (`DbUpdateConcurrencyException`). Run the integration tests. Two tests fail: the stale update, and the parallel award of the *same* offer. Which exception arrives instead, and which text would the user see? Why does the award test with two *different* offers still pass?
<details><summary>Hint</summary>Follow the exception to <code>AppComponent.LoadAsync</code>. The data is still safe, but the user gets a generic text. With different offers, the unique index reports the conflict, and that is the second <code>catch</code>.</details>

**3. Alive but not ready.** Start Compose and run `docker compose stop db`. Compare `/health/live`, `/health/ready`, `docker compose ps` and the log of `web`. Why does the container keep running? Start the database again and watch what happens.
<details><summary>Hint</summary>Live does not check the database. Docker marks the container as unhealthy but does not restart it.</details>
