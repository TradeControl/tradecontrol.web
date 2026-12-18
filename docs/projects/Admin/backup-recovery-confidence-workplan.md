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

The interface distinguishes separately retained long-term backups from the continuous point-in-time recovery window; it does not describe PITR as scheduled snapshots. It also presents deployment-owned recovery objectives and the latest complete exercise evidence without treating either as a guarantee or granting tenant restore authority.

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

## Completed recovery proving slice — 18 December 2026

- The published dedicated-tenant service targets are a recovery point within 10 minutes and validated recovery within four hours. The tenant surface labels these as objectives rather than promises.
- An initial quarantine restore requested a point 10 minutes 17 seconds old. Although it restored and reconciled successfully, it was not counted as the RPO proof because it exceeded the proposed objective by 17 seconds. Its isolated database was deleted after validation.
- The strict exercise restored B8 from an exactly nine-minute-old point into `tc-business8-drill-20261218-02`. Azure accepted the request at 11:42:02 UTC, exposed the Basic 2 GB quarantine database Online at 12:28:14 UTC and completed validation at 12:32:54 UTC. Provider restore-to-online time was 46 minutes 12 seconds; accepted-to-validated time was 50 minutes 52 seconds, published conservatively as 51 minutes.
- Source and restored evidence matched: immutable tenant identity, database-instance identity, build chain `4.1.20` through `4.1.25`, `IsLive`, 44 subjects, 724 projects, 582 invoices, 426 payments, two Identity users, invoice/payment aggregates and the two pre-existing disabled/untrusted foreign-key flags.
- `DBCC CHECKCONSTRAINTS WITH ALL_CONSTRAINTS` and `DBCC CHECKDB WITH NO_INFOMSGS, PHYSICAL_ONLY` completed without errors. The restored `tradecontrol_app_runtime` role, reader/writer memberships and App Service managed-identity user exactly matched the source.
- No catalogue placement, connection string or tenant mapping was changed. Both quarantine databases were deleted after validation; `tc-business8` remained Online on Basic at 2 GB, and B1/B8 liveness and readiness all returned HTTP 200 after cleanup.
- The next exercise is due by 18 January 2027. Long-term-retention policy and retained-point evidence remain read-only; enabling a retention policy is still a separately reviewed platform decision.

The application and infrastructure changes for rendering this evidence passed human review. The six non-secret measured values have been recorded in the integration App Service configuration and B1/B8 remained live and ready. The reviewed application rollout is the final release step for the new surface.

## Schema 8 and retry proof — 18 December 2026

- Catalogue schema 8 was applied idempotently to the existing integration catalogue. Its immutable purpose, environment and database-instance identity were verified before mutation; the existing twelve support requests were retained.
- Existing B8 Event Viewer request `SR-605A7722DAD348089700E8A287CF8C22` completed the permitted `Submitted` to `OperatorReview` transition with a bounded public acknowledgement. A stale `Submitted` transition was rejected with error 51123 and an Event Viewer attempt to enter recovery-only `RecoveryPointConfirmed` was rejected with error 51124. No restoration state was entered.
- The first rejection exercise exposed that the procedure rethrew inside its transaction without rolling back. Schema 8 was corrected to roll back on every caught failure, its infrastructure contract was strengthened and the stale/forbidden exercise then completed without leaving the caller transaction uncommittable.
- Immutable release `tc-recovery-proving-20261218-r2` deployed successfully from web revision `c25c569`; Azure recorded `RuntimeSuccessful`, and B1/B8 liveness and readiness all returned HTTP 200.
- Conditional service registration proved insufficiently observable in the hosted process. The retry worker is now always registered, exits before SQL access when disabled and records whether it starts enabled. Application Insights confirmed the deployed worker started with the configured maximum of three attempts.
- Existing B8 Event Viewer notification `SR-42C73ED64B4F4BE5AA763EA2E40956AB` was placed in a controlled old `Failed` state at attempt one. The deployed worker reconstructed the message from durable catalogue evidence and completed it as `Sent` on attempt two without changing the configured support recipient.
- Existing B8 Event Viewer notification `SR-8EEB6508516444A09254B0465336F313` was placed in the controlled exhausted state. It remained `Failed` at attempt three across worker sweeps.
- The deployed B8 workspace displayed the public operator note and update time, `Sent — 2 delivery attempts`, and `Failed — 3 delivery attempts`. It also truthfully displayed a seven-day continuous recovery window, no configured long-term-retention policy and no retained long-term restore points, while explicitly distinguishing PITR from separately retained backups.
