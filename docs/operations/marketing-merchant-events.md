# Connecting a local commerce or booking source

The marketing studio accepts inventory, shopping, booking and refund facts from a tenant's source. During rehearsal the source and Nabra both run locally. Channel delivery remains simulated. Each workspace has its own source key and its own event history.

## Provision the rehearsal

Set `Marketing__EventSources__<workspace-guid>__KeyBase64` in the API's secret configuration. Use at least 32 cryptographically random bytes encoded in Base64. Use lowercase, hyphenated workspace IDs. A workspace without a configured key has no active ingestion endpoint. Keep provider accounts and their credentials separate from this integration.

POST the raw UTF-8 event to `/api/sources/marketing/{workspace-guid}/events`. Put the current Unix time in seconds in `X-Nabra-Timestamp`. Compute HMAC-SHA256 with the decoded secret over the following sequence.

1. The UTF-8 bytes of `v1` and one LF.
2. The lowercase hyphenated workspace ID and one LF.
3. The exact timestamp header and one LF.
4. The exact body bytes you are submitting.

Set `X-Nabra-Signature` to the 64-character hexadecimal digest. Use TLS outside loopback. Keep the request under 32 KiB. Nabra accepts signed timestamps within five minutes of its clock. A retry can carry a fresh signature while keeping the original event ID, business timestamp and body.

## Example stock event

Replace the example times with the times of the rehearsal. Use a distinct subject for each sellable variant or bookable resource.

```json
{
  "eventId": "store-warehouse5-shoe42-revision18",
  "subject": "SHOE-42",
  "kind": "inventory-updated",
  "occurredAt": "2026-12-04T10:00:00Z",
  "data": {
    "quantity": 3,
    "revision": 18,
    "expiresAt": "2026-12-04T10:30:00Z"
  }
}
```

Inventory availability, slot availability, slot closure and feed outage share an increasing revision sequence for each workspace and subject. An expired observation suspends availability-dependent work. Send a new revision when availability changes or the source recovers. A fresh observation describes the current quantity. Preserve the authoritative source event time.

For `purchase-confirmed`, supply Nabra's customer ID in that workspace and the stable order reference in `data.reference`. Include amount and currency for financial reporting. For `refund-confirmed`, use the refund's own reference and put the original order reference in `data.relatedReference`. The two references represent different business records. Commerce sources can submit store and booking facts. Customer opt-ins, private replies and channel-control events use their own paths.

## Interpreting a receipt

| Response | Source action |
| --- | --- |
| 200 and `recorded: true` | Mark the event recorded in the source ledger. |
| 200 and `recorded: false` | Mark the identical replay acknowledged. |
| 400 | Correct the invalid fields or event type. |
| 401 | Check the workspace key, signed bytes and timestamp. |
| 404 | Check provisioning and the customer-to-workspace mapping. |
| 409 | Compare the existing business event or newer resource revision before resubmitting. |
| 413 | Reduce the request to one event within the size limit. |

When a connection is interrupted, retry with the same event ID and unchanged business facts. Corrections use a new business event or reversal. Rehearse a duplicate purchase, a later refund, an expired inventory feed, a lower inventory revision and an event signed for another workspace. [API acceptance test](../../backend/tests/OmniAI.Api.IntegrationTests/Marketing/MerchantFeedTests.cs)
