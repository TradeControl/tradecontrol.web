namespace TradeControl.Web.AppServices.DatabaseCapacity;

public sealed class NotManagedDatabaseCapacityRequestStore : IDatabaseCapacityRequestStore
{
    public Task<CapacityRequest> EnqueueAsync(DatabaseCapacityTarget previous,
        DatabaseCapacityTarget target, CapacityRate previousRate, CapacityRate targetRate, string requestedBy,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Database capacity is not managed by this deployment.");

    public Task EnsureEffectivePeriodAsync(DatabaseCapacityTarget current, CapacityRate rate,
        DateTimeOffset observedAtUtc, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task<IReadOnlyList<CapacityEffectivePeriod>> ListEffectivePeriodsAsync(
        CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<CapacityEffectivePeriod>>([]);

    public Task<CapacityRequest?> GetActiveAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<CapacityRequest?>(null);
    public Task<IReadOnlyList<CapacityRequest>> ListAsync(int count,
        CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<CapacityRequest>>([]);
    public Task<CapacityRequest?> TryClaimAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<CapacityRequest?>(null);
    public Task MarkSubmittingAsync(Guid requestId, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Database capacity is not managed by this deployment.");
    public Task ResetSubmittingAsync(Guid requestId, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Database capacity is not managed by this deployment.");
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
