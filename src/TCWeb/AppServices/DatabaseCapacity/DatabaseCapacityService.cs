using System.Security;
using System.Security.Claims;
using Microsoft.Extensions.Options;
using TradeControl.Web.Authorization;

namespace TradeControl.Web.AppServices.DatabaseCapacity;

public sealed class DatabaseCapacityService(
    IDatabaseInformationReader informationReader,
    IDatabaseCapacityProvider provider,
    IDatabaseCapacityRequestStore store,
    IOptions<DatabaseCapacityOptions> options) : IDatabaseCapacityService
{
    public async Task<DatabaseCapacityDashboard> GetDashboardAsync(ClaimsPrincipal principal,
        CancellationToken cancellationToken = default)
    {
        DemandAdministrator(principal);
        var database = await informationReader.ReadAsync(cancellationToken);
        var capacity = await provider.GetStatusAsync(cancellationToken);
        var threshold = options.Value.BasicSafetyThresholdGb;
        var eligible = database.Health == DatabaseHealthState.Healthy
            && database.UsedGb <= threshold && database.MaximumGb >= 2m;
        var reason = eligible
            ? $"Used data is within the {threshold:0.##} GB safety threshold."
            : database.Health != DatabaseHealthState.Healthy ? "Database health is not current and healthy."
            : database.UsedGb > threshold ? $"Used data exceeds the {threshold:0.##} GB safety threshold."
            : "The configured maximum size cannot support the 2 GB Basic limit.";
        return new DatabaseCapacityDashboard(database, capacity, eligible, reason,
            await store.GetActiveAsync(cancellationToken), await store.ListAsync(20, cancellationToken));
    }

    public async Task<CapacityRequest> RequestAsync(ClaimsPrincipal principal,
        DatabaseCapacityProfile target, CancellationToken cancellationToken = default)
    {
        DemandAdministrator(principal);
        if (await store.GetActiveAsync(cancellationToken) is not null)
            throw new InvalidOperationException("Another database capacity request is already active.");
        var status = await provider.GetStatusAsync(cancellationToken);
        if (!provider.SupportsScaling || !status.SupportsScaling)
            throw new InvalidOperationException("Database capacity is not managed by this deployment.");
        var current = status.CurrentProfile
            ?? throw new InvalidOperationException("The current database profile could not be verified.");
        if (current == target) throw new InvalidOperationException("The requested database profile is already active.");
        if (target == DatabaseCapacityProfile.Basic)
        {
            var data = await informationReader.ReadAsync(cancellationToken);
            if (data.Health != DatabaseHealthState.Healthy
                || data.UsedGb > options.Value.BasicSafetyThresholdGb || data.MaximumGb < 2m)
                throw new InvalidOperationException("The database is not currently eligible for Basic.");
        }
        var rate = status.Rates.Single(item => item.Profile == target);
        var by = principal.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        return await store.EnqueueAsync(current, target, rate,
            string.IsNullOrWhiteSpace(by)
                ? throw new InvalidOperationException("An opaque authenticated user identifier is required.")
                : by, cancellationToken);
    }

    private static void DemandAdministrator(ClaimsPrincipal principal)
    {
        if (principal.Identity?.IsAuthenticated != true || !principal.IsInRole(Constants.AdministratorsRole))
            throw new SecurityException("Administrator permission is required to view or change database capacity.");
    }
}
