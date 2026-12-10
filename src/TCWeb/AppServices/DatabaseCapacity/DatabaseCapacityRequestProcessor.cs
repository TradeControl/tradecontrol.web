namespace TradeControl.Web.AppServices.DatabaseCapacity;

public sealed class DatabaseCapacityRequestProcessor(
    IDatabaseCapacityRequestStore store,
    IDatabaseCapacityProvider provider,
    IDatabaseInformationReader informationReader)
{
    public async Task ProcessOnceAsync(CancellationToken cancellationToken = default)
    {
        var request = await store.TryClaimAsync(cancellationToken);
        if (request is null) return;

        try
        {
            if (request.State == DatabaseCapacityRequestState.Scaling)
            {
                var operation = await store.GetOperationAsync(request.RequestId, cancellationToken);
                if (operation is null)
                {
                    operation = await provider.BeginScaleAsync(request.TargetProfile, cancellationToken);
                    await store.SetOperationAsync(request.RequestId, operation, cancellationToken);
                    return;
                }
                var state = await provider.PollAsync(operation, request.TargetProfile, cancellationToken);
                if (state == ProviderOperationState.InProgress) return;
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
                    && status.CurrentProfile == request.TargetProfile)
                    await store.TransitionAsync(request.RequestId, DatabaseCapacityRequestState.Verifying,
                        DatabaseCapacityRequestState.Completed, null, cancellationToken);
            }
        }
        catch (HttpRequestException)
        {
            await store.TransitionAsync(request.RequestId, request.State,
                DatabaseCapacityRequestState.ReconciliationRequired, "ProviderResponseAmbiguous", cancellationToken);
        }
    }
}
