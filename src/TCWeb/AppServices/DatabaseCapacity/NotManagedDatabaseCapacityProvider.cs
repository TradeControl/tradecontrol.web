namespace TradeControl.Web.AppServices.DatabaseCapacity;

public sealed class NotManagedDatabaseCapacityProvider : IDatabaseCapacityProvider
{
    public bool SupportsScaling => false;

    public Task<ProviderCapacityStatus> GetStatusAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(new ProviderCapacityStatus(false, false, null, ProviderOperationState.Ready,
            DateTimeOffset.UtcNow, [], "Not managed by this deployment"));

    public Task<string> BeginScaleAsync(DatabaseCapacityProfile target,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Database capacity is not managed by this deployment.");

    public Task<ProviderOperationState> PollAsync(string operationReference, DatabaseCapacityProfile target,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Database capacity is not managed by this deployment.");
}
