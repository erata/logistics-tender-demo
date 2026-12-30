# Azure, locally and in the cloud

Two workflow steps can use Azure services:

- **Contract archive in Blob Storage.** When a contract is signed, a background worker writes a JSON copy to the blob container `contract-archive`: the terms, the signature history and the notice. The copy is written once and never replaced. Buyer and carrier download it from the contract page.
- **Signature events through Service Bus.** *Simulate signature result* and *Replay last event* put the provider event on the queue `signature-events`. A consumer in the app applies it with the same idempotent handler as the direct call. Duplicates are completed without effect, and events that break a rule go to the dead-letter queue.

Both are optional. Without configuration the app archives nothing and handles signature events directly, as before. Tests, the default Compose stack and Kubernetes keep working without Azure.

The code is the same locally and in Azure. Only the configuration differs:

| Workflow step | Local | Azure | Local sign-in | Azure sign-in |
|---|---|---|---|---|
| Contract archive | [Azurite](https://github.com/Azure/Azurite) 3.38.0 | Blob Storage, container `contract-archive`, versioning and soft delete | Azurite's well-known development account | Managed identity, role *Storage Blob Data Contributor* on the container |
| Signature events | [Service Bus emulator](https://learn.microsoft.com/azure/service-bus-messaging/overview-emulator) 2.0.1 with SQL Server 2022 | Service Bus Basic, queue `signature-events` | The emulator's fixed development key | Managed identity, roles *Data Sender* and *Data Receiver* on the queue |
| Database | PostgreSQL 17 container | PostgreSQL Flexible Server 16 | Password from `.env` | Password from Key Vault |
| Telemetry | [Observability stack](observability.md) | Application Insights through the Container Apps OpenTelemetry agent | – | – |

## Configuration

| Setting | Meaning |
|---|---|
| `Azure:Blob:ConnectionString` or `Azure:Blob:ServiceUri` | Turns the archive on. A connection string for Azurite, an endpoint for Azure. |
| `Azure:Blob:Container` | Default `contract-archive`. |
| `Azure:Blob:ArchiveInterval` | How often the worker looks for unarchived contracts. Default 30 s. A signature wakes it at once. |
| `Azure:Blob:ArchiveWorkerEnabled` | Default `true`. Tests set `false` and call the service directly. |
| `Azure:ServiceBus:ConnectionString` or `Azure:ServiceBus:FullyQualifiedNamespace` | Turns the queue on. A connection string for the emulator, a namespace for Azure. |
| `Azure:ServiceBus:SignatureEventsQueue` | Default `signature-events`. |
| `AZURE_CLIENT_ID` | With an endpoint instead of a connection string, `DefaultAzureCredential` signs in. In Container Apps this variable selects the user-assigned managed identity. Locally the Azure CLI login is used. |

In Compose and Kubernetes these settings are environment variables with `__` instead of `:`, for example `Azure__Blob__ConnectionString`.

## Local emulators

```bash
bash scripts/init-env.sh     # PowerShell: .\scripts\init-env.ps1
bash scripts/init-azure.sh   # PowerShell: .\scripts\init-azure.ps1
# Read the license terms below, then set ACCEPT_EULA=Y in .env.azure
docker compose --env-file .env --env-file .env.azure -f compose.yaml -f compose.azure.yaml up --build -d
```

`init-azure` creates `.env.azure` with a random SQL Server password for the emulator. It never overwrites the file, and git ignores it. Use the same `-f` and `--env-file` options for `ps`, `logs` and `down`. The overlay can be combined with `compose.observability.yaml`; Azure SDK spans then appear in Jaeger under the workflow spans.

| Container | Port on 127.0.0.1 | Purpose |
|---|---|---|
| `azurite` | 10000 (`AZURITE_BLOB_PORT`) | Blob endpoint. [Azure Storage Explorer](https://learn.microsoft.com/azure/storage/storage-explorer/vs-azure-tools-storage-manage-with-storage-explorer) connects with *Local storage emulator*. |
| `servicebus` | 5672 (AMQP), 5300 (health) | Service Bus emulator. Its queues come from [servicebus-config.json](../deploy/azure-local/servicebus-config.json). |
| `servicebus-sql` | none | Storage of the emulator, SQL Server Developer edition (`MSSQL_PID=Developer`). |

The app reaches the emulators inside the Compose network, so the host ports are only for your own tools. On Windows, Hyper-V often reserves port ranges that contain 5300 and 5672 (`netsh interface ipv4 show excludedportrange protocol=tcp`). The container then starts, but the port cannot be reached from the host. Set `SERVICEBUS_PORT=15672` and `SERVICEBUS_ADMIN_PORT=15300` in `.env` in that case. The emulator retries until SQL Server is ready, so warnings in the first minute of the web log are expected.

### License terms

Azurite is MIT-licensed. The Service Bus emulator and the SQL Server image it needs are not open source. Their start requires `ACCEPT_EULA=Y`, which means you accept these terms:

- [Service Bus emulator license](https://github.com/Azure/azure-service-bus-emulator-installer/blob/main/EMULATOR_EULA.txt)
- [SQL Server container image license](https://go.microsoft.com/fwlink/?linkid=857698)

In short, both allow development and testing only, not production. They forbid redistributing the software, and SQL Server forbids publishing benchmark results without Microsoft's approval. Both send usage data to Microsoft.

The acceptance is personal: whoever runs the emulators accepts the terms. That is why:

- The scripts never set the variable for you. `.env.azure` contains it as a comment, and Compose refuses to start until it is set.
- `.env.azure` is ignored by git, so your acceptance is never committed and does not apply to anyone who clones the repository.
- The repository contains no emulator or SQL Server files, only image names. Each machine pulls the images from Microsoft's registry.
- CI renders the Compose file with a placeholder but starts neither emulator.

### Limits of the emulators

- The Service Bus emulator is for development only: no Azure AD sign-in, no scaling, at most 50 queues and topics, and configuration only through the JSON file. See [the official limits](https://learn.microsoft.com/azure/service-bus-messaging/overview-emulator#known-limitations).
- Azurite accepts the shared development key, while the Azure storage account allows only Azure AD sign-in. An error in role assignments therefore appears only in Azure.
- The Kubernetes manifests do not contain the emulators. Kubernetes runs the app without Azure services.

## What you see

Sign in as `buyer` and take a tender through to *Simulate success*. With both emulators running:

1. The contract page reports that the event was sent to Service Bus. A moment later it shows *Signed* without a reload, because the consumer applied the event and the change notifier told the page. The archive worker then writes the copy, and the *Archive* row links to it.

   ![A signed contract: the message says the event was sent to Azure Service Bus, and the Archive row links to the copy in Azure Blob Storage](images/contract-archived.png)

2. *Archive copy* downloads the JSON document from `GET /api/contracts/{id}/archive`: the agreed terms, the signature request, the full status history and the notice that the signature is simulated. The winning carrier can download it too, the other carrier gets `404`, and an anonymous request gets `401`.

   ![The archive copy as JSON with terms, signature request, four history entries and the notice](images/archive-copy.png)

3. With the [observability stack](observability.md) running as well, Jaeger shows the whole path as one trace: the Blazor click, `ServiceBusSender.Send`, `ServiceBusProcessor.ProcessMessage` with the `signature.event` span and its SQL commands, and `ServiceBusReceiver.Complete`. The trace context travels inside the message.

   ![A Jaeger trace from the click through the Service Bus send and receive to the signature event and its SQL commands](images/jaeger-queue-trace.png)

   To start all three overlays together:

   ```bash
   docker compose --env-file .env --env-file .env.observability --env-file .env.azure \
     -f compose.yaml -f compose.observability.yaml -f compose.azure.yaml up --build -d
   ```

## Tests

[AzureTests.cs](../tests/LogisticsTenderDemo.IntegrationTests/AzureTests.cs) starts Azurite with Testcontainers and checks the archive: each signed contract is archived once, the copy is never overwritten, a failed upload is retried, only the parties of the contract can read it, and the worker archives soon after the signature.

The two Service Bus tests start the emulator only when `SERVICEBUS_EMULATOR_ACCEPT_EULA=Y` is set, which also means accepting the licenses above. Otherwise they are skipped. They check that an event delivered twice is applied once and that an event for an unknown request is dead-lettered.

```bash
SERVICEBUS_EMULATOR_ACCEPT_EULA=Y dotnet test tests/LogisticsTenderDemo.IntegrationTests --filter "FullyQualifiedName~ServiceBusTests"
```

## Deploy to Azure

[deploy/azure](../deploy/azure) holds Bicep templates for one resource group:

```mermaid
flowchart LR
    User((Browser)) -- HTTPS --> App["Container App 'web'<br/>1 replica, sticky sessions"]
    Job["Container Apps job 'migrate'"] --> Pg
    App --> Pg[(PostgreSQL Flexible Server)]
    App -- "managed identity" --> Blob[(Blob Storage<br/>contract-archive)]
    App -- "managed identity" --> Sb[[Service Bus<br/>signature-events]]
    App -. "secrets" .-> Kv[(Key Vault)]
    App -. "OpenTelemetry agent" .-> Ai["Application Insights"]
```

1. Build the image and push it to a registry, for example an Azure Container Registry:

   ```bash
   az acr build --registry <registry> --image logistics-tender-demo:1.0 .
   ```

2. Deploy. The passwords come from environment variables so they never land in a file:

   ```bash
   az group create --name rg-logistics-demo --location westeurope
   export POSTGRES_ADMIN_PASSWORD='<at least 16 characters>' DEMO_PASSWORD='<at least 12 characters>'
   az deployment group create --resource-group rg-logistics-demo \
     --parameters deploy/azure/main.bicepparam \
     --parameters containerImage=<registry>.azurecr.io/logistics-tender-demo:1.0 containerRegistryName=<registry>
   ```

3. Apply the migrations, then open `appUrl` from the deployment outputs:

   ```bash
   az containerapp job start --resource-group rg-logistics-demo --name <migrationJobName output>
   ```

What the templates choose and why:

- **No keys.** The storage account has shared-key access switched off and Service Bus has local authentication switched off. The app signs in with a user-assigned managed identity whose roles are limited to the one container and the one queue.
- **Secrets in Key Vault.** The database connection string and the demo password are Key Vault secrets. Container Apps reads them with the managed identity, so they do not appear in the app's configuration.
- **One replica with sticky sessions.** Blazor Server keeps each circuit in memory and the change notifier is in-process, as described in the [architecture](architecture.md). More replicas would need a SignalR backplane and a shared notifier.
- **Migrations as a manual job,** the same `migrate` command as in Compose and Kubernetes, so the app never changes the schema on start.

The templates are a starting point for a demo, not a production landing zone. They use public endpoints with the *Allow Azure services* firewall rule on PostgreSQL, the smallest SKUs and no private networking. `az group delete --name rg-logistics-demo` removes everything. The templates were linted and built with Bicep 0.50, but not deployed to a subscription as part of this repository.

## Design choices

- **The archive is written after the signature, not in the same transaction.** A blob upload cannot join a database transaction. The worker first uploads, then records the blob name. If the app stops in between, the next run uploads again; the upload is create-only (`If-None-Match: *`), so the first copy stays and the run just records it. See [ADR-14](decisions.md#adr-14-azure-services-behind-configuration-emulators-locally).
- **The queue does not replace idempotency.** Service Bus delivers at least once. The consumer uses the same check on the provider event ID as the direct call, so a second delivery changes nothing.
- **Poison messages go to the dead-letter queue.** A rule violation or an unreadable body is dead-lettered at once. Other errors abandon the message, and Service Bus dead-letters it after five deliveries.
- **Metrics and alerts.** `logistics.contracts.archived`, `logistics.contracts.archive_failures` and `logistics.signature.queue.messages` (tag `message.result`: `applied`, `duplicate`, `retried`, `dead_lettered`) join the [workflow metrics](observability.md). The Grafana dashboard shows them in its own row, and two [alert rules](observability.md#dashboard-and-alerts) fire on dead-lettered events and on a lasting archive outage.
