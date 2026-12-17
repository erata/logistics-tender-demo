# Concurrency and idempotency

What happens when two things occur at the same time, and which mechanism decides.

## Guarantees

| Race | Mechanism | Result | Test |
|---|---|---|---|
| Two buyers award different offers | Partial unique index `UX_Offers_OneWinnerPerTender` | One winner, one conflict | `Two_awards_…(sameOffer: False)` |
| The same offer is awarded twice | `xmin` check on the tender | One award, one conflict | `Two_awards_…(sameOffer: True)` |
| Award against closing | `xmin` check on the tender | One wins, the other gets a conflict | `Award_that_loses_against_closing_…` |
| Closing during a submission | `FOR SHARE` on the tender | Closing waits. The offer was in time. | `Closing_waits_…` |
| Two submissions | Shared locks do not block each other | Both are saved | `Submissions_do_not_block_each_other` |
| Two contract drafts | Unique index on the tender | One contract, one conflict | `Two_contract_drafts_…` |
| Two signature starts | `xmin` check on the contract | One request is sent | `Two_signature_starts_…` |
| The same signature event in parallel | `FOR UPDATE` on the contract and the stored event ID | Applied once, others ignored | `Duplicates_that_arrive_…` |

The tests are in [`ConcurrencyTests.cs`](../tests/LogisticsTenderDemo.IntegrationTests/ConcurrencyTests.cs).

## Closing during a submission

This example follows a valid offer that acquires its lock before a buyer closes the tender.

```mermaid
sequenceDiagram
    participant S as OfferService
    participant DB as PostgreSQL
    participant T as TenderService
    S->>DB: Begin transaction and read tender FOR SHARE
    DB-->>S: Open tender, shared lock held
    S->>S: Check status and deadline
    T->>DB: Update tender to Closed
    Note over DB,T: Update waits for the shared lock
    S->>DB: Insert offer and commit
    DB-->>S: Offer saved, lock released
    DB-->>T: Close can complete
```

If closing commits first, the locked read instead returns a closed tender and the domain rejects the offer. [OfferService.SubmitAsync](../src/LogisticsTenderDemo/Services/OfferService.cs) reads the clock after acquiring the lock, so waiting cannot preserve an earlier submission time.

## Optimistic by default

PostgreSQL changes the system column `xmin` with every update of a row. EF Core uses it as a concurrency token: `UPDATE … WHERE "Id" = @id AND xmin = @old`. If no row matches, somebody was faster.

This costs nothing without a conflict, and conflicts between buyers are rare. The loser gets a message and sees the current state.

## Locks where a version is not enough

**Submitting an offer** only inserts a row. The tender does not change, so `xmin` cannot notice that it was closed in between. `OfferService.SubmitAsync` therefore reads the tender with `FOR SHARE`. The clock is read after the lock, so a request that had to wait cannot use an old timestamp.

**Signature events** take `FOR UPDATE` on the contract. With `xmin` alone, a parallel duplicate would fail with a conflict, and the provider would deliver it again. With the lock it waits, finds the stored event ID and reports "duplicate".

No lock is held during a call to the provider.

## From a database error to a message

`SaveOrConflictAsync` turns two situations into a `ConflictException`: a stale `xmin`, and a violation of a unique constraint that the caller has named. The constraint names are constants in [`AppDbContext`](../src/LogisticsTenderDemo/Data/AppDbContext.cs), used by both the model and the services.

A violation of any other constraint is a bug. It stays a `DbUpdateException`, is logged with its details, and the user gets a generic message.

## Signature requests

1. Save `SignaturePending` with a new request ID and commit.
2. Call the provider with an idempotency key. No transaction is open.
3. Later, receive an event with the result.

If step 2 fails, the request ID is already stored. The page explains this, and *Send request again* repeats the same request with the same key.

## What is not covered

- **An unknown commit result.** If the connection breaks while PostgreSQL commits, the application cannot know whether the change was saved. The page says that the result is unknown and reloads, so that the user can check.
- **Offer submissions have no idempotency key.** A second submission after such an error creates a second offer, and two offers of one carrier are legal. An ID created together with the form would solve this: the primary key would refuse the second insert, and the service could return the existing offer. Status changes do not have this problem, because the state machine refuses to repeat them.
- **No automatic repair of "saved but not sent".** This would need an outbox table with a background worker, and a reconciliation job that asks the provider about old pending requests.
- **Leaving the page cancels a running change.** It is then either completely saved or not at all, but nobody sees the result until the page is opened again.
