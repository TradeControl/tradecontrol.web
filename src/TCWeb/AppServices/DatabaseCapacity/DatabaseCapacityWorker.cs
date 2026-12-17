using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TradeControl.Web.Tenancy;

namespace TradeControl.Web.AppServices.DatabaseCapacity;

public sealed class DatabaseCapacityWorker(
    IServiceScopeFactory scopeFactory, ITenantDirectory tenants,
    IOptions<DatabaseCapacityOptions> options, ILogger<DatabaseCapacityWorker> logger)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var delay = TimeSpan.FromSeconds(options.Value.WorkerPollSeconds);
        // Let tenant discovery, execution recovery and readiness establish their SQL
        // connections before the shared-host capacity sweep begins.
        await Task.Delay(delay, stoppingToken);
        while (!stoppingToken.IsCancellationRequested)
        {
            foreach (var tenant in tenants.ListEnabled())
            {
                try { await ProcessTenantAsync(tenant, stoppingToken); }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
                catch (Exception exception)
                {
                    logger.LogWarning(exception, "Database capacity polling failed for tenant {TenantId}.", tenant.TenantId);
                }
            }
            await Task.Delay(delay, stoppingToken);
        }
    }

    private async Task ProcessTenantAsync(TenantDescriptor tenant, CancellationToken cancellationToken)
    {
        using var scope = scopeFactory.CreateScope();
        scope.ServiceProvider.GetRequiredService<ITenantContext>().Bind(tenant);
        await scope.ServiceProvider.GetRequiredService<DatabaseCapacityRequestProcessor>()
            .ProcessOnceAsync(cancellationToken);
    }
}
