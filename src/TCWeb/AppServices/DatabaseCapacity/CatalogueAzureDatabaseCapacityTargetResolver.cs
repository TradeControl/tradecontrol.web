using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using TradeControl.Web.Tenancy;

namespace TradeControl.Web.AppServices.DatabaseCapacity;

internal sealed record AzureDatabaseCapacityTarget(string ResourceId);

internal interface IAzureDatabaseCapacityTargetResolver
{
    Task<AzureDatabaseCapacityTarget?> ResolveAsync(CancellationToken cancellationToken = default);
}

internal sealed class CatalogueAzureDatabaseCapacityTargetResolver(
    IConfiguration configuration, IOptions<DatabaseCapacityOptions> options,
    ITenantContext tenantContext) : IAzureDatabaseCapacityTargetResolver
{
    public async Task<AzureDatabaseCapacityTarget?> ResolveAsync(
        CancellationToken cancellationToken = default)
    {
        var connectionName = options.Value.Azure.CatalogueConnectionStringName;
        var connectionString = configuration.GetConnectionString(connectionName)
            ?? throw new InvalidOperationException(
                $"Capacity catalogue connection '{connectionName}' is not configured.");
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT ProviderResourceId
            FROM Catalogue.AzureDatabaseCapacityTarget
            WHERE TenantReference = @tenant AND IsEnabled = 1;
            """;
        command.Parameters.AddWithValue("@tenant", tenantContext.RequiredTenant.TenantId);
        var resourceId = await command.ExecuteScalarAsync(cancellationToken) as string;
        return string.IsNullOrWhiteSpace(resourceId) ? null : new(resourceId);
    }
}
