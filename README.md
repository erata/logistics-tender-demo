# Logistics Tender Demo

A small learning project: buyers publish transport tenders, carriers send offers, the best offer wins and becomes a contract with a **simulated** signature. Built with .NET 10, Blazor Interactive Server, EF Core and PostgreSQL.

This is an independent, fictional demo for local use. All data is synthetic. It creates no legally valid documents and is not ready for production.

## What it does

- **Dashboard** with tenders, offers and contracts by status
- **Tenders** with explicit states: Draft → Open → Closed → Awarded
- **Offers**: submit, sort by price or delivery time, award exactly one, live update on other open pages
- **Contracts**: Draft → Approved → SignaturePending → Signed or Failed, with retry, duplicate protection and history
- **Roles**: one buyer and two carriers. A carrier sees only its own offers.
- **Read-only API**: `GET /api/tenders` and `GET /api/tenders/{id}/offers` (needs the login cookie)

```mermaid
flowchart LR
    Browser <-->|"HTML, then SignalR circuit"| Pages["Blazor components"]
    Client["API client"] -->|JSON| Api["Minimal API"]
    subgraph App["One ASP.NET Core process"]
        Pages --> Services["Application services"]
        Api --> Services
        Services --> Core["Core: rules and state machines"]
        Services --> Port["ISignatureProvider"] --> Fake["Fake provider (no network)"]
    end
    Services -->|EF Core| Db[(PostgreSQL 17)]
    Migrate["migrate command"] --> Db
```

## Quick start

Bash commands work in Git Bash, Linux and macOS. On Windows, use the PowerShell lines. If script execution is blocked, start a script with `powershell -ExecutionPolicy Bypass -File scripts\NAME.ps1`.

First create `.env` with random local passwords. It is ignored by git and never overwritten.

```bash
bash scripts/init-env.sh        # PowerShell: .\scripts\init-env.ps1
```

| Path | You need | URL |
|---|---|---|
| A. Native | .NET SDK 10.0.4xx (10.0.405 or later), Docker for the database | http://localhost:5141 |
| B. Docker Compose | Docker with Compose v2 | http://localhost:8080 |
| C. Rancher Desktop | Rancher Desktop with Kubernetes enabled (tested with dockerd) | http://localhost:8080 (port-forward) |
| D. Minikube | Minikube, kubectl, Docker | http://localhost:8080 (port-forward) |

### A. Native .NET

```bash
bash scripts/native.sh run      # PowerShell: .\scripts\native.ps1 run
bash scripts/native.sh smoke    # in a second terminal
```

`run` starts only PostgreSQL in Docker, builds, applies migrations and starts the app. These are the single steps:

```bash
docker compose up -d db
dotnet restore
dotnet build
dotnet tool restore                                            # dotnet-ef from .config/dotnet-tools.json
dotnet user-secrets set "ConnectionStrings:Default" "Host=localhost;Port=15432;Database=logistics;Username=logistics;Password=YOUR_POSTGRES_PASSWORD" --project src/LogisticsTenderDemo
dotnet user-secrets set "DemoAuth:Password" "YOUR_DEMO_PASSWORD" --project src/LogisticsTenderDemo
ASPNETCORE_ENVIRONMENT=Development dotnet run --project src/LogisticsTenderDemo --no-launch-profile -- migrate
dotnet run --project src/LogisticsTenderDemo
```

In PowerShell, set the variable first: `$env:ASPNETCORE_ENVIRONMENT = 'Development'`.

`dotnet ef database update --project src/LogisticsTenderDemo` also works, if `ConnectionStrings__Default` is set as an environment variable. It does not add the demo data.

**Host names differ.** On your machine the database is `localhost:15432` (the published port). Inside Compose and Kubernetes it is `db:5432` (the service name).

### B. Docker Compose

```bash
docker compose up --build -d
docker compose ps
docker compose logs web migrate
bash scripts/compose-smoke.sh   # PowerShell: .\scripts\compose-smoke.ps1
docker compose down             # stops everything, KEEPS the data
```

`docker compose down -v` also **deletes the database volume**. Change `WEB_PORT` or `DB_PORT` in `.env` if a port is in use.

### C. Rancher Desktop

Rancher Desktop runs a local k3s cluster. (Rancher Manager is a different product that manages many clusters. You do not need it.) Use the engine that is selected in *Preferences → Container Engine*:

```bash
bash scripts/k8s.sh deploy --context rancher-desktop --engine docker     # dockerd (moby)
bash scripts/k8s.sh deploy --context rancher-desktop --engine nerdctl    # containerd
```

```powershell
.\scripts\k8s.ps1 deploy -Context rancher-desktop -Engine docker
```

### D. Minikube

```bash
minikube start --driver=docker --keep-context
bash scripts/k8s.sh deploy --context minikube --engine minikube
```

### Kubernetes commands

The PowerShell script has the same commands with `-Context`, `-Port`, `-Tag`, `-SkipBuild` and `-ConfirmNamespace`.

```bash
bash scripts/k8s.sh password --context rancher-desktop     # login password of this cluster
bash scripts/k8s.sh forward  --context rancher-desktop     # http://localhost:8080
bash scripts/k8s.sh smoke    --context rancher-desktop     # also restarts the pods
bash scripts/k8s.sh status   --context rancher-desktop     # pods, services, volumes, jobs
bash scripts/k8s.sh logs     --context rancher-desktop
bash scripts/k8s.sh stop     --context rancher-desktop     # keeps the data
bash scripts/k8s.sh reset    --context rancher-desktop --confirm logistics-demo   # DELETES the data
```

Every `deploy` builds a new image tag, creates the Secret if it is missing, waits for PostgreSQL, runs the migration Job, and only then updates the web app. To redeploy after a code change, run `deploy` again. To go back to an older image, use `--skip-build --tag OLD_TAG`; this does not undo migrations.

The scripts always need an explicit context, accept only `rancher-desktop`, `minikube` and `minikube-*` with a local API address, and never change your current context.

<details>
<summary>The same steps by hand</summary>

```bash
TAG=my-build-1; CTX=rancher-desktop; NS=logistics-demo
docker build -t logistics-tender-demo:$TAG .        # containerd: nerdctl --namespace k8s.io build -t ...
# Minikube only: docker save -o image.tar logistics-tender-demo:$TAG && minikube image load image.tar
kubectl --context $CTX apply -f deploy/k8s/base/infra/namespace.yaml
# Create the Secret "app-secrets" with POSTGRES_PASSWORD, ConnectionStrings__Default and DemoAuth__Password.
kubectl --context $CTX apply -k deploy/k8s/base/infra
kubectl --context $CTX -n $NS rollout status statefulset/db
kubectl kustomize deploy/k8s/base/migrate | sed "s/demo:local/demo:$TAG/; s/name: db-migrate\$/name: db-migrate-$TAG/" | kubectl --context $CTX apply -f -
kubectl --context $CTX -n $NS wait --for=condition=complete job/db-migrate-$TAG --timeout=180s
kubectl kustomize deploy/k8s/base/web | sed "s/demo:local/demo:$TAG/" | kubectl --context $CTX apply -f -
kubectl --context $CTX -n $NS rollout status deployment/web
kubectl --context $CTX -n $NS port-forward --address 127.0.0.1 svc/web 8080:8080
```

</details>

## Sign in

Accounts: `buyer`, `carrier-alpha`, `carrier-beta`. They share one password: `DEMO_PASSWORD` in `.env`, or the output of the `password` command on Kubernetes. Use a second browser profile to see both sides at the same time.

Seed data: one open tender (Hamburg → Vienna) with two offers, and one draft (Lyon → Milan). Seeding is safe to repeat and is off by default in `appsettings.json`.

## Tests

```bash
dotnet test tests/LogisticsTenderDemo.Tests               # rules and components, no Docker
dotnet test tests/LogisticsTenderDemo.IntegrationTests    # real PostgreSQL through Testcontainers, needs Docker
```

What was tested, where, and what was not: [docs/verification.md](docs/verification.md).

## Troubleshooting

| Symptom | Reason and fix |
|---|---|
| The URL shows a different application | Another program uses the port. Change `WEB_PORT` in `.env`, or use `--port` on Kubernetes. |
| "PostgreSQL runs, but port … is not reachable" on Windows | Windows may have reserved the port. Check with `netsh int ipv4 show excludedportrange protocol=tcp` and choose another `DB_PORT`. |
| "password authentication failed" | `.env` was recreated, but the old volume still has the old password. Restore `.env`, or delete the data with `docker compose down -v`. |
| `/health/ready` returns 503 | The database is down or a migration is missing. Look at the log of the migration. |
| `ErrImageNeverPull`, `ImagePullBackOff` | The image is not in the engine that the cluster uses. Check `--engine` and run `deploy` again. `ImagePullBackOff` on `db` means that `postgres:17.12` could not be downloaded. |
| `CrashLoopBackOff` | `kubectl --context CTX -n logistics-demo logs deploy/web --previous`. Often a missing Secret key or a wrong connection string. |
| PVC stays `Pending` | `kubectl --context CTX get storageclass` must show a default class. `describe pvc data-db-0` shows the reason. |
| Migration failed | The script prints the Job log and leaves the old web version unchanged. Fix the problem and run `deploy` again. |
| "db" cannot be resolved | `kubectl --context CTX -n logistics-demo get endpoints db` is empty until the database pod is ready. |
| Page shows "Rejoining the server" | The circuit was lost, for example because the pod or port-forward restarted. Reload the page. Saved data is safe, unsaved input is gone. |

## Known limits

- Local use only: HTTP, a shared demo password, no account management. See [ADR-7](docs/decisions.md).
- One web replica. See [ADR-8](docs/decisions.md).
- Signatures are simulated, and nothing is sent to anyone.
- A signed-in page keeps its identity until it is reloaded, even if the user signs out in another tab.
- Lists have no paging. This is fine for demo data, but not for thousands of rows.
- There is no license yet, so this is not an open-source project.

## Documentation

- [Learning guide](docs/learning-guide.md): concepts with code, trade-offs and exercises
- [Technical Q&A](docs/technical-qa.md): short answers, a 10-minute demo script and debugging exercises
- [Decisions](docs/decisions.md)
- [Verification](docs/verification.md)
- [Public release checklist](docs/public-release-checklist.md)
