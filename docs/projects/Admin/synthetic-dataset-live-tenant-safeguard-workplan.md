# Live-tenant synthetic dataset safeguard work plan

12 December 2026

## Decision and objective

Synthetic dataset generation must be available only to a tenant deliberately commissioned as a demonstration tenant. A live tenant must not be able to expose, queue or continue the destructive generator, even if a request is forged or an execution was queued before the tenant state changed.

`App.tbOptions.IsLive` is the authoritative, environment-independent tenant classification:

- `1` means live and synthetic generation is prohibited.
- `0` means demonstration and synthetic generation may be offered to an authorised administrator.
- The column is `bit NOT NULL` with `DF_App_tbOptions_IsLive DEFAULT (1)`. Existing and unspecified tenants therefore fail safe as live.

Commissioning a demonstration tenant is an explicit choice on the initial Business Initialisation page. Changing an established live tenant into a demonstration tenant is not an ordinary settings edit; it requires controlled recommissioning or a separately reviewed conversion procedure.

## Authority and boundaries

This plan implements the safeguard approved in `tradecontrol.hosting/docs/environments/live/admin-azure-db-config.md`. Database changes follow `docs/specs/tc-database-schema-policy.md`; in particular, `App.proc_NodeDataInit` remains the sole owner of catalogue reset ordering. The existing generator contract remains in `docs/projects/Admin/synthetic-dataset-spec.md`.

The current implementation exposes Synthetic Demo Data under Setup, queues `NodeEnum.ExecutionType.SyntheticDataset`, handles it in `SyntheticDatasetExecutionHandler`, and ultimately calls `App.proc_DatasetSyntheticMIS`. The generator's bootstrap procedure resets the node and recreates `App.tbOptions`, so an authorised demonstration run must deliberately carry `IsLive = 0` through that reset.

This work does not add backup restoration, direct tenant restore rights, automatic demo-to-live conversion, or a general feature-flag framework. Backup and recovery confidence and support-request handling remain separate work.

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
3. Add a clearly explained Live business control to the initial `SetupPanel` commissioning form, defaulting to selected. Explain that clearing it creates a disposable demonstration tenant whose accounting data may be replaced by the synthetic generator.
4. Do not present this control as an ordinary post-commissioning toggle. A later change from demonstration to live requires a clean reinitialisation or a separately reviewed conversion with proof that synthetic data and test statutory identities cannot be mistaken for production records.
5. Ensure schema upgrades populate existing rows as live through the non-null default. Do not infer tenant classification from Azure, host names, connection strings or deployment environment.

### Tests and acceptance

- A schema upgrade leaves every pre-existing tenant with `IsLive = 1`.
- Initial commissioning writes the administrator's explicit selection.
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
3. Make `DemoDataPanel.QueueExecutionAsync` re-read `App.tbOptions.IsLive` immediately before enqueueing. Reject unless exactly one options row exists and its value is `0`.
4. Put the same admission rule in the application service that accepts synthetic execution requests so the rule is not dependent on a particular Razor component. Record a clear, non-sensitive denial in the Event Log.
5. Preserve the existing administrator authorisation requirement. Demonstration classification grants capability eligibility, not user permission.

### Tests and acceptance

- A live administrator cannot see the tree item.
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
3. Extend `App.proc_DatasetSyntheticMIS_Bootstrap` and `App.proc_NodeBusinessInit` so an authorised synthetic rebuild explicitly recreates `App.tbOptions` with `IsLive = 0`. Do not depend on the default, because the safe default is live.
4. Recheck `IsLive = 0` after bootstrap returns and before the generator continues into project, invoice, payment, tax or asset generation. This proves that continued execution remains authorised after the reset.
5. Keep the SQL procedure as the final authority. Direct calls, background execution and any future caller receive the same protection.

### Tests and acceptance

- Direct execution of `App.proc_DatasetSyntheticMIS` on a live tenant fails before reset and leaves representative business and identity rows unchanged.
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
- Queue, worker and stored-procedure bypass attempts fail closed.
- `App.proc_DatasetSyntheticMIS` checks eligibility before destructive work and again after bootstrap.
- A deliberately commissioned demonstration tenant completes one generator run and remains classified as demonstration.
- Desktop, mobile and non-Azure startup regressions pass.

### Final review gate

The reviewer inspects the schema deployment diff, automated results and the controlled demonstration/live denial evidence. Approval of this plan does not itself authorise schema deployment to production or conversion of an existing tenant.
