namespace TradeControl.Web.AppServices.DatabaseCapacity;

public sealed class NotManagedDatabaseCapacityRequestStore : IDatabaseCapacityRequestStore
{
    public Task<CapacityRequest> EnqueueAsync(DatabaseCapacityProfile previous,
        DatabaseCapacityProfile target, CapacityRate rate, string requestedBy,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Database capacity is not managed by this deployment.");

    public Task<CapacityRequest?> GetActiveAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<CapacityRequest?>(null);
    public Task<IReadOnlyList<CapacityRequest>> ListAsync(int count,
        CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<CapacityRequest>>([]);
    public Task<CapacityRequest?> TryClaimAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<CapacityRequest?>(null);
    public Task SetOperationAsync(Guid requestId, string operationReference,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Database capacity is not managed by this deployment.");
    public Task<string?> GetOperationAsync(Guid requestId,
        CancellationToken cancellationToken = default) => Task.FromResult<string?>(null);
    public Task TransitionAsync(Guid requestId, DatabaseCapacityRequestState expected,
        DatabaseCapacityRequestState next, string? failureCode = null,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Database capacity is not managed by this deployment.");
}
