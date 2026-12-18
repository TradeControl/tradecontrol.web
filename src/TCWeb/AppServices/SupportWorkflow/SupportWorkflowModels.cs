using System.Security.Claims;

namespace TradeControl.Web.AppServices.SupportWorkflow;

public enum RecoveryIncidentCategory : byte
{
    AccidentalDeletion = 0,
    DestructiveImport = 1,
    SyntheticDataGeneration = 2,
    SuspectedCorruption = 3,
    Other = 4
}

public sealed record RecoverySupportRequestInput(
    RecoveryIncidentCategory Category,
    DateTimeOffset IncidentAtUtc,
    DateTimeOffset RequestedRecoveryPointUtc,
    string Impact,
    bool UsersStillWorking,
    bool DataLossAcknowledged);

public sealed record SupportRequestReceipt(
    Guid RequestId,
    string Reference,
    string State,
    DateTimeOffset RequestedAtUtc,
    bool IsDurable,
    bool NotificationSent);

public sealed record SupportRequestSummary(
    Guid RequestId,
    string Reference,
    string RequestType,
    string State,
    string Summary,
    DateTimeOffset RequestedAtUtc,
    DateTimeOffset UpdatedAtUtc,
    string NotificationState,
    int NotificationAttemptCount,
    string? LatestPublicNote);

public interface ISupportRequestService
{
    Task<SupportRequestReceipt> SubmitEventAsync(ClaimsPrincipal principal, string logCode,
        string note, CancellationToken cancellationToken = default);
    Task<SupportRequestReceipt> SubmitRecoveryAsync(ClaimsPrincipal principal,
        RecoverySupportRequestInput request, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<SupportRequestSummary>> ListAsync(ClaimsPrincipal principal, int count,
        CancellationToken cancellationToken = default);
}

public sealed class SupportWorkflowOptions
{
    public const string SectionName = "SupportWorkflow";
    public string CatalogueConnectionStringName { get; set; } = "TenantCatalogue";
    public string RecipientAddress { get; set; } = string.Empty;
    public bool NotificationRetryEnabled { get; set; }
    public int NotificationMaximumAttempts { get; set; } = 3;
    public int NotificationRetryDelaySeconds { get; set; } = 60;
    public int NotificationClaimLeaseSeconds { get; set; } = 300;
    public int NotificationWorkerPollSeconds { get; set; } = 30;
}
