using System;
using System.Data;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using TradeControl.Web.Data;

namespace TradeControl.Web.Tenancy;

internal sealed class ProviderCommissioningProjectCreator(IDbContextFactory<NodeContext> node)
{
    public async Task<ProviderAgreementKeys> CreateAsync(CreateCommissioningProjectRequest request, ApplicantSignupSelection selection,
        CancellationToken cancellationToken)
    {
        await using var database = await node.CreateDbContextAsync(cancellationToken);
        var projectCode = new SqlParameter("@ProjectCode", SqlDbType.NVarChar, 20) { Direction = ParameterDirection.Output };
        var subjectCode = new SqlParameter("@CustomerSubjectCode", SqlDbType.NVarChar, 50) { Direction = ParameterDirection.Output };
        await database.Database.ExecuteSqlRawAsync(
            """
            EXEC Hosting.proc_CreateCommissioningProject @SubjectCode, @CommissioningReference, @ActionOn,
                @ProjectCode OUTPUT, @JurisdictionCode, @BusinessType, @Postcode, @ApplicantId, @BusinessDetails, @CustomerSubjectCode OUTPUT
            """,
            new SqlParameter[]
            {
                new("@SubjectCode", SqlDbType.NVarChar, 50) { Value = (object?)request.SubjectCode?.Trim() ?? DBNull.Value },
                new("@CommissioningReference", SqlDbType.NVarChar, 20) { Value = request.CommissioningReference.Trim() },
                new("@ActionOn", SqlDbType.Date) { Value = request.ActionOn },
                projectCode,
                new("@JurisdictionCode", SqlDbType.NVarChar, 10) { Value = selection.JurisdictionCode },
                new("@BusinessType", SqlDbType.VarChar, 24) { Value = selection.BusinessType },
                new("@Postcode", SqlDbType.NVarChar, 8) { Value = selection.Postcode },
                new("@ApplicantId", SqlDbType.UniqueIdentifier) { Value = request.ApplicantId },
                new("@BusinessDetails", SqlDbType.NVarChar, -1) { Value = (object?)selection.BusinessDetails ?? DBNull.Value },
                subjectCode
            }, cancellationToken);
        if (subjectCode.Value is not string customer || projectCode.Value is not string project)
            throw new InvalidOperationException("The provider did not return the commissioning Subject and Project codes.");
        return new ProviderAgreementKeys(customer, project);
    }
}
