# Verification

Last run: 2026-12-17, on one Windows 11 machine, on the working tree before the first commit. Update this file when you test again.

## Status

| Environment | Status | What was done |
|---|---|---|
| Build and tests | ✅ Passed | 73 tests, 0 warnings, locked restore |
| A. Native .NET | ✅ Passed | Bash and PowerShell scripts, the manual steps from the README, smoke, browser, restart |
| B. Docker Compose | ✅ Passed | Bash and PowerShell smoke, browser, restart, `down` and `up` with the same data |
| C. Rancher Desktop, dockerd (moby) | ✅ Passed | Deploy, smoke, browser through port-forward, failed migration, stop and redeploy |
| C. Rancher Desktop, containerd (nerdctl) | ⚠️ **Not tested** | Only the check that refuses the wrong engine was tested |
| D. Minikube | ✅ Passed, with an older build | Temporary profile with the Docker driver: deploy, smoke, reset. No browser test. Not repeated after the last UI and `forward` changes. |
| Linux and macOS hosts | ⚠️ **Not tested** | The Bash scripts ran only in Git Bash on Windows |
| GitHub Actions | ⚠️ **Not tested** | The workflow file exists, but nothing was pushed |

Versions: .NET SDK 10.0.405, ASP.NET Core 10.0.16, EF Core 10.0.16, Npgsql provider 10.0.4, PostgreSQL 17.12, Docker Engine 29.5.3, Compose 5.1.4, Kubernetes 1.33.5 (k3s), Minikube 1.33.1 with Kubernetes 1.30.0, kubectl 1.32 and 1.30.

## Commands and results

| Command | Result |
|---|---|
| `dotnet build LogisticsTenderDemo.slnx -c Release -p:RestoreLockedMode=true` | 0 warnings, 0 errors |
| `dotnet test tests/LogisticsTenderDemo.Tests` | 48 passed |
| `dotnet test tests/LogisticsTenderDemo.IntegrationTests` | 25 passed, on real PostgreSQL |
| `dotnet list LogisticsTenderDemo.slnx package --vulnerable --include-transitive` | No known vulnerabilities |
| `dotnet ef migrations has-pending-model-changes --project src/LogisticsTenderDemo` | No changes |
| `docker compose config --quiet`, `kubectl kustomize deploy/k8s/base` | Valid |
| `bash scripts/compose-smoke.sh`, `scripts\compose-smoke.ps1` | `COMPOSE SMOKE PASSED` |
| `scripts/k8s.sh smoke`, `scripts\k8s.ps1 smoke` | `KUBERNETES SMOKE PASSED` |

A copy with only the files that git would track also built successfully.

## What is automated

**Domain tests** cover all state transitions, invalid prices and delivery times, expired and closed tenders, a second award, failure and retry, and a wrong request ID.

**Component tests (bUnit)** cover validation, double submit, the state before the page is interactive, loading, empty and error states, selection, a late answer, and live reload.

**Integration tests** cover migrations, seeding, sorting, parallel awards (different offers and the same offer), the lock between submitting and closing, database constraints, parallel duplicate events, a failed provider call, login, antiforgery, open redirects, roles and ownership.

Removing the `FOR SHARE` lock or the `xmin` conflict handling makes tests fail. This was tried, so these tests do check the protection.

**The smoke check** uses HTTP for health, login, dashboard, contract page and API. It runs the workflow through the application services against the database of the running app. Then the scripts restart database and web, and check that the signed contract is still there. **It does not click in a browser.**

## Browser check

This was done with a temporary script and a local Chrome. The script is not part of the repository. To repeat it by hand:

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
- No test with two web replicas. One replica is a decision, see [ADR-8](decisions.md).
- No history check for secrets, because there are no commits yet. A search of all files that git would track found no generated password and no personal path.
