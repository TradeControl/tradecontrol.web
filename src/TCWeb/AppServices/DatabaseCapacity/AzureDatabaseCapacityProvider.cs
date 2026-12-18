using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Azure.Core;
using Azure.Identity;
using Microsoft.Extensions.Options;

namespace TradeControl.Web.AppServices.DatabaseCapacity;

internal sealed class AzureDatabaseCapacityProvider(
    HttpClient client, TokenCredential credential, IOptions<DatabaseCapacityOptions> options,
    IAzureDatabaseCapacityTargetResolver targetResolver)
    : IDatabaseCapacityProvider
{
    private readonly AzureDatabaseCapacityOptions _options = options.Value.Azure;
    public bool SupportsScaling => true;

    public async Task<ProviderCapacityStatus> GetStatusAsync(CancellationToken cancellationToken = default)
    {
        var target = await targetResolver.ResolveAsync(cancellationToken);
        if (target is null)
            return new ProviderCapacityStatus(false, false, null, null, ProviderOperationState.Ready,
                DateTimeOffset.UtcNow, [], "Not managed by this deployment");
        using var document = await SendAsync(HttpMethod.Get, ResourceUri(target), null, cancellationToken);
        var root = document.RootElement;
        var profile = ParseProfile(root);
        var resourceStatus = root.TryGetProperty("properties", out var properties)
            && properties.TryGetProperty("status", out var status) ? status.GetString() : null;
        var operationState = string.Equals(resourceStatus, "Scaling", StringComparison.OrdinalIgnoreCase)
            ? ProviderOperationState.InProgress : ProviderOperationState.Ready;
        var maximumBytes = ParseMaximumBytes(root);
        return new ProviderCapacityStatus(true, true, profile, maximumBytes, operationState,
            DateTimeOffset.UtcNow, Rates(), "Managed by Azure SQL");
    }

    public async Task<string> BeginScaleAsync(DatabaseCapacityTarget target,
        CancellationToken cancellationToken = default)
    {
        var targetResource = await RequiredTargetAsync(cancellationToken);
        var azureProfile = AzureProfile(target.Profile);
        var body = JsonSerializer.Serialize(new
        {
            sku = new
            {
                name = azureProfile.Sku,
                tier = azureProfile.Tier
            },
            properties = new { maxSizeBytes = target.MaximumBytes }
        });
        using var request = await CreateRequestAsync(HttpMethod.Patch, ResourceUri(targetResource), body, cancellationToken);
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        if (response.StatusCode is not (HttpStatusCode.OK or HttpStatusCode.Accepted))
            throw new HttpRequestException("Azure rejected the database capacity operation.", null, response.StatusCode);
        if (!response.Headers.TryGetValues("Azure-AsyncOperation", out var values)) return ResourceUri(targetResource);
        var operation = values.First();
        return Uri.TryCreate(operation, UriKind.Absolute, out _)
            ? operation : $"{_options.ManagementEndpoint.TrimEnd('/')}/{operation.TrimStart('/')}";
    }

    public async Task<ProviderOperationState> PollAsync(string operationReference,
        DatabaseCapacityTarget target, CancellationToken cancellationToken = default)
    {
        var targetResource = await RequiredTargetAsync(cancellationToken);
        if (!string.Equals(operationReference, ResourceUri(targetResource), StringComparison.Ordinal))
        {
            using var operation = await SendAsync(HttpMethod.Get, operationReference, null, cancellationToken);
            if (operation.RootElement.TryGetProperty("status", out var status))
            {
                return status.GetString()?.ToUpperInvariant() switch
                {
                    "SUCCEEDED" => await VerifyTargetAsync(target, cancellationToken),
                    "FAILED" or "CANCELED" => ProviderOperationState.Failed,
                    _ => ProviderOperationState.InProgress
                };
            }
        }
        return await VerifyTargetAsync(target, cancellationToken);
    }

    private async Task<ProviderOperationState> VerifyTargetAsync(DatabaseCapacityTarget target,
        CancellationToken cancellationToken)
    {
        var status = await GetStatusAsync(cancellationToken);
        return status.CurrentProfile == target.Profile && status.MaximumBytes == target.MaximumBytes
            ? ProviderOperationState.Succeeded : ProviderOperationState.InProgress;
    }

    private async Task<JsonDocument> SendAsync(HttpMethod method, string uri, string? body,
        CancellationToken cancellationToken)
    {
        using var request = await CreateRequestAsync(method, uri, body, cancellationToken);
        using var response = await client.SendAsync(request, cancellationToken);
        response.EnsureSuccessStatusCode();
        return JsonDocument.Parse(await response.Content.ReadAsStreamAsync(cancellationToken));
    }

    private async Task<HttpRequestMessage> CreateRequestAsync(HttpMethod method, string uri, string? body,
        CancellationToken cancellationToken)
    {
        var token = await credential.GetTokenAsync(
            new TokenRequestContext(["https://management.azure.com/.default"]), cancellationToken);
        var request = new HttpRequestMessage(method, uri);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.Token);
        if (body is not null) request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        return request;
    }

    private string ResourceUri(AzureDatabaseCapacityTarget target)
    {
        var endpoint = _options.ManagementEndpoint.TrimEnd('/');
        var resource = target.ResourceId.Trim();
        if (!resource.StartsWith('/')) resource = "/" + resource;
        return $"{endpoint}{resource}?api-version={Uri.EscapeDataString(_options.ApiVersion)}";
    }

    private async Task<AzureDatabaseCapacityTarget> RequiredTargetAsync(
        CancellationToken cancellationToken) =>
        await targetResolver.ResolveAsync(cancellationToken)
        ?? throw new NotSupportedException("Database capacity is not managed by this deployment.");

    private IReadOnlyList<CapacityRate> Rates() =>
    [
        new(DatabaseCapacityProfile.Basic, _options.BasicDailyGbp, _options.RateEffectiveDate,
            Region: _options.Region, Currency: _options.Currency),
        new(DatabaseCapacityProfile.S0, _options.S0DailyGbp, _options.RateEffectiveDate,
            Region: _options.Region, Currency: _options.Currency),
        new(DatabaseCapacityProfile.S1, _options.S1DailyGbp, _options.RateEffectiveDate,
            Region: _options.Region, Currency: _options.Currency),
        new(DatabaseCapacityProfile.S2, _options.S2DailyGbp, _options.RateEffectiveDate,
            Region: _options.Region, Currency: _options.Currency)
    ];

    internal static DatabaseCapacityProfile ParseProfile(JsonElement resource)
    {
        var profile = resource.TryGetProperty("properties", out var properties)
            && properties.TryGetProperty("currentServiceObjectiveName", out var serviceObjective)
            ? serviceObjective.GetString()
            : resource.GetProperty("sku").GetProperty("name").GetString();
        return ParseProfile(profile);
    }

    internal static long ParseMaximumBytes(JsonElement resource) =>
        resource.GetProperty("properties").GetProperty("maxSizeBytes").GetInt64();

    private static DatabaseCapacityProfile ParseProfile(string? profile) => profile?.ToUpperInvariant() switch
    {
        "BASIC" => DatabaseCapacityProfile.Basic,
        "S0" => DatabaseCapacityProfile.S0,
        "S1" => DatabaseCapacityProfile.S1,
        "S2" => DatabaseCapacityProfile.S2,
        _ => throw new InvalidOperationException("The Azure SQL profile is outside the configured capacity scope.")
    };

    private static (string Sku, string Tier) AzureProfile(DatabaseCapacityProfile profile) => profile switch
    {
        DatabaseCapacityProfile.Basic => ("Basic", "Basic"),
        DatabaseCapacityProfile.S0 => ("S0", "Standard"),
        DatabaseCapacityProfile.S1 => ("S1", "Standard"),
        DatabaseCapacityProfile.S2 => ("S2", "Standard"),
        _ => throw new InvalidOperationException("The capacity profile is not supported by Azure SQL.")
    };
}
