using System.Security;
using System.Security.Claims;
using Microsoft.Extensions.Options;
using TradeControl.Web.Authorization;
using TradeControl.Web.Tenancy;

namespace TradeControl.Web.AppServices.DatabaseCapacity;

public sealed class DatabaseCapacityService(
    IDatabaseInformationReader informationReader,
    IDatabaseCapacityProvider provider,
    IDatabaseCapacityRequestStore store,
    IDatabaseCapacityProtection protection,
    IDatabaseCapacityDashboardCache dashboardCache,
    ITenantContext tenantContext,
    IOptions<DatabaseCapacityOptions> options) : IDatabaseCapacityService
{
    public async Task<DatabaseCapacityDashboard> GetDashboardAsync(ClaimsPrincipal principal,
        CancellationToken cancellationToken = default)
    {
        DemandAdministrator(principal);
        var tenantReference = tenantContext.RequiredTenant.TenantId;
        try
        {
            var database = await informationReader.ReadAsync(cancellationToken);
            var capacity = await provider.GetStatusAsync(cancellationToken);
            var activeRequest = await store.GetActiveAsync(cancellationToken);
            if (activeRequest is null && capacity.IsManaged
                && capacity.CurrentProfile is DatabaseCapacityProfile currentProfile
                && capacity.MaximumBytes is long currentMaximum)
                await store.EnsureEffectivePeriodAsync(new(currentProfile, currentMaximum),
                    capacity.Rates.Single(rate => rate.Profile == currentProfile),
                    capacity.ObservedAtUtc, cancellationToken);
            var periods = capacity.IsManaged
                ? await store.ListEffectivePeriodsAsync(cancellationToken)
                : [];
            var threshold = options.Value.BasicSafetyThresholdGb;
            var eligible = database.Health == DatabaseHealthState.Healthy
                && database.UsedGb <= threshold && database.MaximumGb >= 2m;
            var reason = eligible
                ? $"Used data is within the {threshold:0.##} GB safety threshold."
                : database.Health != DatabaseHealthState.Healthy ? "Database health is not current and healthy."
                : database.UsedGb > threshold ? $"Used data exceeds the {threshold:0.##} GB safety threshold."
                : "The configured maximum size cannot support the 2 GB Basic limit.";
            var dashboard = new DatabaseCapacityDashboard(database, capacity, eligible, reason,
                activeRequest, await store.ListAsync(20, cancellationToken),
                CapacityShadowLedger.From(periods, DateTimeOffset.UtcNow), options.Value.ChangesEnabled,
                options.Value.ChangesEnabled ? null : options.Value.ChangesDisabledReason);
            dashboardCache.Set(tenantReference, dashboard);
            return dashboard;
        }
        catch (Exception exception) when (exception is not OperationCanceledException
            && dashboardCache.TryGet(tenantReference, out var cached))
        {
            return cached with
            {
                ChangesEnabled = options.Value.ChangesEnabled,
                ChangesDisabledReason = options.Value.ChangesEnabled
                    ? null : options.Value.ChangesDisabledReason,
                IsFallback = true
            };
        }
    }

    public async Task<CapacityRequest> RequestAsync(ClaimsPrincipal principal,
        DatabaseCapacityProfile target, int? maximumGb = null,
        CancellationToken cancellationToken = default)
    {
        DemandAdministrator(principal);
        DemandChangesEnabled();
        if (await store.GetActiveAsync(cancellationToken) is not null)
            throw new InvalidOperationException("Another database capacity request is already active.");
        var blockReason = await protection.GetBlockReasonAsync(cancellationToken);
        if (blockReason is not null)
            throw new InvalidOperationException($"Database scaling is blocked. {blockReason}");
        var status = await provider.GetStatusAsync(cancellationToken);
        if (!provider.SupportsScaling || !status.SupportsScaling)
            throw new InvalidOperationException("Database capacity is not managed by this deployment.");
        var current = status.CurrentProfile
            ?? throw new InvalidOperationException("The current database profile could not be verified.");
        var currentMaximum = status.MaximumBytes
            ?? throw new InvalidOperationException("The current Azure database size limit could not be verified.");
        if (target == DatabaseCapacityProfile.Basic && maximumGb is not null)
            throw new InvalidOperationException("Azure Basic has a fixed 2 GB size limit.");

        var targetMaximum = target == DatabaseCapacityProfile.Basic
            ? DatabaseCapacityLimits.BasicMaximumBytes
            : maximumGb is int requestedMaximum
                ? ValidateS0Maximum(requestedMaximum)
                : currentMaximum;
        if (current == target && currentMaximum == targetMaximum)
            throw new InvalidOperationException("The requested database capacity is already active.");

        if (target == DatabaseCapacityProfile.Basic)
        {
            var data = await informationReader.ReadAsync(cancellationToken);
            if (data.Health != DatabaseHealthState.Healthy
                || data.UsedGb > options.Value.BasicSafetyThresholdGb || data.MaximumGb < 2m)
                throw new InvalidOperationException("The database is not currently eligible for Basic.");
        }
        else if (targetMaximum < currentMaximum)
        {
            await ValidateReductionAsync(DatabaseCapacityLimits.ToGb(targetMaximum), cancellationToken);
        }
        var previousRate = status.Rates.Single(item => item.Profile == current);
        var rate = status.Rates.Single(item => item.Profile == target);
        return await EnqueueAsync(principal, new(current, currentMaximum),
            new(target, targetMaximum), previousRate, rate, cancellationToken);
    }

    public async Task<CapacityRequest> RequestMaximumAsync(ClaimsPrincipal principal, int maximumGb,
        CancellationToken cancellationToken = default)
    {
        return await RequestAsync(principal, DatabaseCapacityProfile.S0, maximumGb, cancellationToken);
    }

    private static long ValidateS0Maximum(int maximumGb)
    {
        if (!DatabaseCapacityLimits.S0MaximumSizeOptionsGb.Contains(maximumGb))
            throw new InvalidOperationException(
                $"Azure S0 supports these database size limits: {string.Join(", ", DatabaseCapacityLimits.S0MaximumSizeOptionsGb)} GB.");
        return DatabaseCapacityLimits.ToBytes(maximumGb);
    }

    private async Task ValidateReductionAsync(decimal maximumGb,
        CancellationToken cancellationToken)
    {
        var data = await informationReader.ReadAsync(cancellationToken);
        var requiredGb = Math.Ceiling(Math.Max(data.UsedGb, data.AllocatedGb));
        if (data.Health != DatabaseHealthState.Healthy)
            throw new InvalidOperationException("Database health must be current and healthy before changing its size limit.");
        if (maximumGb < requiredGb)
            throw new InvalidOperationException(
                $"The limit cannot be reduced below {requiredGb:0} GB while allocated file space is {data.AllocatedGb:0.00} GB.");
    }

    private async Task<CapacityRequest> EnqueueAsync(ClaimsPrincipal principal,
        DatabaseCapacityTarget previous, DatabaseCapacityTarget target, CapacityRate previousRate,
        CapacityRate targetRate,
        CancellationToken cancellationToken)
    {
        var by = principal.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        return await store.EnqueueAsync(previous, target, previousRate, targetRate,
            string.IsNullOrWhiteSpace(by)
                ? throw new InvalidOperationException("An opaque authenticated user identifier is required.")
                : by, cancellationToken);
    }

    private static void DemandAdministrator(ClaimsPrincipal principal)
    {
        if (principal.Identity?.IsAuthenticated != true || !principal.IsInRole(Constants.AdministratorsRole))
            throw new SecurityException("Administrator permission is required to view or change database capacity.");
    }

    private void DemandChangesEnabled()
    {
        if (!options.Value.ChangesEnabled)
            throw new InvalidOperationException(options.Value.ChangesDisabledReason);
    }
}
