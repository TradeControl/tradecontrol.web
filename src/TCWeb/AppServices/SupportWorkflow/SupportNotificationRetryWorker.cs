using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TradeControl.Web.Tenancy;

namespace TradeControl.Web.AppServices.SupportWorkflow;

internal sealed class SupportNotificationRetryWorker(
    IServiceScopeFactory scopeFactory,
    ITenantDirectory tenants,
    IOptions<SupportWorkflowOptions> options,
    ILogger<SupportNotificationRetryWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var delay = TimeSpan.FromSeconds(options.Value.NotificationWorkerPollSeconds);
        await Task.Delay(delay, stoppingToken);
        while (!stoppingToken.IsCancellationRequested)
        {
            foreach (var tenant in tenants.ListEnabled())
            {
                try
                {
                    using var scope = scopeFactory.CreateScope();
                    scope.ServiceProvider.GetRequiredService<ITenantContext>().Bind(tenant);
                    await scope.ServiceProvider.GetRequiredService<SupportNotificationRetryService>()
                        .RetryOnceAsync(stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception exception)
                {
                    logger.LogWarning(exception,
                        "Support notification retry failed for tenant {TenantId}.", tenant.TenantId);
                }
            }

            await Task.Delay(delay, stoppingToken);
        }
    }
}
