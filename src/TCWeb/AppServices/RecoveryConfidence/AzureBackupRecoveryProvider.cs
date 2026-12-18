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
    IOptions<BackupRecoveryOptions> recoveryOptions,
    IAzureDatabaseCapacityTargetResolver targetResolver) : IBackupRecoveryProvider
{
    private readonly AzureDatabaseCapacityOptions _options = options.Value.Azure;
    private readonly BackupRecoveryOptions _recoveryOptions = recoveryOptions.Value;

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
        using var longTermPolicy = await TryGetAsync(LongTermPolicyUri(target.ResourceId), cancellationToken);

        var databaseProperties = database.RootElement.GetProperty("properties");
        var policyProperties = policy.RootElement.GetProperty("properties");
        var location = ReadString(database.RootElement, "location");
        using var longTermBackups = location is null
            ? null
            : await TryGetAsync(LongTermBackupsUri(target.ResourceId, location), cancellationToken);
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
        var longTermPolicyProperties = longTermPolicy?.RootElement.TryGetProperty("properties", out var properties) == true
            ? properties
            : (JsonElement?)null;
        var longTermRestorePoints = ReadLongTermRestorePoints(longTermBackups);
        var longTermEvidenceAvailable = longTermPolicy is not null && longTermBackups is not null;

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
            longTermEvidenceAvailable,
            LongTermPolicyText(longTermPolicyProperties),
            longTermPolicyProperties.HasValue
                ? ReadString(longTermPolicyProperties.Value, "timeBasedImmutability") ?? "Not reported"
                : "Not reported",
            longTermRestorePoints,
            new RecoveryServiceEvidence(
                _recoveryOptions.RecoveryPointObjectiveMinutes,
                _recoveryOptions.RecoveryTimeObjectiveMinutes,
                _recoveryOptions.LastSuccessfulExerciseAtUtc,
                _recoveryOptions.LastSuccessfulExerciseDurationMinutes,
                _recoveryOptions.LastSuccessfulExercisePointAgeMinutes,
                _recoveryOptions.NextExerciseDueAtUtc),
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

    private async Task<JsonDocument?> TryGetAsync(string uri, CancellationToken cancellationToken)
    {
        var token = await credential.GetTokenAsync(
            new TokenRequestContext(["https://management.azure.com/.default"]), cancellationToken);
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.Token);
        using var response = await client.SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode)
            return null;

        return JsonDocument.Parse(await response.Content.ReadAsStreamAsync(cancellationToken));
    }

    private string ResourceUri(string resourceId) =>
        $"{_options.ManagementEndpoint.TrimEnd('/')}/{resourceId.TrimStart('/')}?api-version={Uri.EscapeDataString(_options.ApiVersion)}";

    private string PolicyUri(string resourceId) =>
        $"{_options.ManagementEndpoint.TrimEnd('/')}/{resourceId.TrimStart('/')}/backupShortTermRetentionPolicies/default?api-version={Uri.EscapeDataString(_options.ApiVersion)}";

    private string LongTermPolicyUri(string resourceId) =>
        $"{_options.ManagementEndpoint.TrimEnd('/')}/{resourceId.TrimStart('/')}/backupLongTermRetentionPolicies/default?api-version={Uri.EscapeDataString(_options.ApiVersion)}";

    private string LongTermBackupsUri(string resourceId, string location)
    {
        var subscriptionId = ResourceSegment(resourceId, "subscriptions");
        var serverName = ResourceSegment(resourceId, "servers");
        var databaseName = ResourceSegment(resourceId, "databases");
        return $"{_options.ManagementEndpoint.TrimEnd('/')}/subscriptions/{Uri.EscapeDataString(subscriptionId)}/providers/Microsoft.Sql/locations/{Uri.EscapeDataString(location)}/longTermRetentionServers/{Uri.EscapeDataString(serverName)}/longTermRetentionDatabases/{Uri.EscapeDataString(databaseName)}/longTermRetentionBackups?api-version={Uri.EscapeDataString(_options.ApiVersion)}";
    }

    private static string ResourceSegment(string resourceId, string segmentName)
    {
        var segments = resourceId.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var index = Array.FindIndex(segments, value => value.Equals(segmentName, StringComparison.OrdinalIgnoreCase));
        if (index < 0 || index + 1 >= segments.Length)
            throw new InvalidOperationException($"Azure SQL resource identifier does not contain {segmentName}.");
        return segments[index + 1];
    }

    private static IReadOnlyList<DateTimeOffset> ReadLongTermRestorePoints(JsonDocument? document)
    {
        if (document is null
            || !document.RootElement.TryGetProperty("value", out var values)
            || values.ValueKind != JsonValueKind.Array)
            return [];

        return values.EnumerateArray()
            .Select(value => value.TryGetProperty("properties", out var itemProperties)
                ? ReadDateTimeOffset(itemProperties, "backupTime")
                : null)
            .Where(value => value.HasValue)
            .Select(value => value!.Value)
            .OrderByDescending(value => value)
            .ToArray();
    }

    private static string LongTermPolicyText(JsonElement? properties)
    {
        if (!properties.HasValue)
            return "Not reported";

        var configured = new List<string>();
        AddRetention(configured, "Weekly", ReadString(properties.Value, "weeklyRetention"));
        AddRetention(configured, "Monthly", ReadString(properties.Value, "monthlyRetention"));
        AddRetention(configured, "Yearly", ReadString(properties.Value, "yearlyRetention"));
        return configured.Count == 0 ? "Not configured" : string.Join("; ", configured);
    }

    private static void AddRetention(List<string> configured, string cadence, string? duration)
    {
        if (string.IsNullOrWhiteSpace(duration) || duration.Equals("PT0S", StringComparison.OrdinalIgnoreCase))
            return;
        configured.Add($"{cadence}: {FriendlyDuration(duration)}");
    }

    private static string FriendlyDuration(string duration)
    {
        if (duration.Length > 2
            && duration[0] == 'P'
            && int.TryParse(duration.AsSpan(1, duration.Length - 2), out var amount))
        {
            var unit = duration[^1] switch
            {
                'W' => "week",
                'M' => "month",
                'Y' => "year",
                'D' => "day",
                _ => null
            };
            if (unit is not null)
                return $"{amount} {unit}{(amount == 1 ? string.Empty : "s")}";
        }
        return duration;
    }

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
        false,
        "Not reported",
        "Not reported",
        [],
        new RecoveryServiceEvidence(null, null, null, null, null, null),
        message);
}
