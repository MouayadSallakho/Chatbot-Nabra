# Cross-channel pilot evidence

The support lead can rehearse the staff and visitor workflows locally. The person responsible for the release records a separate result for each real channel once the business connects its assets.

| Workflow | Local rehearsal | Evidence required at the pilot |
| --- | --- | --- |
| Customer message and reply | Use two separate customers in the Messenger and Instagram simulators. Open each thread in the shared inbox. | Record the incoming message, staff reply and receipt on the destination device for each connected account. |
| Ownership and failed sends | Use the Instagram simulator's handover, duplicate notification and delivery recovery scenarios. | Verify that another application's takeover pauses replies and that a missing confirmation cannot deliver twice. |
| Team coverage | Leave an opening delivery question without eligible staff, correct the team and preview routing. Change the rule in a second tab before confirming. Reopen the preview and confirm the new destination. | Record rejection of the stale destination, the assignee on the refreshed thread and removal from the unassigned queue. |
| Customer identity | Give two test customer records the same staff-chosen name on different channels. Verify their identity separately, confirm the merge, inspect an earlier first message and undo the merge from the original record. | Confirm each original conversation and channel returns to the right customer and that later conversations retain their owner. |
| Private information | Add a staff note and inspect both the staff transcript and visitor transcript. Inspect the accessible customer history with and without conversation-read permission. | Record the result using synthetic customers and an account with the appropriate role. |
| Attachments | Exercise a valid local image and an unsupported file. Verify the caption survives an opted-in workspace's thumbnail expiry. | Establish the accepted media types, scanner, storage, backup retention and deletion policy before serving provider downloads. |

## Support-only launch and image retention

The first pilot covers customer-initiated support and staff replies. Campaigns, audience imports and promotional templates are deferred. The project owner has no public domain yet. A staging domain, the responsible business name and a monitored support address are needed before publishing the customer-facing notices.

For the support pilot, start with a proposed **90 days from the image message** for stored JPEG previews. This leaves a quarter for a customer to reopen a case or query a delivery. Before activating the policy, check the age of images in unresolved cases: the current job uses message age and can expire a preview while its conversation is still open. If the team needs those older images, leave the workspace setting disabled until it can support that workflow. After the first quarter, review how often the team actually needed older images and shorten or extend the period on that evidence.

To preview the impact in PostgreSQL, supply the target workspace ID through `psql -v workspace_id=<uuid>`. Each row groups messages by the conversation's current status. An empty result means no previews would expire at the time of the query.

```sql
SELECT c.status, count(DISTINCT c.id) AS conversations,
       count(*) AS messages_with_expiring_previews
FROM conversations c
JOIN messages m ON m.conversation_id = c.id
WHERE c.tenant_id = :'workspace_id'::uuid
  AND m.sent_at < now() - interval '90 days'
  AND EXISTS (
    SELECT 1 FROM unnest(m.attachments) item
    WHERE starts_with(item, 'data:image/jpeg;base64,')
  )
GROUP BY c.status
ORDER BY c.status;
```

Only set `InboxMediaRetention__Workspaces__<workspace-guid>=90` after the workspace approves expiry. The setting affects stored previews in the application database. Captions, message history, original files held by a provider and database backups have separate lifetimes. Before a live pilot, document backup expiry and how deletion requests are handled after a restore. The ICO explains how to set a purpose-based period. Zendesk provides an example of a different approach tied to archived support tickets. [ICO storage limitation](https://ico.org.uk/for-organisations/uk-gdpr-guidance-and-resources/data-protection-principles/a-guide-to-the-data-protection-principles/storage-limitation/) · [Zendesk attachment schedules](https://support.zendesk.com/hc/en-us/articles/9783945525658-Creating-attachment-deletion-schedules)

## Operations sign-off

Record the build revision, host, channel and timestamp alongside each result. Keep credentials and customer content out of the evidence record.

- Set up the staging domain, HTTPS callbacks, production secret store and separate test and production app ownership.
- Populate the operator's support contact, privacy URL, terms and data-deletion route with the business's approved details. Exercise a synthetic deletion request through completion.
- Test backup recovery into an empty database. Compare table counts and assignment history, then verify the recovered deployment with its own secret store and one staff login.
- Verify rejection and recovery when the provider token is revoked, rotate the token, disconnect the test asset, and verify the inbox stops sending through it.
- Complete the WhatsApp validation runbook with an approved test recipient. Test Messenger and Instagram against the selected app products and accounts. Collect review recordings for the permissions actually used.
- Start the pilot with a designated workspace after the owner has approved the end-to-end results. Record delivery, handoff and recovery on every released channel before expanding access.

See [WhatsApp validation](meta-whatsapp-real-validation-runbook.md), [production deployment](production-deployment.md) and [backup and recovery](backup-restore.md).
