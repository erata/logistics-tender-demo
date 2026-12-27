# Authentication and authorization

**Authentication** establishes who signed in. **Authorization** decides whether that user may perform an action or read a particular record. Both login modes use the same authorization code.

```mermaid
flowchart TD
    subgraph Login["Authentication"]
        Demo["Demo password"] --> Session["Application cookie"]
        KC["Keycloak via OIDC"] --> Session
    end
    Session --> Gate["Protected Blazor page or API route"]
    Gate --> Actor["Actor from trusted claims"]
    subgraph Access["Authorization in services and queries"]
        Actor --> Role["Can this role perform the action?"]
        Actor --> Scope["Which records can this user see?"]
        Role --> Award["Only buyers can award"]
        Scope --> Offers["Carriers see their own offers"]
    end
```

The two branches at the bottom illustrate different checks. A request can need both. For example, a carrier must have the carrier role to submit an offer and must be able to see the tender.

## Who establishes identity?

The host enables one sign-in path at startup. In Demo mode, [DemoAccounts](../src/LogisticsTenderDemo/Auth/DemoAccounts.cs) checks a shared password. Anyone who knows it can choose any account, including the buyer. In [Keycloak mode](keycloak.md#follow-a-sign-in), the provider checks individual credentials. [KeycloakLogin](../src/LogisticsTenderDemo/Auth/KeycloakLogin.cs) maps the validated subject to a fixed local account and rejects unknown subjects. The application assigns the role and carrier name.

[Program.cs](../src/LogisticsTenderDemo/Program.cs) registers distinct cookie schemes for the two modes. ASP.NET Core Data Protection protects the authentication ticket. Both application cookies use `HttpOnly`, `SameSite=Strict`, `SecurePolicy=SameAsRequest` and an eight-hour ticket lifetime. The read-only API uses the application cookie in both modes.

## Where is access enforced?

| Boundary | Check | Example |
|---|---|---|
| Page or endpoint | [Protected pages](../src/LogisticsTenderDemo/Components/Pages/TenderDetails.razor) use `[Authorize]`. The [tender API](../src/LogisticsTenderDemo/Api/TenderApi.cs) uses `RequireAuthorization()`. | An anonymous visitor is redirected to login on a protected page. An anonymous API request receives `401`. |
| Component | `AuthorizeView` controls which actions are displayed. | A carrier does not see buyer controls. The service still checks every award. |
| Application service | [Actor](../src/LogisticsTenderDemo.Core/Actor.cs) exposes `RequireBuyer()` and `RequireCarrier()`. | [OfferService](../src/LogisticsTenderDemo/Services/OfferService.cs) checks the buyer role before awarding and takes the submitting carrier's name from the actor. |
| Database query | [EF Core visibility filters](../src/LogisticsTenderDemo/Data/DbContextExtensions.cs) restrict tenders, offers and contracts before results are returned. | A carrier sees no drafts and can read a contract only when its offer won. |

These are application-level query filters. A new query must explicitly reuse them. See the [permission matrix](business-workflows.md#permissions) for the full list of actions.

## Verify the boundary

1. Use separate browser profiles for `buyer` and `carrier-alpha`. Open the same seeded tender in each. The buyer sees both carriers' offers. Alpha sees its own.
2. Compare `GET /api/tenders/{id}/offers` in the same profiles. The JSON follows the same visibility rules as the page. A carrier requesting the buyer's draft receives `404`.
3. Sign out and repeat the API request in that profile. Expect `401`. [AccessTests](../tests/LogisticsTenderDemo.IntegrationTests/AccessTests.cs) covers the HTTP boundary. The [Keycloak browser test](keycloak.md#verify-and-stop) also exercises provider logout.

## Session limits

The demo login form and logout POST require antiforgery validation. Both login paths restrict return URLs to local destinations. A Blazor circuit already open in another tab can retain its identity until reloaded.

Both setups use local HTTP. The application stores Data Protection keys in PostgreSQL without additional encryption at rest. The disposable Keycloak realm is for development. See [production considerations](architecture.md#before-production).

## Azure resources

The [Azure templates](azure.md#deploy-to-azure) give the app no keys or connection strings for storage and messaging.

- The app runs with a user-assigned managed identity. Its roles are *Storage Blob Data Contributor* on the archive container only, *Azure Service Bus Data Sender* and *Data Receiver* on the signature queue only, and *Key Vault Secrets User*.
- The storage account has shared-key access and public blob access switched off. Service Bus has local (SAS) authentication switched off.
- The database connection string and the demo password are Key Vault secrets, referenced by Container Apps, not stored in the app's settings.
- Archive copies are served only through `GET /api/contracts/{id}/archive`, which applies the same contract visibility as the page. The blob container is never exposed to the browser.

The local emulators use well-known development keys (`UseDevelopmentStorage=true`, `SAS_KEY_VALUE`). They are not secrets, they work only against the emulators, and every emulator port is bound to `127.0.0.1`.
