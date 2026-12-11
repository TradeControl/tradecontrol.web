namespace TradeControl.Web.AppServices.DatabaseCapacity;

public sealed class NotManagedDatabaseCapacityProvider : IDatabaseCapacityProvider
{
    public bool SupportsScaling => false;

    public Task<ProviderCapacityStatus> GetStatusAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(new ProviderCapacityStatus(false, false, null, null, ProviderOperationState.Ready,
            DateTimeOffset.UtcNow, [], "Not managed by this deployment"));

    public Task<string> BeginScaleAsync(DatabaseCapacityTarget target,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Database capacity is not managed by this deployment.");

    public Task<ProviderOperationState> PollAsync(string operationReference, DatabaseCapacityTarget target,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Database capacity is not managed by this deployment.");
}
