using System.IO;
using System.Security.Claims;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Options;
using Microsoft.Data.SqlClient;
using TradeControl.Web.Authorization;
using TradeControl.Web.Data;
using TradeControl.Web.Mail;
using TradeControl.Web.Tenancy;

namespace TradeControl.Web.AppServices.SupportWorkflow;

public sealed class SupportRequestService(
    IConfiguration configuration,
    IOptions<SupportWorkflowOptions> supportOptions,
    IOptions<TenantHostingOptions> tenantOptions,
    ITenantContext tenantContext,
    NodeContext nodeContext,
    IFileProvider fileProvider,
    IWebHostEnvironment hostEnvironment,
    IPlatformEmailSender platformEmailSender) : ISupportRequestService
{
    private readonly SupportWorkflowOptions _options = supportOptions.Value;
    private readonly bool _sharedHost = tenantOptions.Value.SharedHostEnabled;

    public async Task<SupportRequestReceipt> SubmitEventAsync(ClaimsPrincipal principal,
        string logCode, string note, CancellationToken cancellationToken = default)
    {
        DemandSupportRole(principal);
        if (string.IsNullOrWhiteSpace(logCode))
            throw new ArgumentException("An Event Viewer reference is required.", nameof(logCode));
        note = Bounded(note, 2000, "Support note");
        var entry = await nodeContext.App_tbEventLogs.AsNoTracking()
            .SingleAsync(value => value.LogCode == logCode, cancellationToken);

        if (!_sharedHost)
        {
            await SendEventNotificationAsync(logCode, note);
            var localId = Guid.NewGuid();
            return new(localId, Reference(localId), "Submitted", DateTimeOffset.UtcNow, false, true);
        }

        var id = Guid.NewGuid();
        var eventMessage = entry.EventMessage ?? string.Empty;
        var eventMessageTruncated = eventMessage.Length > 4000;
        var dispatch = await DurableNotificationWorkflow.CommitThenNotifyAsync(
            token => InsertEventAsync(id, RequiredObjectId(principal), entry.LogCode,
                entry.EventTypeCode, DateTime.SpecifyKind(entry.LoggedOn, DateTimeKind.Utc),
                Snapshot(eventMessage, 4000), eventMessageTruncated, note, token),
            _ => SendEventNotificationAsync(logCode, note),
            (state, failure, token) => UpdateNotificationAsync(id, state, failure, token),
            cancellationToken);
        return new(id, Reference(id), "Submitted", dispatch.CommittedValue, true,
            dispatch.NotificationSent);
    }

    public async Task<SupportRequestReceipt> SubmitRecoveryAsync(ClaimsPrincipal principal,
        RecoverySupportRequestInput request, CancellationToken cancellationToken = default)
    {
        DemandAdministrator(principal);
        if (!_sharedHost)
            throw new NotSupportedException("Durable recovery requests require the hosted tenant catalogue.");
        if (!request.DataLossAcknowledged)
            throw new InvalidOperationException("The recovery-point data-loss acknowledgement is required.");
        if (request.RequestedRecoveryPointUtc > request.IncidentAtUtc)
            throw new InvalidOperationException("The requested recovery point must not be after the incident time.");
        if (request.IncidentAtUtc > DateTimeOffset.UtcNow.AddMinutes(5))
            throw new InvalidOperationException("The incident time cannot be in the future.");

        var impact = BoundedRequired(request.Impact, 2000, "Known impact");
        var id = Guid.NewGuid();
        var message = $"Recovery assistance requested. Incident: {request.IncidentAtUtc:u}; "
            + $"requested point: {request.RequestedRecoveryPointUtc:u}; category: {Category(request.Category)}; "
            + $"users still working: {(request.UsersStillWorking ? "yes" : "no")}. Impact: {impact}";
        var dispatch = await DurableNotificationWorkflow.CommitThenNotifyAsync(
            token => InsertRecoveryAsync(id, RequiredObjectId(principal), request, impact, token),
            _ => SendRecoveryNotificationAsync(Reference(id), message),
            (state, failure, token) => UpdateNotificationAsync(id, state, failure, token),
            cancellationToken);
        return new(id, Reference(id), "Submitted", dispatch.CommittedValue, true,
            dispatch.NotificationSent);
    }

    public async Task<IReadOnlyList<SupportRequestSummary>> ListAsync(ClaimsPrincipal principal,
        int count, CancellationToken cancellationToken = default)
    {
        DemandAdministrator(principal);
        if (!_sharedHost) return [];
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT r.RequestId, r.RequestTypeCode, r.RequestStateCode, r.Summary,
                   r.RequestedAtUtc, r.UpdatedAtUtc, n.NotificationStateCode, n.AttemptCount,
                   latest.PublicNote
            FROM Catalogue.SupportRequest r
            JOIN Catalogue.SupportRequestNotification n ON n.RequestId = r.RequestId
            OUTER APPLY
            (
                SELECT TOP (1) transition.PublicNote
                FROM Catalogue.SupportRequestTransition transition
                WHERE transition.RequestId = r.RequestId
                  AND transition.PublicNote IS NOT NULL
                ORDER BY transition.TransitionNumber DESC
            ) latest
            WHERE r.TenantReference = @tenant
            ORDER BY r.RequestedAtUtc DESC
            OFFSET 0 ROWS FETCH NEXT {Math.Clamp(count, 1, 100)} ROWS ONLY;
            """;
        Add(command, "@tenant", tenantContext.RequiredTenant.TenantId);
        var values = new List<SupportRequestSummary>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var id = reader.GetGuid(0);
            values.Add(new(id, Reference(id), reader.GetString(1), reader.GetString(2),
                reader.GetString(3),
                new DateTimeOffset(DateTime.SpecifyKind(reader.GetDateTime(4), DateTimeKind.Utc)),
                new DateTimeOffset(DateTime.SpecifyKind(reader.GetDateTime(5), DateTimeKind.Utc)),
                reader.GetString(6), reader.GetInt32(7), reader.IsDBNull(8) ? null : reader.GetString(8)));
        }
        return values;
    }

    private async Task<DateTimeOffset> InsertEventAsync(Guid id, Guid requestedBy, string logCode,
        short eventTypeCode, DateTime loggedAtUtc, string eventMessage, bool eventMessageTruncated, string note,
        CancellationToken cancellationToken)
    {
        var requestedAt = DateTimeOffset.UtcNow;
        await ExecuteAsync("""
            SET XACT_ABORT ON;
            BEGIN TRANSACTION;
            INSERT Catalogue.SupportRequest
              (RequestId, TenantReference, RequestTypeCode, RequestStateCode, RequestedByObjectId,
               Summary, Description, RequestedAtUtc, UpdatedAtUtc)
            VALUES (@id, @tenant, 'EventLog', 'Submitted', @by,
                    N'Event Viewer error', @description, @at, @at);
            INSERT Catalogue.SupportRequestEventEvidence
              (RequestId, LogCode, EventTypeCode, EventLoggedAtUtc, EventMessage, EventMessageTruncated)
            VALUES (@id, @logCode, @eventTypeCode, @loggedAt, @eventMessage, @eventMessageTruncated);
            INSERT Catalogue.SupportRequestTransition
              (RequestId, TransitionNumber, RequestStateCode)
            VALUES (@id, 0, 'Submitted');
            INSERT Catalogue.SupportRequestNotification
              (RequestId, NotificationStateCode)
            VALUES (@id, 'Pending');
            COMMIT TRANSACTION;
            """, command =>
        {
            Add(command, "@id", id); Add(command, "@tenant", tenantContext.RequiredTenant.TenantId);
            Add(command, "@by", requestedBy); Add(command, "@description", note);
            Add(command, "@at", requestedAt.UtcDateTime); Add(command, "@logCode", logCode);
            Add(command, "@eventTypeCode", eventTypeCode); Add(command, "@loggedAt", loggedAtUtc);
            Add(command, "@eventMessage", eventMessage); Add(command, "@eventMessageTruncated", eventMessageTruncated);
        }, cancellationToken);
        return requestedAt;
    }

    private async Task<DateTimeOffset> InsertRecoveryAsync(Guid id, Guid requestedBy,
        RecoverySupportRequestInput request, string impact, CancellationToken cancellationToken)
    {
        var requestedAt = DateTimeOffset.UtcNow;
        await ExecuteAsync("""
            SET XACT_ABORT ON;
            BEGIN TRANSACTION;
            INSERT Catalogue.SupportRequest
              (RequestId, TenantReference, RequestTypeCode, RequestStateCode, RequestedByObjectId,
               Summary, Description, RequestedAtUtc, UpdatedAtUtc)
            VALUES (@id, @tenant, 'Recovery', 'Submitted', @by,
                    N'Recovery assistance requested', @impact, @at, @at);
            INSERT Catalogue.RecoveryRequest
              (RequestId, IncidentCategoryCode, IncidentAtUtc, RequestedRecoveryPointUtc,
               UsersStillWorking, DataLossAcknowledged)
            VALUES (@id, @category, @incident, @point, @working, @acknowledged);
            INSERT Catalogue.SupportRequestTransition
              (RequestId, TransitionNumber, RequestStateCode)
            VALUES (@id, 0, 'Submitted');
            INSERT Catalogue.SupportRequestNotification
              (RequestId, NotificationStateCode)
            VALUES (@id, 'Pending');
            COMMIT TRANSACTION;
            """, command =>
        {
            Add(command, "@id", id); Add(command, "@tenant", tenantContext.RequiredTenant.TenantId);
            Add(command, "@by", requestedBy); Add(command, "@impact", impact);
            Add(command, "@at", requestedAt.UtcDateTime); Add(command, "@category", Category(request.Category));
            Add(command, "@incident", request.IncidentAtUtc.UtcDateTime);
            Add(command, "@point", request.RequestedRecoveryPointUtc.UtcDateTime);
            Add(command, "@working", request.UsersStillWorking); Add(command, "@acknowledged", true);
        }, cancellationToken);
        return requestedAt;
    }

    private async Task SendEventNotificationAsync(string logCode, string note)
    {
        var document = await GetSupportDocumentAsync();
        var support = new MailSupport(nodeContext, document, logCode, platformEmailSender);
        await support.Send(RequiredRecipient(), note);
    }

    private async Task SendRecoveryNotificationAsync(string reference, string message)
    {
        var document = await GetSupportDocumentAsync();
        var support = new MailSupport(nodeContext, document, null, platformEmailSender);
        await support.SendRequest(RequiredRecipient(), reference, message,
            "This is a durable recovery assistance request. Do not restore or cut over without operator validation and approval.");
    }

    private async Task<MailDocument> GetSupportDocumentAsync()
    {
        var document = await new TemplateManager(nodeContext, fileProvider).GetSupportRequest();
        var logo = document.Images.SingleOrDefault(image =>
            string.Equals(image.Tag, "LOGO", StringComparison.OrdinalIgnoreCase));
        var emailLogoPath = Path.Combine(hostEnvironment.WebRootPath,
            "content", "email", "support_logo.png");
        if (logo != null && File.Exists(emailLogoPath))
            logo.FileName = emailLogoPath;
        return document;
    }

    private Task UpdateNotificationAsync(Guid id, string state, string? failureCode,
        CancellationToken cancellationToken) => ExecuteAsync("""
            UPDATE Catalogue.SupportRequestNotification
            SET NotificationStateCode = @state,
                AttemptCount = AttemptCount + 1,
                LastAttemptAtUtc = SYSUTCDATETIME(),
                SentAtUtc = CASE WHEN @state = 'Sent' THEN SYSUTCDATETIME() ELSE NULL END,
                FailureCode = @failure
            WHERE RequestId = @id;
            """, command =>
        {
            Add(command, "@id", id); Add(command, "@state", state); Add(command, "@failure", failureCode);
        }, cancellationToken);

    private async Task ExecuteAsync(string sql, Action<SqlCommand> bind,
        CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        bind(command);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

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

    private static Guid RequiredObjectId(ClaimsPrincipal principal)
    {
        var value = principal.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        return Guid.TryParse(value, out var id)
            ? id
            : throw new InvalidOperationException("An opaque authenticated user identifier is required.");
    }

    private static void DemandSupportRole(ClaimsPrincipal principal)
    {
        if (!principal.IsInRole(Constants.AdministratorsRole) && !principal.IsInRole(Constants.ManagersRole))
            throw new UnauthorizedAccessException("A manager or administrator role is required.");
    }

    private static void DemandAdministrator(ClaimsPrincipal principal)
    {
        if (!principal.IsInRole(Constants.AdministratorsRole))
            throw new UnauthorizedAccessException("An administrator role is required.");
    }

    private static string BoundedRequired(string? value, int maximum, string label)
    {
        var bounded = Bounded(value, maximum, label);
        return string.IsNullOrWhiteSpace(bounded)
            ? throw new InvalidOperationException($"{label} is required.")
            : bounded;
    }

    private static string Bounded(string? value, int maximum, string label)
    {
        var bounded = value?.Trim() ?? string.Empty;
        if (bounded.Length > maximum)
            throw new InvalidOperationException($"{label} cannot exceed {maximum} characters.");
        return bounded;
    }

    private static string Snapshot(string value, int maximum) =>
        value.Length <= maximum ? value : value[..maximum];

    private static string Category(RecoveryIncidentCategory value) => value switch
    {
        RecoveryIncidentCategory.AccidentalDeletion => "AccidentalDeletion",
        RecoveryIncidentCategory.DestructiveImport => "DestructiveImport",
        RecoveryIncidentCategory.SyntheticDataGeneration => "SyntheticDataGeneration",
        RecoveryIncidentCategory.SuspectedCorruption => "SuspectedCorruption",
        RecoveryIncidentCategory.Other => "Other",
        _ => throw new ArgumentOutOfRangeException(nameof(value))
    };

    private static string Reference(Guid id) => $"SR-{id:N}".ToUpperInvariant();

    private static void Add(SqlCommand command, string name, object? value) =>
        command.Parameters.AddWithValue(name, value ?? DBNull.Value);
}
