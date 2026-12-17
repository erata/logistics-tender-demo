# Verification

## Optional Keycloak profile, 2026-12-17

The local working tree passed locked restore, Release build (zero warnings), formatting and the NuGet audit. A separate Compose project ran Keycloak 26.8.3, the web host and a seeded PostgreSQL database. With `KEYCLOAK_TEST_DIR` enabled, `dotnet test -c Release --no-build` passed **107 tests** (61 unit/component, 44 integration, 2 Chrome workflows), with zero skips.

The Keycloak workflow exercised all three users and logout. Recreating only the disposable realm during testing caused one rejected sign-in with `IDX10503`. The next full run passed after the signing keys refreshed. See [recovery steps](keycloak.md#sign-in-fails-after-recreating-only-keycloak). The GitHub workflow does not start Keycloak.

## Previous baseline

The local results below were recorded on Windows 11 on 2026-12-17 before the review changes were committed as `e837c55`. [PR #1](https://github.com/erata/logistics-tender-demo/pull/1) merged those changes into `main` at `128fd3b`. Both commits have the same file tree. The local results do not establish the outcome of GitHub-hosted CI.

"Earlier version" refers to checks on `9b86275` that were not repeated for the review changes.

## Status

| Environment | Status | What was done |
|---|---|---|
| Build, format, tests | Passed | Locked restore, 0 warnings, 99 tests. The integration tests ran five times in a row. |
| Clean copy | Passed | Only the files that git would commit: locked restore, build, unit tests, Compose |
| Docker Compose | Passed | Build, migration, startup, smoke, restart with the same data (Bash script) |
| Native .NET | Passed | Bash script: migration, startup, smoke, database outage and recovery. Run before the last change to the offer form and the disabled buttons. |
| Browser | Passed | One workflow with three users in Google Chrome |
| PowerShell scripts | Earlier version | Only a syntax check for the current version |
| Rancher Desktop, dockerd (moby) | Earlier version | Deploy, smoke, port-forward, failed migration, redeploy. The manifests have not changed since and still render. |
| Minikube | Earlier version | Deploy, smoke, reset. No browser test. |
| Rancher Desktop, containerd (nerdctl) | Not executed | Only the check that refuses the wrong engine was tested |
| Linux and macOS hosts | Not executed | The Bash scripts ran only in Git Bash on Windows |
| GitHub Actions | Passed | Reported by the repository owner for `main` at `f1ea242`. See [CI runs](https://github.com/erata/logistics-tender-demo/actions/workflows/ci.yml) for the result of each push or pull request. |

## Post-merge checks

- Gitleaks 8.30.1 scanned the history reachable from `origin/main` at `128fd3b` with `gitleaks git --redact --log-opts=origin/main .` and reported no leaks. Commit author email addresses are a separate privacy check.
- `dotnet list LogisticsTenderDemo.slnx package --vulnerable --include-transitive --no-restore` reported no known vulnerabilities across all five projects. This check covers NuGet dependencies only.

Versions: .NET SDK 10.0.405, ASP.NET Core 10.0.16, EF Core 10.0.16, Npgsql provider 10.0.4, PostgreSQL 17.12, Docker Engine 29.5.3, Playwright 1.66.0.

## Commands and results

| Command | Result |
|---|---|
| `dotnet restore LogisticsTenderDemo.slnx --locked-mode` | Passed |
| `dotnet build LogisticsTenderDemo.slnx --no-restore -c Release` | 0 warnings, 0 errors |
| `dotnet format LogisticsTenderDemo.slnx --verify-no-changes` | No changes |
| `dotnet test tests/LogisticsTenderDemo.Tests` | 54 passed |
| `dotnet test tests/LogisticsTenderDemo.IntegrationTests` | 44 passed, on real PostgreSQL |
| `dotnet test tests/LogisticsTenderDemo.E2ETests` | 1 passed, with Google Chrome |
| `dotnet ef migrations has-pending-model-changes --project src/LogisticsTenderDemo` | No changes |
| `dotnet list … package --vulnerable --include-transitive` | No known vulnerabilities |
| `docker compose config --quiet`, `kubectl kustomize deploy/k8s/base` | Valid |
| `bash scripts/compose-smoke.sh` | `COMPOSE SMOKE PASSED` |
| `bash scripts/native.sh smoke` | `SMOKE PASSED` |
| Relative links and anchors in all Markdown files | No broken links |
| Search of the Git history for key patterns, the local passwords and personal paths | Nothing found. This was a pattern search, not a dedicated secret scanner. |

The regression tests for the defects that are described in [ADR-10](decisions.md#adr-10-the-result-of-a-write-does-not-depend-on-the-read-after-it) and in [concurrency.md](concurrency.md) failed on the previous version of the code before the fixes were made. [testing.md](testing.md#do-the-tests-protect-anything) shows which test fails when a protection is removed.

**The smoke check** uses HTTP for health, login, dashboard, contract page and API. It runs the workflow through the application services against the database of the running app. It does not click in a browser.

## Browser check

The main workflow is automated in [`TenderToSignatureTests`](../tests/LogisticsTenderDemo.E2ETests/TenderToSignatureTests.cs). The longer list below was last checked on 2026-12-17 with the first commit, and was **not repeated** for the current version. To repeat it by hand:

1. Sign in as `buyer`. Submit the empty tender form: four messages appear.
2. Enter a deadline in the past: the service rejects it. Enter a future deadline, create the draft and open it.
3. Sign in as `carrier-alpha` and `carrier-beta` in other browser profiles and open the same tender. Try price `-5` and `0` days: two messages, nothing is saved. Then submit valid offers. Each carrier sees only its own.
4. The buyer page shows both offers without a reload. Change the sort order. Award the offer of `carrier-beta`.
5. `carrier-beta` sees the win without a reload. `carrier-alpha` does not see who won.
6. Create the contract, approve it, start the signature, send the request again, simulate a failure, retry, simulate success.
7. Press *Repeat last event*: a message appears and the history still has 6 entries.
8. Open the contract URL as `carrier-alpha`: "not found". As `carrier-beta`: visible, without buttons.
9. Check the tender list at 360 px width, then sign out. The pages need a login again.

## Failure checks

The database outage was repeated for the current version. The Kubernetes checks are from the first commit.

- A migration Job with a broken image: the script printed the Job log, stopped with an error, and the old web version kept running.
- `docker compose stop db`: `/health/live` stayed 200 and `/health/ready` changed to 503. It recovered after the database started.
- The Kubernetes scripts refused a missing context, an unknown context, the wrong engine, and `reset` without confirmation.
- `forward` reconnected after its kubectl process was stopped.

## Problems seen during testing

- **Ports.** Port 8080 was used by another program on the test machine, so Compose was tested from the host on 8085 and port-forward on 8086. Windows had reserved port 5433, so the default database port is now 15432. The scripts explain both situations.
- **One unexplained test failure.** In one run, all 24 integration tests of that time failed because the test fixture did not start. The message was not recorded and the cause is unknown. All later runs started normally.
- **One stalled deployment.** Once, the local virtual machine stopped responding for about 25 minutes and the rollout timed out. The same deployment then finished in 19 seconds.

## Not done

- No load test, no accessibility audit with a screen reader, no test in Firefox or Safari.
- No test with two web replicas. One replica is a decision, see [ADR-8](decisions.md#adr-8-local-kubernetes-with-one-web-replica).
- The metrics were checked by a test, but not with `dotnet-counters` or an exporter.
- Rendering of the Mermaid diagrams on GitHub was not verified during the local review.
