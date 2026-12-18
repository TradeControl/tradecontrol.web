# Backup and recovery confidence workplan

## Outcome

Give an authorised tenant administrator truthful evidence that the tenant database is protected and a durable route to request operator assistance. The workspace does not grant Azure restore, database replacement or cutover rights.

The evidence surface is provider-neutral and read-only. Hosted Azure tenants may see the continuous point-in-time recovery window, short-term retention policy, backup storage redundancy, geo-restore indication, long-term retention policy and retained long-term restore points. Non-managed deployments neither initialise Azure clients nor render the workspace.

## Implemented first increment

- `IBackupRecoveryProvider` separates browser presentation from provider management APIs.
- `NotManagedBackupRecoveryProvider` keeps local and customer-hosted startup independent of Azure.
- `AzureBackupRecoveryProvider` reads the tenant's registered immutable Azure SQL resource and its short-term retention policy using the existing managed identity boundary.
- **Backup & Recovery** is an Admin Manager workspace under **Infrastructure**, including a mobile layout.
- The interface explicitly describes evidence rather than promising a restore and states that restoration remains operator controlled.

The interface distinguishes separately retained long-term backups from the continuous point-in-time recovery window; it does not describe PITR as scheduled snapshots. Recovery-drill evidence and published RPO/RTO remain subsequent increments.

## Shared durable support workflow

The approved request ledger is platform operational data spanning the tenant and hosting operator, so its authoritative owner is the tenant catalogue rather than the portable tenant accounting database. This follows the existing `Catalogue.DatabaseCapacityRequest` boundary and keeps provider identifiers out of tenant-local domain data.

The workflow is shared by **Backup & Recovery** and **Event Viewer**:

- `Catalogue.SupportRequest` is the tenant-scoped request header with controlled type and state.
- `Catalogue.RecoveryRequest` holds recovery-specific incident category, timestamps, working-state and data-loss acknowledgement.
- `Catalogue.SupportRequestEventEvidence` snapshots the selected Event Viewer record so later log housekeeping cannot erase the submitted evidence.
- Event messages longer than the 4,000-character catalogue snapshot are retained to that boundary and explicitly marked as truncated rather than rejecting the support request.
- `Catalogue.SupportRequestTransition` is the append-only state history.
- `Catalogue.SupportRequestNotification` records delivery state independently from the durable request.

Controlled states cover `Submitted`, `OperatorReview`, `RecoveryPointConfirmed`, `Restoring`, `Validating`, `AwaitingCutoverApproval`, `Completed`, `Failed` and `ReconciliationRequired`. Recovery categories cover accidental deletion, destructive import, synthetic generation, suspected corruption and other reviewed cases.

The browser commits the request, typed evidence, initial transition and pending-notification row in one catalogue transaction before attempting email. A delivery failure therefore leaves a visible durable request and records a pending/failed notification rather than rolling back the case. The support recipient is deployment configuration (`SupportWorkflow__RecipientAddress`), not a source-controlled application address.

The recovery workspace accepts the incident time, requested recovery point, incident category, known impact, whether users are still working and an explicit acknowledgement that later changes may be absent. It displays tenant-scoped Event Viewer and recovery request history. Event Viewer uses the same service rather than sending email directly.

Provider-owned restore/correlation material remains outside the tenant-submitted evidence. A tenant request is never executable authority for restore or cutover.

## Sandbox proof — 17 December 2026

- Catalogue schema version 7 was applied idempotently to the integration catalogue without creating another database.
- B8 displayed truthful Azure SQL recovery evidence and submitted recovery request `SR-D895833F0CF94071BA6EFF18913372AD`; the catalogue recorded its typed synthetic-data category, requested recovery point, initial transition and sent notification.
- B8 submitted Event Viewer request `SR-42C73ED64B4F4BE5AA763EA2E40956AB` for CH79 through the shared workflow. The catalogue retained 4,000 characters, set `EventMessageTruncated = 1`, recorded transition 0 as `Submitted`, and marked the notification `Sent` after one attempt.
- Support submission now disables its action immediately while the durable request and notification attempt are in progress, preventing an accidental double submission. The shared HTML notification uses bounded spacing and a deliberately sized Trade Control mark; both recovery and Event Viewer messages were received through the configured deployment recipient.
- B1 and B8 live and readiness probes returned HTTP 200 after deployment.
- B8 continued to expose the Backup & Recovery workspace after the 17 December homepage deployments, with Azure evidence and support history tenant-scoped through the catalogue registration rather than browser-supplied provider identifiers.
- Event Viewer reload controls now serialise scoped-context reads; the transient concurrent-load error exposed during the proof cannot be recreated by overlapping refresh/filter actions.
- A read-only catalogue comparison proved the tenant partition: B1 had zero support requests while B8 had twelve (one recovery and eleven Event Viewer). The application history query binds `Catalogue.SupportRequest.TenantReference` to `ITenantContext.RequiredTenant.TenantId`; regression coverage now fixes that boundary.
- The deployed B8 workspace passed a 390 x 844 viewport check. The document had no horizontal overflow, recovery controls remained within the content column and the history table used its own responsive horizontal container. No additional support request was submitted for this presentation proof.
- All twelve existing B8 notification records were `Sent` on their first attempt, so the working sandbox recipient was not disrupted to manufacture a live failure.
- An automated controlled-failure proof now runs the production commit-before-notify orchestration with a test-only sender that always fails. It proves the durable result survives, notification is attempted only after commit and the delivery is marked `Failed` with `DeliveryFailed`. A second case proves that even failure of the notification-state write cannot obscure the committed request. The complete boundary suite passes with 609 assertions, alongside 26 Cash Statement assertions.

## Operator progress increment

- Catalogue schema 8 defines `Catalogue.proc_SupportRequestTransition` as the operator-only state-change API. It requires the expected current state, applies request-type-specific transitions under a transaction, records an opaque operator identity and requires a bounded public progress note.
- The tenant runtime is explicitly denied update/delete access to request headers and transitions. Only the separate `tradecontrol_support_operator` role can execute the transition procedure; the API never performs an Azure restore or cutover.
- Tenant history reads only the latest non-null public note for its own `TenantReference`, together with the authoritative state and update time. No operator identity, provider correlation or internal note is exposed.
- Infrastructure validation passes for the schema 8 contract. The catalogue upgrade and a controlled transition exercise remain subject to review before sandbox activation.
- The optional hosted notification worker claims one tenant-scoped `Pending`/`Failed` row atomically with `UPDLOCK`, `READPAST` and `ROWLOCK`, increments the attempt count on claim and completes only while it still owns the returned row version. A dead worker leaves a `Pending` claim that becomes eligible after a longer claim lease; ordinary delivery failures use the shorter retry delay. Attempts stop at the configured maximum.
- Retry messages are reconstructed from catalogue event/recovery evidence rather than depending on mutable Event Log history. The tenant history displays the delivery attempt count. Integration configuration enables three attempts with a 60-second retry delay and a 30-second poll, but activation remains coupled to the reviewed schema/application deployment.
- The Azure evidence adapter also reads the long-term-retention policy and the provider's retained backup-point inventory through the same managed-identity boundary. Failure to obtain that optional evidence does not hide the independently verified continuous recovery window.
- B8 currently reports no configured long-term-retention schedule and no retained long-term backup points. The tenant surface therefore says so explicitly rather than implying that continuous PITR creates scheduled snapshots.

## Remaining proving slices

1. Review and activate catalogue schema 8, then prove one allowed transition and one stale/forbidden transition without commencing restoration.
2. Deploy and prove one controlled failed notification becoming `Sent` on retry, plus one exhausted notification remaining visible, without changing the platform support recipient.
3. Record recovery-drill evidence and publish the agreed RPO/RTO once an operator drill has been completed. Long-term-retention policy and retained-point evidence are implemented read-only; enabling a retention policy remains a separately reviewed platform decision.

## Review checkpoint — end of 17 December 2026

The schema 8, retry-worker, operator-progress, long-term-retention evidence and stale synthetic-queue changes are intentionally uncommitted in `tradecontrol.web` and `tradecontrol.hosting` for human review. No catalogue mutation or application deployment from this increment has occurred.

Validation at this checkpoint:

- `TCWeb` builds with zero warnings and zero errors.
- The web boundary suite passes 609 assertions and the Cash Statement suite passes 26 assertions.
- The tenant-platform Bicep template compiles and its infrastructure contract validator passes.
- `git diff --check` passes in the web repository; only the repository's expected LF-to-CRLF notices are emitted.

Resume in this order so the application never expects a newer catalogue than the catalogue actually provides:

1. Review and checkpoint both repositories.
2. Apply catalogue schema 8 idempotently and verify the recorded schema version before deploying the web application.
3. Exercise an allowed operator transition, then prove a stale expected-state or forbidden transition is rejected. Do not enter a restore state.
4. Deploy the immutable application package and verify B1/B8 live and readiness probes.
5. In B8, confirm the read-only LTR result, tenant-safe public progress note and bounded notification-attempt display.
6. Use controlled catalogue test evidence to prove failed-to-sent retry and exhaustion; do not change the real support recipient and do not create another database.
