using System.Security.Claims;

namespace TradeControl.Web.AppServices.DatabaseCapacity;

public enum DatabaseCapacityProfile : byte { Basic = 0, S0 = 1 }
public enum DatabaseCapacityRequestState : byte
{
    Queued = 0, Scaling = 1, Verifying = 2, Completed = 3,
    Failed = 4, ReconciliationRequired = 5
}
public enum DatabaseHealthState : byte { Healthy = 0, Attention = 1, Unavailable = 2 }
public enum ProviderOperationState : byte { Ready = 0, InProgress = 1, Succeeded = 2, Failed = 3, Unknown = 4 }

public sealed record DatabaseInformation(
    decimal UsedGb, decimal AllocatedGb, decimal MaximumGb, DatabaseHealthState Health,
    DateTimeOffset MeasuredAtUtc, string? AttentionReason = null)
{
    public decimal HeadroomGb => Math.Max(0, MaximumGb - UsedGb);
    public decimal HeadroomPercent => MaximumGb <= 0 ? 0 : Math.Max(0, 100 * HeadroomGb / MaximumGb);
}

public sealed record CapacityRate(
    DatabaseCapacityProfile Profile, decimal DailyGbp, DateOnly EffectiveDate,
    string Source = "Configured Azure planning snapshot")
{
    public decimal HourlyGbp => DailyGbp / 24m;
    public decimal MonthlyGbp => DailyGbp * 365.25m / 12m;
}

public sealed record ProviderCapacityStatus(
    bool IsManaged, bool SupportsScaling, DatabaseCapacityProfile? CurrentProfile,
    ProviderOperationState OperationState, DateTimeOffset ObservedAtUtc,
    IReadOnlyList<CapacityRate> Rates, string CapabilityMessage);

public sealed record CapacityRequest(
    Guid RequestId, DatabaseCapacityProfile PreviousProfile, DatabaseCapacityProfile TargetProfile,
    DatabaseCapacityRequestState State, DateTimeOffset RequestedAtUtc, DateTimeOffset UpdatedAtUtc,
    decimal SealedHourlyGbp, DateOnly RateEffectiveDate, string RateSource,
    string? FailureCode = null);

public sealed record DatabaseCapacityDashboard(
    DatabaseInformation Database, ProviderCapacityStatus Provider,
    bool BasicEligible, string BasicEligibilityReason,
    CapacityRequest? ActiveRequest, IReadOnlyList<CapacityRequest> History)
{
    public bool IsStale(DateTimeOffset now) => now - Database.MeasuredAtUtc > TimeSpan.FromMinutes(15);
}

public interface IDatabaseInformationReader
{
    Task<DatabaseInformation> ReadAsync(CancellationToken cancellationToken = default);
}

public interface IDatabaseCapacityProvider
{
    bool SupportsScaling { get; }
    Task<ProviderCapacityStatus> GetStatusAsync(CancellationToken cancellationToken = default);
    Task<string> BeginScaleAsync(DatabaseCapacityProfile target, CancellationToken cancellationToken = default);
    Task<ProviderOperationState> PollAsync(string operationReference, DatabaseCapacityProfile target,
        CancellationToken cancellationToken = default);
}

public interface IDatabaseCapacityRequestStore
{
    Task<CapacityRequest> EnqueueAsync(DatabaseCapacityProfile previous, DatabaseCapacityProfile target,
        CapacityRate rate, string requestedBy, CancellationToken cancellationToken = default);
    Task<CapacityRequest?> GetActiveAsync(CancellationToken cancellationToken = default);
    Task<IReadOnlyList<CapacityRequest>> ListAsync(int count, CancellationToken cancellationToken = default);
    Task<CapacityRequest?> TryClaimAsync(CancellationToken cancellationToken = default);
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
        CancellationToken cancellationToken = default);
}
