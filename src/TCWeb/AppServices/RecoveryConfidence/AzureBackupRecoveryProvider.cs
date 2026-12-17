using System.Net.Http.Headers;
using System.Text.Json;
using Azure.Core;
using Microsoft.Extensions.Options;
using TradeControl.Web.AppServices.DatabaseCapacity;

namespace TradeControl.Web.AppServices.BackupRecovery;

internal sealed class AzureBackupRecoveryProvider(
    HttpClient client,
    TokenCredential credential,
    IOptions<DatabaseCapacityOptions> options,
    IAzureDatabaseCapacityTargetResolver targetResolver) : IBackupRecoveryProvider
{
    private readonly AzureDatabaseCapacityOptions _options = options.Value.Azure;

    public bool SupportsEvidence => true;

    public async Task<BackupRecoveryEvidence> GetEvidenceAsync(
        CancellationToken cancellationToken = default)
    {
        var target = await targetResolver.ResolveAsync(cancellationToken);
        if (target is null)
            return Unavailable("No managed recovery target is registered for this tenant.");

        var observedAtUtc = DateTimeOffset.UtcNow;
        using var database = await GetAsync(ResourceUri(target.ResourceId), cancellationToken);
        using var policy = await GetAsync(PolicyUri(target.ResourceId), cancellationToken);

        var databaseProperties = database.RootElement.GetProperty("properties");
        var policyProperties = policy.RootElement.GetProperty("properties");
        var earliest = ReadDateTimeOffset(databaseProperties, "earliestRestoreDate");
        var retentionDays = ReadInt32(policyProperties, "retentionDays");
        var differentialHours = ReadInt32(policyProperties, "diffBackupIntervalInHours");
        var redundancy = ReadString(databaseProperties, "currentBackupStorageRedundancy")
            ?? ReadString(databaseProperties, "requestedBackupStorageRedundancy")
            ?? "Not reported";
        var geoRestoreAvailable = redundancy.Contains("Geo", StringComparison.OrdinalIgnoreCase);
        var state = earliest.HasValue && retentionDays.GetValueOrDefault() > 0
            ? BackupProtectionState.Protected
            : BackupProtectionState.Attention;

        return new BackupRecoveryEvidence(
            true,
            state,
            observedAtUtc,
            earliest,
            null,
            retentionDays,
            differentialHours,
            redundancy,
            geoRestoreAvailable,
            state == BackupProtectionState.Protected
                ? "Azure SQL reports a continuous recovery window from the stated earliest point to its latest log backup; the exact latest point is not returned by this evidence API."
                : "Azure SQL did not return a complete point-in-time recovery window.");
    }

    private async Task<JsonDocument> GetAsync(string uri, CancellationToken cancellationToken)
    {
        var token = await credential.GetTokenAsync(
            new TokenRequestContext(["https://management.azure.com/.default"]), cancellationToken);
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.Token);
        using var response = await client.SendAsync(request, cancellationToken);
        response.EnsureSuccessStatusCode();
        return JsonDocument.Parse(await response.Content.ReadAsStreamAsync(cancellationToken));
    }

    private string ResourceUri(string resourceId) =>
        $"{_options.ManagementEndpoint.TrimEnd('/')}/{resourceId.TrimStart('/')}?api-version={Uri.EscapeDataString(_options.ApiVersion)}";

    private string PolicyUri(string resourceId) =>
        $"{_options.ManagementEndpoint.TrimEnd('/')}/{resourceId.TrimStart('/')}/backupShortTermRetentionPolicies/default?api-version={Uri.EscapeDataString(_options.ApiVersion)}";

    private static DateTimeOffset? ReadDateTimeOffset(JsonElement value, string propertyName) =>
        value.TryGetProperty(propertyName, out var property)
        && property.ValueKind == JsonValueKind.String
        && DateTimeOffset.TryParse(property.GetString(), out var parsed)
            ? parsed
            : null;

    private static int? ReadInt32(JsonElement value, string propertyName) =>
        value.TryGetProperty(propertyName, out var property)
        && property.ValueKind == JsonValueKind.Number
        && property.TryGetInt32(out var parsed)
            ? parsed
            : null;

    private static string? ReadString(JsonElement value, string propertyName) =>
        value.TryGetProperty(propertyName, out var property) && property.ValueKind == JsonValueKind.String
            ? property.GetString()
            : null;

    private static BackupRecoveryEvidence Unavailable(string message) => new(
        false,
        BackupProtectionState.Unavailable,
        DateTimeOffset.UtcNow,
        null,
        null,
        null,
        null,
        "Not reported",
        false,
        message);
}
