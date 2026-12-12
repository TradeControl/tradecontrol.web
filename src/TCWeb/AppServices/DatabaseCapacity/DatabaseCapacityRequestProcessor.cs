using System.Net;
using Microsoft.Extensions.Options;

namespace TradeControl.Web.AppServices.DatabaseCapacity;

public sealed class DatabaseCapacityRequestProcessor(
    IDatabaseCapacityRequestStore store,
    IDatabaseCapacityProvider provider,
    IDatabaseInformationReader informationReader,
    IDatabaseCapacityProtection protection,
    IOptions<DatabaseCapacityOptions> options,
    DatabaseCapacityRequestCoordinator coordinator)
{
    public async Task ProcessOnceAsync(CancellationToken cancellationToken = default)
    {
        var request = await store.TryClaimAsync(cancellationToken);
        if (request is null) return;

        await coordinator.ExecuteAsync(request.RequestId, async () =>
        {
            var current = await store.GetActiveAsync(cancellationToken);
            if (current?.RequestId != request.RequestId) return;
            await ProcessClaimedAsync(current, cancellationToken);
        }, cancellationToken);
    }

    private async Task ProcessClaimedAsync(CapacityRequest request,
        CancellationToken cancellationToken)
    {
        var submittingNewOperation = false;
        try
        {
            if (request.State == DatabaseCapacityRequestState.Scaling)
            {
                var operation = await store.GetOperationAsync(request.RequestId, cancellationToken);
                if (operation is null)
                {
                    var status = await provider.GetStatusAsync(cancellationToken);
                    if (Matches(status, request))
                    {
                        await store.TransitionAsync(request.RequestId, DatabaseCapacityRequestState.Scaling,
                            DatabaseCapacityRequestState.Verifying, null, cancellationToken);
                        return;
                    }
                    if (status.OperationState == ProviderOperationState.InProgress)
                    {
                        if (ScalingTimedOut(request)) await ReconciliationRequiredAsync(request, cancellationToken);
                        return;
                    }

                    if (request.ProviderStartedAtUtc is not null)
                    {
                        if (ScalingTimedOut(request)) await ReconciliationRequiredAsync(request, cancellationToken);
                        return;
                    }

                    if (!options.Value.ChangesEnabled)
                    {
                        await store.TransitionAsync(request.RequestId, DatabaseCapacityRequestState.Scaling,
                            DatabaseCapacityRequestState.Failed, "OperatorKillSwitchActive", cancellationToken);
                        return;
                    }

                    var blockReason = await protection.GetBlockReasonAsync(cancellationToken);
                    if (blockReason is not null)
                    {
                        await store.TransitionAsync(request.RequestId, DatabaseCapacityRequestState.Scaling,
                            DatabaseCapacityRequestState.Failed, "ProtectedOperationActive", cancellationToken);
                        return;
                    }

                    await store.MarkSubmittingAsync(request.RequestId, cancellationToken);
                    submittingNewOperation = true;
                    operation = await provider.BeginScaleAsync(Target(request), cancellationToken);
                    await store.SetOperationAsync(request.RequestId, operation, cancellationToken);
                    submittingNewOperation = false;
                    return;
                }
                var state = await provider.PollAsync(operation, Target(request), cancellationToken);
                if (state == ProviderOperationState.InProgress)
                {
                    if (ScalingTimedOut(request)) await ReconciliationRequiredAsync(request, cancellationToken);
                    return;
                }
                if (state != ProviderOperationState.Succeeded)
                {
                    await store.TransitionAsync(request.RequestId, DatabaseCapacityRequestState.Scaling,
                        DatabaseCapacityRequestState.Failed, "ProviderRejected", cancellationToken);
                    return;
                }
                await store.TransitionAsync(request.RequestId, DatabaseCapacityRequestState.Scaling,
                    DatabaseCapacityRequestState.Verifying, null, cancellationToken);
                return;
            }

            if (request.State == DatabaseCapacityRequestState.Verifying)
            {
                var information = await informationReader.ReadAsync(cancellationToken);
                var status = await provider.GetStatusAsync(cancellationToken);
                if (information.Health == DatabaseHealthState.Healthy
                    && Matches(status, request)
                    && request.TargetMaximumBytes is long targetMaximum
                    && Math.Abs(information.MaximumGb - DatabaseCapacityLimits.ToGb(targetMaximum)) <= 0.01m)
                    await store.TransitionAsync(request.RequestId, DatabaseCapacityRequestState.Verifying,
                        DatabaseCapacityRequestState.Completed, null, cancellationToken);
                else if (DateTimeOffset.UtcNow - request.UpdatedAtUtc
                         >= TimeSpan.FromMinutes(options.Value.VerificationTimeoutMinutes))
                    await store.TransitionAsync(request.RequestId, DatabaseCapacityRequestState.Verifying,
                        DatabaseCapacityRequestState.Failed, "VerificationTimedOut", cancellationToken);
            }
        }
        catch (HttpRequestException exception) when (exception.StatusCode == HttpStatusCode.TooManyRequests)
        {
            if (submittingNewOperation)
                await store.ResetSubmittingAsync(request.RequestId, cancellationToken);
        }
        catch (HttpRequestException exception) when (exception.StatusCode is >= HttpStatusCode.BadRequest
                                                     and < HttpStatusCode.InternalServerError)
        {
            await store.TransitionAsync(request.RequestId, request.State,
                DatabaseCapacityRequestState.Failed, "ProviderRejected", cancellationToken);
        }
    }

    private bool ScalingTimedOut(CapacityRequest request)
    {
        var started = request.ProviderStartedAtUtc ?? request.UpdatedAtUtc;
        return DateTimeOffset.UtcNow - started
               >= TimeSpan.FromMinutes(options.Value.ScalingTimeoutMinutes);
    }

    private Task ReconciliationRequiredAsync(CapacityRequest request, CancellationToken cancellationToken) =>
        store.TransitionAsync(request.RequestId, DatabaseCapacityRequestState.Scaling,
            DatabaseCapacityRequestState.ReconciliationRequired, "ProviderTimedOut", cancellationToken);

    private static DatabaseCapacityTarget Target(CapacityRequest request) => new(
        request.TargetProfile,
        request.TargetMaximumBytes
            ?? throw new InvalidOperationException("The durable capacity request has no target size limit."));

    private static bool Matches(ProviderCapacityStatus status, CapacityRequest request) =>
        status.CurrentProfile == request.TargetProfile
        && status.MaximumBytes == request.TargetMaximumBytes;
}
