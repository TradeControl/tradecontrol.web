# Phase 6.8 — HMRC VAT sandbox evidence refresh

Follow-up to [Phase 6.7](phase-6.7-hmrc-production-approval.md). Preparation is planned for **28 December 2026** and the filing session for **4 January 2027**. HMRC's 21 December response reported seeing one endpoint in its 30-day review window. It asked for fresh calls to every endpoint covered by the application, using different hardware and users, and instructed Trade Control to omit two headers for the circumstances described below. The existing application stays with HMRC. The earlier evidence remains the baseline for comparison.

## 28 December — prepare and verify

The two fresh sandbox tenants are commissioned and their VAT returns are ready for owner review in Tax Hub. Both connected via the shared Integration OAuth broker and retrieved an open obligation for **1 April to 30 June 2017**. Each local return matched the exact dates and displayed all nine calculated boxes with no preparation or reconciliation findings. Submission remains locked.

- [x] **Implement the sandbox fraud-header omissions.** The formatter omits `Gov-Client-Multi-Factor` and `Gov-Vendor-License-IDs` when the assessed sign-in is single-factor and the device has no Trade Control software licence. The adapter suite passed all 193 assertions, including strict-mode rejection checks. [Tested adapter revision](https://github.com/TradeControl/tax-hub/commit/ce726a6).
- [x] **Verify the omissions on the deployed sandbox validator route.** The non-filing B11 check returned exactly two missing-header warnings, one for each expected omission.
- [ ] **Verify endpoint evidence on the filing routes.** Record the tested and deployed revisions, and confirm the per-endpoint fraud-header feedback for obligations, submission and readback on each filing device. Tell HMRC if the circumstances behind either omission change.
- [x] **Retire the earlier B3/B4 VAT routes.** The two initial rehearsal tenants are retired in the Integration catalogue. Their public app bindings, OAuth return-host entries and application database role memberships were removed. Verified both routes return HTTP 404 and the active rehearsal and evidence tenants still serve their login pages.
- [x] **Complete B3/B4 cost cleanup.** Verified local database exports and retained them privately with historical evidence before deleting both databases. Confirmed both are absent from the Azure Integration inventory.
- [x] **Verify B3/B4 DNS withdrawal.** Host-it saved the removal of both CNAME and both domain-verification TXT records. All three authoritative nameservers confirmed that the four names no longer exist.
- [x] **Commission the two filing tenants.** B11 is the synthetic VAT-registered micro-company assigned to the laptop. B12 is the synthetic VAT-registered sole trader assigned to the iPhone. Both use the shared Azure Integration topology, distinct Trade Control users and fresh HMRC sandbox organisation identities.
- [x] **Align to actual sandbox obligations.** Verified each tenant's open obligation after brokered OAuth. Both calendars have June 2017 active and contain only 2016–17, 2017–18 and 2018–19. Ran `App.proc_DatasetSyntheticMIS_VatSandboxAlign` using the matching sandbox registration and exact HMRC dates, following [Phase 6.2](phase-6.2-vat-obligations-and-sandbox-alignment.md). Verified both Tax Hub review screens.
- [x] **Return the new tenants to Basic.** Both databases are online on Basic. Verified their historical datasets, filing locks and public login routes after the tier change.
- [ ] **Rehearse both routes with filing disabled.** Check readiness, tenant isolation, sign-in and Tax Hub access from the actual laptop and iPhone. Confirm each user sees the correct obligations and return review, with the submission gate closed. Prepare the private evidence matrix and reply draft. Record any remaining owner actions, such as registration or interactive OAuth, against the affected device.

The owner confirmed B11 works on the iPhone. The planned B11 laptop and B12 iPhone filing assignments remain as listed above until confirmed on filing day. Before opening a filing gate, verify the allocated device can reach the correct tenant and review, the obligation is open, and the deployed sandbox validator confirms the expected omissions. Retain endpoint-specific evidence during each filing journey.

## 4 January — run and report

Use two complete journeys. A third tenant and Azure VM are reserved for an identified evidence gap or a specific HMRC request. Each journey covers three API operations:

| Operation | Evidence to retain privately |
| --- | --- |
| Retrieve VAT obligations | Fresh response and matching open obligation for the authorised organisation |
| Submit VAT return | Exact immutable approved return, explicit submission action and HTTP `201` receipt |
| View VAT return | Retrieved period and exact match across all nine approved values |

1. Run the laptop journey first. Confirm tenant, device, user, sandbox destination and obligation. Obtain explicit contemporaneous owner approval for that filing, enable only that tenant's sandbox submission gate, and submit the exact approved return once. Restore and verify the gate is closed as soon as the attempt ends.
2. Check acceptance, refreshed obligation status, durable Filing History and exact readback. If the outcome is uncertain, close the gate and reconcile the existing attempt before any further write. If the laptop run exposes an unresolved issue, resolve it before proceeding to the iPhone run.
3. Repeat the complete journey on the iPhone with separate approval for that filing. Record the UTC times, device and user aliases, endpoint outcomes, protected correlation references and deployed revision. Review per-endpoint fraud-header feedback and Developer Hub findings for both journeys. Record advisories accurately and resolve any new errors before requesting another review.
4. Prepare the reply on the existing HMRC thread for owner review. Summarise the devices, endpoint coverage, UTC test times and the two omissions. Send promptly after approval while all three calls are fresh in HMRC's 30-day window. Keep case references, identifiers, raw headers and validator output in the private VAT records. Use an appropriate private channel for protected trace information if HMRC asks for it.

The preparation and filing dates are targets. The individual sandbox filing approvals and approval to send the reply are separate decisions. Production enablement and recognition remain governed by Phase 6.7.
