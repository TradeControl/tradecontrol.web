using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using TradeControl.Web.AppServices.Execution;
using TradeControl.Web.Data;
using TradeControl.Web.Tenancy;

namespace TradeControl.Web.AppServices.DatabaseCapacity;

public interface IDatabaseCapacityProtection
{
    Task<string?> GetBlockReasonAsync(CancellationToken cancellationToken = default);
}

internal sealed class DatabaseCapacityProtection(
    IExecutionRuntimeState executionRuntimeState,
    NodeContext nodeContext) : IDatabaseCapacityProtection
{
    public async Task<string?> GetBlockReasonAsync(CancellationToken cancellationToken = default)
    {
        if (executionRuntimeState.TryGetActiveDatabaseMaintenance(out _))
            return "Database maintenance is currently active.";

        if (await nodeContext.Cash_tbCategoryVersions.AsNoTracking()
                .AnyAsync(version => version.SubmissionLockReference != null, cancellationToken))
            return "A protected statutory filing or reconciliation is currently active.";

        return null;
    }
}

public interface IDatabaseCapacityDashboardCache
{
    bool TryGet(Guid tenantReference, out DatabaseCapacityDashboard dashboard);
    void Set(Guid tenantReference, DatabaseCapacityDashboard dashboard);
}

internal sealed class DatabaseCapacityDashboardCache : IDatabaseCapacityDashboardCache
{
    private readonly ConcurrentDictionary<Guid, DatabaseCapacityDashboard> _dashboards = new();

    public bool TryGet(Guid tenantReference, out DatabaseCapacityDashboard dashboard) =>
        _dashboards.TryGetValue(tenantReference, out dashboard!);

    public void Set(Guid tenantReference, DatabaseCapacityDashboard dashboard) =>
        _dashboards[tenantReference] = dashboard;
}

public sealed class DatabaseCapacityRequestCoordinator
{
    private readonly ConcurrentDictionary<Guid, SemaphoreSlim> _requests = new();

    public async Task ExecuteAsync(Guid requestId, Func<Task> action,
        CancellationToken cancellationToken = default)
    {
        var gate = _requests.GetOrAdd(requestId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            await action();
        }
        finally
        {
            gate.Release();
        }
    }
}
