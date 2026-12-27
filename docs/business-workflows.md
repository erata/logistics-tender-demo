# Business workflows

The rules that the application enforces and where they are. Everything is fictional.

## Tender

```mermaid
stateDiagram-v2
    [*] --> Draft
    Draft --> Open: deadline in the future
    Open --> Closed
    Open --> Awarded: select winner
    Closed --> Awarded: select winner
    Awarded --> [*]
```

Code: [`Tender`](../src/LogisticsTenderDemo.Core/Tender.cs)

### The submission deadline

The deadline limits **offers**. It does not change the status of the tender.

| Situation | Behavior |
|---|---|
| Open, before the deadline | Carriers see the form and can submit |
| Open, deadline passed | Offers are rejected. Everyone sees a notice instead of the form. The status stays `Open`. |
| The deadline passes while the form is open | The form stays until the next update of the page. A submission is rejected with the reason, and the refresh replaces the form with the notice. |
| Buyer closes or awards before or after the deadline | Allowed. An early award is a decision of the buyer. |

These points are decisions, not accidents:

- **No automatic closing.** It would need a background job and an answer to the question who closed the tender. The rule "no offers after the deadline" does not depend on it.
- **No timer in the page.** The check in the domain is the one that counts. A timer would only hide the form a little earlier.
- **One rule, one clock.** `Tender.AcceptsOffers` is used by the domain and the page. Both use the server's `TimeProvider`. The clock of the browser plays no role.
- **A tie goes against the offer.** At exactly the deadline, an offer is late.

All times are stored, entered and shown in UTC, and the labels say so.

## Offers

- The price is greater than 0, at most 10,000,000 EUR and has at most two decimal places. Delivery takes 1 to 365 days.
- The carrier name comes from the signed-in account, never from the form.
- A carrier may submit several offers for one tender, for example a cheap and a fast one. The application therefore cannot treat a second offer as an accidental duplicate.
- Offers cannot be changed or withdrawn.
- At most one offer can win. Sorting never selects a winner automatically. The buyer can award any submitted offer while the tender is open or closed.
- A carrier sees its own offers and can tell whether one won. Other carriers cannot see the winner's identity or price.

For example, one carrier offers delivery in four days for EUR 1,480 and another in two days for EUR 1,725.50. Sorting by delivery time puts the faster offer first. The buyer can still choose the cheaper offer. The demo has no negotiation rounds or counteroffers.

Code: [`Offer`](../src/LogisticsTenderDemo.Core/Offer.cs)

## Contract and signature

```mermaid
stateDiagram-v2
    [*] --> Draft: winning offer of an awarded tender
    Draft --> Approved
    Approved --> SignaturePending: attempt 1
    SignaturePending --> Signed
    SignaturePending --> Failed
    Failed --> SignaturePending: retry with a new request ID
    Signed --> [*]
```

- There is at most one contract per tender.
- Each attempt has its own request ID. Sending the same request again keeps the ID and the idempotency key.
- A result must match the current request. A late result for an older attempt is rejected.
- `Signed` is final.

| Signature event | Result |
|---|---|
| New event ID, current request | The state changes |
| Known event ID, same content | Ignored as a duplicate |
| Known event ID, different content | Conflict |
| New event ID, old request | Rejected |

When [Service Bus is configured](azure.md), *Simulate signature result* and *Replay last event* put the event on the queue `signature-events` and the page reports it as queued. A consumer applies it with the same rules as the table above. A duplicate delivery is completed without effect. A rejected event goes to the dead-letter queue and changes nothing.

Code: [`Contract`](../src/LogisticsTenderDemo.Core/Contract.cs), [`ContractService`](../src/LogisticsTenderDemo/Services/ContractService.cs)

## Permissions

| Action | Buyer | Carrier |
|---|---|---|
| See tenders | All | All except drafts |
| Create, open, close, award | Yes | No |
| See offers | All | Own |
| Submit offers | No | For their own company |
| See a contract and its history | All | Only for their own winning offer |
| Change a contract | Yes | No |

Services enforce this table for pages and API. Hidden buttons are only a convenience. An item that a user may not see is "not found", so its existence is not revealed.

## Document archiving

In this demo, `Signed` means the simulated provider reported success. When [Blob Storage is configured](azure.md), a background worker writes a JSON copy of each signed contract to the container `contract-archive`: terms, signature history and the notice that the signature is simulated. The blob name and time are saved on the contract.

- Archiving is tracked separately from the signature. A signed contract is never changed back because an upload failed; the worker retries on its next run.
- A copy is written once. A second upload for the same contract keeps the first copy.
- Only the parties who may see the contract can download the copy, from the contract page or from `GET /api/contracts/{id}/archive`.

There is still no signed PDF from a real provider and no retention workflow. Versioning and soft delete on the Azure storage account protect copies against accidental deletion, but they are not a legal retention policy.

## Audit history

Every change of a tender or contract status writes an entry with the old status, new status, actor and time, in the same transaction. Offers are not status changes and have their own timestamp. The seed data was not created by a user and has no audit entries.
