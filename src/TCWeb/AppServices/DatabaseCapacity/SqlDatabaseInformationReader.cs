using Microsoft.EntityFrameworkCore;
using TradeControl.Web.Data;

namespace TradeControl.Web.AppServices.DatabaseCapacity;

public sealed class SqlDatabaseInformationReader(IDbContextFactory<NodeContext> contextFactory)
    : IDatabaseInformationReader
{
    public async Task<DatabaseInformation> ReadAsync(CancellationToken cancellationToken = default)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var connection = context.Database.GetDbConnection();
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT
              CAST(COALESCE(SUM(FILEPROPERTY(name, 'SpaceUsed')), 0) * 8.0 / 1024 / 1024 AS decimal(19,4)) AS UsedGb,
              CAST(COALESCE(SUM(size), 0) * 8.0 / 1024 / 1024 AS decimal(19,4)) AS AllocatedGb,
              CAST(CASE WHEN MAX(max_size) = -1 THEN CAST(DATABASEPROPERTYEX(DB_NAME(), 'MaxSizeInBytes') AS bigint) / 1073741824.0
                        ELSE MAX(max_size) * 8.0 / 1024 / 1024 END AS decimal(19,4)) AS MaximumGb,
              CAST(DATABASEPROPERTYEX(DB_NAME(), 'Status') AS nvarchar(30)) AS DatabaseStatus
            FROM sys.database_files
            WHERE type = 0;
            """;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
            throw new InvalidOperationException("Database capacity metadata was unavailable.");

        var status = reader.GetString(3);
        var healthy = string.Equals(status, "ONLINE", StringComparison.OrdinalIgnoreCase);
        return new DatabaseInformation(reader.GetDecimal(0), reader.GetDecimal(1), reader.GetDecimal(2),
            healthy ? DatabaseHealthState.Healthy : DatabaseHealthState.Attention,
            DateTimeOffset.UtcNow, healthy ? null : "The database is not online.");
    }
}
