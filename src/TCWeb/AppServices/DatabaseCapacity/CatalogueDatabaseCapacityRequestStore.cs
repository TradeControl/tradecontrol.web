using System.Data;
using System.Text;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using TradeControl.Web.Tenancy;

namespace TradeControl.Web.AppServices.DatabaseCapacity;

public sealed class CatalogueDatabaseCapacityRequestStore : IDatabaseCapacityRequestStore
{
    private readonly string _connectionString;
    private readonly ITenantContext _tenantContext;
    private readonly IDataProtector _protector;

    public CatalogueDatabaseCapacityRequestStore(IConfiguration configuration,
        IOptions<DatabaseCapacityOptions> capacityOptions, ITenantContext tenantContext,
        IDataProtectionProvider dataProtectionProvider)
    {
        var connectionName = capacityOptions.Value.Azure.CatalogueConnectionStringName;
        _connectionString = configuration.GetConnectionString(connectionName)
            ?? throw new InvalidOperationException(
                $"Capacity catalogue connection '{connectionName}' is not configured.");
        _tenantContext = tenantContext;
        _protector = dataProtectionProvider.CreateProtector(
            "TradeControl.DatabaseCapacity.ProviderOperation.v1");
    }

    public async Task<CapacityRequest> EnqueueAsync(DatabaseCapacityTarget previous,
        DatabaseCapacityTarget target, CapacityRate previousRate, CapacityRate targetRate, string requestedBy,
        CancellationToken cancellationToken = default)
    {
        if (!Guid.TryParse(requestedBy, out var requestedByObjectId))
            throw new InvalidOperationException("An opaque authenticated user identifier is required.");
        var id = Guid.NewGuid();
        var baselinePeriodId = Guid.NewGuid();
        await ExecuteAsync("""
            SET XACT_ABORT ON;
            BEGIN TRANSACTION;
            DECLARE @requestedAt datetime2(3) = SYSUTCDATETIME();
            IF NOT EXISTS (SELECT 1 FROM Catalogue.DatabaseCapacityEffectivePeriod WITH (UPDLOCK, HOLDLOCK)
                           WHERE TenantReference = @tenant AND EffectiveToUtc IS NULL)
                INSERT Catalogue.DatabaseCapacityEffectivePeriod
                  (PeriodId, TenantReference, SourceRequestId, ProfileCode, MaximumBytes,
                   EffectiveFromUtc, HourlyGbp, RateEffectiveDate, RateSource, RateRegion, RateCurrency)
                VALUES (@baselinePeriodId, @tenant, NULL, @previous, @previousMaximum,
                        @requestedAt, @previousRate, @previousDate, @previousSource,
                        @previousRegion, @previousCurrency);
            INSERT Catalogue.DatabaseCapacityRequest
              (RequestId, TenantReference, PreviousProfile, TargetProfile,
               PreviousMaximumBytes, TargetMaximumBytes, RequestState,
               RequestedByObjectId, RequestedAtUtc, UpdatedAtUtc, SealedHourlyGbp,
               RateEffectiveDate, RateSource, RateRegion, RateCurrency)
            VALUES (@id, @tenant, @previous, @target, @previousMaximum, @targetMaximum,
                    'Queued', @by, @requestedAt, @requestedAt, @rate, @date, @source, @region, @currency);
            INSERT Catalogue.DatabaseCapacityActiveRequest (TenantReference, RequestId)
            VALUES (@tenant, @id);
            INSERT Catalogue.DatabaseCapacityTransition (RequestId, TransitionNumber, RequestState)
            VALUES (@id, 0, 'Queued');
            COMMIT TRANSACTION;
            """, command =>
        {
            Add(command, "@id", id); Add(command, "@tenant", TenantReference);
            Add(command, "@baselinePeriodId", baselinePeriodId);
            Add(command, "@previous", Profile(previous.Profile)); Add(command, "@target", Profile(target.Profile));
            Add(command, "@previousMaximum", previous.MaximumBytes);
            Add(command, "@targetMaximum", target.MaximumBytes);
            Add(command, "@previousRate", previousRate.HourlyGbp);
            Add(command, "@previousDate", previousRate.EffectiveDate.ToDateTime(TimeOnly.MinValue));
            Add(command, "@previousSource", previousRate.Source); Add(command, "@previousRegion", previousRate.Region);
            Add(command, "@previousCurrency", previousRate.Currency);
            Add(command, "@by", requestedByObjectId); Add(command, "@rate", targetRate.HourlyGbp);
            Add(command, "@date", targetRate.EffectiveDate.ToDateTime(TimeOnly.MinValue));
            Add(command, "@source", targetRate.Source); Add(command, "@region", targetRate.Region);
            Add(command, "@currency", targetRate.Currency);
        }, cancellationToken);
        return (await ReadOneAsync("WHERE RequestId = @id AND TenantReference = @tenant",
            command => Add(command, "@id", id), cancellationToken))!;
    }

    public Task EnsureEffectivePeriodAsync(DatabaseCapacityTarget current, CapacityRate rate,
        DateTimeOffset observedAtUtc, CancellationToken cancellationToken = default) => ExecuteAsync("""
            SET XACT_ABORT ON;
            BEGIN TRANSACTION;
            DECLARE @open uniqueidentifier, @profile varchar(16), @maximum bigint;
            SELECT @open = PeriodId, @profile = ProfileCode, @maximum = MaximumBytes
            FROM Catalogue.DatabaseCapacityEffectivePeriod WITH (UPDLOCK, HOLDLOCK)
            WHERE TenantReference = @tenant AND EffectiveToUtc IS NULL;
            IF @open IS NULL OR @profile <> @profileCode OR @maximum <> @maximumBytes
            BEGIN
                UPDATE Catalogue.DatabaseCapacityEffectivePeriod
                SET EffectiveToUtc = @observed
                WHERE PeriodId = @open AND EffectiveToUtc IS NULL;
                INSERT Catalogue.DatabaseCapacityEffectivePeriod
                  (PeriodId, TenantReference, SourceRequestId, ProfileCode, MaximumBytes,
                   EffectiveFromUtc, HourlyGbp, RateEffectiveDate, RateSource, RateRegion, RateCurrency)
                VALUES (@periodId, @tenant, NULL, @profileCode, @maximumBytes,
                        @observed, @rate, @date, @source, @region, @currency);
            END;
            COMMIT TRANSACTION;
            """, command =>
        {
            Add(command, "@tenant", TenantReference); Add(command, "@periodId", Guid.NewGuid());
            Add(command, "@profileCode", Profile(current.Profile)); Add(command, "@maximumBytes", current.MaximumBytes);
            Add(command, "@observed", observedAtUtc.UtcDateTime); Add(command, "@rate", rate.HourlyGbp);
            Add(command, "@date", rate.EffectiveDate.ToDateTime(TimeOnly.MinValue)); Add(command, "@source", rate.Source);
            Add(command, "@region", rate.Region); Add(command, "@currency", rate.Currency);
        }, cancellationToken);

    public async Task<IReadOnlyList<CapacityEffectivePeriod>> ListEffectivePeriodsAsync(
        CancellationToken cancellationToken = default)
    {
        var values = new List<CapacityEffectivePeriod>();
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT PeriodId, SourceRequestId, ProfileCode, MaximumBytes, EffectiveFromUtc,
                   EffectiveToUtc, HourlyGbp, RateEffectiveDate, RateSource, RateRegion, RateCurrency
            FROM Catalogue.DatabaseCapacityEffectivePeriod
            WHERE TenantReference = @tenant
            ORDER BY EffectiveFromUtc DESC;
            """;
        Add(command, "@tenant", TenantReference);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) values.Add(ReadPeriod(reader));
        return values;
    }

    public Task<CapacityRequest?> GetActiveAsync(CancellationToken cancellationToken = default) =>
        ReadOneAsync("WHERE TenantReference = @tenant AND RequestState IN ('Queued','Scaling','Verifying') ORDER BY RequestedAtUtc DESC",
            null, cancellationToken);

    public async Task<IReadOnlyList<CapacityRequest>> ListAsync(int count,
        CancellationToken cancellationToken = default)
    {
        var values = new List<CapacityRequest>();
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = Select($"WHERE TenantReference = @tenant ORDER BY RequestedAtUtc DESC OFFSET 0 ROWS FETCH NEXT {Math.Clamp(count, 1, 100)} ROWS ONLY");
        Add(command, "@tenant", TenantReference);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) values.Add(Read(reader));
        return values;
    }

    public async Task<CapacityRequest?> TryClaimAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(
            IsolationLevel.ReadCommitted, cancellationToken);
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            DECLARE @claimed table (RequestId uniqueidentifier);
            UPDATE target WITH (UPDLOCK, READPAST, ROWLOCK)
              SET RequestState = 'Scaling', UpdatedAtUtc = SYSUTCDATETIME()
              OUTPUT inserted.RequestId INTO @claimed
            FROM (SELECT TOP (1) * FROM Catalogue.DatabaseCapacityRequest
                  WHERE TenantReference = @tenant AND RequestState = 'Queued'
                  ORDER BY RequestedAtUtc) target;
            INSERT Catalogue.DatabaseCapacityTransition (RequestId, TransitionNumber, RequestState)
              SELECT RequestId, 1, 'Scaling' FROM @claimed;
            SELECT RequestId FROM @claimed;
            """;
        Add(command, "@tenant", TenantReference);
        var result = await command.ExecuteScalarAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return result is Guid id
            ? await ReadOneAsync("WHERE RequestId = @id AND TenantReference = @tenant",
                c => Add(c, "@id", id), cancellationToken)
            : await ReadOneAsync("WHERE TenantReference = @tenant AND RequestState IN ('Scaling','Verifying') ORDER BY RequestedAtUtc",
                null, cancellationToken);
    }

    public Task MarkSubmittingAsync(Guid requestId, CancellationToken cancellationToken = default) =>
        ExecuteAsync("""
            UPDATE Catalogue.DatabaseCapacityRequest
            SET ProviderStartedAtUtc = COALESCE(ProviderStartedAtUtc, SYSUTCDATETIME()),
                UpdatedAtUtc = SYSUTCDATETIME()
            WHERE RequestId = @id AND TenantReference = @tenant AND RequestState = 'Scaling';
            """, command => { Add(command, "@id", requestId); Add(command, "@tenant", TenantReference); },
            cancellationToken);

    public Task ResetSubmittingAsync(Guid requestId, CancellationToken cancellationToken = default) =>
        ExecuteAsync("""
            UPDATE Catalogue.DatabaseCapacityRequest
            SET ProviderStartedAtUtc = NULL, ProviderOperationPayload = NULL,
                UpdatedAtUtc = SYSUTCDATETIME()
            WHERE RequestId = @id AND TenantReference = @tenant AND RequestState = 'Scaling';
            """, command => { Add(command, "@id", requestId); Add(command, "@tenant", TenantReference); },
            cancellationToken);

    public Task SetOperationAsync(Guid requestId, string operationReference,
        CancellationToken cancellationToken = default)
    {
        var protectedPayload = _protector.Protect(Encoding.UTF8.GetBytes(operationReference));
        return ExecuteAsync("""
            UPDATE Catalogue.DatabaseCapacityRequest
            SET ProviderOperationPayload = @payload,
                ProviderStartedAtUtc = COALESCE(ProviderStartedAtUtc, SYSUTCDATETIME()),
                UpdatedAtUtc = SYSUTCDATETIME()
            WHERE RequestId = @id AND TenantReference = @tenant AND RequestState = 'Scaling';
            """, c => { Add(c, "@id", requestId); Add(c, "@tenant", TenantReference); Add(c, "@payload", protectedPayload); },
            cancellationToken);
    }

    public async Task<string?> GetOperationAsync(Guid requestId,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT ProviderOperationPayload FROM Catalogue.DatabaseCapacityRequest
            WHERE RequestId = @id AND TenantReference = @tenant;
            """;
        Add(command, "@id", requestId); Add(command, "@tenant", TenantReference);
        var payload = await command.ExecuteScalarAsync(cancellationToken) as byte[];
        return payload is null ? null : Encoding.UTF8.GetString(_protector.Unprotect(payload));
    }

    public async Task TransitionAsync(Guid requestId, DatabaseCapacityRequestState expected,
        DatabaseCapacityRequestState next, string? failureCode = null,
        CancellationToken cancellationToken = default)
    {
        await ExecuteAsync("""
            SET XACT_ABORT ON;
            BEGIN TRANSACTION;
            DECLARE @changed table (RequestId uniqueidentifier);
            UPDATE Catalogue.DatabaseCapacityRequest
            SET RequestState = @next, UpdatedAtUtc = SYSUTCDATETIME(), FailureCode = @failure,
                CompletedAtUtc = CASE WHEN @next IN ('Completed','Failed','ReconciliationRequired')
                                      THEN SYSUTCDATETIME() ELSE CompletedAtUtc END
            OUTPUT inserted.RequestId INTO @changed
            WHERE RequestId = @id AND TenantReference = @tenant AND RequestState = @expected;
            IF NOT EXISTS (SELECT 1 FROM @changed)
            BEGIN
                ROLLBACK TRANSACTION;
                THROW 51800, 'The capacity request changed concurrently.', 1;
            END;
            INSERT Catalogue.DatabaseCapacityTransition
                (RequestId, TransitionNumber, RequestState, FailureCode)
            SELECT changed.RequestId,
                   (SELECT ISNULL(MAX(t.TransitionNumber), -1) + 1
                    FROM Catalogue.DatabaseCapacityTransition t WITH (UPDLOCK, HOLDLOCK)
                    WHERE t.RequestId = changed.RequestId),
                   @next, @failure
            FROM @changed changed;
            DELETE Catalogue.DatabaseCapacityActiveRequest
            WHERE TenantReference = @tenant AND RequestId = @id
              AND @next IN ('Completed','Failed','ReconciliationRequired');
            IF @next = 'Completed'
            BEGIN
                DECLARE @effectiveAt datetime2(3) = SYSUTCDATETIME();
                UPDATE Catalogue.DatabaseCapacityEffectivePeriod
                SET EffectiveToUtc = @effectiveAt
                WHERE TenantReference = @tenant AND EffectiveToUtc IS NULL;
                INSERT Catalogue.DatabaseCapacityEffectivePeriod
                  (PeriodId, TenantReference, SourceRequestId, ProfileCode, MaximumBytes,
                   EffectiveFromUtc, HourlyGbp, RateEffectiveDate, RateSource, RateRegion, RateCurrency)
                SELECT @periodId, TenantReference, RequestId, TargetProfile, TargetMaximumBytes,
                       @effectiveAt, SealedHourlyGbp, RateEffectiveDate, RateSource, RateRegion, RateCurrency
                FROM Catalogue.DatabaseCapacityRequest WHERE RequestId = @id;
            END;
            COMMIT TRANSACTION;
            """, c =>
        {
            Add(c, "@id", requestId); Add(c, "@tenant", TenantReference);
            Add(c, "@expected", State(expected)); Add(c, "@next", State(next));
            Add(c, "@failure", failureCode ?? (object)DBNull.Value);
            Add(c, "@periodId", Guid.NewGuid());
        }, cancellationToken);
    }

    private Guid TenantReference => _tenantContext.RequiredTenant.TenantId;

    private async Task<CapacityRequest?> ReadOneAsync(string clause, Action<SqlCommand>? parameters,
        CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = Select(clause);
        Add(command, "@tenant", TenantReference);
        parameters?.Invoke(command);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? Read(reader) : null;
    }

    private static string Select(string clause) => $"""
        SELECT RequestId, PreviousProfile, TargetProfile, PreviousMaximumBytes, TargetMaximumBytes,
               RequestState, RequestedAtUtc, UpdatedAtUtc, SealedHourlyGbp, RateEffectiveDate,
               RateSource, RateRegion, RateCurrency, FailureCode, ProviderStartedAtUtc
        FROM Catalogue.DatabaseCapacityRequest {clause};
        """;

    private static CapacityRequest Read(System.Data.Common.DbDataReader reader) => new(
        reader.GetGuid(0), ParseProfile(reader.GetString(1)), ParseProfile(reader.GetString(2)),
        reader.IsDBNull(3) ? null : reader.GetInt64(3), reader.IsDBNull(4) ? null : reader.GetInt64(4),
        ParseState(reader.GetString(5)),
        new DateTimeOffset(DateTime.SpecifyKind(reader.GetDateTime(6), DateTimeKind.Utc)),
        new DateTimeOffset(DateTime.SpecifyKind(reader.GetDateTime(7), DateTimeKind.Utc)),
        reader.GetDecimal(8), DateOnly.FromDateTime(reader.GetDateTime(9)), reader.GetString(10),
        reader.GetString(11), reader.GetString(12), reader.IsDBNull(13) ? null : reader.GetString(13),
        reader.IsDBNull(14) ? null : new DateTimeOffset(DateTime.SpecifyKind(reader.GetDateTime(14), DateTimeKind.Utc)));

    private static CapacityEffectivePeriod ReadPeriod(System.Data.Common.DbDataReader reader) => new(
        reader.GetGuid(0), reader.IsDBNull(1) ? null : reader.GetGuid(1), ParseProfile(reader.GetString(2)),
        reader.GetInt64(3), new DateTimeOffset(DateTime.SpecifyKind(reader.GetDateTime(4), DateTimeKind.Utc)),
        reader.IsDBNull(5) ? null : new DateTimeOffset(DateTime.SpecifyKind(reader.GetDateTime(5), DateTimeKind.Utc)),
        reader.GetDecimal(6), DateOnly.FromDateTime(reader.GetDateTime(7)), reader.GetString(8),
        reader.GetString(9), reader.GetString(10));

    private async Task<SqlConnection> OpenAsync(CancellationToken cancellationToken)
    {
        var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        return connection;
    }

    private async Task<int> ExecuteAsync(string sql, Action<SqlCommand> parameters,
        CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        parameters(command);
        return await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static string Profile(DatabaseCapacityProfile profile) => profile.ToString();
    private static DatabaseCapacityProfile ParseProfile(string value) => Enum.Parse<DatabaseCapacityProfile>(value);
    private static string State(DatabaseCapacityRequestState state) => state.ToString();
    private static DatabaseCapacityRequestState ParseState(string value) => Enum.Parse<DatabaseCapacityRequestState>(value);
    private static void Add(SqlCommand command, string name, object value) => command.Parameters.AddWithValue(name, value);
}
