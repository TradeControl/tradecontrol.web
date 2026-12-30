using System;
using System.Data;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;

namespace TradeControl.Web.Tenancy;

internal sealed record ApplicantVerificationDelivery(string ContactName, string EmailAddress, DateTimeOffset ExpiresAtUtc);

internal interface IApplicantEmailVerificationIssuer
{
    Task<ApplicantVerificationDelivery?> IssueAsync(Guid applicantId, Guid operatorId, byte[] tokenDigest,
        CancellationToken cancellationToken);
}

internal interface IApplicantEmailVerificationConfirmer
{
    Task<(Guid ApplicantId, Guid InvitationId)?> ConfirmAsync(byte[] tokenDigest, CancellationToken cancellationToken);
}

internal sealed class SqlApplicantEmailVerificationStore(CommercialInvitationDatabase database)
    : IApplicantEmailVerificationIssuer, IApplicantEmailVerificationConfirmer
{
    public async Task<ApplicantVerificationDelivery?> IssueAsync(Guid applicantId, Guid operatorId, byte[] tokenDigest,
        CancellationToken cancellationToken)
    {
        await using var connection = database.CreateConnection();
        using var command = CreateCommand(connection, "Commercial.IssueApplicantEmailVerification", tokenDigest);
        command.Parameters.Add("@ApplicantId", SqlDbType.UniqueIdentifier).Value = applicantId;
        command.Parameters.Add("@VerificationId", SqlDbType.UniqueIdentifier).Value = Guid.NewGuid();
        command.Parameters.Add("@IssuedBy", SqlDbType.UniqueIdentifier).Value = operatorId;
        await connection.OpenAsync(cancellationToken);
        await using var reader = await command.ExecuteReaderAsync(CommandBehavior.SingleRow, cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? new(reader.GetString(0), reader.GetString(1), new DateTimeOffset(reader.GetDateTime(2), TimeSpan.Zero)) : null;
    }

    public async Task<(Guid ApplicantId, Guid InvitationId)?> ConfirmAsync(byte[] tokenDigest, CancellationToken cancellationToken)
    {
        await using var connection = database.CreateConnection();
        using var command = CreateCommand(connection, "Commercial.ConfirmApplicantEmailVerification", tokenDigest);
        await connection.OpenAsync(cancellationToken);
        await using var reader = await command.ExecuteReaderAsync(CommandBehavior.SingleRow, cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? (reader.GetGuid(0), reader.GetGuid(1)) : null;
    }

    private SqlCommand CreateCommand(SqlConnection connection, string procedure, byte[] digest)
    {
        var command = new SqlCommand(procedure, connection) { CommandType = CommandType.StoredProcedure };
        database.AddIdentity(command);
        command.Parameters.Add("@TokenDigest", SqlDbType.Binary, 32).Value = digest;
        return command;
    }
}
