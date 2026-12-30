# Observability

The application sends traces, metrics and logs with OpenTelemetry. An optional local stack receives them and shows them in Grafana. Without that stack the app behaves as before: nothing is exported and the console log is unchanged.

```mermaid
flowchart LR
    Web["ASP.NET Core web<br/>OpenTelemetry SDK"] -- "OTLP gRPC :4317" --> Col["OpenTelemetry Collector"]
    Col -- "metrics, scraped on :8889" --> Prom[(Prometheus)]
    Col -- "traces" --> Jaeger[(Jaeger)]
    Col -- "logs" --> Loki[(Loki)]
    Prom --> Grafana["Grafana"]
    Jaeger --> Grafana
    Loki --> Grafana
```

The app knows only one address: the collector. Which backend stores what is collector configuration, so a hosted service could replace Jaeger, Loki or Prometheus without a code change. See [why a collector](#design-choices).

## Start

```bash
bash scripts/init-env.sh             # PowerShell: .\scripts\init-env.ps1
bash scripts/init-observability.sh   # PowerShell: .\scripts\init-observability.ps1
docker compose --env-file .env --env-file .env.observability -f compose.yaml -f compose.observability.yaml up --build -d
```

The second script creates `.env.observability` with a random Grafana admin password. It never overwrites the file, and git ignores it. Use the same `-f` and `--env-file` options for `ps`, `logs` and `down`.

| UI | URL | Sign-in |
|---|---|---|
| Application | <http://localhost:8080> | Demo accounts, see the [README](../README.md#demo-accounts) |
| Grafana | <http://localhost:3000> | The dashboard opens without sign-in. Explore needs `admin` with `GRAFANA_ADMIN_PASSWORD` from `.env.observability`. |
| Prometheus | <http://localhost:9090> | None. Alerts under *Alerts*. |
| Jaeger | <http://localhost:16686> | None |

If a port is in use, set `GRAFANA_PORT`, `PROMETHEUS_PORT` or `JAEGER_PORT` in `.env`. All ports are bound to `127.0.0.1`.

Click through the [workflow](business-workflows.md) once. The dashboard updates every 10 seconds, because the overlay sets `OTEL_METRIC_EXPORT_INTERVAL` to 10 s instead of the default 60 s.

`docker compose ... down` stops everything. Prometheus and Loki keep their data in volumes until `down -v`. Jaeger and Grafana keep nothing.

### Follow one action from log to trace

1. Grafana → sign in as `admin` → *Explore* → data source **Loki**.
2. Query `{service_name="logistics-tender-demo"} |= "duplicate"` and open a log line.
3. Select **Jaeger** next to `trace_id`. The trace shows the Blazor click, the `signature.event` span and every SQL command, each with its duration.

The response header `X-Correlation-ID` contains the same trace ID, so a support request can be matched to its trace.

With the [Azure overlay](azure.md#what-you-see) running too, the same click continues through Service Bus: the trace contains the send, the receive and the `signature.event` span that the consumer creates.

## Signals

### Traces

ASP.NET Core, Blazor, `HttpClient` and Npgsql create their spans automatically. Health probes and static framework files are not traced. The workflow adds its own spans from the `ActivitySource` `LogisticsTenderDemo.Workflow`:

| Span | Tags | Marks an error when |
|---|---|---|
| `offer.submit` | `tender.id`, `offer.id` | The request fails |
| `tender.award` | `offer.id`, `tender.id` | Another change won the race (award conflict) |
| `signature.send` | `contract.id`, `signature.request_id` | The provider could not be reached |
| `signature.event` | `signature.request_id`, `signature.event_id`, `signature.outcome`, `contract.id`, `signature.duplicate` | The request fails |
| `contract.archive` | `contract.id`, `archive.name` | The upload or the save fails ([Azure](azure.md)) |

With [Azure configured](azure.md), the Azure SDK adds spans for each Blob Storage request and each Service Bus send and receive.

In Interactive Server mode a button click travels over the existing WebSocket, not as a new HTTP request. Its trace therefore starts with the Blazor event span (`Event onclick -> ...`), not with an HTTP span.

### Metrics

Prometheus names, as the collector writes them:

| Metric | Type | Labels | Meaning |
|---|---|---|---|
| `logistics_offers_submitted_total` | Counter | | Offers saved |
| `logistics_tenders_awarded_total` | Counter | | Successful awards |
| `logistics_tenders_award_conflicts_total` | Counter | | Awards rejected by the [concurrency checks](concurrency.md) |
| `logistics_signature_events_total` | Counter | `signature_outcome` | Provider events applied: `Completed` or `Failed` |
| `logistics_signature_duplicate_events_total` | Counter | | Repeated provider events that changed nothing |
| `logistics_signature_request_failures_total` | Counter | | Requests that could not be sent |
| `logistics_signature_request_duration_seconds` | Histogram | `signature_result` | Duration of the provider call: `sent` or `failed` |
| `logistics_contracts_archived_total` | Counter | | Signed contracts copied to the [archive](azure.md) |
| `logistics_contracts_archive_failures_total` | Counter | | Archive attempts that failed and will be retried |
| `logistics_signature_queue_messages_total` | Counter | `message_result` | Service Bus messages: `applied`, `duplicate`, `retried` or `dead_lettered` |
| `http_server_request_duration_seconds` | Histogram | `http_route`, `http_response_status_code`, ... | Built into ASP.NET Core |
| `aspnetcore_components_circuit_active` | Gauge | | Open Blazor circuits, each holding server memory |
| `db_client_operation_duration_seconds`, `db_client_connection_count` | Histogram, gauge | | Npgsql commands and connection pool |
| `dotnet_*` | Various | | Runtime: GC, memory, CPU, thread pool, exceptions |

Labels have a small, fixed set of values. Tender, offer and contract IDs appear only on spans and in logs: as metric labels they would create one time series per record.

At startup the app records a zero for every workflow counter. Otherwise a counter would first appear with the value 1, and `increase()` in Prometheus would not count that first event.

### Logs

The console log stays as it is. With export enabled, the same records also go to Loki with their message template, placeholders, scopes, `trace_id` and `span_id`. As before, logs contain IDs and status names but no prices, passwords or connection strings.

### Dashboard and alerts

The provisioned dashboard **Logistics Tender Workflow** has four rows: business workflow, Azure integrations, HTTP and Blazor, database and runtime. The Azure row shows archived contracts, archive failures and Service Bus messages by result; it stays at zero when [Azure](azure.md) is not configured. Its JSON is in [deploy/observability/grafana/dashboards](../deploy/observability/grafana/dashboards/logistics-workflow.json) and cannot be changed in the UI. Edit the file and restart Grafana.

[Alert rules](../deploy/observability/alerts.yaml) are evaluated by Prometheus:

| Alert | Fires when |
|---|---|
| `NoTelemetryFromApp` | The app has sent no metrics for about five minutes |
| `CollectorDown` | Prometheus cannot reach the collector |
| `HighServerErrorRate` | More than 5% of requests fail with 5xx for 5 minutes |
| `SlowRequests` | p95 request duration is above one second for 10 minutes |
| `SignatureProviderUnavailable` | A signature request could not be sent in the last 10 minutes |
| `FrequentAwardConflicts` | More than five award conflicts in 15 minutes (info) |
| `SignatureEventsDeadLettered` | A signature event went to the Service Bus dead-letter queue in the last 15 minutes ([Azure](azure.md)) |
| `ContractArchiveFailing` | More than two failed archive attempts in 10 minutes, for 5 minutes ([Azure](azure.md)) |

There is no Alertmanager, so an alert is visible but notifies nobody.

## Kubernetes

The same stack runs in the `logistics-demo` namespace of the [local cluster](deployment.md#kubernetes-commands). Deploy the app first.

```bash
bash scripts/k8s.sh observability    --context rancher-desktop   # stack, Grafana password, OTEL settings for web
bash scripts/k8s.sh grafana-password --context rancher-desktop
bash scripts/k8s.sh grafana          --context rancher-desktop   # http://localhost:3000
```

The manifests in [deploy/observability](../deploy/observability/kustomization.yaml) mount the same configuration files as Compose. All containers run as non-root with a read-only root file system. Storage is `emptyDir`: data is gone when a pod restarts. The `observability` command sets the `OTEL_*` variables on the web Deployment with `kubectl set env`. Later `deploy` runs keep them, because `kubectl apply` removes only fields that an earlier apply had set.

## Configuration

Everything follows the standard [OpenTelemetry environment variables](https://opentelemetry.io/docs/specs/otel/configuration/sdk-environment-variables/).

| Variable | Default | Effect |
|---|---|---|
| `OTEL_EXPORTER_OTLP_ENDPOINT` | Not set | Export is on only when this is set |
| `OTEL_EXPORTER_OTLP_PROTOCOL` | `grpc` | `http/protobuf` for collectors without gRPC |
| `OTEL_SERVICE_NAME` | `logistics-tender-demo` | The `job` label in Prometheus and the service in Jaeger |
| `OTEL_METRIC_EXPORT_INTERVAL` | `60000` | Milliseconds between metric exports |
| `OTEL_TRACES_SAMPLER`, `OTEL_TRACES_SAMPLER_ARG` | Every trace | For example `parentbased_traceidratio` and `0.1` |

To send data to a hosted backend, point `OTEL_EXPORTER_OTLP_ENDPOINT` at it and add credentials with `OTEL_EXPORTER_OTLP_HEADERS`, or keep the collector and change only its exporters.

The setup is in [TelemetrySetup.cs](../src/LogisticsTenderDemo/Observability/TelemetrySetup.cs), the workflow instruments in [WorkflowMetrics.cs](../src/LogisticsTenderDemo/Services/WorkflowMetrics.cs).

## Design choices

**OTLP to a collector, no `/metrics` endpoint in the app.** One protocol for all three signals, and the app needs no Prometheus-specific package or public scrape endpoint. Batching, retries and backend choice live in the collector. The price is one more container.

**Instrumentation always on, export opt-in.** Tests, `dotnet-counters` and `dotnet-trace` see the same spans and metrics as Grafana. A developer without the stack gets no connection errors.

**SQL text, but no parameters.** Npgsql records each statement, which shows which query was slow. Parameter values such as prices are not recorded.

**One-shot commands are not instrumented.** The container health probe runs every 10 seconds and would otherwise appear as a separate service instance.

**Grafana without a shared default password.** Anonymous visitors may only view. Explore can run any query, so it needs the admin account, whose password is random per machine.

## Troubleshooting

| Symptom | Reason and fix |
|---|---|
| The dashboard is empty | Check `docker compose ... logs otel-collector` and that `web` has `OTEL_EXPORTER_OTLP_ENDPOINT`. The first values appear about 10 seconds after a request. |
| Stat panels show 0 after an action | The range is older than the action, or the app was restarted between two scrapes. Choose a longer range. |
| Loki returns 503 for the first minute | Loki is still starting. The collector retries, so no log line is lost. |
| *Explore* redirects to the dashboard | Sign in as `admin`. Anonymous viewers cannot use Explore. |
| "Create .env.observability first" | Run `scripts/init-observability` and pass `--env-file .env.observability`. |

## Limitations

- Local only: no TLS between the components, in-memory or `emptyDir` storage, no retention planning.
- No Alertmanager and no on-call routing.
- No exemplars linking a metric point to a trace, and no tail-based sampling.
- One web replica. With more, the `instance` label distinguishes them, but the dashboard sums them.
