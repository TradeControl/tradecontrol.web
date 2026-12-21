using System;
using System.Collections.Generic;

namespace TradeControl.Web.Pages.Tax.Hub.Models
{
    public sealed class TaxHubResult
    {
        public bool IsSuccess { get; init; }
        public string Message { get; init; } = string.Empty;
        public TaxHubWorkflowState? State { get; init; }
    }

    public sealed class TaxHubDashboardModel
    {
        public string BusinessType { get; init; } = string.Empty;
        public IReadOnlyList<string> ActiveRegimes { get; init; } = Array.Empty<string>();
        public TaxHubReportingReadinessSummary ReportingReadiness { get; init; } = new();
        public IReadOnlyList<TaxHubObligationSummary> Obligations { get; init; } = Array.Empty<TaxHubObligationSummary>();
        public IReadOnlyList<TaxHubDashboardCard> Cards { get; init; } = Array.Empty<TaxHubDashboardCard>();
        public TaxHubPayloadAuditSummary PayloadAudit { get; init; } = new();
    }

    public sealed class TaxHubReportingReadinessSummary
    {
        public bool IsReady { get; init; }
        public IReadOnlyList<TaxHubReportingReadinessItem> Profiles { get; init; } = Array.Empty<TaxHubReportingReadinessItem>();
    }

    public sealed class TaxHubReportingReadinessItem
    {
        public short ReportingTypeCode { get; init; }
        public string ReportingType { get; init; } = string.Empty;
        public string Authority { get; init; } = string.Empty;
        public bool IsReady { get; init; }
        public IReadOnlyList<string> Findings { get; init; } = Array.Empty<string>();
    }

    public sealed class TaxHubDashboardCard
    {
        public TaxHubWorkspace Workspace { get; init; }
        public string Title { get; init; } = string.Empty;
        public string Subtitle { get; init; } = string.Empty;
        public string Status { get; init; } = string.Empty;
        public string PrimaryValue { get; init; } = string.Empty;
        public string SecondaryValue { get; init; } = string.Empty;
        public string Detail { get; init; } = string.Empty;
    }

    public sealed class TaxHubObligationSummary
    {
        public short TaxTypeCode { get; init; }
        public string TaxType { get; init; } = string.Empty;
        public string CashCode { get; init; } = string.Empty;
        public string CashDescription { get; init; } = string.Empty;
        public string SubjectCode { get; init; } = string.Empty;
        public string SubjectName { get; init; } = string.Empty;
        public DateTime? NextFilingDueOn { get; init; }
        public DateTime? NextPaymentDueOn { get; init; }
        public DateTime? FilingPeriodFrom { get; init; }
        public DateTime? FilingPeriodTo { get; init; }
        public DateTime? PaymentPeriodFrom { get; init; }
        public DateTime? PaymentPeriodTo { get; init; }
    }

    public sealed class TaxHubMappingHealthSummary
    {
        public int SourceCount { get; init; }
        public int ErrorCount { get; init; }
        public int WarningCount { get; init; }
        public IReadOnlyList<TaxHubMappingHealthItem> Sources { get; init; } = Array.Empty<TaxHubMappingHealthItem>();
    }

    public sealed class TaxHubMappingHealthItem
    {
        public string TaxSourceCode { get; init; } = string.Empty;
        public string SourceName { get; init; } = string.Empty;
        public int ErrorCount { get; init; }
        public int WarningCount { get; init; }
    }

    public sealed class TaxHubValidationIssue
    {
        public bool IsError { get; init; }
        public string? TagCode { get; init; }
        public string? TagName { get; init; }
        public string? CashCode { get; init; }
        public string? CategoryCode { get; init; }
        public int? HitCount { get; init; }
        public string Message { get; init; } = string.Empty;
    }

    public sealed record TaxHubProjectedTaxDue
    {
        public decimal VatDue { get; init; }
        public decimal BusinessTaxDue { get; init; }
    }

    public sealed class TaxHubPayloadAuditSummary
    {
        public string Status { get; init; } = "PASS";
        public int TotalRows { get; init; }
        public int ErrorRows { get; init; }
        public decimal TotalDifference { get; init; }
    }

    public sealed class TaxHubVatWorkspaceModel
    {
        public string? SelectedPeriodName { get; init; }
        public DateTime? SelectedPeriodStartOn { get; init; }
        public short? SelectedYearNumber { get; init; }
        public string? SelectedYearDescription { get; init; }
        public bool IsAllYears { get; init; }
        public bool IsAllPeriodsInYear { get; init; }
        public DateTime? ActiveStatementStartOn { get; init; }
        public IReadOnlyList<TaxHubVatTotalRow> Totals { get; init; } = Array.Empty<TaxHubVatTotalRow>();
        public IReadOnlyList<TaxHubVatStatementRow> Statement { get; init; } = Array.Empty<TaxHubVatStatementRow>();
        public IReadOnlyList<TaxHubVatPeriodRow> Periods { get; init; } = Array.Empty<TaxHubVatPeriodRow>();
    }

    public sealed class TaxHubVatTotalRow
    {
        public short YearNumber { get; init; }
        public string Description { get; init; } = string.Empty;
        public string Period { get; init; } = string.Empty;
        public DateTime StartOn { get; init; }
        public decimal vatDueSales { get; init; }
        public decimal vatDueAcquisitions { get; init; }
        public decimal totalVatDue { get; init; }
        public decimal vatReclaimedCurrPeriod { get; init; }
        public decimal netVatDue { get; init; }
        public decimal totalValueSalesExVAT { get; init; }
        public decimal totalValuePurchasesExVAT { get; init; }
        public decimal totalValueGoodsSuppliedExVAT { get; init; }
        public decimal totalValueGoodsReceivedExVAT { get; init; }
    }

    public sealed class TaxHubVatStatementRow
    {
        public long RowNumber { get; init; }
        public DateTime StartOn { get; init; }
        public decimal VatDue { get; init; }
        public decimal VatPaid { get; init; }
        public decimal Balance { get; init; }
    }

    public sealed class TaxHubVatPeriodRow
    {
        public DateTime StartOn { get; init; }
        public string TaxCode { get; init; } = string.Empty;
        public decimal vatDueSales { get; init; }
        public decimal vatDueAcquisitions { get; init; }
        public decimal vatReclaimedCurrPeriod { get; init; }
        public decimal totalValueSalesExVAT { get; init; }
        public decimal totalValuePurchasesExVAT { get; init; }
        public decimal totalValueGoodsSuppliedExVAT { get; init; }
        public decimal totalValueGoodsReceivedExVAT { get; init; }
    }

    public sealed class TaxHubBusinessTaxWorkspaceModel
    {
        public bool SupportsCorporationTax { get; init; }
        public short? SelectedYearNumber { get; init; }
        public string? SelectedYearDescription { get; init; }
        public DateTime? SelectedPeriodStartOn { get; init; }
        public string? SelectedPeriodDescription { get; init; }
        public DateOnly? SelectedFinancialYearStart { get; init; }
        public DateOnly? SelectedFinancialYearEnd { get; init; }
        public DateOnly CorporationTaxIdentityAsOf { get; init; }
        public bool IsAllYears { get; init; }
        public bool IsAllPeriodsInYear { get; init; }
        public IReadOnlyList<TaxHubCorporationTaxAnnualRow> CorporationTaxCalculations { get; init; } =
            Array.Empty<TaxHubCorporationTaxAnnualRow>();
        public IReadOnlyList<TaxHubSoleTraderTaxAnnualRow> SoleTraderTaxCalculations { get; init; } =
            Array.Empty<TaxHubSoleTraderTaxAnnualRow>();
        public IReadOnlyList<TaxHubBusinessTaxStatementRow> Statement { get; init; } = Array.Empty<TaxHubBusinessTaxStatementRow>();
        public IReadOnlyList<TaxHubBusinessTaxLossesRow> LossesCarriedForward { get; init; } = Array.Empty<TaxHubBusinessTaxLossesRow>();
        public IReadOnlyList<TaxHubBusinessTaxSourceWorkspace> Sources { get; init; } = Array.Empty<TaxHubBusinessTaxSourceWorkspace>();
    }

    public sealed record TaxHubCorporationTaxContinuation(
        string AccountsApprovalReference,
        string AccountsConversationReference,
        DateOnly AccountsPeriodStart,
        DateOnly AccountsPeriodEnd,
        string AccountsSnapshotSha256,
        bool AcceptanceSimulated = false,
        string CompanyIdentitySha256 = "",
        string FullAccountsSha256 = "",
        DateTimeOffset? AcceptedAtUtc = null,
        IReadOnlyList<TaxHubCorporationTaxPeriod>? Periods = null);

    public sealed record TaxHubCorporationTaxPeriod(
        DateOnly PeriodStart,
        DateOnly PeriodEnd,
        string LogicalIdentity);

    public sealed class TaxHubBusinessTaxSourceWorkspace
    {
        public string TaxSourceCode { get; init; } = string.Empty;
        public string SourceName { get; init; } = string.Empty;
        public IReadOnlyList<TaxHubBusinessTaxSubmissionRow> Submissions { get; init; } = Array.Empty<TaxHubBusinessTaxSubmissionRow>();
        public IReadOnlyList<TaxHubBusinessTaxPayloadRow> Payload { get; init; } = Array.Empty<TaxHubBusinessTaxPayloadRow>();
    }

    public sealed class TaxHubCorporationTaxAnnualRow
    {
        public short YearNumber { get; init; }
        public string Description { get; init; } = string.Empty;
        public DateOnly PeriodStart { get; init; }
        public DateOnly PeriodEnd { get; init; }
        public decimal AccountingResult { get; init; }
        public decimal DepreciationAddBack { get; init; }
        public decimal RelevantDistributions { get; init; }
        public decimal LossUsed { get; init; }
        public decimal TaxableTotalProfits { get; init; }
        public decimal AugmentedProfits { get; init; }
        public string CalculationCode { get; init; } = string.Empty;
        public decimal TaxBeforeMarginalRelief { get; init; }
        public decimal MarginalRelief { get; init; }
        public decimal BusinessTaxAdjustment { get; init; }
        public decimal TaxDue { get; init; }
        public bool IsProvisional { get; init; }
        public bool IsAccrualReady { get; init; }
        public bool IsFilingReady { get; init; }

        public decimal AccountingProfitBeforeTax => AccountingResult - DepreciationAddBack;
        public decimal MarginalReliefDeduction => -Math.Abs(MarginalRelief);
        public decimal EffectiveTaxRate => TaxableTotalProfits == 0m ? 0m : TaxDue / TaxableTotalProfits;
    }

    public sealed class TaxHubSoleTraderTaxAnnualRow
    {
        public short YearNumber { get; init; }
        public string Description { get; init; } = string.Empty;
        public DateOnly PeriodStart { get; init; }
        public DateOnly PeriodEnd { get; init; }
        public decimal TaxableResult { get; init; }
        public decimal LossUsed { get; init; }
        public decimal TaxableProfitAfterRelief { get; init; }
        public decimal EffectiveTaxRate { get; init; }
        public decimal TaxBeforeRelief { get; init; }
        public decimal TaxReliefApplied { get; init; }
        public decimal BusinessTaxAdjustment { get; init; }
        public decimal TaxDue { get; init; }
    }

    public sealed class TaxHubBusinessTaxStatementRow
    {
        public DateTime StartOn { get; init; }
        public decimal TaxDue { get; init; }
        public decimal TaxPaid { get; init; }
        public decimal Balance { get; init; }
    }

    public sealed class TaxHubBusinessTaxLossesRow
    {
        public string YearEndDescription { get; init; } = string.Empty;
        public DateTime StartOn { get; init; }
        public decimal TaxDue { get; init; }
        public decimal TaxBalance { get; init; }
        public decimal LossesCarriedForward { get; init; }
    }

    public sealed class TaxHubBusinessTaxSubmissionRow
    {
        public string TaxSourceCode { get; init; } = string.Empty;
        public string TagCode { get; init; } = string.Empty;
        public DateTime PeriodFrom { get; init; }
        public DateTime PeriodTo { get; init; }
        public decimal TaxableAmount { get; init; }
    }

    public sealed class TaxHubBusinessTaxPayloadRow
    {
        public string TaxSourceCode { get; init; } = string.Empty;
        public string TagCode { get; init; } = string.Empty;
        public string ParentCode { get; init; } = string.Empty;
        public string CashCode { get; init; } = string.Empty;
        public string CategoryCode { get; init; } = string.Empty;
        public short CashTypeCode { get; init; }
        public DateTime PeriodStartOn { get; init; }
        public DateTime PeriodFrom { get; init; }
        public DateTime PeriodTo { get; init; }
        public decimal PeriodInvoiceValue { get; init; }
    }

    public enum TaxHubAccountsWorkspaceSection
    {
        Annual = 0,
        Monthly = 1,
        BalanceSheet = 2,
        Validation = 3,
        Filing = 4
    }

    public sealed class TaxHubAccountsWorkspaceModel
    {
        public short? SelectedYearNumber { get; init; }
        public string SelectedYearName { get; init; } = string.Empty;
        public string SelectedPreviousYearName { get; init; } = string.Empty;
        public DateTime? SelectedPeriodStartOn { get; init; }
        public string SelectedPeriodName { get; init; } = string.Empty;
        public string SelectedPreviousPeriodName { get; init; } = string.Empty;
        public bool IsYearEndBalanceSheet { get; init; }
        public IReadOnlyList<TaxHubProfitAndLossRow> AnnualProfitAndLoss { get; set; } = Array.Empty<TaxHubProfitAndLossRow>();
        public IReadOnlyList<TaxHubProfitAndLossRow> MonthlyProfitAndLoss { get; set; } = Array.Empty<TaxHubProfitAndLossRow>();
        public IReadOnlyList<TaxHubProfitAndLossDetailSection> AnnualDetails { get; set; } = Array.Empty<TaxHubProfitAndLossDetailSection>();
        public IReadOnlyList<TaxHubProfitAndLossDetailSection> MonthlyDetails { get; set; } = Array.Empty<TaxHubProfitAndLossDetailSection>();
        public IReadOnlyList<TaxHubBalanceSheetRow> BalanceSheet { get; set; } = Array.Empty<TaxHubBalanceSheetRow>();
        public TaxHubSubjectBalanceEvidence? SubjectBalanceEvidence { get; set; }
        public TaxHubBankCashEvidence? BankCashEvidence { get; set; }
        public TaxHubFixedAssetEvidence? FixedAssetEvidence { get; set; }
        public TaxHubAccountsValidationSummary ValidationSummary { get; set; } = new();
        public IReadOnlyList<TaxHubEquityReconciliationRow> EquityReconciliation { get; set; } = Array.Empty<TaxHubEquityReconciliationRow>();
        public TaxHubCompaniesHouseReadiness CompaniesHouse { get; set; } = new();
    }

    public sealed class TaxHubSubjectBalanceEvidence
    {
        public DateOnly EffectiveDate { get; init; }
        public decimal DebtorTotal { get; init; }
        public decimal CreditorTotal { get; init; }
        public int DebtorCount { get; init; }
        public int CreditorCount { get; init; }
        public bool IsReconciled { get; init; }
        public bool IsClosedPeriod { get; init; }
        public string SnapshotToken { get; init; } = string.Empty;
        public string SubjectBrowserUrl { get; init; } = string.Empty;
    }

    public sealed class TaxHubBankCashEvidence
    {
        public DateOnly EffectiveDate { get; init; }
        public IReadOnlyList<TaxHubBankCashEvidenceItem> Accounts { get; init; } = Array.Empty<TaxHubBankCashEvidenceItem>();
        public decimal CurrentAccountTotal { get; init; }
        public decimal ReserveAccountTotal { get; init; }
        public decimal BalanceSheetCashTotal { get; init; }
        public decimal BalanceSheetBankTotal { get; init; }
        public decimal ReconciliationDifference { get; init; }
        public bool IsReconciled { get; init; }
        public string SnapshotToken { get; init; } = string.Empty;
    }

    public sealed class TaxHubBankCashEvidenceItem
    {
        public string AccountCode { get; init; } = string.Empty;
        public string AccountName { get; init; } = string.Empty;
        public string AccountKind { get; init; } = string.Empty;
        public decimal Balance { get; init; }
        public string CashManagerUrl { get; init; } = string.Empty;
    }

    public sealed class TaxHubFixedAssetEvidence
    {
        public DateOnly PeriodStart { get; init; }
        public DateOnly EffectiveDate { get; init; }
        public IReadOnlyList<TaxHubFixedAssetEvidenceItem> Assets { get; init; } = Array.Empty<TaxHubFixedAssetEvidenceItem>();
        public decimal OpeningCarryingValue { get; init; }
        public decimal Increases { get; init; }
        public decimal Reductions { get; init; }
        public decimal ClosingCarryingValue { get; init; }
        public decimal BalanceSheetTotal { get; init; }
        public decimal ReconciliationDifference { get; init; }
        public bool IsReconciled { get; init; }
        public int DueWriteOffCount { get; init; }
        public decimal DueWriteOffTotal { get; init; }
        public bool IsReadyForConfirmation => IsReconciled && DueWriteOffCount == 0;
        public string SnapshotToken { get; init; } = string.Empty;
    }

    public sealed class TaxHubFixedAssetEvidenceItem
    {
        public string AccountCode { get; init; } = string.Empty;
        public string AssetName { get; init; } = string.Empty;
        public decimal OpeningCarryingValue { get; init; }
        public decimal Increases { get; init; }
        public decimal Reductions { get; init; }
        public decimal ClosingCarryingValue { get; init; }
        public List<TaxHubScheduledAssetWriteOff> ScheduledWriteOffs { get; init; } = [];
        public string CashManagerUrl { get; init; } = string.Empty;
        public string ScheduleManagerUrl { get; init; } = string.Empty;
    }

    public sealed class TaxHubScheduledAssetWriteOff
    {
        public string PaymentCode { get; init; } = string.Empty;
        public DateOnly DueOn { get; init; }
        public string Reference { get; init; } = string.Empty;
        public decimal Amount { get; init; }
        public bool IsDue { get; init; }
    }

    public sealed class TaxHubCompaniesHouseReadiness
    {
        public bool IsEligible { get; init; }
        public string Status { get; init; } = "Not assessed";
        public string CompanyNumberDisplay { get; init; } = string.Empty;
        public string PeriodDisplay { get; init; } = string.Empty;
        public string FilingProfile { get; init; } = "Unaudited filleted FRS 105 micro-entity accounts";
        public string AccountsSequence { get; init; } = string.Empty;
        public string EquityBridgeStatus { get; init; } = string.Empty;
        public bool IsYearClosed { get; init; }
        public bool IsExactDocumentPrepared { get; init; }
        public bool ExternalRequestMade { get; init; }
        public TaxHubCompaniesHouseFilingInputDraft FilingInputs { get; init; } = new();
        public IReadOnlyList<TaxHubCompaniesHouseReadinessFinding> Findings { get; init; } =
            Array.Empty<TaxHubCompaniesHouseReadinessFinding>();
    }

    public sealed class TaxHubCompaniesHouseFilingInputDraft
    {
        public DateOnly PeriodStart { get; set; }
        public DateOnly PeriodEnd { get; set; }
        public bool IsFirstAccountsPeriod { get; set; }
        public DateTime? ApprovedOn { get; set; }
        public string SigningDirectorName { get; set; } = string.Empty;
        public string PrincipalActivity { get; set; } = string.Empty;
        public string AccountingPolicies { get; set; } = string.Empty;
        public int AverageEmployees { get; set; }
        public bool? ConfirmsNoMaterialCommitmentsOrContingencies { get; set; } = true;
        public List<TaxHubCompaniesHouseDirectorAdvanceInput> DirectorAdvances { get; set; } = [];
    }

    public sealed class TaxHubCompaniesHouseDirectorAdvanceInput
    {
        public string DirectorName { get; set; } = string.Empty;
        public decimal OpeningBalance { get; set; }
        public decimal Advances { get; set; }
        public decimal Repayments { get; set; }
        public decimal ClosingBalance { get; set; }
        public string Terms { get; set; } = string.Empty;
    }

    public sealed class TaxHubCompaniesHouseReadinessFinding
    {
        public bool IsBlocking { get; init; }
        public string Code { get; init; } = string.Empty;
        public string Message { get; init; } = string.Empty;
    }

    public sealed class TaxHubProfitAndLossRow
    {
        public string CategoryCode { get; init; } = string.Empty;
        public string Category { get; init; } = string.Empty;
        public decimal CurrentValue { get; init; }
        public decimal PreviousValue { get; init; }
    }

    public sealed class TaxHubProfitAndLossDetailSection
    {
        public string CategoryCode { get; init; } = string.Empty;
        public string Category { get; init; } = string.Empty;
        public IReadOnlyList<TaxHubProfitAndLossDetailRow> Rows { get; init; } = Array.Empty<TaxHubProfitAndLossDetailRow>();
        public decimal CurrentTotal { get; init; }
        public decimal PreviousTotal { get; init; }
    }

    public sealed class TaxHubProfitAndLossDetailRow
    {
        public string CashCode { get; init; } = string.Empty;
        public string CashDescription { get; init; } = string.Empty;
        public decimal CurrentValue { get; init; }
        public decimal PreviousValue { get; init; }
    }

    public sealed class TaxHubBalanceSheetRow
    {
        public string AssetCode { get; init; } = string.Empty;
        public string AssetName { get; init; } = string.Empty;
        public decimal CurrentBalance { get; init; }
        public decimal PreviousBalance { get; init; }
        public bool IsCapital { get; init; }
    }

    public sealed class TaxHubEquityReconciliationRow
    {
        public short YearNumber { get; init; }
        public string Description { get; init; } = string.Empty;
        public decimal OpeningCapital { get; init; }
        public decimal ClosingCapital { get; init; }
        public decimal Profit { get; init; }
        public decimal BusinessTax { get; init; }
        public decimal ProfitAfterTax { get; init; }
        public decimal TaxCarry { get; init; }
        public decimal CapitalMovement { get; init; }
        public decimal OpeningSubjectPosition { get; init; }
        public decimal OpeningAccountPosition { get; init; }
        public decimal OpeningLossesCarriedForward { get; init; }
        public decimal ClosingLossesCarriedForward { get; init; }
        public decimal LossesCarriedForwardDelta { get; init; }
        public decimal CapitalDelta { get; init; }
        public decimal Variance { get; init; }
        public decimal CalculatedClosingCapital { get; init; }
        public string Status { get; init; } = string.Empty;
    }

    public sealed class TaxHubAccountsValidationSummary
    {
        public decimal Tolerance { get; init; } = 0.10m;
        public int TotalRows { get; init; }
        public int AssessedCount { get; init; }
        public int PassCount { get; init; }
        public int WarnCount { get; init; }
        public int FailCount { get; init; }
        public int OpenCount { get; init; }
        public string Status { get; init; } = "PENDING";
    }
}
