# CT-E product test matrix

## Purpose and status

**Evidence status — 6 December 2026:** in progress. This matrix records Trade Control's own
pre-application product testing for the proposed Corporation Tax recognition scope. It does not
claim HMRC recognition, production access or completion of scenarios assigned by HMRC.

The matrix separates evidence already obtained from the remaining CT-E acceptance work. Public
references identify reproducible tests and safe summaries. Credentials, tax identifiers, exact
credentialed messages, tenant identities and unrestricted authority responses remain in protected
evidence storage.

Status terms are used consistently:

- **Complete** — the intended result has identifiable evidence and no further CT-E execution is
  currently required;
- **Partial** — useful evidence exists, but a stated execution or owner review remains; and
- **Outstanding** — the required CT-E evidence has not yet been obtained.

An implementation or automated-test result is not owner acceptance unless the
**Owner review / next action** field says **Accepted**.

The scenarios below use stacked records rather than a wide Markdown table. This keeps the
evidence readable in narrow editors and generated previews while preserving the matrix fields.

## Calculation and filing scope

### Supported MIN and STD company projections

**Status:** Complete

**Expected result**

Both supported accounting projections produce coherent accounts and Corporation Tax inputs without widening the filing scope.

**Evidence obtained**

On 28 November 2026 the current Tax Hub solution built without warnings or errors, the deterministic company suite passed 121 assertions, and connected DP5/CO1–CO4 source, artifact and reconciliation verification passed against both local build-23 projections. The protected CT-E execution record retains the exact revisions and results.

**Owner review / next action**

Accepted by the owner on 7 December 2026.

### Small-profits, marginal-relief and main-rate boundaries

**Status:** Complete

**Expected result**

The statutory kernel selects the correct basis and reconciles tax before relief, relief and tax due.

**Evidence obtained**

`CorporationTaxMarginalReliefAuthority.sql`, `CorporationTaxMarginalReliefBoundaries.sql` and the accepted [marginal-relief programme](../ct-marginal-relief.md).

**Owner review / next action**

Accepted during CT-A; retain in the final regression.

### Relevant distributions

**Status:** Complete

**Expected result**

Distributions are excluded from taxable profits and included in augmented profits without becoming taxed trading profit.

**Evidence obtained**

`CorporationTaxRelevantDistributions.sql`, annual calculation review and genuine validated service artifacts.

**Owner review / next action**

Accepted during CT-A; retain in the final regression.

### Loss followed by profitable recovery year

**Status:** Complete

**Expected result**

The first year creates a genuine accounting and tax loss with no tax due; the next year uses the opening loss and taxes only the residual profit.

**Evidence obtained**

`CorporationTaxLossCarryForwardRecovery.sql` passed on 27 November 2026. The accepted calibration produced a first-year accounting loss of £3,524.58, a tax loss of £8,516.58, full second-year use and residual Corporation Tax of £271.77. It also reconciled to the active annual calculation and Equity Bridge.

**Owner review / next action**

Observed in the local product on 27 November 2026 and accepted by the owner on 7 December 2026.

### Depreciation add-back and reviewed allowances

**Status:** Complete

**Expected result**

Book depreciation is added back once; reviewed allowances and adjustments remain attributable and reconcile into the computation.

**Evidence obtained**

Contract/population suites and the artifact assurance recorded in [Phase 5.8](../phase-5.8-corporation-tax-service-artifact-assurance.md). The earlier double-add defect was corrected before the accepted validation runs.

**Owner review / next action**

Include the accepted fixture identifiers in the protected application record.

### Current and comparative accounts

**Status:** Complete

**Expected result**

The exact accounts contain distinguishable current and comparative facts and bind to the computation and CT600 period.

**Evidence obtained**

The 28 November 2026 company-contract run reproduced exact artifact digests and the connected MIN/STD runs passed current/comparative source, populated-artifact and Corporation Tax reconciliation. On 6 December 2026 a local product run also proved that an approved accounts preparation survives a pre-dispatch configuration failure: the application resumed the same durable conversation, preserved both approved digests and sent it once to the Companies House official test gateway, which acknowledged it. The completed product journey is documented by the [Company Corporation Tax User Guide](https://tradecontrol.github.io/tax/tax-hub-business-tax-company/). Exact submission and authority evidence remains in protected storage.

**Owner review / next action**

Accepted by the owner on 7 December 2026. Reproduce once more only if the frozen application artifact changes.

### Long accounts period

**Status:** Complete

**Expected result**

One accounts period is divided into no more than two valid Corporation Tax periods without duplicating the accounts or filing journey.

**Evidence obtained**

Filing-scope and contract coverage is implemented and recorded in the [recognition roadmap](../ct-recognition-roadmap.md). On 2 December 2026 a dedicated integration company was commissioned with incorporation on 1 June 2025 and a 30 June 2026 first accounts end. The read-only `SyntheticLongPeriodCompany.sql` regression passed: the 13-month fixture retained reviewed synthetic incorporation evidence and contained no economic Project, invoice or payment activity before incorporation. Its public tenant route, TLS, database readiness and neighbouring-tenant readiness all passed after activation. The authenticated accounts journey then presented one first-accounts period from 1 June 2025 to 30 June 2026. It exposed and, after correction, proved that fixed-asset evidence uses the same statutory start rather than the 1 July financial-year start; the corrected boundary is fingerprinted in the retained evidence review. On 4 December 2026 the product completed the evidence review, prepared one exact 13-month accounts document without the former missing-liability finding, and retained a visibly simulated accepted official-test outcome. A subsequent revised-accounts pass proved that the reviewed Corporation Tax charge reduces both profit after tax and retained reserves before the corrected document was approved, submitted once to the official-test gateway and given a visibly simulated accepted outcome. The final rollback-protected calculation check independently reproduced two filing-ready Corporation Tax periods: £47.70 for the first twelve months and £273.07 for the final month, reconciling to the accepted-accounts charge of £320.77 with no calculation findings. A product defect that excluded first accounts beginning before the normal financial-year start was corrected by associating accepted accounts with the financial year in which they end; the genuine-submission gate remains unchanged. The deployed File Return then selected the accepted 13-month accounts once, displayed exactly the two expected CT periods, reconciled profit and tax to `0.00`, and durably retained a separate revision-1 review for each filing identity. Internal preparation retained the accepted accounts once and produced separately fingerprinted computation and CT600 service documents for both periods; inspection reproduced £47.69801 and £273.07452 respectively. One approval bound the complete retained package. A single fake-authority send then created two durable conversations, both of which reached Accepted with separate transactions, support references, request digests, response digests and downloadable receipts. The fake authority cannot contact HMRC.

**Owner review / next action**

Accepted 4 December 2026. Repeat the journey for the public User Guide so the exceptional two-return branch is explained with screenshots.

### Conditional CT600A

**Status:** Complete

**Expected result**

CT600A is emitted only for the supported participator-loan case.

**Evidence obtained**

Conditional serialization and validation are implemented; safe baseline evidence is indexed by [Phase 5.8](../phase-5.8-corporation-tax-service-artifact-assurance.md). On 6 December 2026 the application preparation boundary was exercised with otherwise identical reviewed periods. The ordinary period produced no `SupplementaryPageA`; the supported participator-loan schedule produced CT600A values of `£10,000.00` outstanding, `£3,375.00` chargeable and `£3,375.00` paid. The offline data-provision suite passed. The company contract suite then passed 121 assertions, including presence for the positive service document, omission for the negative document and rejection of invalid or negative schedules.

**Owner review / next action**

Accepted by the owner on 7 December 2026.

### Unsupported supplementary pages and regimes

**Status:** Complete

**Expected result**

Unsupported scenarios fail closed with a useful scope finding and no substitute calculation.

**Evidence obtained**

The frozen exclusions are documented in the dossier and roadmap. Document preparation requires the explicit versioned `TC-CT-SCOPE-1` declaration; its exact text and SHA-256 are retained with the preparation and bound into the approval digest. The 28 November 2026 build and 515-assertion Tax Hub boundary suite passed, including server refusal when confirmation is absent. On 2 December 2026 the deployed product marked a retained pre-declaration preview stale, explained that the supported-scope declaration was missing or changed, and disabled replacement preparation while confirmation was absent. After the exact declaration was confirmed, the same reconciled return produced a new immutable preview retaining the scope version and digest. No approval, authority dispatch or HMRC contact occurred.

**Owner review / next action**

Accepted 2 December 2026. Retain both states in the final regression.

### Jurisdiction isolation

**Status:** Complete

**Expected result**

The UK provider is selected only for the supported UK company context.

**Evidence obtained**

`CorporationTaxJurisdictionIsolation.sql` and provider-selection tests pass.

**Owner review / next action**

Retain in the final regression.

### Provisional statutory parameters

**Status:** Complete

**Expected result**

Provisional rates support labelled planning accruals but cannot make a return filing-ready.

**Evidence obtained**

`CorporationTaxPeriodParametersUk.sql`, filing-readiness findings and annual Calculation presentation.

**Owner review / next action**

Retain in the final regression.


## Artifact and HMRC test services

### Authoritative taxonomy and RIM validation

**Status:** Complete

**Expected result**

The frozen accounts, computation and CT600 package validates against the pinned authoritative assets.

**Evidence obtained**

Arelle and HMRC LTS passed without findings; versions and safe provenance are recorded in [Phase 5.8](../phase-5.8-corporation-tax-service-artifact-assurance.md).

**Owner review / next action**

Recheck versions immediately before applying.

### Genuine TPVS validation

**Status:** Complete

**Expected result**

HMRC returns a successful validation response with no application findings.

**Evidence obtained**

Separately authorised TPVS run returned HTTP 200 and success messages, with exact evidence retained privately.

**Owner review / next action**

No replay unless the final frozen artifact changes materially.

### Genuine External Test Service conversation

**Status:** Complete

**Expected result**

Submit, acknowledgement, polling, terminal response, receipt and delete follow the Transaction Engine protocol.

**Evidence obtained**

The separately authorised ETS run completed successfully; see [Phase 5.10](../phase-5.10-ct-external-test-local.md).

**Owner review / next action**

No replay unless required by HMRC or the frozen transport changes.

### Exact artifact reproducibility

**Status:** Complete

**Expected result**

Approved accounts, computation and CT600 bytes are retained with SHA-256 identities and are not rebuilt at submission time.

**Evidence obtained**

Immutable preparation, approval and evidence-digest controls are implemented and exercised by the product journey.

**Owner review / next action**

Reproduce the final application artifact once during the frozen regression.


## Product journey, negative outcomes and recovery

### Accepted Companies House accounts to CT review

**Status:** Complete

**Expected result**

The selected accepted accounts, current transactions and Corporation Tax period reconcile before preparation is allowed.

**Evidence obtained**

Two complete product walkthroughs and the published User Guide; stale or mismatched accounts block preparation.

**Owner review / next action**

Accepted during CT-D; retain the final frozen walkthrough.

### Accounting-period closure integrity

**Status:** Complete

**Expected result**

A year-level status cannot make current or forecast periods fileable; the normal Period End sequence incorporates posted year-end adjustments before accounts preparation.

**Evidence obtained**

On 28 November 2026 a shared integration fixture deliberately combined a Closed year header with Current and Forecast periods. The product now refused preparation with `CH-PERIODS-NOT-CLOSED`. After the periods were closed in sequence, the posted £833.33 depreciation appeared as an expense, annual profit became £1,257.19, the Equity Bridge returned to 0.00 and the filing journey became ready.

**Owner review / next action**

Accepted by the owner on 7 December 2026.

### Declaration, immutable approval and separate submission

**Status:** Complete

**Expected result**

Approval is attributable, binds exact document digests and does not itself submit; submission requires a later explicit action.

**Evidence obtained**

Deployed development journey completed and documented in the User Guide.

**Owner review / next action**

Accepted during CT-D.

### Accepted fake-authority outcome

**Status:** Complete

**Expected result**

The development-only authority exercises the production-shaped workflow while remaining visibly distinguishable from HMRC.

**Evidence obtained**

Exactly-once send, durable outcome, receipt download and dashboard readback completed.

**Owner review / next action**

Accepted during CT-D; do not present it as HMRC evidence.

### Validation failure before send

**Status:** Complete

**Expected result**

Invalid or stale inputs fail before authority dispatch and explain the corrective action.

**Evidence obtained**

Automated stale-source, immutable-approval and readiness coverage exists. On 6 December 2026 the customer-facing failure was made explicit: “The approved Corporation Tax return is no longer current. Nothing was sent. Return to File Return, prepare the current figures and approve the new return before submitting.” The boundary suite pins the current-source check ahead of both durable conversation lookup and preparation, exposes that message in the filing UI and passed 523 assertions.

**Owner review / next action**

Accepted by the owner on 7 December 2026.

### Credential failure

**Status:** Complete

**Expected result**

Missing credentials fail before dispatch. A gateway authentication rejection is retained as a safe support-required outcome without retaining the plaintext password or permitting a blind second send.

**Evidence obtained**

Credential lifetime and redaction boundaries pass; the development authority emits the production-shaped gateway error `1046 Authentication failed`. On 6 December 2026 the 523-assertion Tax Hub boundary suite and 190-assertion submission-adapter suite passed.

The deployed local product journey was then exercised with disposable credentials and the deliberate `Credential rejected` fake-authority scenario. The application created one durable conversation, retained the exact authority response and moved immediately to `Support required`. It removed the credential controls, offered no second-send action and instructed the customer not to submit another return. A full browser reload preserved the support-required state and surfaced support reference `CT-D77C55008E3B` on the Tax Hub dashboard. The downloaded retained response confirmed fatal gateway error `1046 Authentication failed`; its SHA-256 is `49C5D0E6B13D283BEA32450D8465B395E763C9FA28B51CA872B32CE76CC97BE2`. The approved document SHA-256 remained `1F9729B5939C4E5D9959AB9DFCE8487300764B6DEBB8E4FEC3AE3BDE160ABC3B` and the submitted-request SHA-256 is `9FFD9046495B137C871DF112E084BD93F7162B426BD461D61CFC32CA72378FFA`.

**Owner review / next action**

Execution complete. Corrected credentials do not silently rematerialise or resend the approved return; recovery remains an explicit support operation against the retained conversation.

### Immediate gateway error and business rejection

**Status:** Complete

**Expected result**

Transport failure and HMRC business rejection are distinct, durable and do not masquerade as acceptance.

**Evidence obtained**

Direct presentation fixtures cover rejected and support-required wording. The development authority supplies distinct gateway and correlated business errors, and the Tax Hub boundary suite passed 523 assertions on 6 December 2026.

The deployed local product journey was exercised separately for both outcomes. The credential-rejection run retained fatal gateway error `1046 Authentication failed`, moved to `Support required` and prohibited a blind second send. A fresh company and approved return were then sent once with the deliberate `Business rejection` fake-authority scenario. The UI progressed through `Received`, `Outcome received` and the terminal `Rejected` state; it instructed the user to download the retained response and made clear that the approved return could not be altered or submitted again.

The business-rejection conversation has transaction ID `33D42C9A3E144BBF914CC56A8B164625` and support reference `CT-4128F0984CAC`. Its approved-return SHA-256 is `5ECAD9ECB489C57377543CA853E24BB2813E2BDA2CD13A12C9ACA91DBBF94CA7`, submitted-request SHA-256 is `A88B8E4F28BF46EF14980073E824AE3AE471B6F544EC5BE360D764EF9ECDBAC5`, and retained authority-response SHA-256 is `C47E8C96876ED8C487442C823207505F2EEC3CF1D45D777FDE2094162EE4C581`.

**Owner review / next action**

Execution complete. Gateway failure and business rejection are visibly distinct terminal outcomes, retain separate evidence and never present as acceptance.

### Pending conversation

**Status:** Complete

**Expected result**

A pending response displays safe status and continues outside the initiating browser circuit.

**Evidence obtained**

Background-worker and presentation coverage exists, and a deterministic pending-then-accepted
authority scenario passes in the Tax Hub boundary suite. On 7 December 2026, a disposable local
company completed the deployed product journey for the accounting period 1 August 2025 to 31 July
2026. The fake authority first returned `Received — awaiting fake-authority outcome`; the Tax Hub
explained that the user could leave the page while Trade Control continued checking in the
background. A separately opened browser circuit displayed `Corporation Tax return received` with a
`Pending` status. Without another send, that circuit subsequently loaded the durable `Accepted`
outcome and exposed the retained receipt.

The conversation has transaction ID `646B1ACD587D4523A19729671EF8E411` and support reference
`CT-9C6DAEB9E8CA`. Its approved-return SHA-256 is
`DB44F162ACCF8ECD0F9438A53FD9B134375B389A1914797C286F81A438D9747A`, submitted-request SHA-256 is
`6C8E17E473897D71A39570706B26AF2F046C27C70EBB80F06150B64959D4D1C5`, and retained
authority-response SHA-256 is
`2290A6B057AD67503A60D13EA7D2C1069EC64CA005841A283B44A1C51597BA36`. The run used simulated
Companies House acceptance and the in-process fake authority, so it is product-behaviour evidence,
not evidence of an HMRC submission.

**Owner review / next action**

Execution complete. Retain the conversation and its digests as development evidence; do not present
the fake-authority outcome as HMRC evidence.

### Uncertain send and authenticated recovery

**Status:** Complete

**Expected result**

An ambiguous send blocks resubmission and offers recovery of the existing conversation.

**Evidence obtained**

On 7 December 2026 the 2024-25 return for the local `CT PENDING TEST LTD` matrix tenant was sent once to the development fake authority using the `Lost acknowledgement and recovery` scenario. The product moved transaction `7FFD726969FF4592AA8FD9AF989522BD` to `SubmissionUncertain`, displayed `Do not submit it again`, disabled the submit path and offered only authenticated status recovery. Support reference `CT-4F11AF5793AA`, approved-return SHA-256 `4E988FE4140BC7090A59888A8F1A8E9AFEB3EFF1B60836B1B67EA94A6C6F0432` and submitted-request SHA-256 `FA463DDCF1412ADEAC09EA4973FD8C953A448D006DE1D18EF4F82FF51FCF76D3` remained unchanged through the exercise.

The web process was stopped and restarted before recovery. The same uncertain conversation was restored from shared workflow persistence and still blocked a second submit. Authenticated `DATA_REQUEST` recovery reconciled the retained transaction, after which background polling and deletion completed the original conversation as accepted. The terminal fake-authority response SHA-256 is `9D3142E1E1C2288CBC3C8BCEF323774CC7BFA9B77E47254F5854B0BEC035BC69`.

The first recovery attempt exposed a development-double defect: the process-local fake authority had forgotten its retained side of the exchange after restart, so `DATA_RESPONSE` contained no matching submission. The fake service now reconstructs only the retained lost-acknowledgement side from the already-durable transaction ID before the development recovery exchange; it does not create or resend a submission. The Tax Hub boundary suite includes restart regression coverage and passes 525 assertions.

**Owner review / next action**

Execution complete. Retain this as development recovery evidence; the simulated Companies House acceptance and fake-authority outcome are not HMRC evidence.

### Delete failure

**Status:** Complete

**Expected result**

A terminal business outcome remains durable while delete cleanup is retried without changing the outcome.

**Evidence obtained**

The Transaction Engine fixture proves durable terminal retention and restart-safe delete retry. The 28 November Tax Hub run also proved a deterministic first-delete interruption followed by successful recovery; exact execution detail is retained in the protected record.

**Owner review / next action**

Accepted by the owner on 7 December 2026.

### Duplicate-send prevention

**Status:** Complete

**Expected result**

Only one durable conversation owns the permitted send for an accounting period.

**Evidence obtained**

Automated service and persistence coverage rejects duplicate submission once an attempt is claimed or uncertain.

**Owner review / next action**

Retain in the final regression.

### Category Tree or source drift after approval

**Status:** Complete

**Expected result**

A changed source digest, Category Tree version or reviewed input prevents use of the stale approval.

**Evidence obtained**

Category Tree submission-lock and immutable-source tests are implemented. On 6 December 2026 the
deployed B10 product journey re-opened a previously reviewed 2025-26 return after its transaction or
statutory source had changed. The calculation review displayed **Review again**, identified revision 1
as no longer current and retained the earlier document package as immutable evidence. The Return
documents panel displayed **Preview stale**, required a new calculation review and disabled replacement
preparation and approval. No authority action was offered or performed.

**Owner review / next action**

Accepted by the owner on 7 December 2026. Retain the stale and replacement-preparation states in
the final regression.


## Security, accessibility and operations

### Filing-owner and role isolation

**Status:** Complete

**Expected result**

A different owner or unauthorised role cannot read, approve, dispatch or download protected CT evidence.

**Evidence obtained**

Automated owner-scoped lookup, role-gated outcome access and encrypted-content tests pass.

**Owner review / next action**

Retain in the final security regression.

### Cross-tenant and foreign-reference denial

**Status:** Complete

**Expected result**

Host, principal, workflow reference and protected content cannot cross tenant boundaries.

**Evidence obtained**

Shared-host resolution and general tenant isolation tests pass. The 28 November CT-specific run stored encrypted exact-wire content, restored it for its owner, and rejected a different filing owner, a different tenant and an unbound foreign content reference.

**Owner review / next action**

Accepted by the owner on 7 December 2026.

### Protected evidence retrieval

**Status:** Complete

**Expected result**

Downloads are decrypted only after authorisation, digest-checked, labelled safely and returned without cacheable disclosure.

**Evidence obtained**

Automated controls and the deployed accepted-path receipt download passed.

**Owner review / next action**

Accepted during CT-D.

### Keyboard and accessible status semantics

**Status:** Complete

**Expected result**

The complete journey is operable by keyboard and exposes meaningful alert, status, disclosure and download labels.

**Evidence obtained**

Initial keyboard review and automated accepted/rejected/uncertain presentation semantics passed. On 28 November 2026 the deployed B9 Calculation workspace exposed a named Corporation Tax heading and Diagnostics control, selectable named tabs, labelled financial-year controls and every responsive calculation value as a labelled data item.

**Owner review / next action**

Complete the screen-reader and full-journey keyboard review; the semantic inspection does not replace it.

### Responsive presentation

**Status:** Complete

**Expected result**

Calculation, review, declaration, submission and outcome remain usable at the supported narrow viewport.

**Evidence obtained**

On 28 November 2026 a B9 blue-theme review at 200% browser zoom found that the responsive Calculation row retained its desktop minimum width. The narrow-width override was corrected, boundary-tested, deployed and rechecked on a fresh circuit: annual-calculation labels and values remained paired in the visible row at 200%.

On 7 December 2026 the completed 2024-25 `CT PENDING TEST LTD` journey was reviewed end to end in Edge at 200% browser zoom. Accepted-accounts selection and reconciliation, retained document metadata and document actions, declaration and immutable approval, supported-scope confirmation, the submission panel, support reference, request and response digests, receipt action and terminal accepted outcome remained readable and operable. Content reflowed within the workspace, long digests remained associated with their labels, controls were not clipped and no horizontal page-level action was lost.

**Owner review / next action**

Execution complete. Repeat after any material filing-workspace layout change.

### Restart and worker recovery

**Status:** Complete

**Expected result**

Restart or worker turnover resumes the durable conversation without another send or lost terminal evidence.

**Evidence obtained**

On 7 December 2026 the application process was stopped while transaction `7FFD726969FF4592AA8FD9AF989522BD` was durably uncertain, then restarted against the same shared workflow persistence. The return reopened in `SubmissionUncertain`; no second submit control was available. Explicit authenticated recovery moved the original conversation to received, and the background worker retained the terminal response and completed deletion without user polling or another send. The request and terminal response digests match the uncertain-send evidence above.

**Owner review / next action**

Restart recovery is complete. A multi-instance scale-out exercise remains useful hosting evidence, but is not required to accept this product scenario because all conversation state and evidence used by the restarted worker came from shared persistence.

### Customer and operator support

**Status:** Complete

**Expected result**

Rejected, uncertain and support-required states provide safe next actions and a support reference without exposing protected content.

**Evidence obtained**

The retained credential-rejection, business-rejection and uncertain-send product runs expose distinct customer states and safe next actions. The File Return journey displays a bounded support reference, transaction ID, update time and SHA-256 evidence digests without displaying a password, UTR, raw request or unrestricted authority response. Credential rejection `CT-D77C55008E3B`, business rejection `CT-4128F0984CAC` and uncertain-send recovery `CT-4F11AF5793AA` remained available after reload or restart. Rejected returns direct the customer to the retained authority response and prohibit simple resubmission; uncertain sends explicitly prohibit resubmission and offer authenticated recovery of the existing transaction; support-required states direct the customer to quote the reference.

The private filing-support and recovery guide now agrees with the implemented presentation. It tells customers what information is safe to provide, prohibits passwords in support requests, and requires an approved secure route for exact filing evidence. Its operator procedure requires authorisation and owner scoping, records stage and digests before action, honours poll intervals, preserves terminal outcomes during cleanup, uses `DATA_REQUEST` rather than a second submit for uncertainty, and forbids clearing or fabricating workflow state. Boundary tests verify accepted, rejected, uncertain and support-required wording, while protected-content tests prove that exact request and response bytes are encrypted and cannot be read by another filing owner or tenant.

**Owner review / next action**

Execution complete. Review the private operator guide again when the live support function and secure evidence-transfer route are commissioned.

### Production submission gate

**Status:** Complete

**Expected result**

Production CT dispatch remains closed until recognition and controlled activation.

**Evidence obtained**

The CT family gate remains fail-closed; development simulation and official test evidence are visibly classified.

**Owner review / next action**

Reconfirm immediately before applying.


## Owner acceptance and pre-application closure

The owner accepted this completed matrix on 7 December 2026. Acceptance records that the product
evidence is sufficient for Trade Control's proposed recognition scope; it does not authorise an email,
external test or production submission.

Acceptance was recorded after:

- every **Partial** or **Outstanding** row required by the proposed scope is completed or explicitly
  removed from that scope with a fail-closed product boundary;
- the current CT taxonomy, RIM, LTS/TPVS/ETS expectations and HMRC contact route have been rechecked;
- protected evidence has a controlled index suitable for an HMRC follow-up.

Freezing the final source revision and artifact digests, and obtaining authority to send the
recognition request, remain separate application-release gates in the
[recognition evidence dossier](corporation-tax-recognition-evidence.md).

HMRC-assigned recognition scenarios will be added only after HMRC supplies them. They will remain
separate from Trade Control's own CT-E evidence so the two assurance boundaries cannot be confused.
