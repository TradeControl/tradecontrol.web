using System;
using System.Data;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using TradeControl.Web.Tenancy;

namespace TradeControl.Web.AppServices.TaxHub.CompaniesHouse;

public sealed record TenantFilingLockStatus(bool IsLocked, string? FilingIntentReference,
    DateTimeOffset? UnlockExpiresAtUtc);

public interface ITenantFilingLockService
{
    Task<TenantFilingLockStatus> GetStatusAsync(CancellationToken cancellationToken = default);
    Task ClaimAsync(string filingIntentReference, CancellationToken cancellationToken = default);
}

internal sealed class CatalogueTenantFilingLockService : ITenantFilingLockService
{
    private readonly ITenantContext _tenantContext;
    private readonly string _connectionString;

    public CatalogueTenantFilingLockService(ITenantContext tenantContext,
        IOptions<TenantHostingOptions> tenancyOptions, IConfiguration configuration)
    {
        _tenantContext = tenantContext;
        var connectionName = tenancyOptions.Value.CatalogueConnectionStringName;
        _connectionString = configuration.GetConnectionString(connectionName)
            ?? throw new InvalidOperationException(
                $"Catalogue connection '{connectionName}' is not configured.");
    }

    public async Task<TenantFilingLockStatus> GetStatusAsync(
        CancellationToken cancellationToken = default)
    {
        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT EffectiveIsFilingLocked, FilingIntentReference, UnlockExpiresAtUtc
            FROM Catalogue.TenantFilingPolicy
            WHERE TenantReference = @tenant;
            """;
        command.Parameters.Add(new SqlParameter("@tenant", SqlDbType.UniqueIdentifier)
            { Value = _tenantContext.RequiredTenant.TenantId });
        await using var reader = await command.ExecuteReaderAsync(CommandBehavior.SingleRow,
            cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
            return new(true, null, null);

        return new(reader.GetBoolean(0),
            reader.IsDBNull(1) ? null : reader.GetString(1),
            reader.IsDBNull(2)
                ? null
                : new DateTimeOffset(DateTime.SpecifyKind(reader.GetDateTime(2), DateTimeKind.Utc)));
    }

    public async Task ClaimAsync(string filingIntentReference,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(filingIntentReference) || filingIntentReference.Length > 100)
            throw new ArgumentException("A valid filing intent reference is required.",
                nameof(filingIntentReference));

        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText =
            "EXEC Catalogue.proc_TenantFilingLockClaim @TenantReference, @FilingIntentReference;";
        command.Parameters.Add(new SqlParameter("@TenantReference", SqlDbType.UniqueIdentifier)
            { Value = _tenantContext.RequiredTenant.TenantId });
        command.Parameters.Add(new SqlParameter("@FilingIntentReference", SqlDbType.VarChar, 100)
            { Value = filingIntentReference.Trim() });
        var claimed = Convert.ToBoolean(await command.ExecuteScalarAsync(cancellationToken));
        if (!claimed)
            throw new InvalidOperationException(
                "Statutory filing is locked for this tenant or the temporary unlock does not match this filing intent.");
    }
}
