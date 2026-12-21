using System;
using System.Collections.Generic;
using System.Data;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using TradeControl.Web.Data;
using TradeControl.Web.Models;
using TradeControl.Web.Pages.Tax.Hub.Models;
using TradeControl.Web.AppServices.TaxHub.CompaniesHouse;
using TradeControl.Web.Tenancy;

namespace TradeControl.Web.AppServices.TaxHub
{
    public sealed class TaxHubService : ITaxHubService
    {
        private const string CapitalCode = "CAPITAL";
        private const string AccountsTaxSourceCode = "UK-CO-ACCTS-2026";
        private const decimal ValidationTolerance = 0.10m;

        private readonly NodeContext _nodeContext;
        private readonly ICompaniesHouseReadinessService _companiesHouseReadiness;
        private readonly IBusinessClock _businessClock;

        public TaxHubService(NodeContext nodeContext, ICompaniesHouseReadinessService companiesHouseReadiness,
            IBusinessClock businessClock)
        {
            _nodeContext = nodeContext;
            _companiesHouseReadiness = companiesHouseReadiness;
            _businessClock = businessClock;
        }

        public Task<TaxHubResult> GetShellStateAsync()
        {
            var result = new TaxHubResult
            {
                IsSuccess = true,
                Message = "Tax Hub is ready.",
                State = new TaxHubWorkflowState
                {
                    SelectedWorkspace = TaxHubWorkspace.Dashboard,
                    Title = "Tax Hub",
                    Subtitle = "Reporting and validation workspace"
                }
            };

            return Task.FromResult(result);
        }

        public async Task<TaxHubDashboardModel> GetDashboardAsync()
        {
            NodeSettings nodeSettings = new NodeSettings(_nodeContext);
            var bizTaxType = await nodeSettings.BizTaxType();

            var taxTypes = await _nodeContext.App_TaxTypes
                .AsNoTracking()
                .Where(t => t.IsEnabled && (t.TaxTypeCode == (short)bizTaxType
                    || t.TaxTypeCode == (short)NodeEnum.TaxType.VAT))
                .OrderBy(t => t.TaxTypeCode)
                .ToListAsync();

            var obligations = new List<TaxHubObligationSummary>();

            foreach (var taxType in taxTypes)
            {
                var nextFiling = await GetNextDueDateAsync(taxType.TaxTypeCode, isAccrual: true);
                var nextPayment = await GetNextDueDateAsync(taxType.TaxTypeCode, isAccrual: false);

                obligations.Add(new TaxHubObligationSummary
                {
                    TaxTypeCode = taxType.TaxTypeCode,
                    TaxType = taxType.TaxType,
                    CashCode = taxType.CashCode,
                    CashDescription = taxType.CashDescription,
                    SubjectCode = taxType.SubjectCode,
                    SubjectName = taxType.SubjectName,
                    NextFilingDueOn = nextFiling?.PayOn,
                    NextPaymentDueOn = nextPayment?.PayOn,
                    FilingPeriodFrom = nextFiling?.PayFrom,
                    FilingPeriodTo = nextFiling?.PayTo,
                    PaymentPeriodFrom = nextPayment?.PayFrom,
                    PaymentPeriodTo = nextPayment?.PayTo
                });
            }

            var vatTotals = await _nodeContext.Cash_TaxVatTotals
                .AsNoTracking()
                .OrderByDescending(t => t.StartOn)
                .FirstOrDefaultAsync();

            var businessTaxPeriod = await _nodeContext.App_Periods
                .AsNoTracking()
                .Where(t => t.StartOn <= _businessClock.TodayDateTime)
                .OrderByDescending(t => t.StartOn)
                .Select(t => t.Description)
                .FirstOrDefaultAsync();

            var projectedDue = await _nodeContext.GetProjectedTaxDueAsync(_businessClock.TodayDateTime);

            var businessType = await _nodeContext.Cash_tbTaxTypes
                .AsNoTracking()
                .Where(t => t.TaxTypeCode == (short)bizTaxType)
                .Select(t => t.TaxTypeCode == 0 ? "Limited Company" : "Sole Trader")
                .FirstOrDefaultAsync() ?? string.Empty;

            var businessTaxCard = await BuildBusinessTaxCard(businessTaxPeriod, obligations, projectedDue);
            var reportingReadiness = await GetReportingReadinessAsync();

            return new TaxHubDashboardModel
            {
                BusinessType = businessType,
                ReportingReadiness = reportingReadiness,
                ActiveRegimes = taxTypes
                    .Select(t => t.TaxType)
                    .ToArray(),
                Obligations = obligations,
                Cards = new[]
                {
                    BuildVatCard(vatTotals, obligations, projectedDue),
                    businessTaxCard
                }
            };
        }

        public async Task<TaxHubDashboardCard> GetAccountsValidationCardAsync()
        {
            var summary = await GetAccountsValidationSummaryAsync();
            return BuildAccountsCard(summary);
        }

        private async Task<TaxHubReportingReadinessSummary> GetReportingReadinessAsync()
        {
            var options = await _nodeContext.App_tbOptions
                .AsNoTracking()
                .Select(item => new { item.SubjectCode })
                .SingleAsync();

            var activeStatusCodes = await _nodeContext.App_tbStatutoryStatuses
                .AsNoTracking()
                .Where(item => item.IsActive)
                .Select(item => item.StatusCode)
                .ToListAsync();

            var profiles = await (
                from profile in _nodeContext.Cash_tbReportingProfiles.AsNoTracking()
                join reportingType in _nodeContext.App_tbReportingTypes.AsNoTracking()
                    on profile.ReportingTypeCode equals reportingType.ReportingTypeCode
                join authority in _nodeContext.App_tbAuthorities.AsNoTracking()
                    on profile.AuthorityCode equals authority.AuthorityCode
                where profile.SubjectCode == options.SubjectCode
                orderby reportingType.ReportingTypeName, profile.ValidFrom descending
                select new
                {
                    profile.ReportingTypeCode,
                    reportingType.ReportingTypeName,
                    authority.AuthorityName,
                    profile.TaxSourceCode,
                    profile.StatusCode,
                    profile.IsReviewed,
                    profile.ValidFrom
                })
                .ToListAsync();

            var currentProfiles = profiles
                .GroupBy(item => item.ReportingTypeCode)
                .Select(group => group.First())
                .ToList();

            if (currentProfiles.Count == 0)
            {
                return new TaxHubReportingReadinessSummary
                {
                    IsReady = false,
                    Profiles = new[]
                    {
                        new TaxHubReportingReadinessItem
                        {
                            ReportingType = "Statutory reporting",
                            IsReady = false,
                            Findings = new[] { "No statutory reporting profiles are configured for this business." }
                        }
                    }
                };
            }

            var results = new List<TaxHubReportingReadinessItem>();
            var connection = _nodeContext.Database.GetDbConnection();
            var closeConnection = connection.State != ConnectionState.Open;

            if (closeConnection)
                await connection.OpenAsync();

            try
            {
                foreach (var profile in currentProfiles)
                {
                    var findings = new List<string>();

                    await using var command = connection.CreateCommand();
                    command.CommandText = "SELECT FindingMessage FROM App.fnStatutoryContextReadiness(@SubjectCode, @ReportingTypeCode, @TaxSourceCode, NULL, NULL, @AsOfDate)";
                    command.Parameters.Add(new SqlParameter("@SubjectCode", SqlDbType.NVarChar, 50) { Value = options.SubjectCode });
                    command.Parameters.Add(new SqlParameter("@ReportingTypeCode", SqlDbType.SmallInt) { Value = profile.ReportingTypeCode });
                    command.Parameters.Add(new SqlParameter("@TaxSourceCode", SqlDbType.NVarChar, 20)
                    {
                        Value = string.IsNullOrWhiteSpace(profile.TaxSourceCode) ? DBNull.Value : profile.TaxSourceCode
                    });
                    command.Parameters.Add(new SqlParameter("@AsOfDate", SqlDbType.Date) { Value = _businessClock.TodayDateTime });

                    await using var reader = await command.ExecuteReaderAsync();
                    while (await reader.ReadAsync())
                        findings.Add(reader.GetString(0));

                    if (!profile.IsReviewed)
                        findings.Add("The reporting profile has not been reviewed.");

                    if (!activeStatusCodes.Contains(profile.StatusCode))
                        findings.Add("The reporting profile is not active.");

                    findings = findings
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToList();

                    results.Add(new TaxHubReportingReadinessItem
                    {
                        ReportingTypeCode = profile.ReportingTypeCode,
                        ReportingType = profile.ReportingTypeName,
                        Authority = profile.AuthorityName,
                        IsReady = findings.Count == 0,
                        Findings = findings
                    });
                }
            }
            finally
            {
                if (closeConnection)
                    await connection.CloseAsync();
            }

            return new TaxHubReportingReadinessSummary
            {
                IsReady = results.All(item => item.IsReady),
                Profiles = results
            };
        }

        public async Task<IReadOnlyList<TaxHubYearOption>> GetYearsAsync()
        {
            return await _nodeContext.App_tbYears
                .AsNoTracking()
                .Where(t => t.CashStatusCode > 0 && t.CashStatusCode < 3)
                .OrderByDescending(t => t.YearNumber)
                .Select(t => new TaxHubYearOption
                {
                    YearNumber = t.YearNumber,
                    Description = t.Description
                })
                .ToListAsync();
        }

        public async Task<IReadOnlyList<TaxHubPeriodOption>> GetPeriodsAsync(short yearNumber)
        {
            return await _nodeContext.App_Periods
                .AsNoTracking()
                .Where(t => t.YearNumber == yearNumber)
                .OrderByDescending(t => t.StartOn)
                .Select(t => new TaxHubPeriodOption
                {
                    YearNumber = t.YearNumber,
                    MonthNumber = t.MonthNumber,
                    StartOn = t.StartOn,
                    Description = t.Description
                })
                .ToListAsync();
        }

        public async Task<TaxHubPeriodOption?> GetDefaultPeriodAsync()
        {
            var activeStartOn = new FinancialPeriods(_nodeContext).ActiveStartOn;

            return await _nodeContext.App_Periods
                .AsNoTracking()
                .Where(t => t.StartOn == activeStartOn)
                .Select(t => new TaxHubPeriodOption
                {
                    YearNumber = t.YearNumber,
                    MonthNumber = t.MonthNumber,
                    StartOn = t.StartOn,
                    Description = t.Description
                })
                .FirstOrDefaultAsync();
        }

        public async Task<TaxHubVatWorkspaceModel> GetVatWorkspaceAsync(short? yearNumber, DateTime? periodStartOn)
        {
            var totalsQuery = _nodeContext.Cash_TaxVatTotals
                .AsNoTracking()
                .AsQueryable();

            if (yearNumber.HasValue)
                totalsQuery = totalsQuery.Where(t => t.YearNumber == yearNumber.Value);
            if (periodStartOn.HasValue)
                totalsQuery = totalsQuery.Where(t => t.StartOn == periodStartOn.Value);

            var totals = await totalsQuery
                .OrderByDescending(t => t.StartOn)
                .Select(t => new TaxHubVatTotalRow
                {
                    YearNumber = t.YearNumber,
                    Description = t.Description,
                    Period = t.Period,
                    StartOn = t.StartOn,
                    vatDueSales = t.vatDueSales,
                    vatDueAcquisitions = t.vatDueAcquisitions,
                    totalVatDue = t.totalVatDue,
                    vatReclaimedCurrPeriod = t.vatReclaimedCurrPeriod,
                    netVatDue = t.netVatDue,
                    totalValueSalesExVAT = t.totalValueSalesExVAT,
                    totalValuePurchasesExVAT = t.totalValuePurchasesExVAT,
                    totalValueGoodsSuppliedExVAT = t.totalValueGoodsSuppliedExVAT,
                    totalValueGoodsReceivedExVAT = t.totalValueGoodsReceivedExVAT
                })
                .ToListAsync();

            var statement = await _nodeContext.Cash_TaxVatStatement
                .AsNoTracking()
                .OrderByDescending(t => t.RowNumber)
                .Select(t => new TaxHubVatStatementRow
                {
                    RowNumber = t.RowNumber,
                    StartOn = t.StartOn,
                    VatDue = t.VatDue,
                    VatPaid = t.VatPaid,
                    Balance = t.Balance
                })
                .ToListAsync();

            DateTime? selectedStartOn = periodStartOn?.Date;
            bool isAllPeriodsInYear = !selectedStartOn.HasValue;

            if (!yearNumber.HasValue)
                selectedStartOn = null;

            string? selectedPeriodName = null;
            string? selectedYearDescription = null;

            if (yearNumber.HasValue)
            {
                selectedYearDescription = await _nodeContext.App_tbYears
                    .AsNoTracking()
                    .Where(t => t.YearNumber == yearNumber.Value)
                    .Select(t => t.Description)
                    .FirstOrDefaultAsync();
            }

            if (selectedStartOn.HasValue)
            {
                selectedPeriodName = await _nodeContext.App_Periods
                    .AsNoTracking()
                    .Where(t => t.StartOn == selectedStartOn.Value)
                    .Select(t => t.Description)
                    .FirstOrDefaultAsync();
            }

            var periodsQuery = _nodeContext.Cash_TaxVatSummary
                .AsNoTracking()
                .AsQueryable();

            if (selectedStartOn.HasValue)
            {
                periodsQuery = periodsQuery.Where(t => t.StartOn == selectedStartOn.Value);
            }
            else if (yearNumber.HasValue)
            {
                periodsQuery = periodsQuery
                    .Join(
                        _nodeContext.App_Periods.AsNoTracking().Where(p => p.YearNumber == yearNumber.Value),
                        summary => summary.StartOn,
                        period => period.StartOn,
                        (summary, period) => summary);
            }

            var periods = await periodsQuery
                .OrderBy(t => t.StartOn)
                .ThenBy(t => t.TaxCode)
                .Select(t => new TaxHubVatPeriodRow
                {
                    StartOn = t.StartOn,
                    TaxCode = t.TaxCode,
                    vatDueSales = t.vatDueSales,
                    vatDueAcquisitions = t.vatDueAcquisitions,
                    vatReclaimedCurrPeriod = t.vatReclaimedCurrPeriod,
                    totalValueSalesExVAT = t.totalValueSalesExVAT,
                    totalValuePurchasesExVAT = t.totalValuePurchasesExVAT,
                    totalValueGoodsSuppliedExVAT = t.totalValueGoodsSuppliedExVAT,
                    totalValueGoodsReceivedExVAT = t.totalValueGoodsReceivedExVAT
                })
                .ToListAsync();

            var activeStatementStartOn = statement
                .Where(t => t.StartOn.Date >= _businessClock.TodayDateTime)
                .OrderBy(t => t.StartOn)
                .Select(t => (DateTime?)t.StartOn)
                .FirstOrDefault();

            return new TaxHubVatWorkspaceModel
            {
                SelectedPeriodName = selectedPeriodName,
                SelectedPeriodStartOn = selectedStartOn,
                SelectedYearNumber = yearNumber,
                SelectedYearDescription = selectedYearDescription,
                IsAllYears = !yearNumber.HasValue,
                IsAllPeriodsInYear = isAllPeriodsInYear,
                ActiveStatementStartOn = activeStatementStartOn,
                Totals = totals,
                Statement = statement,
                Periods = periods
            };
        }

        public async Task<TaxHubBusinessTaxWorkspaceModel> GetBusinessTaxWorkspaceAsync(short? yearNumber,
            DateTime? periodStartOn, bool includeTechnicalDetails = false)
        {
            var subjectCode = await _nodeContext.App_tbOptions
                .AsNoTracking()
                .Select(item => item.SubjectCode)
                .SingleAsync();
            var supportsCorporationTax = await _nodeContext.Cash_tbReportingProfiles
                .AsNoTracking()
                .AnyAsync(profile => profile.SubjectCode == subjectCode
                    && profile.ReportingTypeCode == (short)NodeEnum.ReportingType.CompanyTax);

            var corporationTaxCalculations = supportsCorporationTax
                ? await GetCorporationTaxAnnualCalculationsAsync(yearNumber)
                : Array.Empty<TaxHubCorporationTaxAnnualRow>();
            var soleTraderTaxCalculations = supportsCorporationTax
                ? Array.Empty<TaxHubSoleTraderTaxAnnualRow>()
                : await GetSoleTraderTaxAnnualCalculationsAsync(yearNumber);

            var yearPeriodStartDates = yearNumber.HasValue
                ? await _nodeContext.App_tbYearPeriods
                    .AsNoTracking()
                    .Where(t => t.YearNumber == yearNumber.Value)
                    .OrderBy(t => t.StartOn)
                    .Select(t => t.StartOn)
                    .ToListAsync()
                : new List<DateTime>();
            var corporationTaxIdentityAsOf = DateOnly.FromDateTime(
                yearPeriodStartDates.Count > 0
                    ? yearPeriodStartDates[^1].AddMonths(1).AddDays(-1)
                    : _businessClock.TodayDateTime);
            var selectedFinancialYearStart = yearPeriodStartDates.Count > 0
                ? DateOnly.FromDateTime(yearPeriodStartDates[0])
                : (DateOnly?)null;
            var selectedFinancialYearEnd = yearPeriodStartDates.Count > 0
                ? corporationTaxIdentityAsOf
                : (DateOnly?)null;

            // Statement StartOn is the Corporation Tax liability payment date or an actual
            // payment date. It is deliberately not an App.tbYearPeriod start and cannot be
            // filtered by the Tax Hub accounting-period selector without losing valid rows and
            // corrupting the meaning of its running balance.
            var statement = await _nodeContext.Cash_TaxBizStatement
                .AsNoTracking()
                .OrderBy(t => t.StartOn)
                .Select(t => new TaxHubBusinessTaxStatementRow
                {
                    StartOn = t.StartOn,
                    TaxDue = t.TaxDue,
                    TaxPaid = t.TaxPaid,
                    Balance = t.Balance
                })
                .ToListAsync();

            var lossesCarriedForward = await _nodeContext.Cash_TaxLossesCarriedForward
                .AsNoTracking()
                .OrderBy(t => t.StartOn)
                .Select(t => new TaxHubBusinessTaxLossesRow
                {
                    YearEndDescription = t.YearEndDescription,
                    StartOn = t.StartOn,
                    TaxDue = t.TaxDue,
                    TaxBalance = t.TaxBalance,
                    LossesCarriedForward = t.LossesCarriedForward
                })
                .ToListAsync();

            string? selectedYearDescription = null;
            string? selectedPeriodDescription = null;
            bool isAllPeriodsInYear = !periodStartOn.HasValue;

            if (yearNumber.HasValue)
            {
                selectedYearDescription = await _nodeContext.App_tbYears
                    .AsNoTracking()
                    .Where(t => t.YearNumber == yearNumber.Value)
                    .Select(t => t.Description)
                    .FirstOrDefaultAsync();
            }

            if (periodStartOn.HasValue)
            {
                selectedPeriodDescription = await _nodeContext.App_Periods
                    .AsNoTracking()
                    .Where(t => t.StartOn == periodStartOn.Value)
                    .Select(t => t.Description)
                    .FirstOrDefaultAsync();
            }

            var sources = new List<TaxHubBusinessTaxSourceWorkspace>();
            if (includeTechnicalDetails)
            {
            var sourceNames = await _nodeContext.Cash_tbTaxTagSources
                .AsNoTracking()
                .ToDictionaryAsync(t => t.TaxSourceCode, t => t.SourceName);

            DateTime? yearStart = yearPeriodStartDates.Count > 0 ? yearPeriodStartDates.First() : null;
            DateTime? yearLastPeriodStart = yearPeriodStartDates.Count > 0 ? yearPeriodStartDates.Last() : null;
            DateTime? yearEndExclusive = null;

            if (yearLastPeriodStart.HasValue)
            {
                var nextPeriodStart = await _nodeContext.App_tbYearPeriods
                    .AsNoTracking()
                    .Where(t => t.StartOn > yearLastPeriodStart.Value)
                    .OrderBy(t => t.StartOn)
                    .Select(t => (DateTime?)t.StartOn)
                    .FirstOrDefaultAsync();

                yearEndExclusive = nextPeriodStart ?? yearLastPeriodStart.Value.AddMonths(1);
            }

            var payloadQuery = _nodeContext.Cash_vwTaxBizPayloads
                .AsNoTracking()
                .AsQueryable();

            if (periodStartOn.HasValue)
            {
                payloadQuery = payloadQuery.Where(t => t.PeriodStartOn == periodStartOn.Value);
            }
            else if (yearPeriodStartDates.Count > 0)
            {
                payloadQuery = payloadQuery.Where(t => yearPeriodStartDates.Contains(t.PeriodStartOn));
            }

            var payload = await payloadQuery
                .OrderBy(t => t.TaxSourceCode)
                .ThenBy(t => t.PeriodFrom)
                .ThenBy(t => t.TagCode)
                .ThenBy(t => t.CashCode)
                .Select(t => new TaxHubBusinessTaxPayloadRow
                {
                    TaxSourceCode = t.TaxSourceCode,
                    TagCode = t.TagCode,
                    ParentCode = t.ParentCode,
                    CashCode = t.CashCode,
                    CategoryCode = t.CategoryCode,
                    CashTypeCode = t.CashTypeCode,
                    PeriodStartOn = t.PeriodStartOn,
                    PeriodFrom = t.PeriodFrom,
                    PeriodTo = t.PeriodTo,
                    PeriodInvoiceValue = t.PeriodInvoiceValue
                })
                .ToListAsync();

            var submissionQuery = _nodeContext.Cash_vwTaxBizSubmissions
                .AsNoTracking()
                .AsQueryable();

            if (yearStart.HasValue && yearEndExclusive.HasValue)
            {
                submissionQuery = submissionQuery.Where(t =>
                    t.PeriodFrom < yearEndExclusive.Value &&
                    t.PeriodTo >= yearStart.Value);
            }

            if (periodStartOn.HasValue)
            {
                submissionQuery = submissionQuery.Where(t =>
                    t.PeriodFrom <= periodStartOn.Value &&
                    t.PeriodTo >= periodStartOn.Value);
            }

            var submissions = await submissionQuery
                .OrderBy(t => t.TaxSourceCode)
                .ThenBy(t => t.PeriodFrom)
                .ThenBy(t => t.TagCode)
                .Select(t => new TaxHubBusinessTaxSubmissionRow
                {
                    TaxSourceCode = t.TaxSourceCode,
                    TagCode = t.TagCode,
                    PeriodFrom = t.PeriodFrom,
                    PeriodTo = t.PeriodTo,
                    TaxableAmount = t.TaxableAmount
                })
                .ToListAsync();

            var taxSourceCodes = payload
                .Select(t => t.TaxSourceCode)
                .Concat(submissions.Select(t => t.TaxSourceCode))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(t => t)
                .ToList();

            sources = taxSourceCodes
                .Select(taxSourceCode => new TaxHubBusinessTaxSourceWorkspace
                {
                    TaxSourceCode = taxSourceCode,
                    SourceName = sourceNames.TryGetValue(taxSourceCode, out var sourceName) ? sourceName : taxSourceCode,
                    Submissions = submissions
                        .Where(t => string.Equals(t.TaxSourceCode, taxSourceCode, StringComparison.OrdinalIgnoreCase))
                        .ToList(),
                    Payload = payload
                        .Where(t => string.Equals(t.TaxSourceCode, taxSourceCode, StringComparison.OrdinalIgnoreCase))
                        .ToList()
                })
                .ToList();
            }

            return new TaxHubBusinessTaxWorkspaceModel
            {
                SupportsCorporationTax = supportsCorporationTax,
                SelectedYearNumber = yearNumber,
                SelectedYearDescription = selectedYearDescription,
                SelectedPeriodStartOn = periodStartOn,
                SelectedPeriodDescription = selectedPeriodDescription,
                SelectedFinancialYearStart = selectedFinancialYearStart,
                SelectedFinancialYearEnd = selectedFinancialYearEnd,
                CorporationTaxIdentityAsOf = corporationTaxIdentityAsOf,
                IsAllYears = !yearNumber.HasValue,
                IsAllPeriodsInYear = isAllPeriodsInYear,
                CorporationTaxCalculations = corporationTaxCalculations,
                SoleTraderTaxCalculations = soleTraderTaxCalculations,
                Statement = statement,
                LossesCarriedForward = lossesCarriedForward,
                Sources = sources
            };
        }

        public async Task<TaxHubAccountsWorkspaceModel> GetAccountsWorkspaceAsync(short? yearNumber, DateTime? periodStartOn,
            TaxHubAccountsWorkspaceSection section = TaxHubAccountsWorkspaceSection.Annual)
        {
            var financialPeriods = new FinancialPeriods(_nodeContext);
            var selectedYear = yearNumber ?? financialPeriods.ActiveYear;
            var selectedPeriodInfo = periodStartOn.HasValue
                ? await _nodeContext.App_tbYearPeriods
                    .AsNoTracking()
                    .Where(t => t.YearNumber == selectedYear && t.StartOn == periodStartOn.Value)
                    .FirstOrDefaultAsync()
                : await _nodeContext.App_tbYearPeriods
                    .AsNoTracking()
                    .Where(t => t.YearNumber == selectedYear)
                    .OrderByDescending(t => t.StartOn)
                    .FirstOrDefaultAsync();
            if (selectedPeriodInfo is null)
                throw new InvalidOperationException(periodStartOn.HasValue
                    ? "The selected accounting period does not belong to the selected financial year."
                    : "The selected financial year has no accounting periods.");
            var selectedPeriod = selectedPeriodInfo.StartOn;

            var selectedYearName = await _nodeContext.App_tbYears
                .AsNoTracking()
                .Where(t => t.YearNumber == selectedYear)
                .Select(t => t.Description)
                .FirstOrDefaultAsync() ?? string.Empty;

            var selectedPreviousYearNumber = await _nodeContext.Cash_ProfitAndLossByYear
                .AsNoTracking()
                .Where(t => t.YearNumber < selectedYear)
                .MaxAsync(t => (short?)t.YearNumber);

            var selectedPreviousYearName = selectedPreviousYearNumber.HasValue
                ? await _nodeContext.App_tbYears
                    .AsNoTracking()
                    .Where(t => t.YearNumber == selectedPreviousYearNumber.Value)
                    .Select(t => t.Description)
                    .FirstOrDefaultAsync() ?? string.Empty
                : string.Empty;

            IReadOnlyList<TaxHubProfitAndLossRow> annualProfitAndLoss = [];
            IReadOnlyList<TaxHubProfitAndLossDetailSection> annualDetails = [];
            if (section == TaxHubAccountsWorkspaceSection.Annual)
            {
                var annualTrade = await _nodeContext.Cash_ProfitAndLossByYear
                    .AsNoTracking()
                    .Where(t => t.CashTypeCode == (short)NodeEnum.CashType.Trade
                        && (t.YearNumber == selectedYear
                            || selectedPreviousYearNumber.HasValue && t.YearNumber == selectedPreviousYearNumber.Value))
                    .OrderByDescending(t => t.YearNumber)
                    .ThenBy(t => t.DisplayOrder)
                    .ToListAsync();

                annualProfitAndLoss = BuildProfitAndLossRows(
                    annualTrade.Where(t => t.YearNumber == selectedYear),
                    selectedPreviousYearNumber.HasValue
                        ? annualTrade.Where(t => t.YearNumber == selectedPreviousYearNumber.Value)
                        : Enumerable.Empty<Cash_vwProfitAndLossByYear>());

                annualDetails = await BuildAnnualProfitAndLossDetailsAsync(selectedYear, selectedPreviousYearNumber);
            }

            var selectedPeriodName = await _nodeContext.App_Periods
                .AsNoTracking()
                .Where(t => t.StartOn == selectedPeriod)
                .Select(t => t.Description)
                .FirstOrDefaultAsync() ?? string.Empty;

            string selectedPreviousPeriodName = string.Empty;
            short? selectedPreviousPeriodYear = null;

            if (selectedPeriodInfo is not null)
            {
                selectedPreviousPeriodYear = await _nodeContext.App_tbYearPeriods
                    .AsNoTracking()
                    .Where(t => t.MonthNumber == selectedPeriodInfo.MonthNumber && t.YearNumber < selectedPeriodInfo.YearNumber)
                    .MaxAsync(t => (short?)t.YearNumber);

                if (selectedPreviousPeriodYear.HasValue)
                {
                    selectedPreviousPeriodName = await _nodeContext.App_Periods
                        .AsNoTracking()
                        .Where(t => t.YearNumber == selectedPreviousPeriodYear.Value && t.MonthNumber == selectedPeriodInfo.MonthNumber)
                        .Select(t => t.Description)
                        .FirstOrDefaultAsync() ?? string.Empty;
                }
            }

            IReadOnlyList<TaxHubProfitAndLossRow> monthlyProfitAndLoss = [];
            IReadOnlyList<TaxHubProfitAndLossDetailSection> monthlyDetails = [];
            if (section == TaxHubAccountsWorkspaceSection.Monthly)
            {
                var monthlyTrade = await _nodeContext.Cash_ProfitAndLossByMonth
                    .AsNoTracking()
                    .Where(t =>
                        t.MonthNumber == selectedPeriodInfo.MonthNumber &&
                        t.StartOn <= selectedPeriod &&
                        t.CashTypeCode == (short)NodeEnum.CashType.Trade &&
                        (t.YearNumber == selectedPeriodInfo.YearNumber
                            || selectedPreviousPeriodYear.HasValue && t.YearNumber == selectedPreviousPeriodYear.Value))
                    .OrderByDescending(t => t.YearNumber)
                    .ThenBy(t => t.DisplayOrder)
                    .ToListAsync();

                monthlyProfitAndLoss = BuildProfitAndLossRows(
                    monthlyTrade.Where(t => t.YearNumber == selectedPeriodInfo.YearNumber),
                    selectedPreviousPeriodYear.HasValue
                        ? monthlyTrade.Where(t => t.YearNumber == selectedPreviousPeriodYear.Value)
                        : Enumerable.Empty<Cash_vwProfitAndLossByPeriod>());

                monthlyDetails = await BuildMonthlyProfitAndLossDetailsAsync(selectedPeriod,
                    selectedPeriodInfo.YearNumber, selectedPreviousPeriodYear, selectedPeriodInfo.MonthNumber);
            }

            var balanceSheet = section == TaxHubAccountsWorkspaceSection.BalanceSheet
                ? await BuildBalanceSheetAsync(selectedPeriod, selectedPeriodInfo)
                : Array.Empty<TaxHubBalanceSheetRow>();

            var selectedYearEndStartOn = selectedPeriodInfo is null
                ? null
                : await _nodeContext.App_tbYearPeriods
                    .AsNoTracking()
                    .Where(t => t.YearNumber == selectedPeriodInfo.YearNumber)
                    .MaxAsync(t => (DateTime?)t.StartOn);
            var isYearEndBalanceSheet = selectedPeriodInfo is not null
                && selectedYearEndStartOn.HasValue
                && selectedPeriodInfo.StartOn.Date == selectedYearEndStartOn.Value.Date;

            var requiresValidation = section is TaxHubAccountsWorkspaceSection.Validation
                or TaxHubAccountsWorkspaceSection.Filing;
            var equityReconciliation = requiresValidation
                ? await GetEquityReconciliationRowsAsync()
                : Array.Empty<TaxHubEquityReconciliationRow>();
            var validationSummary = BuildAccountsValidationSummary(equityReconciliation);
            var selectedEquityVariance = equityReconciliation
                .Where(row => row.YearNumber == selectedYear)
                .Select(row => (decimal?)row.Variance)
                .SingleOrDefault();
            var companiesHouse = section == TaxHubAccountsWorkspaceSection.Filing
                ? await _companiesHouseReadiness.AssessAsync(selectedYear, selectedPeriod,
                    selectedEquityVariance)
                : new TaxHubCompaniesHouseReadiness();
            TaxHubSubjectBalanceEvidence? subjectBalanceEvidence = null;
            TaxHubBankCashEvidence? bankCashEvidence = null;
            TaxHubFixedAssetEvidence? fixedAssetEvidence = null;

            if (isYearEndBalanceSheet && section is TaxHubAccountsWorkspaceSection.BalanceSheet
                or TaxHubAccountsWorkspaceSection.Filing)
            {
                var effectiveDate = new DateOnly(
                    selectedPeriod.Year,
                    selectedPeriod.Month,
                    DateTime.DaysInMonth(selectedPeriod.Year, selectedPeriod.Month));
                var snapshot = await new Subjects(_nodeContext).YearEndBalanceSnapshotAsync(effectiveDate);
                subjectBalanceEvidence = new TaxHubSubjectBalanceEvidence
                {
                    EffectiveDate = snapshot.EffectiveDate,
                    DebtorTotal = snapshot.DebtorTotal,
                    CreditorTotal = snapshot.CreditorTotal,
                    DebtorCount = snapshot.DebtorCount,
                    CreditorCount = snapshot.CreditorCount,
                    IsReconciled = snapshot.Reconciliation.IsReconciled,
                    IsClosedPeriod = companiesHouse.IsYearClosed,
                    SnapshotToken = snapshot.SnapshotToken,
                    SubjectBrowserUrl = $"/Subject/Browser/Index?mode=Balances&balanceView=Historical&asOf={Uri.EscapeDataString(effectiveDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))}"
                };
                if (section == TaxHubAccountsWorkspaceSection.Filing)
                {
                    bankCashEvidence = await BuildBankCashEvidenceAsync(selectedPeriodInfo!.YearNumber, selectedPeriod, effectiveDate);
                    if (TryResolveAccountsEvidencePeriodStart(companiesHouse, out var accountsPeriodStart))
                        fixedAssetEvidence = await BuildFixedAssetEvidenceAsync(selectedPeriodInfo.YearNumber,
                            accountsPeriodStart, selectedPeriod, effectiveDate);
                }
            }

            return new TaxHubAccountsWorkspaceModel
            {
                SelectedYearNumber = selectedYear,
                SelectedYearName = selectedYearName,
                SelectedPreviousYearName = selectedPreviousYearName,
                SelectedPeriodStartOn = selectedPeriod,
                SelectedPeriodName = selectedPeriodName,
                SelectedPreviousPeriodName = selectedPreviousPeriodName,
                IsYearEndBalanceSheet = isYearEndBalanceSheet,
                AnnualProfitAndLoss = annualProfitAndLoss,
                MonthlyProfitAndLoss = monthlyProfitAndLoss,
                AnnualDetails = annualDetails,
                MonthlyDetails = monthlyDetails,
                BalanceSheet = balanceSheet,
                SubjectBalanceEvidence = subjectBalanceEvidence,
                BankCashEvidence = bankCashEvidence,
                FixedAssetEvidence = fixedAssetEvidence,
                ValidationSummary = validationSummary,
                EquityReconciliation = equityReconciliation,
                CompaniesHouse = companiesHouse
            };
        }

        private async Task<TaxHubBankCashEvidence> BuildBankCashEvidenceAsync(
            short yearNumber,
            DateTime selectedPeriod,
            DateOnly effectiveDate)
        {
            var accounts = new List<TaxHubBankCashEvidenceItem>();
            var connection = _nodeContext.Database.GetDbConnection();
            var shouldClose = connection.State != ConnectionState.Open;

            if (shouldClose)
                await connection.OpenAsync();

            try
            {
                await using var command = connection.CreateCommand();
                command.CommandText = @"
                    WITH account_balances AS
                    (
                        SELECT
                            account.AccountCode,
                            account.AccountName,
                            CASE WHEN account.CashCode IS NULL THEN N'Reserve' ELSE N'Current' END AS AccountKind,
                            COALESCE(statement.PaidBalance, account.OpeningBalance, 0) AS Balance,
                            ROW_NUMBER() OVER
                            (
                                PARTITION BY account.AccountCode
                                ORDER BY statement.StartOn DESC, statement.EntryNumber DESC
                            ) AS BalanceRank
                        FROM Subject.tbAccount AS account
                        LEFT JOIN Cash.vwAccountStatement AS statement
                            ON statement.AccountCode = account.AccountCode
                            AND statement.StartOn <= @SelectedPeriod
                        WHERE account.AccountTypeCode = 0
                          AND account.AccountClosed = 0
                    )
                    SELECT AccountCode, AccountName, AccountKind, Balance
                    FROM account_balances
                    WHERE BalanceRank = 1
                    ORDER BY AccountKind, AccountCode;";

                var periodParameter = command.CreateParameter();
                periodParameter.ParameterName = "@SelectedPeriod";
                periodParameter.DbType = DbType.DateTime;
                periodParameter.Value = selectedPeriod;
                command.Parameters.Add(periodParameter);

                await using var reader = await command.ExecuteReaderAsync();
                while (await reader.ReadAsync())
                {
                    var accountCode = reader.GetString(0);
                    accounts.Add(new TaxHubBankCashEvidenceItem
                    {
                        AccountCode = accountCode,
                        AccountName = reader.GetString(1),
                        AccountKind = reader.GetString(2),
                        Balance = reader.GetDecimal(3),
                        CashManagerUrl = $"/Cash/Manager/Index?AccountCode={Uri.EscapeDataString(accountCode)}&YearNumber={yearNumber.ToString(CultureInfo.InvariantCulture)}"
                    });
                }
            }
            finally
            {
                if (shouldClose)
                    await connection.CloseAsync();
            }

            var balanceSheetAccounts = await _nodeContext.Cash_BalanceSheet
                .AsNoTracking()
                .Where(row => row.StartOn == selectedPeriod && (row.AssetName == "CASH" || row.AssetName == "BANK"))
                .Select(row => new { row.AssetName, row.Balance })
                .ToListAsync();

            var currentTotal = accounts.Where(account => account.AccountKind == "Current").Sum(account => account.Balance);
            var reserveTotal = accounts.Where(account => account.AccountKind == "Reserve").Sum(account => account.Balance);
            var balanceSheetCashTotal = balanceSheetAccounts.Where(row => row.AssetName == "CASH").Sum(row => row.Balance);
            var balanceSheetBankTotal = balanceSheetAccounts.Where(row => row.AssetName == "BANK").Sum(row => row.Balance);
            var difference = (currentTotal + reserveTotal) - (balanceSheetCashTotal + balanceSheetBankTotal);

            var canonical = new StringBuilder()
                .Append("bank-cash/v1\n")
                .Append(effectiveDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)).Append('\n')
                .Append(currentTotal.ToString("0.00000", CultureInfo.InvariantCulture)).Append('|')
                .Append(reserveTotal.ToString("0.00000", CultureInfo.InvariantCulture)).Append('|')
                .Append(balanceSheetCashTotal.ToString("0.00000", CultureInfo.InvariantCulture)).Append('|')
                .Append(balanceSheetBankTotal.ToString("0.00000", CultureInfo.InvariantCulture)).Append('\n');

            foreach (var account in accounts.OrderBy(account => account.AccountCode, StringComparer.Ordinal))
            {
                canonical.Append(account.AccountCode).Append('|')
                    .Append(account.AccountName).Append('|')
                    .Append(account.AccountKind).Append('|')
                    .Append(account.Balance.ToString("0.00000", CultureInfo.InvariantCulture)).Append('\n');
            }

            return new TaxHubBankCashEvidence
            {
                EffectiveDate = effectiveDate,
                Accounts = accounts,
                CurrentAccountTotal = currentTotal,
                ReserveAccountTotal = reserveTotal,
                BalanceSheetCashTotal = balanceSheetCashTotal,
                BalanceSheetBankTotal = balanceSheetBankTotal,
                ReconciliationDifference = difference,
                IsReconciled = Math.Abs(difference) < 0.00001m,
                SnapshotToken = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical.ToString())))
            };
        }

        internal static bool TryResolveAccountsEvidencePeriodStart(
            TaxHubCompaniesHouseReadiness readiness,
            out DateTime accountsPeriodStart)
        {
            if (readiness.FilingInputs.PeriodStart == default)
            {
                accountsPeriodStart = default;
                return false;
            }

            accountsPeriodStart = readiness.FilingInputs.PeriodStart.ToDateTime(TimeOnly.MinValue);
            return true;
        }

        private async Task<TaxHubFixedAssetEvidence> BuildFixedAssetEvidenceAsync(
            short yearNumber,
            DateTime accountsPeriodStart,
            DateTime selectedPeriod,
            DateOnly effectiveDate)
        {
            var assets = new List<TaxHubFixedAssetEvidenceItem>();
            var connection = _nodeContext.Database.GetDbConnection();
            var shouldClose = connection.State != ConnectionState.Open;

            if (shouldClose)
                await connection.OpenAsync();

            try
            {
                await using var command = connection.CreateCommand();
                command.CommandText = @"
                    SELECT
                        account.AccountCode,
                        account.AccountName,
                        COALESCE(closing_balance.PaidBalance, account.OpeningBalance, 0) AS ClosingCarryingValue,
                        COALESCE(movements.Increases, 0) AS Increases,
                        COALESCE(movements.Reductions, 0) AS Reductions
                    FROM Subject.tbAccount AS account
                    OUTER APPLY
                    (
                        SELECT TOP (1) statement.PaidBalance
                        FROM Cash.vwAccountStatement AS statement
                        WHERE statement.AccountCode = account.AccountCode
                          AND statement.StartOn <= @SelectedPeriod
                        ORDER BY statement.StartOn DESC, statement.EntryNumber DESC
                    ) AS closing_balance
                    OUTER APPLY
                    (
                        SELECT
                            SUM(payment.PaidInValue) AS Increases,
                            SUM(payment.PaidOutValue) AS Reductions
                        FROM Cash.tbPayment AS payment
                        WHERE payment.AccountCode = account.AccountCode
                          AND payment.PaymentStatusCode = 1
                          AND payment.PaidOn >= @AccountsPeriodStart
                          AND payment.PaidOn < DATEADD(DAY, 1, @EffectiveDate)
                    ) AS movements
                    WHERE account.AccountTypeCode = 2
                      AND account.AccountClosed = 0
                      AND EXISTS
                      (
                          SELECT 1
                          FROM Cash.vwTaxTagCashCode AS mapping
                          WHERE mapping.TaxSourceCode = @TaxSourceCode
                            AND mapping.CashCode = account.CashCode
                            AND mapping.MappingRoot IN (N'CA-ASSET', N'CA-DEPREC')
                      )
                    ORDER BY account.AccountCode;";

                command.CommandText += @"

                    SELECT
                        payment.AccountCode,
                        payment.PaymentCode,
                        payment.PaidOn,
                        COALESCE(payment.PaymentReference, N''),
                        payment.PaidOutValue
                    FROM Cash.tbPayment AS payment
                    INNER JOIN Subject.tbAccount AS account
                        ON account.AccountCode = payment.AccountCode
                    WHERE account.AccountTypeCode = 2
                      AND account.AccountClosed = 0
                      AND payment.PaymentStatusCode = 0
                      AND payment.PaidInValue = 0
                      AND payment.PaidOutValue > 0
                      AND EXISTS
                      (
                          SELECT 1
                          FROM Cash.vwTaxTagCashCode AS mapping
                          WHERE mapping.TaxSourceCode = @TaxSourceCode
                            AND mapping.CashCode = account.CashCode
                            AND mapping.MappingRoot IN (N'CA-ASSET', N'CA-DEPREC')
                      )
                    ORDER BY payment.AccountCode, payment.PaidOn, payment.PaymentCode;";

                var selectedPeriodParameter = command.CreateParameter();
                selectedPeriodParameter.ParameterName = "@SelectedPeriod";
                selectedPeriodParameter.DbType = DbType.DateTime;
                selectedPeriodParameter.Value = selectedPeriod;
                command.Parameters.Add(selectedPeriodParameter);

                var accountsPeriodStartParameter = command.CreateParameter();
                accountsPeriodStartParameter.ParameterName = "@AccountsPeriodStart";
                accountsPeriodStartParameter.DbType = DbType.DateTime;
                accountsPeriodStartParameter.Value = accountsPeriodStart;
                command.Parameters.Add(accountsPeriodStartParameter);

                var effectiveDateParameter = command.CreateParameter();
                effectiveDateParameter.ParameterName = "@EffectiveDate";
                effectiveDateParameter.DbType = DbType.Date;
                effectiveDateParameter.Value = effectiveDate.ToDateTime(TimeOnly.MinValue);
                command.Parameters.Add(effectiveDateParameter);

                var taxSourceParameter = command.CreateParameter();
                taxSourceParameter.ParameterName = "@TaxSourceCode";
                taxSourceParameter.DbType = DbType.String;
                taxSourceParameter.Value = AccountsTaxSourceCode;
                command.Parameters.Add(taxSourceParameter);

                await using var reader = await command.ExecuteReaderAsync();
                while (await reader.ReadAsync())
                {
                    var accountCode = reader.GetString(0);
                    var closing = reader.GetDecimal(2);
                    var increases = reader.GetDecimal(3);
                    var reductions = reader.GetDecimal(4);
                    assets.Add(new TaxHubFixedAssetEvidenceItem
                    {
                        AccountCode = accountCode,
                        AssetName = reader.GetString(1),
                        OpeningCarryingValue = closing - increases + reductions,
                        Increases = increases,
                        Reductions = reductions,
                        ClosingCarryingValue = closing,
                        CashManagerUrl = $"/Cash/Manager/Index?AccountCode={Uri.EscapeDataString(accountCode)}&YearNumber={yearNumber.ToString(CultureInfo.InvariantCulture)}",
                        ScheduleManagerUrl = $"/Cash/Manager/Index?AccountCode={Uri.EscapeDataString(accountCode)}&Section=Assets"
                    });
                }

                if (await reader.NextResultAsync())
                {
                    var assetsByCode = assets.ToDictionary(asset => asset.AccountCode, StringComparer.OrdinalIgnoreCase);
                    while (await reader.ReadAsync())
                    {
                        var accountCode = reader.GetString(0);
                        if (!assetsByCode.TryGetValue(accountCode, out var asset))
                            continue;

                        var dueOn = DateOnly.FromDateTime(reader.GetDateTime(2));
                        asset.ScheduledWriteOffs.Add(new TaxHubScheduledAssetWriteOff
                        {
                            PaymentCode = reader.GetString(1),
                            DueOn = dueOn,
                            Reference = reader.GetString(3),
                            Amount = reader.GetDecimal(4),
                            IsDue = dueOn <= effectiveDate
                        });
                    }
                }
            }
            finally
            {
                if (shouldClose)
                    await connection.CloseAsync();
            }

            var assetCodes = assets.Select(asset => asset.AccountCode).ToList();
            var balanceSheetTotal = assetCodes.Count == 0
                ? 0m
                : await _nodeContext.Cash_BalanceSheet
                    .AsNoTracking()
                    .Where(row => row.StartOn == selectedPeriod && assetCodes.Contains(row.AssetCode))
                    .SumAsync(row => row.Balance);
            var opening = assets.Sum(asset => asset.OpeningCarryingValue);
            var increasesTotal = assets.Sum(asset => asset.Increases);
            var reductionsTotal = assets.Sum(asset => asset.Reductions);
            var closingTotal = assets.Sum(asset => asset.ClosingCarryingValue);
            var difference = closingTotal - balanceSheetTotal;
            var dueWriteOffs = assets
                .SelectMany(asset => asset.ScheduledWriteOffs)
                .Where(writeOff => writeOff.IsDue)
                .ToList();

            var canonical = new StringBuilder()
                .Append("fixed-assets/v2\n")
                .Append(accountsPeriodStart.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)).Append('|')
                .Append(effectiveDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)).Append('\n')
                .Append(opening.ToString("0.00000", CultureInfo.InvariantCulture)).Append('|')
                .Append(increasesTotal.ToString("0.00000", CultureInfo.InvariantCulture)).Append('|')
                .Append(reductionsTotal.ToString("0.00000", CultureInfo.InvariantCulture)).Append('|')
                .Append(closingTotal.ToString("0.00000", CultureInfo.InvariantCulture)).Append('|')
                .Append(balanceSheetTotal.ToString("0.00000", CultureInfo.InvariantCulture)).Append('\n');

            foreach (var asset in assets.OrderBy(asset => asset.AccountCode, StringComparer.Ordinal))
            {
                canonical.Append(asset.AccountCode).Append('|')
                    .Append(asset.AssetName).Append('|')
                    .Append(asset.OpeningCarryingValue.ToString("0.00000", CultureInfo.InvariantCulture)).Append('|')
                    .Append(asset.Increases.ToString("0.00000", CultureInfo.InvariantCulture)).Append('|')
                    .Append(asset.Reductions.ToString("0.00000", CultureInfo.InvariantCulture)).Append('|')
                    .Append(asset.ClosingCarryingValue.ToString("0.00000", CultureInfo.InvariantCulture)).Append('\n');

                foreach (var writeOff in asset.ScheduledWriteOffs
                    .OrderBy(writeOff => writeOff.DueOn)
                    .ThenBy(writeOff => writeOff.PaymentCode, StringComparer.Ordinal))
                {
                    canonical.Append(writeOff.PaymentCode).Append('|')
                        .Append(writeOff.DueOn.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)).Append('|')
                        .Append(writeOff.Amount.ToString("0.00000", CultureInfo.InvariantCulture)).Append('|')
                        .Append(writeOff.Reference).Append('\n');
                }
            }

            return new TaxHubFixedAssetEvidence
            {
                PeriodStart = DateOnly.FromDateTime(accountsPeriodStart),
                EffectiveDate = effectiveDate,
                Assets = assets,
                OpeningCarryingValue = opening,
                Increases = increasesTotal,
                Reductions = reductionsTotal,
                ClosingCarryingValue = closingTotal,
                BalanceSheetTotal = balanceSheetTotal,
                ReconciliationDifference = difference,
                IsReconciled = Math.Abs(difference) < 0.00001m,
                DueWriteOffCount = dueWriteOffs.Count,
                DueWriteOffTotal = dueWriteOffs.Sum(writeOff => writeOff.Amount),
                SnapshotToken = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical.ToString())))
            };
        }

        public async Task<TaxHubPayloadAuditSummary> GetPayloadAuditSummaryAsync()
        {
            var rows = await _nodeContext.Cash_vwTaxBizPayloadAudits
                .AsNoTracking()
                .Select(t => new
                {
                    t.Difference
                })
                .ToListAsync();

            var errorRows = rows.Count(t => t.Difference != 0m);
            var totalDifference = rows.Sum(t => t.Difference);

            return new TaxHubPayloadAuditSummary
            {
                Status = totalDifference == 0m ? "PASS" : "FAIL",
                TotalRows = rows.Count,
                ErrorRows = errorRows,
                TotalDifference = totalDifference
            };
        }

        private async Task<IReadOnlyList<TaxHubEquityReconciliationRow>> GetEquityReconciliationRowsAsync()
        {
            var rows = await _nodeContext.Cash_vwEquityReconciliationByYears
                .AsNoTracking()
                .OrderBy(t => t.YearNumber)
                .ToListAsync();

            var yearStatuses = await _nodeContext.App_tbYears
                .AsNoTracking()
                .Where(year => rows.Select(row => row.YearNumber).Contains(year.YearNumber))
                .ToDictionaryAsync(year => year.YearNumber, year => year.CashStatusCode);

            return rows
                .Select(t =>
                {
                    var calculatedClosingCapital = t.OpeningCapital
                        + t.ProfitAfterTax
                        + t.CapitalMovement
                        + t.OpeningAccountPosition;

                    var variance = t.Variance;
                    var isClosed = yearStatuses.TryGetValue(t.YearNumber, out var cashStatusCode)
                        && cashStatusCode == (short)NodeEnum.CashStatus.Closed;
                    var status = isClosed ? GetValidationStatus(variance) : "OPEN";

                    return new TaxHubEquityReconciliationRow
                    {
                        YearNumber = t.YearNumber,
                        Description = t.Description ?? string.Empty,
                        OpeningCapital = t.OpeningCapital,
                        ClosingCapital = t.ClosingCapital,
                        Profit = t.Profit,
                        BusinessTax = t.BusinessTax,
                        ProfitAfterTax = t.ProfitAfterTax,
                        TaxCarry = t.TaxCarry,
                        CapitalMovement = t.CapitalMovement,
                        OpeningSubjectPosition = t.OpeningSubjectPosition,
                        OpeningAccountPosition = t.OpeningAccountPosition,
                        OpeningLossesCarriedForward = t.OpeningLossesCarriedForward,
                        ClosingLossesCarriedForward = t.ClosingLossesCarriedForward,
                        LossesCarriedForwardDelta = t.LossesCarriedForwardDelta,
                        CapitalDelta = t.CapitalDelta,
                        Variance = variance,
                        CalculatedClosingCapital = calculatedClosingCapital,
                        Status = status
                    };
                })
                .ToList();
        }

        private async Task<TaxHubAccountsValidationSummary> GetAccountsValidationSummaryAsync()
        {
            var rows = await GetEquityReconciliationRowsAsync();
            return BuildAccountsValidationSummary(rows);
        }

        private static TaxHubAccountsValidationSummary BuildAccountsValidationSummary(IReadOnlyList<TaxHubEquityReconciliationRow> rows)
        {
            var passCount = rows.Count(t => t.Status == "PASS");
            var warnCount = rows.Count(t => t.Status == "WARN");
            var failCount = rows.Count(t => t.Status == "FAIL");
            var openCount = rows.Count(t => t.Status == "OPEN");
            var assessedCount = passCount + warnCount + failCount;

            var status = failCount > 0
                ? "FAIL"
                : warnCount > 0
                    ? "WARN"
                    : assessedCount > 0
                        ? "PASS"
                        : "PENDING";

            return new TaxHubAccountsValidationSummary
            {
                Tolerance = ValidationTolerance,
                TotalRows = rows.Count,
                AssessedCount = assessedCount,
                PassCount = passCount,
                WarnCount = warnCount,
                FailCount = failCount,
                OpenCount = openCount,
                Status = status
            };
        }

        private static string GetValidationStatus(decimal variance)
        {
            var absolute = Math.Abs(variance);

            if (absolute <= ValidationTolerance)
                return "PASS";

            if (absolute <= ValidationTolerance * 10)
                return "WARN";

            return "FAIL";
        }

        private async Task<IReadOnlyList<TaxHubBalanceSheetRow>> BuildBalanceSheetAsync(DateTime selectedPeriod, App_tbYearPeriod selectedPeriodInfo)
        {
            var balances = await _nodeContext.Cash_BalanceSheet
                .AsNoTracking()
                .Where(t => t.MonthNumber == selectedPeriodInfo.MonthNumber && t.StartOn <= selectedPeriod)
                .OrderByDescending(t => t.YearNumber)
                .ThenByDescending(t => t.CashPolarityCode)
                .ThenByDescending(t => t.LiquidityLevel)
                .ThenByDescending(t => t.EntryNumber)
                .ToListAsync();

            var currentRows = balances
                .Where(t => t.YearNumber == selectedPeriodInfo.YearNumber)
                .Select(t => new TaxHubBalanceSheetRow
                {
                    AssetCode = t.AssetCode,
                    AssetName = t.AssetName,
                    CurrentBalance = Convert.ToDecimal(t.Balance)
                })
                .ToList();

            var previousYearNumber = balances
                .Where(t => t.YearNumber < selectedPeriodInfo.YearNumber)
                .Select(t => (short?)t.YearNumber)
                .Max();

            if (previousYearNumber.HasValue)
            {
                foreach (var previous in balances.Where(t => t.YearNumber == previousYearNumber.Value))
                {
                    var existing = currentRows.FirstOrDefault(t => t.AssetCode == previous.AssetCode);

                    if (existing is not null)
                    {
                        currentRows[currentRows.IndexOf(existing)] = new TaxHubBalanceSheetRow
                        {
                            AssetCode = existing.AssetCode,
                            AssetName = existing.AssetName,
                            CurrentBalance = existing.CurrentBalance,
                            PreviousBalance = Convert.ToDecimal(previous.Balance)
                        };
                    }
                    else
                    {
                        currentRows.Add(new TaxHubBalanceSheetRow
                        {
                            AssetCode = previous.AssetCode,
                            AssetName = previous.AssetName,
                            CurrentBalance = 0m,
                            PreviousBalance = Convert.ToDecimal(previous.Balance)
                        });
                    }
                }
            }

            currentRows.Add(new TaxHubBalanceSheetRow
            {
                AssetCode = CapitalCode,
                AssetName = CapitalCode,
                CurrentBalance = currentRows.Sum(t => t.CurrentBalance),
                PreviousBalance = currentRows.Sum(t => t.PreviousBalance),
                IsCapital = true
            });

            return currentRows;
        }

        private async Task<IReadOnlyList<TaxHubProfitAndLossDetailSection>> BuildAnnualProfitAndLossDetailsAsync(short currentYearNumber, short? previousYearNumber)
        {
            var categories = await _nodeContext.Cash_FlowCategories
                .AsNoTracking()
                .Where(c => c.CashTypeCode == (int)NodeEnum.CashType.Trade)
                .OrderBy(c => c.EntryId)
                .ToListAsync();

            var cashCodes = await _nodeContext.Cash_tbCodes
                .AsNoTracking()
                .Where(c => c.IsEnabled != 0)
                .Select(c => new { c.CashCode, c.CashDescription })
                .ToDictionaryAsync(c => c.CashCode, c => c.CashDescription);

            var currentRows = await _nodeContext.Cash_FlowCategoryByYears
                .AsNoTracking()
                .Where(c => c.YearNumber == currentYearNumber)
                .ToListAsync();

            var previousRows = previousYearNumber.HasValue
                ? await _nodeContext.Cash_FlowCategoryByYears
                    .AsNoTracking()
                    .Where(c => c.YearNumber == previousYearNumber.Value)
                    .ToListAsync()
                : new List<Cash_vwFlowCategoryByYear>();

            return BuildProfitAndLossDetailSections(
                categories,
                currentRows.Select(r => (
                    r.CategoryCode,
                    r.CashCode,
                    cashCodes.TryGetValue(r.CashCode, out var description) ? description : r.CashCode,
                    r.InvoiceValue ?? 0m)),
                previousRows.Select(r => (
                    r.CategoryCode,
                    r.CashCode,
                    cashCodes.TryGetValue(r.CashCode, out var description) ? description : r.CashCode,
                    r.InvoiceValue ?? 0m)));
        }

        private async Task<IReadOnlyList<TaxHubProfitAndLossDetailSection>> BuildMonthlyProfitAndLossDetailsAsync(
            DateTime selectedPeriod,
            short currentYearNumber,
            short? previousYearNumber,
            short monthNumber)
        {
            var categories = await _nodeContext.Cash_FlowCategories
                .AsNoTracking()
                .Where(c => c.CashTypeCode == (int)NodeEnum.CashType.Trade)
                .OrderBy(c => c.EntryId)
                .ToListAsync();

            var cashCodes = await _nodeContext.Cash_tbCodes
                .AsNoTracking()
                .Where(c => c.IsEnabled != 0)
                .Select(c => new { c.CashCode, c.CashDescription })
                .ToDictionaryAsync(c => c.CashCode, c => c.CashDescription);

            var currentRows = await _nodeContext.Cash_FlowCategoryByPeriods
                .AsNoTracking()
                .Where(c => c.StartOn == selectedPeriod)
                .ToListAsync();

            List<Cash_vwFlowCategoryByPeriod> previousRows;

            if (previousYearNumber.HasValue)
            {
                var previousStartOn = await _nodeContext.App_tbYearPeriods
                    .AsNoTracking()
                    .Where(p => p.YearNumber == previousYearNumber.Value && p.MonthNumber == monthNumber)
                    .Select(p => (DateTime?)p.StartOn)
                    .SingleOrDefaultAsync();

                previousRows = previousStartOn.HasValue
                    ? await _nodeContext.Cash_FlowCategoryByPeriods
                        .AsNoTracking()
                        .Where(c => c.StartOn == previousStartOn.Value)
                        .ToListAsync()
                    : new List<Cash_vwFlowCategoryByPeriod>();
            }
            else
            {
                previousRows = new List<Cash_vwFlowCategoryByPeriod>();
            }

            return BuildProfitAndLossDetailSections(
                categories,
                currentRows.Select(r => (
                    r.CategoryCode,
                    r.CashCode,
                    cashCodes.TryGetValue(r.CashCode, out var description) ? description : r.CashCode,
                    r.InvoiceValue ?? 0m)),
                previousRows.Select(r => (
                    r.CategoryCode,
                    r.CashCode,
                    cashCodes.TryGetValue(r.CashCode, out var description) ? description : r.CashCode,
                    r.InvoiceValue ?? 0m)));
        }

        private static IReadOnlyList<TaxHubProfitAndLossDetailSection> BuildProfitAndLossDetailSections<TCategory>(
            IEnumerable<TCategory> categories,
            IEnumerable<(string CategoryCode, string CashCode, string CashDescription, decimal InvoiceValue)> currentRows,
            IEnumerable<(string CategoryCode, string CashCode, string CashDescription, decimal InvoiceValue)> previousRows)
            where TCategory : class
        {
            var previousLookup = previousRows.ToDictionary(
                r => $"{r.CategoryCode}|{r.CashCode}",
                r => r.InvoiceValue,
                StringComparer.OrdinalIgnoreCase);

            var currentGrouped = currentRows
                .GroupBy(r => r.CategoryCode, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);

            var result = new List<TaxHubProfitAndLossDetailSection>();

            foreach (var category in categories)
            {
                var categoryCode = (string)category!.GetType().GetProperty("CategoryCode")!.GetValue(category)!;
                var categoryName = (string)category.GetType().GetProperty("Category")!.GetValue(category)!;

                if (!currentGrouped.TryGetValue(categoryCode, out var detailRows) || detailRows.Count == 0)
                    continue;

                var rows = detailRows
                    .Select(row =>
                    {
                        previousLookup.TryGetValue($"{row.CategoryCode}|{row.CashCode}", out var previousValue);

                        return new TaxHubProfitAndLossDetailRow
                        {
                            CashCode = row.CashCode,
                            CashDescription = row.CashDescription,
                            CurrentValue = row.InvoiceValue,
                            PreviousValue = previousValue
                        };
                    })
                    .OrderBy(r => r.CashCode)
                    .ToList();

                result.Add(new TaxHubProfitAndLossDetailSection
                {
                    CategoryCode = categoryCode,
                    Category = categoryName,
                    Rows = rows,
                    CurrentTotal = rows.Sum(r => r.CurrentValue),
                    PreviousTotal = rows.Sum(r => r.PreviousValue)
                });
            }

            return result;
        }

        private static IReadOnlyList<TaxHubProfitAndLossRow> BuildProfitAndLossRows<T>(
            IEnumerable<T> current,
            IEnumerable<T> previous)
            where T : class
        {
            var previousMap = previous.ToDictionary(
                item => (string)item.GetType().GetProperty("CategoryCode")!.GetValue(item)!,
                item => Convert.ToDecimal(item.GetType().GetProperty("InvoiceValue")!.GetValue(item)!));

            return current
                .Select(item =>
                {
                    var categoryCode = (string)item.GetType().GetProperty("CategoryCode")!.GetValue(item)!;
                    var category = (string)item.GetType().GetProperty("Category")!.GetValue(item)!;
                    var currentValue = Convert.ToDecimal(item.GetType().GetProperty("InvoiceValue")!.GetValue(item)!);

                    previousMap.TryGetValue(categoryCode, out var previousValue);

                    return new TaxHubProfitAndLossRow
                    {
                        CategoryCode = categoryCode,
                        Category = category,
                        CurrentValue = currentValue,
                        PreviousValue = previousValue
                    };
                })
                .ToList();
        }

        private TaxHubDashboardCard BuildVatCard(
            Cash_vwTaxVatSubmission? vatTotals,
            IReadOnlyCollection<TaxHubObligationSummary> obligations,
            TaxHubProjectedTaxDue projectedDue)
        {
            var vatObligation = obligations.FirstOrDefault(o => o.TaxTypeCode == 1);

            return new TaxHubDashboardCard
            {
                Workspace = TaxHubWorkspace.Vat,
                Title = "VAT",
                Subtitle = vatTotals?.Period ?? "No VAT totals available",
                Status = vatTotals is null ? "Not available" : "Active",
                PrimaryValue = projectedDue.VatDue == 0m ? "—" : projectedDue.VatDue.ToString("C"),
                SecondaryValue = vatObligation?.NextPaymentDueOn?.ToString("dd MMM yyyy") ?? "No payment due date",
                Detail = vatObligation?.NextFilingDueOn is null
                    ? "No filing obligation available"
                    : $"Next filing due {vatObligation.NextFilingDueOn:dd MMM yyyy}"
            };
        }

        private async Task<IReadOnlyList<TaxHubCorporationTaxAnnualRow>> GetCorporationTaxAnnualCalculationsAsync(
            short? yearNumber)
        {
            var rows = new List<TaxHubCorporationTaxAnnualRow>();
            var connection = _nodeContext.Database.GetDbConnection();
            var shouldClose = connection.State != ConnectionState.Open;

            if (shouldClose)
                await connection.OpenAsync();

            try
            {
                await using var command = connection.CreateCommand();
                command.CommandText = """
                    SELECT liability.YearNumber, liability.Description, liability.PeriodStart, liability.PeriodEnd,
                           liability.AccountingResult,
                           DepreciationAddBack = COALESCE(depreciation.StatutoryAmount, 0),
                           liability.RelevantDistributions, liability.LossUsed, liability.TaxableTotalProfits,
                           AugmentedProfits, CalculationCode, TaxBeforeMarginalRelief,
                           MarginalRelief, BusinessTaxAdjustment, TaxDue,
                           IsProvisional, IsAccrualReady, IsFilingReady
                    FROM Cash.vwTaxCorpLiabilityUK liability
                    OUTER APPLY
                    (
                        SELECT projection.StatutoryAmount
                        FROM Cash.fnTaxBizCumulative
                        (
                            liability.TaxSourceCode,
                            liability.PeriodStart,
                            DATEADD(day, 1, liability.PeriodEnd)
                        ) projection
                        WHERE projection.TagCode = N'AddBacks.AccountingDepreciation'
                          AND projection.SupportStatus = N'Supported'
                    ) depreciation
                    WHERE (@YearNumber IS NULL OR liability.YearNumber = @YearNumber)
                    ORDER BY liability.PeriodStart DESC;
                    """;
                command.Parameters.Add(new SqlParameter("@YearNumber", SqlDbType.SmallInt)
                {
                    Value = yearNumber.HasValue ? yearNumber.Value : DBNull.Value
                });

                await using var reader = await command.ExecuteReaderAsync();
                while (await reader.ReadAsync())
                {
                    rows.Add(new TaxHubCorporationTaxAnnualRow
                    {
                        YearNumber = reader.GetInt16(0),
                        Description = reader.GetString(1),
                        PeriodStart = DateOnly.FromDateTime(reader.GetDateTime(2)),
                        PeriodEnd = DateOnly.FromDateTime(reader.GetDateTime(3)),
                        AccountingResult = reader.GetDecimal(4),
                        DepreciationAddBack = reader.GetDecimal(5),
                        RelevantDistributions = reader.GetDecimal(6),
                        LossUsed = reader.GetDecimal(7),
                        TaxableTotalProfits = reader.GetDecimal(8),
                        AugmentedProfits = reader.GetDecimal(9),
                        CalculationCode = reader.GetString(10),
                        TaxBeforeMarginalRelief = reader.GetDecimal(11),
                        MarginalRelief = reader.GetDecimal(12),
                        BusinessTaxAdjustment = reader.GetDecimal(13),
                        TaxDue = reader.GetDecimal(14),
                        IsProvisional = reader.GetBoolean(15),
                        IsAccrualReady = reader.GetBoolean(16),
                        IsFilingReady = reader.GetBoolean(17)
                    });
                }
            }
            finally
            {
                if (shouldClose)
                    await connection.CloseAsync();
            }

            return rows;
        }

        private async Task<IReadOnlyList<TaxHubSoleTraderTaxAnnualRow>> GetSoleTraderTaxAnnualCalculationsAsync(
            short? yearNumber)
        {
            var rows = new List<TaxHubSoleTraderTaxAnnualRow>();
            var connection = _nodeContext.Database.GetDbConnection();
            var shouldClose = connection.State != ConnectionState.Open;

            if (shouldClose)
                await connection.OpenAsync();

            try
            {
                await using var command = connection.CreateCommand();
                command.CommandText = """
                    SELECT YearNumber, Description, PeriodStart, PeriodEnd,
                           TaxableResult, LossUsed, TaxableProfitAfterRelief,
                           EffectiveTaxRate, TaxBeforeRelief, TaxReliefApplied,
                           BusinessTaxAdjustment, TaxDue
                    FROM Cash.vwTaxBizComputationByYear
                    WHERE (@YearNumber IS NULL OR YearNumber = @YearNumber)
                    ORDER BY PeriodStart DESC;
                    """;
                command.Parameters.Add(new SqlParameter("@YearNumber", SqlDbType.SmallInt)
                {
                    Value = yearNumber.HasValue ? yearNumber.Value : DBNull.Value
                });

                await using var reader = await command.ExecuteReaderAsync();
                while (await reader.ReadAsync())
                {
                    rows.Add(new TaxHubSoleTraderTaxAnnualRow
                    {
                        YearNumber = reader.GetInt16(0),
                        Description = reader.GetString(1),
                        PeriodStart = DateOnly.FromDateTime(reader.GetDateTime(2)),
                        PeriodEnd = DateOnly.FromDateTime(reader.GetDateTime(3)),
                        TaxableResult = reader.GetDecimal(4),
                        LossUsed = reader.GetDecimal(5),
                        TaxableProfitAfterRelief = reader.GetDecimal(6),
                        EffectiveTaxRate = reader.GetDecimal(7),
                        TaxBeforeRelief = reader.GetDecimal(8),
                        TaxReliefApplied = reader.GetDecimal(9),
                        BusinessTaxAdjustment = reader.GetDecimal(10),
                        TaxDue = reader.GetDecimal(11)
                    });
                }
            }
            finally
            {
                if (shouldClose)
                    await connection.CloseAsync();
            }

            return rows;
        }

        private async Task<TaxHubDashboardCard> BuildBusinessTaxCard(
            string? businessTaxPeriod,
            IReadOnlyCollection<TaxHubObligationSummary> obligations,
            TaxHubProjectedTaxDue projectedDue)
        {
            NodeSettings nodeSettings = new NodeSettings(_nodeContext);
            var bizTypeCode = await nodeSettings.BizTaxType();
            var businessTaxObligation = obligations.FirstOrDefault(o => o.TaxTypeCode == (short)bizTypeCode);

            return new TaxHubDashboardCard
            {
                Workspace = TaxHubWorkspace.BusinessTax,
                Title = "Business Tax",
                Subtitle = businessTaxPeriod ?? "No Business Tax period available",
                Status = businessTaxPeriod is null ? "Not available" : "Active",
                PrimaryValue = projectedDue.BusinessTaxDue == 0m ? "—" : projectedDue.BusinessTaxDue.ToString("C"),
                SecondaryValue = businessTaxObligation?.NextPaymentDueOn?.ToString("dd MMM yyyy") ?? "No payment due date",
                Detail = businessTaxObligation?.NextFilingDueOn is null
                    ? "No filing obligation available"
                    : $"Next filing due {businessTaxObligation.NextFilingDueOn:dd MMM yyyy}"
            };
        }

        private static TaxHubDashboardCard BuildAccountsCard(TaxHubAccountsValidationSummary summary)
        {
            var status = summary.Status switch
            {
                "FAIL" => "Fail",
                "WARN" => "Warning",
                "PASS" => "Pass",
                _ => "Pending"
            };

            var primaryValue = summary.AssessedCount == 0
                ? "—"
                : $"{summary.PassCount}/{summary.AssessedCount}";

            var secondaryValue = summary.TotalRows == 0
                ? "No validation rows"
                : $"{summary.FailCount} fail, {summary.WarnCount} warning, {summary.OpenCount} open";

            var detail = summary.TotalRows == 0
                ? "Equity bridge validation has not returned any rows."
                : $"Tolerance {summary.Tolerance:#,##0.00;(#,##0.00);-}. PASS {summary.PassCount}, WARN {summary.WarnCount}, FAIL {summary.FailCount}, OPEN {summary.OpenCount}. Open years are provisional and do not affect filing validation.";

            return new TaxHubDashboardCard
            {
                Workspace = TaxHubWorkspace.Accounts,
                Title = "Accounts Validation",
                Subtitle = "Equity bridge reconciliation",
                Status = status,
                PrimaryValue = primaryValue,
                SecondaryValue = secondaryValue,
                Detail = detail
            };
        }

        private async Task<TaxHubDueDateWindow?> GetNextDueDateAsync(short taxTypeCode, bool isAccrual)
        {
            var dueDates = new List<TaxHubDueDateWindow>();

            var connection = _nodeContext.Database.GetDbConnection();
            var shouldClose = connection.State != ConnectionState.Open;

            if (shouldClose)
                await connection.OpenAsync();

            try
            {
                await using var command = connection.CreateCommand();
                command.CommandText = @"
                    SELECT PayOn, PayFrom, PayTo
                    FROM Cash.fnTaxTypeDueDates(@TaxTypeCode, @IsAccrual)
                    ORDER BY PayOn;";

                var taxTypeParameter = command.CreateParameter();
                taxTypeParameter.ParameterName = "@TaxTypeCode";
                taxTypeParameter.DbType = DbType.Int16;
                taxTypeParameter.Value = taxTypeCode;
                command.Parameters.Add(taxTypeParameter);

                var accrualParameter = command.CreateParameter();
                accrualParameter.ParameterName = "@IsAccrual";
                accrualParameter.DbType = DbType.Boolean;
                accrualParameter.Value = isAccrual;
                command.Parameters.Add(accrualParameter);

                await using var reader = await command.ExecuteReaderAsync();
                while (await reader.ReadAsync())
                {
                    dueDates.Add(new TaxHubDueDateWindow
                    {
                        PayOn = reader.IsDBNull(0) ? DateTime.MinValue : reader.GetDateTime(0),
                        PayFrom = reader.IsDBNull(1) ? null : reader.GetDateTime(1),
                        PayTo = reader.IsDBNull(2) ? null : reader.GetDateTime(2)
                    });
                }
            }
            finally
            {
                if (shouldClose)
                    await connection.CloseAsync();
            }

            var today = _businessClock.TodayDateTime;

            return dueDates
                .Where(d => d.PayOn.Date >= today)
                .OrderBy(d => d.PayOn)
                .FirstOrDefault()
                ?? dueDates.OrderByDescending(d => d.PayOn).FirstOrDefault();
        }
    }
}
