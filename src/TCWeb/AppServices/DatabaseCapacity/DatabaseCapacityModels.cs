using System.Security.Claims;

namespace TradeControl.Web.AppServices.DatabaseCapacity;

public enum DatabaseCapacityProfile : byte { Basic = 0, S0 = 1, S1 = 2, S2 = 3 }
public enum DatabaseCapacityRequestState : byte
{
    Queued = 0, Scaling = 1, Verifying = 2, Completed = 3,
    Failed = 4, ReconciliationRequired = 5
}
public enum DatabaseHealthState : byte { Healthy = 0, Attention = 1, Unavailable = 2 }
public enum ProviderOperationState : byte { Ready = 0, InProgress = 1, Succeeded = 2, Failed = 3, Unknown = 4 }

public static class DatabaseCapacityLimits
{
    public const long BytesPerGb = 1024L * 1024 * 1024;
    public const long BasicMaximumBytes = 2L * BytesPerGb;
    public const int StandardMinimumGb = 2;
    public const int StandardMaximumGb = 250;
    public static readonly IReadOnlyList<int> StandardMaximumSizeOptionsGb =
        [2, 5, 10, 20, 30, 40, 50, 100, 150, 200, 250];

    public static decimal ToGb(long bytes) => bytes / (decimal)BytesPerGb;
    public static long ToBytes(int gigabytes) => gigabytes * BytesPerGb;
}

public sealed record DatabaseCapacityProfileDefinition(
    DatabaseCapacityProfile Profile, IReadOnlyList<int> MaximumSizeOptionsGb)
{
    public bool HasFixedMaximum => MaximumSizeOptionsGb.Count == 1;
}

public static class DatabaseCapacityProfiles
{
    public static readonly IReadOnlyList<DatabaseCapacityProfileDefinition> All =
    [
        new(DatabaseCapacityProfile.Basic, [2]),
        new(DatabaseCapacityProfile.S0, DatabaseCapacityLimits.StandardMaximumSizeOptionsGb),
        new(DatabaseCapacityProfile.S1, DatabaseCapacityLimits.StandardMaximumSizeOptionsGb),
        new(DatabaseCapacityProfile.S2, DatabaseCapacityLimits.StandardMaximumSizeOptionsGb)
    ];

    public static DatabaseCapacityProfileDefinition Get(DatabaseCapacityProfile profile) =>
        All.Single(definition => definition.Profile == profile);
}

public sealed record DatabaseCapacityTarget(DatabaseCapacityProfile Profile, long MaximumBytes)
{
    public decimal MaximumGb => DatabaseCapacityLimits.ToGb(MaximumBytes);
}

public sealed record DatabaseInformation(
    decimal UsedGb, decimal AllocatedGb, decimal MaximumGb, DatabaseHealthState Health,
    DateTimeOffset MeasuredAtUtc, string? AttentionReason = null)
{
    public decimal HeadroomGb => Math.Max(0, MaximumGb - UsedGb);
    public decimal HeadroomPercent => MaximumGb <= 0 ? 0 : Math.Max(0, 100 * HeadroomGb / MaximumGb);
}

public sealed record CapacityRate(
    DatabaseCapacityProfile Profile, decimal DailyGbp, DateOnly EffectiveDate,
    string Source = "Configured Azure planning snapshot", string Region = "UK South",
    string Currency = "GBP")
{
    public decimal HourlyGbp => DailyGbp / 24m;
    public decimal MonthlyGbp => DailyGbp * 365.25m / 12m;
}

public sealed record ProviderCapacityStatus(
    bool IsManaged, bool SupportsScaling, DatabaseCapacityProfile? CurrentProfile,
    long? MaximumBytes, ProviderOperationState OperationState, DateTimeOffset ObservedAtUtc,
    IReadOnlyList<CapacityRate> Rates, string CapabilityMessage);

public sealed record CapacityRequest(
    Guid RequestId, DatabaseCapacityProfile PreviousProfile, DatabaseCapacityProfile TargetProfile,
    long? PreviousMaximumBytes, long? TargetMaximumBytes,
    DatabaseCapacityRequestState State, DateTimeOffset RequestedAtUtc, DateTimeOffset UpdatedAtUtc,
    decimal SealedHourlyGbp, DateOnly RateEffectiveDate, string RateSource,
    string RateRegion = "UK South", string RateCurrency = "GBP", string? FailureCode = null,
    DateTimeOffset? ProviderStartedAtUtc = null);

public sealed record CapacityEffectivePeriod(
    Guid PeriodId, Guid? SourceRequestId, DatabaseCapacityProfile Profile, long MaximumBytes,
    DateTimeOffset EffectiveFromUtc, DateTimeOffset? EffectiveToUtc, decimal HourlyGbp,
    DateOnly RateEffectiveDate, string RateSource, string RateRegion, string RateCurrency)
{
    public decimal HoursAt(DateTimeOffset asOfUtc) =>
        Math.Max(0m, (decimal)((EffectiveToUtc ?? asOfUtc) - EffectiveFromUtc).TotalHours);
    public decimal ShadowCostAt(DateTimeOffset asOfUtc) => HoursAt(asOfUtc) * HourlyGbp;
}

public sealed record CapacityShadowLedger(
    DateTimeOffset? TrackedFromUtc, DateTimeOffset AsOfUtc, decimal ProfileHours,
    decimal ShadowCostGbp, IReadOnlyList<CapacityEffectivePeriod> Periods)
{
    public static CapacityShadowLedger From(IReadOnlyList<CapacityEffectivePeriod> periods,
        DateTimeOffset asOfUtc)
    {
        var merged = MergeAdjacent(periods);
        return new(merged.Count == 0 ? null : merged.Min(x => x.EffectiveFromUtc),
            asOfUtc, merged.Sum(x => x.HoursAt(asOfUtc)),
            merged.Sum(x => x.ShadowCostAt(asOfUtc)), merged);
    }

    private static IReadOnlyList<CapacityEffectivePeriod> MergeAdjacent(
        IReadOnlyList<CapacityEffectivePeriod> periods)
    {
        var ordered = periods.OrderBy(period => period.EffectiveFromUtc).ToArray();
        if (ordered.Length < 2) return ordered.OrderByDescending(x => x.EffectiveFromUtc).ToArray();

        var merged = new List<CapacityEffectivePeriod>(ordered.Length) { ordered[0] };
        foreach (var current in ordered.Skip(1))
        {
            var previous = merged[^1];
            if (previous.EffectiveToUtc == current.EffectiveFromUtc
                && previous.Profile == current.Profile
                && previous.MaximumBytes == current.MaximumBytes
                && previous.HourlyGbp == current.HourlyGbp
                && previous.RateEffectiveDate == current.RateEffectiveDate
                && previous.RateSource == current.RateSource
                && previous.RateRegion == current.RateRegion
                && previous.RateCurrency == current.RateCurrency)
            {
                merged[^1] = current with
                {
                    SourceRequestId = current.SourceRequestId ?? previous.SourceRequestId,
                    EffectiveFromUtc = previous.EffectiveFromUtc
                };
            }
            else
            {
                merged.Add(current);
            }
        }
        merged.Reverse();
        return merged;
    }
}

public sealed record DatabaseCapacityDashboard(
    DatabaseInformation Database, ProviderCapacityStatus Provider,
    bool BasicEligible, string BasicEligibilityReason,
    CapacityRequest? ActiveRequest, IReadOnlyList<CapacityRequest> History,
    CapacityShadowLedger ShadowLedger, bool ChangesEnabled = false,
    string? ChangesDisabledReason = null, bool IsFallback = false)
{
    public bool IsStale(DateTimeOffset now) => IsFallback
        || now - Database.MeasuredAtUtc > TimeSpan.FromMinutes(15);
}

public interface IDatabaseInformationReader
{
    Task<DatabaseInformation> ReadAsync(CancellationToken cancellationToken = default);
}

public interface IDatabaseCapacityProvider
{
    bool SupportsScaling { get; }
    Task<ProviderCapacityStatus> GetStatusAsync(CancellationToken cancellationToken = default);
    Task<string> BeginScaleAsync(DatabaseCapacityTarget target, CancellationToken cancellationToken = default);
    Task<ProviderOperationState> PollAsync(string operationReference, DatabaseCapacityTarget target,
        CancellationToken cancellationToken = default);
}

public interface IDatabaseCapacityRequestStore
{
    Task<CapacityRequest> EnqueueAsync(DatabaseCapacityTarget previous, DatabaseCapacityTarget target,
        CapacityRate previousRate, CapacityRate targetRate, string requestedBy,
        CancellationToken cancellationToken = default);
    Task EnsureEffectivePeriodAsync(DatabaseCapacityTarget current, CapacityRate rate,
        DateTimeOffset observedAtUtc, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<CapacityEffectivePeriod>> ListEffectivePeriodsAsync(
        CancellationToken cancellationToken = default);
    Task<CapacityRequest?> GetActiveAsync(CancellationToken cancellationToken = default);
    Task<IReadOnlyList<CapacityRequest>> ListAsync(int count, CancellationToken cancellationToken = default);
    Task<CapacityRequest?> TryClaimAsync(CancellationToken cancellationToken = default);
    Task MarkSubmittingAsync(Guid requestId, CancellationToken cancellationToken = default);
    Task ResetSubmittingAsync(Guid requestId, CancellationToken cancellationToken = default);
    Task SetOperationAsync(Guid requestId, string operationReference, CancellationToken cancellationToken = default);
    Task<string?> GetOperationAsync(Guid requestId, CancellationToken cancellationToken = default);
    Task TransitionAsync(Guid requestId, DatabaseCapacityRequestState expected,
        DatabaseCapacityRequestState next, string? failureCode = null,
        CancellationToken cancellationToken = default);
}

public interface IDatabaseCapacityService
{
    Task<DatabaseCapacityDashboard> GetDashboardAsync(ClaimsPrincipal principal,
        CancellationToken cancellationToken = default);
    Task<CapacityRequest> RequestAsync(ClaimsPrincipal principal, DatabaseCapacityProfile target,
        int? maximumGb = null,
        CancellationToken cancellationToken = default);
}
