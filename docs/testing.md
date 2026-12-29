# Testing

Run tests from the repository root with the SDK specified in [global.json](../global.json). The default suite includes 62 domain, authentication and component tests, 49 integration tests and one browser workflow. Two more integration tests need the [Service Bus emulator](azure.md#tests) and are skipped by default. A second browser test requires the [Keycloak stack](keycloak.md#verify-and-stop). See [verification](verification.md) for recorded results.

| Level | Project | Proves | Needs |
|---|---|---|---|
| Domain | `LogisticsTenderDemo.Tests` | State machines, limits, deadline | Nothing |
| Component (bUnit) | `LogisticsTenderDemo.Tests` | Validation, loading and error states, double clicks, late responses, disposal | Nothing |
| Service and API | `LogisticsTenderDemo.IntegrationTests` | Queries, roles, data isolation, login, migrations, idempotency, workflow metrics and spans | Docker |
| Page on real services (bUnit) | `LogisticsTenderDemo.IntegrationTests` | What the user sees when a write succeeds and the refresh fails, live updates | Docker |
| Concurrency | `LogisticsTenderDemo.IntegrationTests` | The table in [concurrency.md](concurrency.md) | Docker |
| Azure Blob Storage | `LogisticsTenderDemo.IntegrationTests` | Contract archive against Azurite: once, never overwritten, retried, access-checked | Docker |
| Azure Service Bus (opt-in) | `LogisticsTenderDemo.IntegrationTests` | Duplicate delivery, dead-lettering | Docker, `SERVICEBUS_EMULATOR_ACCEPT_EULA=Y` (license acceptance) |
| Browser (Playwright) | `LogisticsTenderDemo.E2ETests` | One workflow with three users, circuits and cookies | Docker, Google Chrome |
| Keycloak (opt-in) | `LogisticsTenderDemo.E2ETests` | Three successive sign-ins, carrier isolation and logout | Seeded Keycloak Compose stack, Google Chrome, `KEYCLOAK_TEST_DIR` |

```bash
dotnet test LogisticsTenderDemo.slnx
```

## Choices

**Real PostgreSQL, no EF Core InMemory.** InMemory has no transactions, unique indexes, `xmin` or row locks. The most important tests would prove nothing. Testcontainers starts one throwaway container per test project, with the same image as Compose and Kubernetes.

**Few interfaces for tests.** `IOfferService` exists because the component tests need answers in a chosen order. The page tests need no further interfaces: they use the real services and replace only the `IDbContextFactory`, which can then fail or wait.

**Browser sessions.** The default workflow uses three isolated Chrome contexts to observe changes across sessions. The Keycloak test deliberately reuses one context so an unexpected automatic sign-in after logout would break the next account switch. CI skips this extra test unless explicitly configured.

## Continuous integration

The [CI workflow](../.github/workflows/ci.yml) and the [security workflow](../.github/workflows/security.yml) run on pull requests and pushes to `main`. Pushing a feature branch alone does not trigger them. All jobs run independently.

- `build-and-test` restores locked packages (which also audits them for known vulnerabilities), checks formatting, builds in Release with the .NET analyzers at the `recommended` level and warnings as errors, runs all three test projects and checks for pending EF Core model changes.
- `deployment-files` starts the Compose stack, runs the smoke and restart checks, renders the Kubernetes manifests and checks Bash syntax. It does not deploy to a cluster.
- `observability-files` validates the collector configuration, the Prometheus configuration with its alert rules and the dashboard JSON, and renders the Compose overlay and the Kubernetes manifests of the [observability stack](observability.md).
- `azure-files` lints and builds the [Bicep templates](azure.md#deploy-to-azure) and their parameter file, validates the emulator queue definition and renders the Compose overlay. It starts no emulator, so no license is accepted in CI.
- `codeql` analyzes the C# code and the workflow files with the `security-and-quality` queries. Findings appear under *Security > Code scanning*. It also runs weekly.
- `dependency-review` fails a pull request that adds a dependency with a known high or critical vulnerability.
- `trivy` scans the repository for vulnerable packages, committed secrets and Dockerfile or Kubernetes misconfiguration, then builds the image and scans its operating-system and .NET packages. High and critical findings with an available fix fail the job.

[Dependabot](../.github/dependabot.yml) opens weekly update pull requests for NuGet packages, GitHub Actions and container images. Analyzer rules that are switched off on purpose are listed with their reason in [.editorconfig](../.editorconfig).

## How the concurrency tests work

A test that starts two tasks and hopes for a collision can pass for the wrong reason. Two tools avoid this:

- **`BeforeSave`**, an EF Core interceptor, stops an operation after it has read its data and before it writes. With `AllArrived(2)`, both operations have seen the same state before either continues.
- **`WaitForBlockedSessionsAsync`** asks PostgreSQL through `pg_blocking_pids` whether another session really waits for a lock. The first operation continues only then.

Timeouts limit how long a broken test can hang. They never decide whether a test passes.

Each test also checks the stored result: winner, status and audit history.

## Do the tests protect anything?

To find out, the protection was removed from the production code, one piece at a time. Each change made at least one test fail:

| Removed or changed | Failing test |
|---|---|
| `FOR SHARE` when submitting | `Closing_waits_for_a_running_submission` |
| `FOR SHARE` replaced by `FOR UPDATE` | `Submissions_do_not_block_each_other` |
| `FOR UPDATE` for events | `Duplicates_that_arrive_while_the_first_event_is_processed_are_ignored` |
| Handling of stale updates | Four tests, among them the award of the same offer |
| Winner index as an expected constraint | The award of different offers |
| Log and notification before the commit | `Failed_commit_leaves_no_trace_in_data_or_log` |
| Check for outdated loads | Three component and page tests |

This was done once by hand and is not part of CI.

## Screenshots

The browser test writes the pictures of the README when `SCREENSHOT_DIR` is set to an absolute path:

```bash
SCREENSHOT_DIR="$PWD/docs/images" dotnet test tests/LogisticsTenderDemo.E2ETests
```

It saves six pictures along the workflow. The pictures of the Grafana dashboard and of the Azure path (`contract-archived.png`, `archive-copy.png`, `jaeger-queue-trace.png`) were taken by hand from the running Compose stacks, following [observability.md](observability.md) and [azure.md](azure.md#what-you-see), with the same synthetic data. Chrome starts with an English UI so date fields look the same on every machine. Before each picture, the test removes elements that browser extensions or local filtering software add outside `<body>`.
