using System;
using System.Data;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;

namespace TradeControl.Web.Tenancy;

internal sealed record InvitationIssueReceipt(Guid InvitationId, Guid ApplicantId, DateTimeOffset ExpiresAtUtc,
    bool Superseded, bool Redeemed);
internal sealed record ProviderBindingReceipt(Guid CustomerReference, Guid AgreementReference);

internal interface IInvitationOperatorStore
{
    Task<InvitationIssueReceipt> IssueAsync(InvitationIssueRequest request, Guid operatorId, CancellationToken cancellationToken);
    Task RecordDeliveryAsync(InvitationDeliveryRequest request, Guid operatorId, CancellationToken cancellationToken);
    Task RevokeAsync(Guid applicantId, Guid operatorId, CancellationToken cancellationToken);
    Task AdvanceOnboardingAsync(ApplicantAdvanceRequest request, ApplicantOnboardingStage stage, Guid operatorId,
        CancellationToken cancellationToken);
    Task<ApplicantSignupSelection?> ReadApprovedSignupSelectionAsync(Guid applicantId, CancellationToken cancellationToken);
    Task<ProviderBindingReceipt> BindProviderAsync(ProviderBindingRequest request, Guid providerTenantId,
        ProviderAgreementKeys keys, Guid operatorId, CancellationToken cancellationToken);
    Task RecordCommissioningProgressAsync(CommissioningProgressRequest request, Guid providerTenantId,
        ProviderCommissioningProgress progress, Guid operatorId, CancellationToken cancellationToken);
}

internal sealed class SqlInvitationOperatorStore(CommercialInvitationDatabase database) : IInvitationOperatorStore
{
    public async Task<ApplicantSignupSelection?> ReadApprovedSignupSelectionAsync(Guid applicantId, CancellationToken cancellationToken)
    {
        await using var connection = database.CreateConnection();
        await connection.OpenAsync(cancellationToken);
        await database.CheckIdentityAsync(connection, cancellationToken);
        using var command = new SqlCommand("Commercial.GetApprovedSignupSelection", connection)
        {
            CommandType = CommandType.StoredProcedure
        };
        command.Parameters.Add(Reference("@ApplicantId", applicantId));
        await using var reader = await command.ExecuteReaderAsync(CommandBehavior.SingleRow, cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? new(reader.GetString(0), reader.GetString(1), reader.GetString(2),
                reader.FieldCount > 3 && !reader.IsDBNull(3) ? reader.GetString(3) : null)
            : null;
    }

    public async Task<InvitationIssueReceipt> IssueAsync(InvitationIssueRequest request, Guid operatorId,
        CancellationToken cancellationToken)
    {
        await using var connection = database.CreateConnection();
        await connection.OpenAsync(cancellationToken);
        await database.CheckIdentityAsync(connection, cancellationToken);
        using var command = new SqlCommand("Commercial.IssueInvitation", connection) { CommandType = CommandType.StoredProcedure };
        command.Parameters.Add("@InvitationId", SqlDbType.UniqueIdentifier).Value = request.InvitationId;
        command.Parameters.Add("@ApplicantId", SqlDbType.UniqueIdentifier).Value = request.ApplicantId;
        command.Parameters.Add("@ContactEvidenceReference", SqlDbType.UniqueIdentifier).Value = request.ContactEvidenceReference;
        command.Parameters.Add("@IssuedBy", SqlDbType.UniqueIdentifier).Value = operatorId;
        command.Parameters.Add("@LifetimeMinutes", SqlDbType.Int).Value = request.LifetimeMinutes;
        command.Parameters.Add("@SupersedesInvitationId", SqlDbType.UniqueIdentifier).Value =
            (object?)request.SupersedesInvitationId ?? DBNull.Value;
        command.Parameters.Add("@ReissueReason", SqlDbType.NVarChar, 160).Value = (object?)request.ReissueReason ?? DBNull.Value;

        await using var reader = await command.ExecuteReaderAsync(CommandBehavior.SingleRow, cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
            throw new InvalidOperationException("The commercial store did not return an invitation receipt.");
        return new InvitationIssueReceipt(reader.GetGuid(0), reader.GetGuid(1),
            new DateTimeOffset(reader.GetDateTime(2), TimeSpan.Zero), !reader.IsDBNull(3), !reader.IsDBNull(4));
    }

    public Task RecordDeliveryAsync(InvitationDeliveryRequest request, Guid operatorId, CancellationToken cancellationToken) =>
        ExecuteAsync("Commercial.RecordInvitationDelivery", cancellationToken,
            Reference("@InvitationId", request.InvitationId), Reference("@DeliveryEvidenceReference", request.DeliveryEvidenceReference),
            Reference("@RecordedBy", operatorId));

    public Task RevokeAsync(Guid applicantId, Guid operatorId, CancellationToken cancellationToken) =>
        ExecuteAsync("Commercial.RevokeApplicant", cancellationToken,
            Reference("@ApplicantId", applicantId), Reference("@RevokedBy", operatorId));

    public Task AdvanceOnboardingAsync(ApplicantAdvanceRequest request, ApplicantOnboardingStage stage, Guid operatorId,
        CancellationToken cancellationToken) =>
        ExecuteAsync("Commercial.AdvanceApplicantOnboarding", cancellationToken,
            Reference("@OperationId", request.OperationId),
            Reference("@ApplicantId", request.ApplicantId),
            new SqlParameter("@Stage", SqlDbType.TinyInt) { Value = (byte)stage },
            Reference("@EvidenceReference", request.EvidenceReference),
            new SqlParameter("@TermsVersionReference", SqlDbType.UniqueIdentifier)
            {
                Value = (object?)request.TermsVersionReference ?? DBNull.Value
            },
            Reference("@RecordedBy", operatorId));

    public async Task<ProviderBindingReceipt> BindProviderAsync(ProviderBindingRequest request, Guid providerTenantId,
        ProviderAgreementKeys keys, Guid operatorId, CancellationToken cancellationToken)
    {
        await using var connection = database.CreateConnection();
        await connection.OpenAsync(cancellationToken);
        await database.CheckIdentityAsync(connection, cancellationToken);
        using var command = new SqlCommand("Commercial.BindApprovedApplicant", connection) { CommandType = CommandType.StoredProcedure };
        command.Parameters.AddRange(
        [
            Reference("@OperationId", request.OperationId),
            Reference("@ApplicantId", request.ApplicantId),
            Reference("@ProviderTenantId", providerTenantId),
            new SqlParameter("@SubjectCode", SqlDbType.NVarChar, 50) { Value = keys.SubjectCode },
            new SqlParameter("@ProjectCode", SqlDbType.NVarChar, 20) { Value = keys.ProjectCode },
            Reference("@EvidenceReference", request.EvidenceReference),
            Reference("@RecordedBy", operatorId)
        ]);
        await using var reader = await command.ExecuteReaderAsync(CommandBehavior.SingleRow, cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
            throw new InvalidOperationException("The commercial store did not return a provider binding.");
        return new ProviderBindingReceipt(reader.GetGuid(0), reader.GetGuid(1));
    }

    public Task RecordCommissioningProgressAsync(CommissioningProgressRequest request, Guid providerTenantId,
        ProviderCommissioningProgress progress, Guid operatorId, CancellationToken cancellationToken) =>
        ExecuteAsync("Commercial.RecordCommissioningProgress", cancellationToken,
            Reference("@ApplicantId", request.ApplicantId), Reference("@ProviderTenantId", providerTenantId),
            new SqlParameter("@SubjectCode", SqlDbType.NVarChar, 50) { Value = request.SubjectCode },
            new SqlParameter("@ProjectCode", SqlDbType.NVarChar, 20) { Value = request.ProjectCode },
            new SqlParameter("@Stage", SqlDbType.TinyInt) { Value = progress.Stage },
            new SqlParameter("@ProviderRevision", SqlDbType.BigInt) { Value = progress.Revision },
            Reference("@RecordedBy", operatorId));

    private async Task ExecuteAsync(string procedure, CancellationToken cancellationToken, params SqlParameter[] parameters)
    {
        await using var connection = database.CreateConnection();
        await connection.OpenAsync(cancellationToken);
        await database.CheckIdentityAsync(connection, cancellationToken);
        using var command = new SqlCommand(procedure, connection) { CommandType = CommandType.StoredProcedure };
        command.Parameters.AddRange(parameters);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static SqlParameter Reference(string name, Guid value) =>
        new(name, SqlDbType.UniqueIdentifier) { Value = value };
}
