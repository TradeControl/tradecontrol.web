using System;
using System.Collections.Generic;
using System.Data;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace TradeControl.Web.Tenancy;

internal sealed class SqlApplicantInvitationStore : IApplicantInvitationStore, IApplicantOnboardingReader
{
    private readonly CommercialInvitationDatabase _database;

    public SqlApplicantInvitationStore(string connectionString, string? environmentName, string? databaseInstanceId)
        => _database = new CommercialInvitationDatabase(connectionString, environmentName, databaseInstanceId);

    public static void Add(IServiceCollection services, IConfiguration configuration, string connection)
    {
        var store = new SqlApplicantInvitationStore(connection, configuration["CommercialControlPlane:EnvironmentName"],
            configuration["CommercialControlPlane:DatabaseInstanceId"]);
        services.AddSingleton<IApplicantInvitationStore>(store);
        services.AddSingleton<IApplicantOnboardingReader>(store);
        services.AddSingleton<IApplicantEmailVerificationConfirmer>(new SqlApplicantEmailVerificationStore(store._database));
        if (Guid.TryParse(configuration["SignupTerms:VersionReference"], out var version) && version != Guid.Empty
            && Uri.TryCreate(configuration["SignupTerms:Url"], UriKind.Absolute, out var url) && url.Scheme == Uri.UriSchemeHttps
            && string.IsNullOrEmpty(url.UserInfo))
            services.AddSingleton(new SignupTerms(version, url));
    }

    public async Task<Guid?> RedeemAsync(Guid invitationId, CancellationToken cancellationToken, ApplicantSignupSelection? selection = null,
        bool requireBusinessDetails = false) =>
        await ExecuteAsync("Commercial.RedeemInvitation", invitationId, null, cancellationToken, selection,
            requireBusinessDetails) is Guid applicantId
            ? applicantId
            : null;

    public async Task<bool> IsSessionActiveAsync(Guid applicantId, Guid invitationId, CancellationToken cancellationToken) =>
        await ExecuteAsync("Commercial.IsApplicantSessionActive", invitationId, applicantId, cancellationToken) is true;

    public async Task<IReadOnlyList<SignupJurisdiction>> ReadSignupJurisdictionsAsync(CancellationToken cancellationToken)
    {
        await using var connection = _database.CreateConnection();
        using var command = new SqlCommand("Commercial.GetSignupJurisdictions", connection) { CommandType = CommandType.StoredProcedure };
        _database.AddIdentity(command);
        await connection.OpenAsync(cancellationToken);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var jurisdictions = new List<SignupJurisdiction>();
        while (await reader.ReadAsync(cancellationToken))
            jurisdictions.Add(new SignupJurisdiction(reader.GetString(0), reader.GetString(1)));
        return jurisdictions;
    }

    public async Task<bool> SubmitBusinessDetailsAsync(Guid applicantId, Guid invitationId, ApplicantSignupSelection selection,
        SignupBusinessDetails details, Guid termsVersionReference, CancellationToken cancellationToken)
    {
        await using var connection = _database.CreateConnection();
        using var command = SessionCommand("Commercial.SubmitApplicantBusinessDetails", connection, invitationId, applicantId);
        command.Parameters.Add("@JurisdictionCode", SqlDbType.NVarChar, 10).Value = selection.JurisdictionCode;
        command.Parameters.Add("@BusinessType", SqlDbType.VarChar, 24).Value = selection.BusinessType;
        command.Parameters.Add("@Postcode", SqlDbType.NVarChar, 8).Value = selection.Postcode;
        command.Parameters.Add("@BusinessName", SqlDbType.NVarChar, 255).Value = details.BusinessName;
        command.Parameters.Add("@BusinessAddress", SqlDbType.NVarChar, 500).Value = details.BusinessAddress;
        command.Parameters.Add("@ContactName", SqlDbType.NVarChar, 100).Value = details.ContactName;
        command.Parameters.Add("@PhoneNumber", SqlDbType.NVarChar, 50).Value = details.PhoneNumber;
        command.Parameters.Add("@EmailAddress", SqlDbType.NVarChar, 255).Value = details.EmailAddress;
        command.Parameters.Add("@TermsVersionReference", SqlDbType.UniqueIdentifier).Value = termsVersionReference;
        AddOptional(command, "@MainPhoneNumber", 50, details.MainPhoneNumber);
        AddOptional(command, "@MainEmailAddress", 255, details.MainEmailAddress);
        AddOptional(command, "@CompanyNumber", 20, details.CompanyNumber);
        AddOptional(command, "@RegistryJurisdictionCode", 10, details.RegistryJurisdictionCode);
        AddOptional(command, "@VatNumber", 50, details.VatNumber);
        AddOptional(command, "@WebSite", 255, details.WebSite);
        AddOptional(command, "@BusinessDescription", 500, details.BusinessDescription);
        command.Parameters.Add("@NumberOfEmployees", SqlDbType.Int).Value = (object?)details.NumberOfEmployees ?? DBNull.Value;
        AddOptional(command, "@NameTitle", 25, details.NameTitle);
        AddOptional(command, "@NickName", 100, details.NickName);
        AddOptional(command, "@JobTitle", 100, details.JobTitle);
        AddOptional(command, "@Department", 50, details.Department);
        AddOptional(command, "@MobileNumber", 50, details.MobileNumber);
        await connection.OpenAsync(cancellationToken);
        return await command.ExecuteScalarAsync(cancellationToken) is true;
    }

    private static void AddOptional(SqlCommand command, string name, int length, string? value) =>
        command.Parameters.Add(name, SqlDbType.NVarChar, length).Value = (object?)value ?? DBNull.Value;

    public async Task<ApplicantOnboardingStatus?> ReadAsync(Guid applicantId, Guid invitationId,
        CancellationToken cancellationToken)
    {
        await using var connection = _database.CreateConnection();
        using var command = SessionCommand("Commercial.GetApplicantOnboarding", connection, invitationId, applicantId);
        await connection.OpenAsync(cancellationToken);
        await using var reader = await command.ExecuteReaderAsync(CommandBehavior.SingleRow, cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
            return null;

        var stage = (ApplicantOnboardingStage)reader.GetByte(0);
        if (!Enum.IsDefined(stage))
            throw new InvalidOperationException("The commercial store returned an unsupported applicant stage.");
        // Older commercial databases return only the application stage and terms.
        var commissioningStage = reader.FieldCount > 2 && !reader.IsDBNull(2)
            ? (ApplicantCommissioningStage?)reader.GetByte(2)
            : null;
        if (commissioningStage is { } value && !Enum.IsDefined(value))
            throw new InvalidOperationException("The commercial store returned unsupported commissioning progress.");
        return new ApplicantOnboardingStatus(stage.ToString(), reader.IsDBNull(1) ? null : reader.GetGuid(1),
            commissioningStage?.ToString(), reader.FieldCount > 3 && reader.GetBoolean(3));
    }

    private async Task<object?> ExecuteAsync(string procedure, Guid invitationId, Guid? applicantId,
        CancellationToken cancellationToken, ApplicantSignupSelection? selection = null, bool requireBusinessDetails = false)
    {
        await using var connection = _database.CreateConnection();
        using var command = SessionCommand(procedure, connection, invitationId, applicantId);
        if (selection is not null)
        {
            command.Parameters.Add("@JurisdictionCode", SqlDbType.NVarChar, 4000).Value = selection.JurisdictionCode;
            command.Parameters.Add("@BusinessType", SqlDbType.VarChar, 4000).Value = selection.BusinessType;
            command.Parameters.Add("@Postcode", SqlDbType.NVarChar, 4000).Value = selection.Postcode;
        }
        if (requireBusinessDetails)
            command.Parameters.Add("@RequireBusinessDetails", SqlDbType.Bit).Value = true;
        await connection.OpenAsync(cancellationToken);
        return await command.ExecuteScalarAsync(cancellationToken);
    }

    private SqlCommand SessionCommand(string procedure, SqlConnection connection, Guid invitationId, Guid? applicantId)
    {
        var command = new SqlCommand(procedure, connection) { CommandType = CommandType.StoredProcedure };
        _database.AddIdentity(command);
        command.Parameters.Add("@InvitationId", SqlDbType.UniqueIdentifier).Value = invitationId;
        if (applicantId is { } applicant)
            command.Parameters.Add("@ApplicantId", SqlDbType.UniqueIdentifier).Value = applicant;

        return command;
    }
}

internal sealed class CommercialInvitationDatabase
{
    private readonly string _connectionString;
    private readonly string _environmentName;
    private readonly Guid _databaseInstanceId;

    public CommercialInvitationDatabase(string connectionString, string? environmentName, string? databaseInstanceId)
    {
        var connection = new SqlConnectionStringBuilder(connectionString);
        if (string.IsNullOrWhiteSpace(connection.InitialCatalog) || !string.IsNullOrEmpty(connection.AttachDBFilename)
            || string.IsNullOrWhiteSpace(connection.DataSource)
            || environmentName is not ("local" or "integration" or "production")
            || !Guid.TryParse(databaseInstanceId, out _databaseInstanceId) || _databaseInstanceId == Guid.Empty)
        {
            throw new InvalidOperationException("Commercial invitations require a dedicated SQL database and its reviewed identity.");
        }
        _connectionString = connection.ConnectionString;
        _environmentName = environmentName;
    }

    public SqlConnection CreateConnection() => new(_connectionString);

    public void AddIdentity(SqlCommand command)
    {
        command.Parameters.Add("@EnvironmentName", SqlDbType.VarChar, 32).Value = _environmentName;
        command.Parameters.Add("@DatabaseInstanceId", SqlDbType.UniqueIdentifier).Value = _databaseInstanceId;
    }

    public async Task CheckIdentityAsync(SqlConnection connection, CancellationToken cancellationToken)
    {
        using var command = new SqlCommand("Commercial.CheckRuntimeIdentity", connection)
        {
            CommandType = CommandType.StoredProcedure
        };
        AddIdentity(command);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}
