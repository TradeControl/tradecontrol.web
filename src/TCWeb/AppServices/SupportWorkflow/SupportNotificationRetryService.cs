using System.IO;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Options;
using TradeControl.Web.Data;
using TradeControl.Web.Mail;
using TradeControl.Web.Tenancy;

namespace TradeControl.Web.AppServices.SupportWorkflow;

internal sealed record SupportNotificationClaim(
    Guid RequestId,
    byte[] RowVersion,
    string RequestType,
    string Description,
    string? LogCode,
    string? EventMessage,
    bool EventMessageTruncated,
    string? IncidentCategory,
    DateTimeOffset? IncidentAtUtc,
    DateTimeOffset? RequestedRecoveryPointUtc,
    bool? UsersStillWorking);

internal sealed class SupportNotificationRetryService(
    IConfiguration configuration,
    IOptions<SupportWorkflowOptions> options,
    ITenantContext tenantContext,
    NodeContext nodeContext,
    IFileProvider fileProvider,
    IWebHostEnvironment hostEnvironment,
    IPlatformEmailSender platformEmailSender)
{
    private readonly SupportWorkflowOptions _options = options.Value;

    public async Task<bool> RetryOnceAsync(CancellationToken cancellationToken)
    {
        var claim = await ClaimAsync(cancellationToken);
        if (claim is null) return false;

        try
        {
            var document = await GetSupportDocumentAsync();
            var support = new MailSupport(nodeContext, document, null, platformEmailSender);
            await support.SendRequest(RequiredRecipient(), Reference(claim.RequestId), Message(claim),
                "This notification was retried from durable support evidence. No restore or cutover has been authorised.");
            await CompleteAsync(claim, "Sent", null, cancellationToken);
        }
        catch (Exception)
        {
            try { await CompleteAsync(claim, "Failed", "DeliveryFailed", cancellationToken); }
            catch
            {
                // The claim remains Pending and becomes eligible after the retry delay.
            }
        }

        return true;
    }

    private async Task<SupportNotificationClaim?> ClaimAsync(CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SET XACT_ABORT ON;
            BEGIN TRANSACTION;

            DECLARE @claimed TABLE (RequestId uniqueidentifier NOT NULL);

            UPDATE TOP (1) notification WITH (UPDLOCK, READPAST, ROWLOCK)
            SET NotificationStateCode = 'Pending',
                AttemptCount = AttemptCount + 1,
                LastAttemptAtUtc = SYSUTCDATETIME(),
                SentAtUtc = NULL,
                FailureCode = NULL
            OUTPUT inserted.RequestId INTO @claimed (RequestId)
            FROM Catalogue.SupportRequestNotification notification
            JOIN Catalogue.SupportRequest request ON request.RequestId = notification.RequestId
            WHERE request.TenantReference = @tenant
              AND notification.NotificationStateCode IN ('Pending', 'Failed')
              AND notification.AttemptCount < @maximumAttempts
              AND request.RequestedAtUtc <= DATEADD(SECOND, -@retryDelaySeconds, SYSUTCDATETIME())
              AND
              (
                  (notification.NotificationStateCode = 'Failed'
                   AND notification.LastAttemptAtUtc <= DATEADD(SECOND, -@retryDelaySeconds, SYSUTCDATETIME()))
                  OR
                  (notification.NotificationStateCode = 'Pending'
                   AND
                   (
                       notification.LastAttemptAtUtc IS NULL
                       OR notification.LastAttemptAtUtc <= DATEADD(SECOND, -@claimLeaseSeconds, SYSUTCDATETIME())
                   ))
              );

            COMMIT TRANSACTION;

            SELECT request.RequestId, notification.RowVersion, request.RequestTypeCode, request.Description,
                   evidence.LogCode, evidence.EventMessage, evidence.EventMessageTruncated,
                   recovery.IncidentCategoryCode, recovery.IncidentAtUtc,
                   recovery.RequestedRecoveryPointUtc, recovery.UsersStillWorking
            FROM @claimed claimed
            JOIN Catalogue.SupportRequest request ON request.RequestId = claimed.RequestId
            JOIN Catalogue.SupportRequestNotification notification ON notification.RequestId = request.RequestId
            LEFT JOIN Catalogue.SupportRequestEventEvidence evidence ON evidence.RequestId = request.RequestId
            LEFT JOIN Catalogue.RecoveryRequest recovery ON recovery.RequestId = request.RequestId;
            """;
        Add(command, "@tenant", tenantContext.RequiredTenant.TenantId);
        Add(command, "@maximumAttempts", _options.NotificationMaximumAttempts);
        Add(command, "@retryDelaySeconds", _options.NotificationRetryDelaySeconds);
        Add(command, "@claimLeaseSeconds", _options.NotificationClaimLeaseSeconds);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return null;
        return new(
            reader.GetGuid(0),
            (byte[])reader[1],
            reader.GetString(2),
            reader.GetString(3),
            reader.IsDBNull(4) ? null : reader.GetString(4),
            reader.IsDBNull(5) ? null : reader.GetString(5),
            !reader.IsDBNull(6) && reader.GetBoolean(6),
            reader.IsDBNull(7) ? null : reader.GetString(7),
            reader.IsDBNull(8) ? null : Utc(reader.GetDateTime(8)),
            reader.IsDBNull(9) ? null : Utc(reader.GetDateTime(9)),
            reader.IsDBNull(10) ? null : reader.GetBoolean(10));
    }

    private async Task CompleteAsync(SupportNotificationClaim claim, string state, string? failure,
        CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE Catalogue.SupportRequestNotification
            SET NotificationStateCode = @state,
                SentAtUtc = CASE WHEN @state = 'Sent' THEN SYSUTCDATETIME() ELSE NULL END,
                FailureCode = @failure
            WHERE RequestId = @id
              AND RowVersion = @rowVersion;
            """;
        Add(command, "@id", claim.RequestId);
        Add(command, "@rowVersion", claim.RowVersion);
        Add(command, "@state", state);
        Add(command, "@failure", failure);
        if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
            throw new InvalidOperationException("The support notification claim is no longer owned by this worker.");
    }

    private async Task<MailDocument> GetSupportDocumentAsync()
    {
        var document = await new TemplateManager(nodeContext, fileProvider).GetSupportRequest();
        var logo = document.Images.SingleOrDefault(image =>
            string.Equals(image.Tag, "LOGO", StringComparison.OrdinalIgnoreCase));
        var emailLogoPath = Path.Combine(hostEnvironment.WebRootPath,
            "content", "email", "support_logo.png");
        if (logo != null && File.Exists(emailLogoPath)) logo.FileName = emailLogoPath;
        return document;
    }

    private static string Message(SupportNotificationClaim claim) => claim.RequestType switch
    {
        "EventLog" => $"Event Viewer support request. Log code: {claim.LogCode ?? "unavailable"}. "
            + $"Submitted note: {claim.Description}. Evidence: {claim.EventMessage ?? "unavailable"}"
            + (claim.EventMessageTruncated ? " [catalogue snapshot truncated]" : string.Empty),
        "Recovery" => $"Recovery assistance requested. Incident: {claim.IncidentAtUtc:u}; "
            + $"requested point: {claim.RequestedRecoveryPointUtc:u}; category: {claim.IncidentCategory}; "
            + $"users still working: {(claim.UsersStillWorking == true ? "yes" : "no")}. "
            + $"Impact: {claim.Description}",
        _ => $"Support request evidence: {claim.Description}"
    };

    private async Task<SqlConnection> OpenAsync(CancellationToken cancellationToken)
    {
        var connectionString = configuration.GetConnectionString(_options.CatalogueConnectionStringName)
            ?? throw new InvalidOperationException(
                $"Support catalogue connection '{_options.CatalogueConnectionStringName}' is not configured.");
        var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        return connection;
    }

    private string RequiredRecipient() => !string.IsNullOrWhiteSpace(_options.RecipientAddress)
        ? _options.RecipientAddress.Trim()
        : throw new InvalidOperationException("The platform support recipient is not configured.");

    private static DateTimeOffset Utc(DateTime value) =>
        new(DateTime.SpecifyKind(value, DateTimeKind.Utc));

    private static string Reference(Guid id) => $"SR-{id:N}".ToUpperInvariant();

    private static void Add(SqlCommand command, string name, object? value) =>
        command.Parameters.AddWithValue(name, value ?? DBNull.Value);
}
