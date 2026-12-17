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
    string NotificationState);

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
}
