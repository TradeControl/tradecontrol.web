using System;
using System.Collections.Generic;
using System.Data;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Threading;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace TradeControl.Web.Tenancy;

public sealed record CatalogueTenantRecord(
    Guid TenantReference,
    string HostName,
    string SqlServerFqdn,
    string DatabaseName,
    Guid DatabaseInstanceId,
    string BusinessTimeZoneId,
    bool VatSubmissionEnabled,
    string ActualSchemaVersion);

public interface ICatalogueTenantSource
{
    IReadOnlyList<CatalogueTenantRecord> LoadActive();
}

public sealed class SqlCatalogueTenantSource : ICatalogueTenantSource
{
    private readonly TenantHostingOptions _options;
    private readonly string _connectionString;
    private readonly ILogger<SqlCatalogueTenantSource> _logger;

    public SqlCatalogueTenantSource(IOptions<TenantHostingOptions> options, IConfiguration configuration,
        ILogger<SqlCatalogueTenantSource> logger)
    {
        _options = options.Value;
        _logger = logger;
        _connectionString = configuration.GetConnectionString(_options.CatalogueConnectionStringName)
            ?? throw new InvalidOperationException(
                $"Catalogue connection '{_options.CatalogueConnectionStringName}' is not configured.");
    }

    public IReadOnlyList<CatalogueTenantRecord> LoadActive()
        => CatalogueRetryPolicy.Execute(LoadActiveOnce, IsTransientCatalogueFailure,
            delay => Thread.Sleep(delay), (exception, attempt, delay) =>
            {
                SqlConnection.ClearAllPools();
                _logger.LogWarning(exception,
                    "Transient tenant-catalogue connection failure on attempt {Attempt}; retrying in {DelaySeconds} seconds.",
                    attempt, delay.TotalSeconds);
            });

    private IReadOnlyList<CatalogueTenantRecord> LoadActiveOnce()
    {
        using var connection = new SqlConnection(_connectionString);
        connection.Open();

        ValidateCatalogueIdentity(connection);

        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT TenantReference, HostName, SqlServerFqdn, DatabaseName,
                   DatabaseInstanceId, BusinessTimeZoneId, VatSubmissionEnabled,
                   ActualSchemaVersion
            FROM Catalogue.ActiveTenant
            ORDER BY HostName;
            """;

        var records = new List<CatalogueTenantRecord>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            records.Add(new CatalogueTenantRecord(
                reader.GetGuid(0), reader.GetString(1), reader.GetString(2), reader.GetString(3),
                reader.GetGuid(4), reader.GetString(5), reader.GetBoolean(6), reader.GetString(7)));
        }

        return records;
    }

    private static bool IsTransientCatalogueFailure(Exception exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (current is IOException or SocketException or TimeoutException)
                return true;

            if (current is SqlException sqlException && sqlException.Errors
                    .Cast<SqlError>()
                    .Any(error => TransientSqlErrorNumbers.Contains(error.Number)))
                return true;
        }

        return false;
    }

    private static readonly HashSet<int> TransientSqlErrorNumbers =
    [
        -2, 20, 53, 64, 233, 1205, 4060, 40143, 40197, 40501, 40613,
        40918, 49918, 49919, 49920, 10053, 10054, 10060, 11001
    ];

    private void ValidateCatalogueIdentity(SqlConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT DatabasePurpose, EnvironmentName, SchemaVersion
            FROM Catalogue.RuntimeIdentity;
            """;
        using var reader = command.ExecuteReader(CommandBehavior.SingleRow);
        if (!reader.Read())
            throw new InvalidOperationException("The tenant catalogue has no database identity.");

        var purpose = reader.GetString(0);
        var environment = reader.GetString(1);
        var schemaVersion = reader.GetInt32(2);
        if (!string.Equals(purpose, "TenantCatalogue", StringComparison.Ordinal)
            || !string.Equals(environment, Required(_options.CatalogueEnvironmentName),
                StringComparison.Ordinal)
            || schemaVersion != _options.CatalogueSchemaVersion)
        {
            throw new InvalidOperationException(
                "The tenant catalogue identity or schema does not match the hosted environment.");
        }
    }

    private static string Required(string? value) => string.IsNullOrWhiteSpace(value)
        ? throw new InvalidOperationException("A catalogue environment name is required.")
        : value.Trim();
}

internal static class CatalogueRetryPolicy
{
    private static readonly TimeSpan[] Delays =
    [
        TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2),
        TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(8)
    ];

    internal static T Execute<T>(Func<T> action, Func<Exception, bool> isTransient,
        Action<TimeSpan> delay, Action<Exception, int, TimeSpan>? onRetry = null)
    {
        ArgumentNullException.ThrowIfNull(action);
        ArgumentNullException.ThrowIfNull(isTransient);
        ArgumentNullException.ThrowIfNull(delay);

        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return action();
            }
            catch (Exception exception) when (attempt <= Delays.Length && isTransient(exception))
            {
                var retryDelay = Delays[attempt - 1];
                onRetry?.Invoke(exception, attempt, retryDelay);
                delay(retryDelay);
            }
        }
    }
}

public sealed class CatalogueTenantDirectory : ITenantDirectory
{
    private readonly IReadOnlyDictionary<string, TenantDescriptor> _byHost;
    private readonly Dictionary<string, TenantDescriptor> _registrationHosts = new(StringComparer.Ordinal);
    private readonly IReadOnlyList<TenantDescriptor> _tenants;

    public CatalogueTenantDirectory(ICatalogueTenantSource source,
        IOptions<TenantHostingOptions> options, IConfiguration configuration)
    {
        var settings = options.Value;
        if (!settings.SharedHostEnabled)
            throw new InvalidOperationException("Catalogue tenant resolution requires shared-host mode.");

        var template = configuration.GetConnectionString(settings.TenantConnectionStringTemplateName)
            ?? throw new InvalidOperationException(
                $"Tenant connection template '{settings.TenantConnectionStringTemplateName}' is not configured.");
        var supportedVersions = settings.SupportedTenantSchemaVersions
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(value => value.Trim())
            .ToHashSet(StringComparer.Ordinal);
        if (supportedVersions.Count == 0)
            throw new InvalidOperationException("Hosted mode requires an explicit supported tenant-schema set.");

        var descriptors = source.LoadActive().Select(record =>
        {
            if (!supportedVersions.Contains(record.ActualSchemaVersion))
                throw new InvalidOperationException(
                    $"An active tenant has unsupported schema version '{record.ActualSchemaVersion}'.");

            var canonicalHost = CanonicalHost(record.HostName);
            var (timeZoneId, timeZone) = RequiredBusinessTimeZone(record.BusinessTimeZoneId);
            var connectionString = BuildTenantConnectionString(template,
                record.SqlServerFqdn, record.DatabaseName);
            return new TenantDescriptor(record.TenantReference, canonicalHost,
                $"catalogue:{record.DatabaseName}", connectionString,
                timeZoneId, timeZone, record.VatSubmissionEnabled);
        }).ToArray();

        if (descriptors.Length == 0)
            throw new InvalidOperationException("The hosted catalogue contains no active tenants.");

        _byHost = descriptors.ToDictionary(item => item.CanonicalHost,
            StringComparer.OrdinalIgnoreCase);
        _tenants = Array.AsReadOnly(descriptors);
        if (settings.CatalogueEnvironmentName == "integration"
            && configuration["WEBSITE_SITE_NAME"] == "tc-int-ewgodpsc3r6m4-web")
        {
            foreach (var window in settings.SandboxRegistrationWindows)
            {
                var host = window.DatabaseName switch
                {
                    "tc-business11" => "business11.tradecontrol.co.uk",
                    "tc-business12" => "business12.tradecontrol.co.uk",
                    _ => throw new InvalidOperationException("Sandbox registration is restricted to B11 and B12.")
                };
                if (window.TenantReference == Guid.Empty || !System.Net.IPAddress.TryParse(window.ClientIp, out _)
                    || string.IsNullOrWhiteSpace(window.Email) || window.ExpiresAtUtc > DateTimeOffset.UtcNow.AddHours(4))
                    throw new InvalidOperationException("Invalid sandbox registration window.");
                var connection = BuildTenantConnectionString(template,
                    "tc-int-ewgodpsc3r6m4-uksouth-sql.database.windows.net", window.DatabaseName);
                _registrationHosts.Add(host, new TenantDescriptor(window.TenantReference, host,
                    $"registration:{window.DatabaseName}", connection, "Europe/London",
                    TimeZoneInfo.FindSystemTimeZoneById("Europe/London"), vatSubmissionEnabled: false)
                    { RegistrationWindow = window });
            }
        }
    }

    public TenantDescriptor? ResolveHost(string host)
    {
        if (string.IsNullOrWhiteSpace(host))
            return null;
        try
        {
            var canonicalHost = CanonicalHost(host);
            return _byHost.GetValueOrDefault(canonicalHost) ?? _registrationHosts.GetValueOrDefault(canonicalHost);
        }
        catch (InvalidOperationException) { return null; }
    }

    public IReadOnlyList<TenantDescriptor> ListEnabled() => _tenants;

    private static string BuildTenantConnectionString(string template, string server, string database)
    {
        var builder = new SqlConnectionStringBuilder(template)
        {
            DataSource = Required(server, "The catalogue supplied an empty SQL server."),
            InitialCatalog = Required(database, "The catalogue supplied an empty database name."),
            Encrypt = true,
            TrustServerCertificate = false
        };
        return builder.ConnectionString;
    }

    private static string CanonicalHost(string? host)
    {
        var value = Required(host, "The catalogue supplied an empty tenant host.").TrimEnd('.');
        if (value.Contains(':') || value.Contains('/') || value.Length > 253)
            throw new InvalidOperationException("A catalogue tenant host is not a canonical DNS name.");
        try { return new IdnMapping().GetAscii(value).ToLowerInvariant(); }
        catch (ArgumentException exception)
        {
            throw new InvalidOperationException("A catalogue tenant host is invalid.", exception);
        }
    }

    private static (string Id, TimeZoneInfo Zone) RequiredBusinessTimeZone(string? value)
    {
        var id = Required(value, "Each active catalogue tenant requires an IANA business time zone.");
        if (!TimeZoneInfo.TryConvertIanaIdToWindowsId(id, out _))
            throw new InvalidOperationException(
                $"Business time zone '{id}' is not a supported IANA identifier.");
        try { return (id, TimeZoneInfo.FindSystemTimeZoneById(id)); }
        catch (Exception exception) when (exception is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            throw new InvalidOperationException($"Business time zone '{id}' is unavailable.", exception);
        }
    }

    private static string Required(string? value, string message) => string.IsNullOrWhiteSpace(value)
        ? throw new InvalidOperationException(message)
        : value.Trim();
}
