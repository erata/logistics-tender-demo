# Logistics Tender Workflow

A standalone case study in logistics procurement built with .NET 10, Blazor Interactive Server, EF Core and PostgreSQL.

Buyers compare carrier offers and select a winner. The project demonstrates how concurrent award attempts are handled and how duplicate events from a simulated signature provider are processed safely.

This is an independent fictional application designed for local use, with optional Azure services that also run locally in emulators. All business data is synthetic, and electronic signatures are simulated.

## Business workflow

1. A buyer creates a transport tender and opens it for offers.
2. Carriers can submit offers while the tender is open and before the UTC deadline. Each carrier sees only its own offers.
3. The buyer compares offers by price or delivery time and awards exactly one.
4. The buyer turns the winning offer into a contract, approves it and starts a simulated signature.
5. The provider reports success or failure. A failed signature can be retried, and a repeated event changes nothing.
6. With [Azure configured](docs/azure.md), the signed contract is archived to Blob Storage and provider events travel through a Service Bus queue. Without it, steps 1 to 5 work the same.

Tender and contract detail pages refresh automatically when another user changes the same tender or contract. Reload the dashboard and tender list to see changes. See [business rules and permissions](docs/business-workflows.md).

## Screenshots

One workflow in order, taken by the browser test from the running application. All data is fictional.

| 1. The buyer creates and tracks tenders | 2. A carrier submits an offer and sees only its own |
|---|---|
| ![The tender list with an awarded tender and the form for a new tender](docs/images/tender-list.png) | ![A carrier's tender page with one own offer and the offer form](docs/images/carrier-offer.png) |
| **3. The buyer compares all offers** | **4. The winner sees the result without a reload** |
| ![A tender page with two offers sorted by price and award buttons](docs/images/compare-offers.png) | ![The winning carrier's tender page with the offer marked as the winning offer](docs/images/carrier-won.png) |
| **5. The contract waits for the simulated signature** | **6. Signed, and a repeated event changes nothing** |
| ![A contract with the status signature pending and buttons to simulate success or failure](docs/images/signature-pending.png) | ![A contract page with its history and the message that a duplicate event was ignored](docs/images/signed-contract.png) |

## Technology stack

| Area | Used here |
|---|---|
| Application | .NET 10, ASP.NET Core, Blazor (Interactive Server and static SSR), Minimal API with OpenAPI |
| Data | EF Core 10, PostgreSQL 17 |
| Authentication | ASP.NET Core cookies in both modes. Local demo login by default, optional [Keycloak 26.8.3](docs/keycloak.md) with OpenID Connect and Authorization Code Flow with PKCE (S256) |
| Authorization | Buyer and carrier roles, server-side ownership checks and per-carrier query filters |
| Observability | OpenTelemetry traces, metrics and logs over OTLP. Optional local stack: OpenTelemetry Collector, Prometheus with alert rules, Jaeger, Loki and a provisioned Grafana dashboard |
| Azure | Blob Storage for the contract archive and Service Bus for signature events, with managed identity. Locally Azurite and the Service Bus emulator. Bicep templates for Container Apps, PostgreSQL Flexible Server, Key Vault and Application Insights |
| Tests | xUnit, bUnit, Testcontainers (PostgreSQL, Azurite, Service Bus emulator), Playwright |
| Code quality and security | .NET analyzers (warnings are errors), `dotnet format`, CodeQL, dependency review, Trivy repository and image scans, Dependabot |
| Delivery | Docker, Docker Compose, Kubernetes manifests with Kustomize, Bicep for Azure Container Apps, GitHub Actions (CI only, no deployment) |

## Engineering highlights

- **One winner under concurrency.** PostgreSQL's `xmin` detects stale updates, and a partial unique index allows one winning offer per tender. Status, winner and audit entry are saved in one transaction. → [`OfferService`](src/LogisticsTenderDemo/Services/OfferService.cs)
- **No offer after closing.** A submission takes a shared row lock, so closing waits for it while other submissions continue.
- **Idempotent signature events.** The event record and the state change commit together. A duplicate waits for the first delivery and is then ignored. → [`ContractService`](src/LogisticsTenderDemo/Services/ContractService.cs)
- **Honest feedback in the UI.** A saved change is never reported as failed because the read after it failed, and a slow response never replaces a newer one. → [`AppComponent`](src/LogisticsTenderDemo/Components/AppComponent.cs)
- **Traceable from click to SQL.** OpenTelemetry follows a Blazor click through the workflow span to each SQL command. Log lines carry the trace ID, and business metrics such as award conflicts and duplicate signature events feed a Grafana dashboard and Prometheus alerts. → [Observability](docs/observability.md)
- **Azure locally, same code in the cloud.** Signed contracts are archived to Blob Storage once and never overwritten, and signature events can travel through a Service Bus queue with dead-lettering. Locally Azurite and the Service Bus emulator stand in; in Azure a managed identity replaces every key. → [Azure](docs/azure.md)
- **Concurrency tests without luck.** The tests stop operations at defined points and ask PostgreSQL which sessions are blocked, instead of relying on delays. → [`ConcurrencyTests`](tests/LogisticsTenderDemo.IntegrationTests/ConcurrencyTests.cs)

## Quick start

Choose one sign-in mode. Run commands from the repository root with Docker and Compose v2. On Windows, use Git Bash or the PowerShell alternatives in the comments.

### Default demo login

```bash
bash scripts/init-env.sh        # PowerShell: .\scripts\init-env.ps1
docker compose up --build -d
```

The first command creates `.env` with random local passwords. Then open <http://localhost:8080>. If the port is in use, change `WEB_PORT` in `.env`.

`docker compose down` stops everything and keeps the data.

### Keycloak login

If the default stack is running, stop it with `docker compose down` first. The following commands start the same application with a local identity provider on port 8180.

```bash
bash scripts/init-env.sh       # PowerShell: .\scripts\init-env.ps1
bash scripts/init-keycloak.sh  # PowerShell: .\scripts\init-keycloak.ps1
docker compose --env-file .env --env-file .env.keycloak -f compose.yaml -f compose.keycloak.yaml up --build -d
```

Wait for the [realm discovery document](http://localhost:8180/realms/logistics/.well-known/openid-configuration) to return JSON. Open [the application](http://localhost:8080/tenders) using `localhost` and your configured `WEB_PORT`, then select **Sign in with Keycloak**. See [Keycloak setup, testing and shutdown](docs/keycloak.md) for the full procedure.

### With observability

Adds an OpenTelemetry Collector, Prometheus, Jaeger, Loki and Grafana with a ready-made dashboard to the default stack.

```bash
bash scripts/init-env.sh             # PowerShell: .\scripts\init-env.ps1
bash scripts/init-observability.sh   # PowerShell: .\scripts\init-observability.ps1
docker compose --env-file .env --env-file .env.observability -f compose.yaml -f compose.observability.yaml up --build -d
```

Grafana opens on <http://localhost:3000> with the **Logistics Tender Workflow** dashboard, Jaeger on <http://localhost:16686> and Prometheus on <http://localhost:9090>. See [observability](docs/observability.md) for the signals, alerts and the Kubernetes variant.

![The Grafana dashboard after one workflow: two offers, one award, one signed contract and one ignored duplicate event; in the Azure row one archived contract and one applied Service Bus message](docs/images/grafana-dashboard.png)

### With local Azure services

Adds Azurite (Blob Storage) and the Service Bus emulator. The emulator is licensed separately; read [the license terms](docs/azure.md#license-terms) and set `ACCEPT_EULA=Y` in `.env.azure` before the first start.

```bash
bash scripts/init-env.sh     # PowerShell: .\scripts\init-env.ps1
bash scripts/init-azure.sh   # PowerShell: .\scripts\init-azure.ps1
docker compose --env-file .env --env-file .env.azure -f compose.yaml -f compose.azure.yaml up --build -d
```

Sign a contract: the event goes through the Service Bus queue, the page switches to *Signed* by itself, and an archive copy in Blob Storage appears within seconds. See [Azure](docs/azure.md) for the configuration, the tests and the Bicep deployment.

![A signed contract whose event was sent to Azure Service Bus, with a link to its archive copy in Azure Blob Storage](docs/images/contract-archived.png)

## Demo accounts

In default mode all three accounts use `DEMO_PASSWORD` from `.env`. In Keycloak mode use the individual password from `.env.keycloak` shown below. Keep both files private. The application enforces the same permissions in either mode.

| Account | Keycloak password variable | Permissions |
|---|---|---|
| `buyer` | `BUYER_PASSWORD` | Creates tenders, compares all offers, awards and manages contracts |
| `carrier-alpha` | `ALPHA_PASSWORD` | Submits and views Alpha Freight offers |
| `carrier-beta` | `BETA_PASSWORD` | Submits and views Beta Cargo offers |

Use a second browser profile to see two users at the same time. The seed data has one open tender with two offers and one draft.

## Try the read-only API

The Blazor pages call C# services directly on the server. These HTTP endpoints expose two of the same queries as JSON for manual exploration, smoke checks and integration tests. See [who calls what](docs/architecture.md#who-calls-the-api) and [how access is enforced](docs/architecture.md#authentication-and-access-control).

Sign in as `buyer`, then open [the tender list as JSON](http://localhost:8080/api/tenders) in the same browser profile. Use your configured port if you changed `WEB_PORT`. Copy the open tender's ID into the offers URL.

| Request | Result |
|---|---|
| `GET /api/tenders` | Visible tenders with offer counts for the signed-in user |
| `GET /api/tenders/{id}/offers` | Offers ordered by price, then delivery time |
| `GET /api/tenders/{id}/offers?sort=DeliveryTime` | Offers ordered by delivery time, then price |

Try the same URL as a carrier to see how the results differ. Both endpoints require the login cookie. Anonymous requests return `401`, and a tender hidden from the caller returns `404` on the offers endpoint. The OpenAPI document at `/openapi/v1.json` is available only in Development.

## Architecture

The application is a **modular monolith** with one ASP.NET Core host and a separate domain library. It borrows the independent domain model from Clean Architecture. Application services use EF Core directly so the database queries and transaction boundaries stay visible in each use case.

```mermaid
flowchart TD
    UI["Blazor pages"] --> Services["Application services"]
    API["Read-only Minimal API"] --> Services
    Services --> Domain["Domain rules"]
    Services --> EF["EF Core"]
    Services --> Signature["Simulated signature"]
    EF --> DB[(PostgreSQL)]
    Services -. "optional" .-> Blob[(Azure Blob Storage<br/>contract archive)]
    Services -. "optional" .-> Bus[[Azure Service Bus<br/>signature events]]
```

**Authentication** identifies the user through the demo form or Keycloak. **Authorization** determines what that user may do and which records they can see. For example, both carriers can open the same tender, but each sees only its own offers.

Explore the [access checks](docs/security.md), [Keycloak sign-in sequence](docs/keycloak.md#follow-a-sign-in), [transaction timeline](docs/concurrency.md#closing-during-a-submission) and [deployment diagram](docs/deployment.md#compose-topology).

### Repository map

| Start here | What to look for |
|---|---|
| [Domain](src/LogisticsTenderDemo.Core) | Which tender and contract transitions are legal? |
| [Web host](src/LogisticsTenderDemo) | How do Blazor pages, API routes, application services and EF Core work together? |
| [Tests](tests) | Which rules can be checked in memory and which require PostgreSQL or Chrome? |
| [Scripts](scripts) and [Kubernetes manifests](deploy/k8s/base) | How do I start, migrate and verify a local deployment? |
| [Integrations](src/LogisticsTenderDemo/Integrations) and [Bicep templates](deploy/azure) | How does the app use Blob Storage and Service Bus, and how would it run in Azure? |

See the [folder guide](docs/architecture.md#repository-layout), [comparison with Clean Architecture](docs/architecture.md#how-this-compares-with-clean-architecture) and [worked example of changing an award rule](docs/architecture.md#changing-an-award-rule).

## Important decisions

| Decision | Reason | Price |
|---|---|---|
| Modular monolith | An award changes three tables in one transaction | One deployment unit |
| Interactive Server, components call services directly | No second API and client model for the UI | A connection and server memory per open page |
| `IDbContextFactory`, one context per operation | A circuit lives too long for a scoped `DbContext` | Services load their data again |
| PostgreSQL-specific concurrency | Row locks coordinate writes and a unique index prevents two winners | Bound to PostgreSQL |
| Signature request saved before the provider call | A failed call can be repeated with the same key | The user must press a button; there is no outbox |
| Azure services behind configuration, emulators locally | The same code runs on a laptop, in tests and in Azure | The Service Bus emulator needs a license acceptance and its tests are opt-in |

The full records with alternatives: [docs/decisions.md](docs/decisions.md).

## Testing

Use the .NET SDK specified in [global.json](global.json). Run the first command for a quick check without containers.

```bash
dotnet test tests/LogisticsTenderDemo.Tests               # domain and components, no Docker
dotnet test tests/LogisticsTenderDemo.IntegrationTests    # real PostgreSQL and Azurite, needs Docker
dotnet test tests/LogisticsTenderDemo.E2ETests            # default browser workflow, needs Docker and Google Chrome
```

Two Service Bus tests start the emulator only after you accept its license with `SERVICEBUS_EMULATOR_ACCEPT_EULA=Y`; otherwise they are skipped. See [Azure tests](docs/azure.md#tests).

Every pull request also runs CodeQL, a dependency review and Trivy scans of the repository and the image. See [continuous integration](docs/testing.md#continuous-integration).

The [Keycloak browser test](docs/keycloak.md#verify-and-stop) runs only when `KEYCLOAK_TEST_DIR` points to the repository and the seeded Keycloak stack is running. It checks account switching, carrier isolation and logout. See [testing](docs/testing.md) and [recorded results](docs/verification.md).

## Local deployment options

Besides Compose, the application runs natively with the .NET SDK, on Rancher Desktop and on Minikube. Commands and troubleshooting: [docs/deployment.md](docs/deployment.md). Bicep templates for Azure Container Apps and the steps to deploy them are in [docs/azure.md](docs/azure.md#deploy-to-azure); they have not been deployed as part of this repository.

## Known limitations

- Built for local use. Both modes use HTTP and fixed accounts. The default login shares one password. The optional Keycloak realm runs in development mode. This is not production-grade security.
- One web replica. [Scaling out](docs/architecture.md#scaling-out) needs session affinity and a distributed change notification.
- If the connection breaks exactly during a commit, the result is unknown to the application. The UI says so and reloads, but offer submissions have no idempotency key. See [docs/concurrency.md](docs/concurrency.md#what-is-not-covered).
- Signatures are simulated and have no legal effect. The optional [archive](docs/business-workflows.md#document-archiving) stores a JSON copy of each signed contract, not a signed document, and has no retention policy.
- Lists have no paging.

## Further documentation

- [Architecture](docs/architecture.md), [decisions](docs/decisions.md), [business workflows](docs/business-workflows.md), [concurrency](docs/concurrency.md)
- [Testing](docs/testing.md), [verification](docs/verification.md), [deployment](docs/deployment.md), [observability](docs/observability.md), [Azure](docs/azure.md), [security](docs/security.md), [Keycloak login](docs/keycloak.md)
- [Learning guide](docs/learning-guide.md): the code explained for developers who come from Angular

## License

[MIT](LICENSE)
