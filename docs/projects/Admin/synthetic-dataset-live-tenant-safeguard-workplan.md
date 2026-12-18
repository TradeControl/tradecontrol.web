# Live-tenant synthetic dataset safeguard work plan

12 December 2026

## Decision and objective

Synthetic dataset generation must be available only to a tenant deliberately commissioned as a demonstration tenant. A live tenant must not be able to expose, queue or continue the destructive generator, even if a request is forged or an execution was queued before the tenant state changed.

`App.tbOptions.IsLive` is the authoritative, environment-independent tenant classification:

- `1` means live and synthetic generation is prohibited.
- `0` means demonstration and synthetic generation may be offered to an authorised administrator.
- The column is `bit NOT NULL` with `DF_App_tbOptions_IsLive DEFAULT (1)`. Existing and unspecified tenants therefore fail safe as live.

Commissioning presents two explicit outcomes on the initial Business Initialisation page: create a protected live business, or create a disposable demonstration business and continue directly to synthetic dataset creation. `IsLive` is not presented as an ordinary settings toggle. An established live tenant cannot be re-initialised from the tenant administrator or changed into a demonstration tenant; either operation requires a separately reviewed operator procedure.

## Authority and boundaries

This plan implements the safeguard approved in `tradecontrol.hosting/docs/environments/live/admin-azure-db-config.md`. Database changes follow `docs/specs/tc-database-schema-policy.md`; in particular, `App.proc_NodeDataInit` remains the sole owner of catalogue reset ordering. The existing generator contract remains in `docs/projects/Admin/synthetic-dataset-spec.md`.

The current implementation exposes Synthetic Demo Data under Setup, queues `NodeEnum.ExecutionType.SyntheticDataset`, handles it in `SyntheticDatasetExecutionHandler`, and ultimately calls `App.proc_DatasetSyntheticMIS`. The generator's bootstrap procedure resets the node and recreates `App.tbOptions`, so an authorised demonstration run must deliberately carry `IsLive = 0` through that reset.

This work does not add backup restoration, direct tenant restore rights, in-place demo-to-live conversion, or a general feature-flag framework. A demonstration administrator may deliberately rebuild the tenant as a clean live business; this destroys the synthetic business data before setting the protected live classification. Backup and recovery confidence and support-request handling remain separate work.

## Delivery sequence

1. Add the schema contract and commissioning choice.
2. Fail closed in the administration and queueing surfaces.
3. Revalidate in the worker and SQL procedure, including after bootstrap.
4. Prove live denial, demonstration success and safe upgrade defaults before sandbox activation.

Each phase may be reviewed independently, but no live deployment is complete until all four phases pass.

## Phase 1: Tenant classification and commissioning

### Purpose

Make the live/demo classification durable in the tenant database and set it only as part of deliberate commissioning.

### Implementation

1. Add `IsLive bit NOT NULL CONSTRAINT DF_App_tbOptions_IsLive DEFAULT (1)` to `src/sqlnode/src/tcNodeDb4/App/Tables/tbOptions.sql` and map it on `Models.App_tbOption`.
2. Extend `App.proc_NodeBusinessInit`, `NodeContext.ConfigureNode` and their callers with an `@IsLive`/`isLive` value. Keep the SQL parameter default live for compatibility with existing callers.
3. Replace the generic Initialise action with two clearly explained commissioning actions: Create live business and Create demonstration business. The live action writes `IsLive = 1`; the demonstration action writes `IsLive = 0` and continues directly to Synthetic Demo Data setup. Both actions must work on mobile without a hidden or preselected toggle.
4. Do not present `IsLive` as an ordinary post-commissioning setting. An established live tenant cannot be reset or converted by a tenant administrator. A demonstration tenant may be promoted only by passing the existing destructive-reset confirmation and selecting **Go live with clean business**. That action must run the authoritative node reset, remove synthetic organisations and transactions, clear demo execution and Event Log history, reset synthetic-consumed document and invoice numbering, recommission with `IsLive = 1`, and require administrator registration again. It must never relabel an existing synthetic dataset as live.
5. Ensure schema upgrades populate existing rows as live through the non-null default. Do not infer tenant classification from Azure, host names, connection strings or deployment environment.

### Tests and acceptance

- A schema upgrade leaves every pre-existing tenant with `IsLive = 1`.
- Initial commissioning writes the administrator's explicit selection.
- The two commissioning actions are unambiguous on desktop and mobile, and the demonstration action opens synthetic dataset setup.
- A demonstration tenant offers a mobile-safe **Go live with clean business** action only after explicit wipe confirmation; promotion removes the demo dataset and its operational history, restores production numbering seeds, then persists `IsLive = 1`.
- An omitted SQL or application parameter produces a live tenant.
- The EF model reads and writes the column without client-side shadow state.

### Review gate

Review the wording and placement of the commissioning control, the database default and the generated deployment script. Do not activate the demonstration path until the remaining enforcement phases are complete.

## Phase 2: Administration and queue admission

### Purpose

Prevent ordinary navigation and forged UI requests from admitting destructive work for a live tenant.

### Implementation

1. Resolve the current `IsLive` value when the Admin Manager shell loads.
2. Hide Synthetic Demo Data in `ManagerTreeHost` when the tenant is live. If a saved or manipulated manager selection requests that node, return to a safe Setup selection rather than rendering the panel.
3. Replace the destructive Setup re-initialisation workflow with a protected live-business message when `IsLive = 1`.
4. Make `DemoDataPanel.QueueExecutionAsync` re-read `App.tbOptions.IsLive` immediately before enqueueing. Reject unless exactly one options row exists and its value is `0`.
5. Put the same admission rule in the application service that accepts synthetic execution requests so the rule is not dependent on a particular Razor component. Record a clear, non-sensitive denial in the Event Log.
6. Preserve the existing administrator authorisation requirement. Demonstration classification grants capability eligibility, not user permission.

### Tests and acceptance

- A live administrator cannot see the tree item.
- A live administrator cannot access the destructive re-initialisation workflow.
- Direct or manipulated navigation cannot display the generator for a live tenant.
- A forged enqueue attempt is rejected and creates no queued synthetic execution.
- A demonstration administrator can reach the existing warning and configuration workflow.
- Missing or multiple `App.tbOptions` rows fail closed.

### Review gate

Inspect desktop and mobile Admin Manager behaviour and the denial audit record. Confirm that no live path reaches the queue before proceeding.

## Phase 3: Worker and database enforcement

### Purpose

Stop stale queued work and direct SQL execution even when application admission has been bypassed.

### Implementation

1. Re-read `App.tbOptions.IsLive` in `SyntheticDatasetExecutionHandler.ExecuteAsync` immediately before calling `GenerateSyntheticDataset`. Mark an ineligible queued execution as failed with a safe explanation and Event Log evidence.
2. At the start of `App.proc_DatasetSyntheticMIS`, before opening the destructive transaction or invoking bootstrap, require exactly one `App.tbOptions` row with `IsLive = 0`; otherwise `THROW` a dedicated error number and make no data changes.
3. At the start of `App.proc_NodeDataInit`, refuse an existing live tenant before opening the reset transaction. Pristine databases with no options row and demonstration tenants remain eligible for their intended initialisation paths.
4. Extend `App.proc_DatasetSyntheticMIS_Bootstrap` and `App.proc_NodeBusinessInit` so an authorised synthetic rebuild explicitly recreates `App.tbOptions` with `IsLive = 0`. Do not depend on the default, because the safe default is live.
5. Recheck `IsLive = 0` after bootstrap returns and before the generator continues into project, invoice, payment, tax or asset generation. This proves that continued execution remains authorised after the reset.
6. Keep the SQL procedures as the final authority. Direct calls, background execution and any future caller receive the same protection.

### Tests and acceptance

- Direct execution of `App.proc_DatasetSyntheticMIS` on a live tenant fails before reset and leaves representative business and identity rows unchanged.
- Direct execution of `App.proc_NodeDataInit` on a live tenant fails before reset and leaves representative business and identity rows unchanged.
- An execution queued while demonstration is refused if the tenant is live when the worker starts.
- An authorised demonstration run retains `IsLive = 0` through bootstrap and completes normally.
- If bootstrap recreates the options row as live or cannot recreate exactly one row, continued generation stops.
- The failure state and Event Log distinguish policy refusal from an unexpected generator fault without disclosing sensitive data.

### Review gate

Review transaction placement, dedicated SQL error handling and evidence that both pre-bootstrap and post-bootstrap checks execute. No sandbox activation is authorised without a destructive-path regression test on a disposable database.

## Phase 4: Regression proof and sandbox activation

### Purpose

Demonstrate that the safeguard blocks live tenants without breaking deliberately disposable tenants or ordinary non-Azure deployments.

### Implementation and evidence

1. Add focused source-contract tests to `TCWeb.TaxHub.Tests` for the column, safe default, UI/service admission, worker revalidation and both SQL checks.
2. Build the SQL project and web solution, then run the existing web contract suite.
3. Upgrade a copy of a pre-existing tenant and prove it is live by default with the generator absent and direct execution denied.
4. Commission a disposable tenant with Live business cleared, run one synthetic generation, and prove the flag remains false after completion.
5. Change the disposable test tenant to the live state only through the reviewed test fixture, then prove an already queued request cannot execute.
6. Start a non-Azure deployment and prove that tenant classification and ordinary startup do not require the optional Azure capability adapter.

### Completion criteria

The safeguard is complete when all of the following are evidenced:

- Existing and unspecified tenants are live by default.
- Live tenants neither expose nor admit synthetic generation.
- Live tenants cannot be re-initialised through tenant administration or a direct default call to `App.proc_NodeDataInit`.
- Queue, worker and stored-procedure bypass attempts fail closed.
- `App.proc_DatasetSyntheticMIS` checks eligibility before destructive work and again after bootstrap.
- A deliberately commissioned demonstration tenant completes one generator run and remains classified as demonstration.
- Desktop, mobile and non-Azure startup regressions pass.

### Final review gate

The reviewer inspects the schema deployment diff, automated results and the controlled demonstration/live denial evidence. Approval of this plan does not itself authorise schema deployment to production or conversion of an existing tenant.

## Implementation status

As of 12 December 2026, phases 1–3 are implemented locally and the phase 4 source-contract coverage is in place. The web build, SQL project build, 581 web boundary assertions and 26 Cash Statement assertions pass.

Local database `DESKTOP-4RQOF6O.neosDesignDb4` was upgraded from SQL build 4.1.24 to 4.1.25 after a verified copy-only backup. The pre-existing options row acquired `IsLive = 1`, all recreated foreign keys remained trusted, `DBCC CHECKDB` passed, and a direct synthetic generator call returned the 51321 live-tenant refusal without changing subject, project, invoice or payment counts. The non-Azure web application then reported healthy live and readiness endpoints against the upgraded database.

The clarified two-action commissioning flow, live reset guard and subsequent demonstration workflow corrections remain within the same 4.1.25 development cycle. A direct `App.proc_NodeDataInit` call against the live local tenant returned the 51324 refusal before its reset transaction; subject, Identity user, invoice and payment counts were unchanged, and `DBCC CHECKDB` passed. Sandbox activation and its queued-then-live refusal exercise remain a separate reviewed deployment step.

Local node `DESKTOP-4RQOF6O.neosDemoDb4` then completed the full promotion journey on 12 December 2026. A VAT-profit synthetic dataset (`PriceRatio = 3.0`) completed, a VAT-loss dataset (`PriceRatio = 0.5`) replaced it, and both executions remained attributed to the linked `JW` profile without new errors. **Go live with clean business** subsequently rebuilt the tenant with `IsLive = 1` and returned it to administrator registration. Final inspection found zero Identity accounts pending registration, zero synthetic-named rows, objects, projects, invoices, payments, executions and Event Log entries. Standard order and invoice numbering was restored to production seeds, only the four commissioned core subjects remained, and `DBCC CHECKDB` passed. The promotion-only reset now owns that operational-history and numbering cleanup; ordinary demonstration rebuilds continue to retain their active execution record.

On 12 December 2026 SQL build 4.1.25 was applied to the qualifying integration tenants B1 and B3-B10. Existing options rows were classified as live through the safe non-null default, and the deployed application subsequently hid the synthetic-data path and presented the protected-live message. B8 live and readiness probes have continued to pass after later application deployments.

The worker stale-queue boundary now has an executable regression test: a request queued while eligible is passed to `SyntheticDatasetExecutionHandler` after its policy reports the tenant live. The handler revalidates the initiating user, returns the bounded policy refusal and leaves progress at `Queued`, proving destructive work was not entered. The integration server contains only the protected live tenants B1 and B3-B10; none was downgraded and no extra database was created merely to manufacture the test.

The remaining environment-level acceptance item is the same transition against a future disposable integration demonstration tenant: queue synthetic generation, promote the tenant to live through the reviewed clean-business path before the worker claims the request, and retain the resulting failed execution and Event Log evidence. This should be included when the next disposable tenant is commissioned; no existing live integration tenant may be converted to demonstration for the test.
