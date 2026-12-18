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
        var settings = options.Value;
        if (!settings.NotificationRetryEnabled)
        {
            logger.LogInformation("Support notification retry worker is disabled.");
            return;
        }

        logger.LogInformation(
            "Support notification retry worker started with a maximum of {MaximumAttempts} attempts.",
            settings.NotificationMaximumAttempts);
        var delay = TimeSpan.FromSeconds(settings.NotificationWorkerPollSeconds);
        await Task.Delay(delay, stoppingToken);
        while (!stoppingToken.IsCancellationRequested)
        {
            foreach (var tenant in tenants.ListEnabled())
            {
                try
                {
                    using var scope = scopeFactory.CreateScope();
                    scope.ServiceProvider.GetRequiredService<ITenantContext>().Bind(tenant);
                    if (await scope.ServiceProvider.GetRequiredService<SupportNotificationRetryService>()
                        .RetryOnceAsync(stoppingToken))
                    {
                        logger.LogInformation(
                            "Processed one support notification retry for tenant {TenantId}.", tenant.TenantId);
                    }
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
