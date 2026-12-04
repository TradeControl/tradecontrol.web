using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using TradeControl.Tax.UK.Adapters.TradeControl.Data;
using TradeControl.Tax.UK.Adapters.TradeControl.Readers;
using TradeControl.Tax.UK.Application.DataProvision;
using TradeControl.Web.Data;
using TradeControl.Web.Pages.Tax.Hub.Models;
using TradeControl.Web.Tenancy;

namespace TradeControl.Web.AppServices.TaxHub.CompaniesHouse;

public interface ICompaniesHouseReadinessService
{
    Task<TaxHubCompaniesHouseReadiness> AssessAsync(short yearNumber, DateTime selectedPeriodStart,
        CancellationToken cancellationToken = default);
    Task<TaxHubCompaniesHouseReadiness> AssessAsync(short yearNumber, DateTime selectedPeriodStart,
        decimal? equityVariance, CancellationToken cancellationToken = default);
}

public sealed class CompaniesHouseReadinessService(NodeContext nodeContext)
    : ICompaniesHouseReadinessService
{
    private const decimal EquityBridgeTolerance = 0.10m;
    internal const string CompanyIncorporationDateSettingCode = "COMPANY-INCORPORATION-DATE";

    public async Task<TaxHubCompaniesHouseReadiness> AssessAsync(short yearNumber,
        DateTime selectedPeriodStart, CancellationToken cancellationToken = default)
    {
        var equityVariance = await nodeContext.Cash_vwEquityReconciliationByYears.AsNoTracking()
            .Where(item => item.YearNumber == yearNumber)
            .Select(item => (decimal?)item.Variance)
            .SingleOrDefaultAsync(cancellationToken);

        return await AssessAsync(yearNumber, selectedPeriodStart, equityVariance, cancellationToken);
    }

    public async Task<TaxHubCompaniesHouseReadiness> AssessAsync(short yearNumber,
        DateTime selectedPeriodStart, decimal? equityVariance,
        CancellationToken cancellationToken = default)
    {
        var periods = await nodeContext.App_tbYearPeriods
            .AsNoTracking()
            .Where(period => period.YearNumber == yearNumber)
            .OrderBy(period => period.StartOn)
            .Select(period => new { period.MonthNumber, period.StartOn, period.CashStatusCode })
            .ToListAsync(cancellationToken);
        var year = await nodeContext.App_tbYears.AsNoTracking()
            .Where(item => item.YearNumber == yearNumber)
            .Select(item => new { item.CashStatusCode })
            .SingleOrDefaultAsync(cancellationToken);

        if (periods.Count == 0 || year is null)
            return Unavailable("CH-PERIOD-NOT-FOUND", "The selected accounting year could not be verified.");

        var (firstPeriod, lastPeriod, periodEndDateTime) = ResolvePeriodBounds(
            periods.Select(period => period.StartOn));
        var periodEnd = DateOnly.FromDateTime(periodEndDateTime);
        var isSelectedYearEnd = selectedPeriodStart.Date == lastPeriod;
        var isClosed = year.CashStatusCode == 2;
        var areAllPeriodsClosed = AreAllPeriodsClosed(
            periods.Select(period => period.CashStatusCode));
        StatutoryContextSnapshot context;
        try
        {
            var connectionString = nodeContext.Database.GetConnectionString();
            if (string.IsNullOrWhiteSpace(connectionString))
                return Unavailable("CH-SOURCE-CONNECTION-MISSING",
                    "The statutory accounting source is not configured.");
            var contextAsOfDate = periodEnd;
            context = await new TcStatutoryContextReader(new ConnectionFactory(), connectionString)
                .ReadAsync(contextAsOfDate, cancellationToken);
        }
        catch
        {
            return Unavailable("CH-STATUTORY-CONTEXT-UNAVAILABLE",
                "The statutory company context could not be verified.");
        }

        var findings = new List<TaxHubCompaniesHouseReadinessFinding>();
        void Block(string code, string message) => findings.Add(new() { IsBlocking = true, Code = code, Message = message });

        if (!isSelectedYearEnd)
            Block("CH-YEAR-END-REQUIRED", "Select the final period of the accounting year for a Companies House filing review.");
        if (!isClosed)
            Block("CH-YEAR-NOT-CLOSED", "The selected accounting year is not closed.");
        if (!areAllPeriodsClosed)
            Block("CH-PERIODS-NOT-CLOSED",
                "Close every period in the selected accounting year using Period End before preparing the accounts.");
        if (context.Identity.BusinessTaxTypeCode != 0)
            Block("CH-COMPANY-REQUIRED", "Companies House accounts are available only for a company node.");
        if (string.IsNullOrWhiteSpace(context.Identity.CompanyNumber))
            Block("CH-COMPANY-NUMBER-MISSING", "The company number is missing from the statutory company identity.");

        var profile = context.Profiles.FirstOrDefault(item =>
            item.ReportingTypeCode == "STATUTORY-ACCOUNTS"
            && item.AuthorityCode == "COMPANIES-HOUSE");
        if (profile is null)
            Block("CH-PROFILE-MISSING", "The Companies House statutory-accounts reporting profile is missing.");
        else if (!profile.IsReviewed)
            Block("CH-PROFILE-UNREVIEWED", "The Companies House statutory-accounts reporting profile has not been reviewed.");

        var accountsPeriodStart = DateOnly.FromDateTime(firstPeriod);
        var isFirstAccountsPeriod = false;
        if (profile is not null)
        {
            var incorporationSetting = context.Settings.FirstOrDefault(item =>
                item.ProfileCode == profile.ProfileCode
                && item.SettingCode == CompanyIncorporationDateSettingCode);
            if (incorporationSetting is null)
                Block("CH-INCORPORATION-DATE-MISSING",
                    "Enter the company incorporation date in the Companies House reporting profile.");
            else if (!TryParseCompanyIncorporationDate(incorporationSetting.DisplayValue,
                         out var incorporationDate))
                Block("CH-INCORPORATION-DATE-INVALID",
                    "The company incorporation date in the Companies House reporting profile is invalid.");
            else
            {
                try
                {
                    var resolved = ResolveAccountsPeriod(accountsPeriodStart, periodEnd,
                        incorporationDate);
                    accountsPeriodStart = resolved.PeriodStart;
                    isFirstAccountsPeriod = resolved.IsFirstAccountsPeriod;
                }
                catch (ArgumentOutOfRangeException)
                {
                    Block("CH-INCORPORATION-DATE-AFTER-PERIOD",
                        "The company incorporation date is after the selected accounting period.");
                }
            }
        }

        foreach (var finding in VerifyCompaniesHouseContext(context, profile?.ProfileCode))
            Block($"CH-{finding.Code}", finding.Message);

        if (!equityVariance.HasValue)
            Block("CH-EQUITY-BRIDGE-MISSING", "The selected year has no Equity Bridge evidence.");
        else if (Math.Abs(equityVariance.Value) > EquityBridgeTolerance)
            Block("CH-EQUITY-BRIDGE-FAILED", "The selected year's Equity Bridge exceeds the accepted tolerance.");

        var isEligible = findings.All(item => !item.IsBlocking);
        var accountsDefaults = context.Identity.BusinessTaxTypeCode == 0
            ? CompanyAccountsDraftDefaults.Create(context)
            : null;
        return new()
        {
            IsEligible = isEligible,
            Status = isEligible ? "Ready to prepare document" : "Not ready",
            CompanyNumberDisplay = MaskCompanyNumber(NormalizeCompanyNumber(context.Identity.CompanyNumber)),
            PeriodDisplay = $"{accountsPeriodStart:dd MMM yyyy} – {periodEndDateTime:dd MMM yyyy}",
            AccountsSequence = isFirstAccountsPeriod ? "First accounts" : "Subsequent accounts with comparatives",
            EquityBridgeStatus = equityVariance.HasValue
                ? $"{(Math.Abs(equityVariance.Value) <= EquityBridgeTolerance ? "Pass" : "Fail")} · variance {equityVariance.Value:0.00}"
                : "Missing",
            IsYearClosed = isClosed && areAllPeriodsClosed,
            IsExactDocumentPrepared = false,
            ExternalRequestMade = false,
            FilingInputs = new()
            {
                PeriodStart = accountsPeriodStart,
                PeriodEnd = periodEnd,
                IsFirstAccountsPeriod = isFirstAccountsPeriod,
                PrincipalActivity = accountsDefaults?.PrincipalActivity.Value ?? string.Empty,
                AccountingPolicies = accountsDefaults?.AccountingPolicies.Value ?? string.Empty,
                AverageEmployees = accountsDefaults?.AverageEmployees.Value ?? 0,
            },
            Findings = findings
        };
    }

    private static TaxHubCompaniesHouseReadiness Unavailable(string code, string message) => new()
    {
        Status = "Unavailable",
        Findings = [new() { IsBlocking = true, Code = code, Message = message }],
        IsExactDocumentPrepared = false,
        ExternalRequestMade = false
    };

    internal static string MaskCompanyNumber(string? value)
    {
        var normalized = value?.Trim() ?? string.Empty;
        if (normalized.Length <= 4)
            return normalized;
        return $"{new string('•', normalized.Length - 4)}{normalized[^4..]}";
    }

    internal static bool AreAllPeriodsClosed(IEnumerable<short> statuses)
    {
        var values = statuses.ToArray();
        return values.Length > 0
            && values.All(value => value >= (short)NodeEnum.CashStatus.Closed);
    }

    internal static string NormalizeCompanyNumber(string? value)
    {
        var normalized = value?.Trim().Replace(" ", string.Empty, StringComparison.Ordinal)
            .ToUpperInvariant() ?? string.Empty;
        return normalized.Length is > 0 and < 8 && normalized.All(char.IsAsciiDigit)
            ? normalized.PadLeft(8, '0')
            : normalized;
    }

    internal static IReadOnlyList<DataProvisionFinding> VerifyCompaniesHouseContext(
        StatutoryContextSnapshot context, string? companiesHouseProfileCode)
    {
        var findings = new List<DataProvisionFinding>();
        var identity = context.Identity;

        Required(identity.SubjectName, "LEGAL-NAME-MISSING", "The reporting name is missing.");
        Required(identity.RegistryJurisdictionCode, "REGISTRY-JURISDICTION-MISSING",
            "The registry jurisdiction is missing.");
        Required(identity.CurrencyCode, "CURRENCY-MISSING", "The reporting currency is missing.");
        Required(identity.StatutoryAddress, "STATUTORY-ADDRESS-MISSING", "The statutory address is missing.");

        if (identity.Versions.Count == 0
            || identity.Versions.Any(version => string.IsNullOrWhiteSpace(version.RowVersion)))
            findings.Add(new("IDENTITY-PROVENANCE-MISSING", "Identity source provenance is incomplete."));

        foreach (var registration in context.Registrations.Where(item => item.IsSensitive))
            if (!registration.DisplayValue.Contains('*'))
                findings.Add(new("SENSITIVE-IDENTIFIER-UNMASKED",
                    $"{registration.SchemeCode} is not masked."));

        if (!string.IsNullOrWhiteSpace(companiesHouseProfileCode))
        {
            foreach (var setting in context.Settings.Where(item =>
                         item.ProfileCode == companiesHouseProfileCode))
            {
                if (!setting.IsReviewed)
                    findings.Add(new("SETTING-UNREVIEWED",
                        "A Companies House reporting setting has not been reviewed."));
                if (setting.IsSensitive && !setting.DisplayValue.Contains('*'))
                    findings.Add(new("SENSITIVE-SETTING-UNMASKED",
                        $"{setting.SettingCode} is not masked."));
            }
        }

        return findings;

        void Required(string? value, string code, string message)
        {
            if (string.IsNullOrWhiteSpace(value)) findings.Add(new(code, message));
        }
    }

    internal static (DateTime PeriodStart, DateTime LastPeriodStart, DateTime PeriodEnd)
        ResolvePeriodBounds(IEnumerable<DateTime> periodStarts)
    {
        var ordered = periodStarts.Select(value => value.Date).OrderBy(value => value).ToArray();
        if (ordered.Length == 0)
            throw new ArgumentException("At least one accounting period is required.", nameof(periodStarts));
        var last = ordered[^1];
        return (ordered[0], last,
            new DateTime(last.Year, last.Month, DateTime.DaysInMonth(last.Year, last.Month)));
    }

    internal static bool TryParseCompanyIncorporationDate(string? value, out DateOnly date) =>
        DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture,
            DateTimeStyles.None, out date);

    internal static (DateOnly PeriodStart, bool IsFirstAccountsPeriod) ResolveAccountsPeriod(
        DateOnly financialYearStart, DateOnly periodEnd, DateOnly incorporationDate)
    {
        if (financialYearStart > periodEnd)
            throw new ArgumentOutOfRangeException(nameof(financialYearStart));
        if (incorporationDate > periodEnd)
            throw new ArgumentOutOfRangeException(nameof(incorporationDate));

        var earliestPermittedFirstAccountsStart = periodEnd.AddDays(1).AddMonths(-18);
        return incorporationDate >= earliestPermittedFirstAccountsStart
            ? (incorporationDate, true)
            : (financialYearStart, false);
    }
}
