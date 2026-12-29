using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using TradeControl.Web.Data;

namespace TradeControl.Web.Tenancy;

internal sealed record ProviderAgreementKeys(string SubjectCode, string ProjectCode);
internal sealed record ProviderCommissioningProgress(byte Stage, long Revision);
public sealed record ProviderCommissioningOperation(string ProjectCode, string SubjectCode, string ProjectStatus,
    short OperationNumber, string Operation, string OperationStatus);

internal interface IProviderAgreementReader
{
    Task<ProviderAgreementKeys?> FindAsync(string subjectCode, string projectCode, CancellationToken cancellationToken);
    Task<ProviderCommissioningProgress?> ReadCommissioningAsync(string subjectCode, string projectCode,
        CancellationToken cancellationToken);
    Task<IReadOnlyList<ProviderCommissioningOperation>> ReadCommissioningProjectAsync(string projectCode,
        CancellationToken cancellationToken);
}

internal sealed class ProviderAgreementReader(IDbContextFactory<NodeContext> node) : IProviderAgreementReader
{
    public async Task<ProviderAgreementKeys?> FindAsync(string subjectCode, string projectCode,
        CancellationToken cancellationToken)
    {
        // The operator gate has already bound this scope to the provider tenant.
        await using var database = await node.CreateDbContextAsync(cancellationToken);
        return await (
            from subject in database.Subject_tbSubjects.AsNoTracking()
            join project in database.Project_tbProjects.AsNoTracking() on subject.SubjectCode equals project.SubjectCode
            where subject.SubjectCode == subjectCode && project.ProjectCode == projectCode
            select new ProviderAgreementKeys(subject.SubjectCode, project.ProjectCode)
        ).SingleOrDefaultAsync(cancellationToken);
    }

    public async Task<ProviderCommissioningProgress?> ReadCommissioningAsync(string subjectCode, string projectCode,
        CancellationToken cancellationToken)
    {
        await using var database = await node.CreateDbContextAsync(cancellationToken);
        var progress = await database.Database.SqlQuery<ProviderCommissioningProgress>(
            $"EXEC Hosting.proc_ReadCommissioningProgress @SubjectCode={subjectCode}, @ProjectCode={projectCode}")
            .ToListAsync(cancellationToken);
        return progress.SingleOrDefault();
    }

    public async Task<IReadOnlyList<ProviderCommissioningOperation>> ReadCommissioningProjectAsync(string projectCode,
        CancellationToken cancellationToken)
    {
        await using var database = await node.CreateDbContextAsync(cancellationToken);
        return await database.Database.SqlQuery<ProviderCommissioningOperation>(
            $"EXEC Hosting.proc_ReadCommissioningProject @ProjectCode={projectCode}").ToListAsync(cancellationToken);
    }
}
