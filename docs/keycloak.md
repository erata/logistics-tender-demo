# Local OpenID Connect with Keycloak

The default Compose stack uses the application's demo login. The [Compose override](../compose.keycloak.yaml) switches the web host to OpenID Connect and starts Keycloak 26.8.3. You need Docker Compose v2 and free host port 8180. Use only a trusted local machine.

## How the host selects a login method

[Program.cs](../src/LogisticsTenderDemo/Program.cs) reads `Authentication:Mode` at startup through [LoginMode](../src/LogisticsTenderDemo/Auth/KeycloakLogin.cs). The Compose override sets `Authentication__Mode=OpenIdConnect` and supplies `Authentication__ClientSecret` from `KC_CLIENT_SECRET`. The client secret is for the server's code exchange only.

| Setting | Default stack | Keycloak stack |
|---|---|---|
| Mode | `Demo` or unset | `OpenIdConnect` |
| Credential check | Application password form | Keycloak realm `logistics` |
| Identity mapping | Fixed demo account name | Validated issuer and allowlisted `sub` |
| Application cookie | `logistics-demo-auth` | `logistics-keycloak-auth` |
| Sign out | Clear the local session | Clear the local session and request provider logout |

An unrecognized mode or a missing OIDC client secret prevents web startup. If Keycloak is unavailable, the host does not enable the shared password form as a fallback.

## Start

Run these commands at the repository root. The setup scripts leave existing files intact.

```powershell
.\scripts\init-env.ps1
.\scripts\init-keycloak.ps1
```

In Bash, use `bash scripts/init-env.sh` and `bash scripts/init-keycloak.sh` instead. If the default stack is running, stop it with `docker compose down` first. Keep the database volume.

```text
docker compose --env-file .env --env-file .env.keycloak -f compose.yaml -f compose.keycloak.yaml up --build -d
```

Wait for the [realm discovery document](http://localhost:8180/realms/logistics/.well-known/openid-configuration) to return JSON. The app can become healthy before Keycloak finishes importing the realm. Open `http://localhost:8080/tenders`, substituting the `WEB_PORT` from `.env`. Use **localhost** exactly. Select **Sign in with Keycloak**.

| Keycloak username | Password entry in .env.keycloak | Expected access |
|---|---|---|
| `buyer` | `BUYER_PASSWORD` | All tenders and offers |
| `carrier-alpha` | `ALPHA_PASSWORD` | Alpha Freight offers only |
| `carrier-beta` | `BETA_PASSWORD` | Beta Cargo offers only |

Keep both environment files private. `KC_CLIENT_SECRET` authenticates the web application to Keycloak. Never enter it as a user password. To switch accounts use **Sign out**, which clears the application cookie and redirects to Keycloak for provider logout.

## Follow a sign-in

```mermaid
sequenceDiagram
    participant B as Browser
    participant W as ASP.NET Core
    participant K as Keycloak
    B->>W: GET /auth/keycloak
    W-->>B: Redirect with state, nonce and PKCE challenge
    B->>K: Authenticate in the logistics realm
    K-->>B: Redirect with authorization code and state
    B->>W: GET /signin-oidc
    W->>K: Redeem code with client secret and PKCE verifier
    K-->>W: Token response
    W->>W: Validate ID token and map subject to Actor
    W-->>B: Set application cookie and redirect to local page
    B->>W: GET /api/tenders with application cookie
    W-->>B: Tenders visible to this actor
```

1. The cookie handler redirects an anonymous page request to [Login.razor](../src/LogisticsTenderDemo/Components/Pages/Login.razor). The Keycloak link makes a full browser navigation to `/auth/keycloak`. Only local return URLs are allowed.
2. The ASP.NET Core OIDC handler challenges the confidential client `logistics-web`. The [realm import](../deploy/keycloak/logistics-realm.json) requires PKCE with S256 and restricts redirects to the configured callback URLs. Keycloak supports pushed authorization requests, so the handler sends the parameters server to server first. The browser URL then shows only `client_id` and `request_uri`, and the PKCE challenge is not visible there.
3. Keycloak returns a short-lived authorization code to `/signin-oidc`. The host redeems it using the client secret and PKCE verifier. The OIDC middleware validates the identity token against the realm's metadata and signing keys.
4. [KeycloakLogin](../src/LogisticsTenderDemo/Auth/KeycloakLogin.cs) maps the subject from that issuer to an allowlisted actor. Unknown subjects fail. The app owns the buyer and carrier assignments. Changing a username or supplying a role claim cannot grant another company's access.
5. The host issues a protected `logistics-keycloak-auth` cookie. It retains the ID token for logout and discards access and refresh tokens. Blazor and the two read-only API routes still use cookie authentication. There is no bearer-token API.

The containers share a network namespace so the host and browser resolve the same issuer, `http://localhost:8180/realms/logistics`. The provider uses development mode and a disposable database. Removing its container resets its realm. Application data stays in PostgreSQL.

## Verify and stop

The default test run skips the external realm test. With the seeded stack running, Google Chrome installed and the SDK available, run the following in PowerShell. Use the same `WEB_PORT` in `.env` and Compose because the test reads the port directly from the file.

```powershell
$env:KEYCLOAK_TEST_DIR = (Get-Location).Path
try {
    dotnet test tests/LogisticsTenderDemo.E2ETests --filter FullyQualifiedName~KeycloakTests
} finally {
    Remove-Item Env:KEYCLOAK_TEST_DIR
}
```

In Bash use `KEYCLOAK_TEST_DIR="$PWD" dotnet test tests/LogisticsTenderDemo.E2ETests --filter FullyQualifiedName~KeycloakTests`. The [test](../tests/LogisticsTenderDemo.E2ETests/KeycloakTests.cs) uses a single browser session to check each account, seeded offer visibility and anonymous API access after logout. The default password-based smoke command is disabled for this profile.

```text
docker compose --env-file .env --env-file .env.keycloak -f compose.yaml -f compose.keycloak.yaml down
```

Run `docker compose up --build -d` to return to the default login. After changing ports or credentials, recreate the Keycloak stack with the full down and up commands so realm import runs again.

### Sign-in fails after recreating only Keycloak

The disposable realm generates fresh signing keys on creation. A running web host can still have the previous public keys cached. If the web log shows `IDX10503` after a realm reset, wait for discovery to become available and retry in a fresh browser session. To clear the host's discovery cache immediately, use the full down and up sequence above. Keep signature validation enabled. Existing application cookies have their own lifetime and may survive a realm reset because the application database stores their protection keys.

## Limits

This profile targets local Compose. Kubernetes manifests still use Demo mode. HTTP, the development realm and unencrypted database key storage are unsuitable for production. A deployment needs HTTPS, managed secrets, account provisioning, session revocation and encrypted key storage. Signing out in one browser tab does not immediately invalidate an already connected Blazor circuit in another tab.
