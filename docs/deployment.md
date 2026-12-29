# Local deployment

Four ways to run the same application. The recommended one is Docker Compose, see the [quick start](../README.md#quick-start). Nothing here deploys to production. Bicep templates for Azure Container Apps are described in [azure.md](azure.md#deploy-to-azure).

| Path | You need | URL |
|---|---|---|
| [Docker Compose](#docker-compose) | Docker with Compose v2 | http://localhost:8080 |
| ↳ [Optional Keycloak override](keycloak.md#start) | Compose v2, `.env.keycloak`, free port 8180 | App on http://localhost:8080, issuer on http://localhost:8180/realms/logistics |
| ↳ [Optional observability override](observability.md#start) | Compose v2, `.env.observability`, free ports 3000, 9090, 16686 | Grafana on http://localhost:3000 |
| ↳ [Optional Azure emulators override](azure.md#local-emulators) | Compose v2, `.env.azure`, accepted emulator licenses, free ports 10000, 5672, 5300 | App on http://localhost:8080, Azurite on http://localhost:10000 |
| [Native .NET](#native-net) | .NET SDK 10.0.4xx (10.0.405 or later), Docker for the database | http://localhost:5141 |
| [Rancher Desktop](#rancher-desktop) | Rancher Desktop with Kubernetes enabled (tested with dockerd) | http://localhost:8080 (port-forward) |
| [Minikube](#minikube) | Minikube, kubectl, Docker | http://localhost:8080 (port-forward) |

Bash commands work in Git Bash, Linux and macOS. On Windows, use the PowerShell lines. If script execution is blocked, start a script with `powershell -ExecutionPolicy Bypass -File scripts\NAME.ps1`.

All paths except Kubernetes need `.env` with random local passwords. The script never overwrites an existing file, and git ignores it.

```bash
bash scripts/init-env.sh        # PowerShell: .\scripts\init-env.ps1
```

**Accounts.** `buyer`, `carrier-alpha` and `carrier-beta` share one password: `DEMO_PASSWORD` in `.env`, or the output of the `password` command on Kubernetes. For individual passwords and OpenID Connect, use the [Keycloak profile](keycloak.md) with Compose. Seeding is safe to repeat and is off by default in `appsettings.json`.

## Compose topology

```mermaid
flowchart TD
    Browser["Browser"] --> Web["ASP.NET Core web"]
    Browser -.-> KC["Optional Keycloak"]
    Web -.-> KC
    Web --> DB[(PostgreSQL)]
    Migrate["Migration job"] --> DB
```

Solid arrows show connections in the default stack. Dashed arrows show the [Keycloak override](keycloak.md). The browser visits Keycloak for sign-in and sign-out. The web host also contacts it for discovery and token exchange.

Compose starts PostgreSQL first. Once the database is healthy, the migration job applies the schema and seeds demo data. The web host starts only after the job succeeds. Keycloak shares the web container's network namespace and can finish starting later.

## Docker Compose

The commands below use the default password form. For OIDC, use the [Keycloak commands](keycloak.md) for both startup and shutdown. The override disables the password-based smoke check. Use the [Keycloak Playwright test](keycloak.md#verify-and-stop) instead. The native scripts and Kubernetes manifests use the default login.

```bash
docker compose up --build -d
docker compose ps
docker compose logs web migrate
bash scripts/compose-smoke.sh   # PowerShell: .\scripts\compose-smoke.ps1
docker compose down             # stops everything, KEEPS the data
```

`docker compose down -v` also **deletes the database volume**. Change `WEB_PORT` or `DB_PORT` in `.env` if a port is in use.

## Native .NET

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

## Rancher Desktop

Rancher Desktop runs a local k3s cluster. (Rancher Manager is a different product that manages many clusters. You do not need it.) Use the engine that is selected in *Preferences → Container Engine*:

```bash
bash scripts/k8s.sh deploy --context rancher-desktop --engine docker     # dockerd (moby)
bash scripts/k8s.sh deploy --context rancher-desktop --engine nerdctl    # containerd
```

```powershell
.\scripts\k8s.ps1 deploy -Context rancher-desktop -Engine docker
```

## Minikube

```bash
minikube start --driver=docker --keep-context
bash scripts/k8s.sh deploy --context minikube --engine minikube
```

## Kubernetes commands

The PowerShell script has the same commands with `-Context`, `-Port`, `-Tag`, `-SkipBuild` and `-ConfirmNamespace`.

```bash
bash scripts/k8s.sh password --context rancher-desktop     # login password of this cluster
bash scripts/k8s.sh forward  --context rancher-desktop     # http://localhost:8080
bash scripts/k8s.sh smoke    --context rancher-desktop     # also restarts the pods
bash scripts/k8s.sh status   --context rancher-desktop     # pods, services, volumes, jobs
bash scripts/k8s.sh logs     --context rancher-desktop
bash scripts/k8s.sh stop     --context rancher-desktop     # keeps the data
bash scripts/k8s.sh reset    --context rancher-desktop --confirm logistics-demo   # DELETES the data
bash scripts/k8s.sh observability --context rancher-desktop  # optional, see observability.md
bash scripts/k8s.sh grafana       --context rancher-desktop  # http://localhost:3000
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
