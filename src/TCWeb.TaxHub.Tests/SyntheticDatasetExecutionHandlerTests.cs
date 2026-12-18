using System.Text.Json;
using TradeControl.Web.AppServices.Execution;
using TradeControl.Web.Data;
using TradeControl.Web.Models;

internal static class SyntheticDatasetExecutionHandlerTests
{
    public static async Task<int> RunAsync()
    {
        var assertions = 0;

        void Assert(bool condition, string message)
        {
            assertions++;
            if (!condition)
                throw new InvalidOperationException(message);
        }

        var policy = new LiveAtExecutionPolicy();
        var handler = new SyntheticDatasetExecutionHandler(
            null!, null!, null!, null!, policy);
        var queued = new App_tbExecution
        {
            ExecutionCode = "EXSTALEQUEUE00000001",
            ExecutionType = NodeEnum.ExecutionType.SyntheticDataset.ToString(),
            ExecutionStatusCode = (short)NodeEnum.ExecutionStatus.Pending,
            QueuedBy = "TEST",
            QueuedOn = new DateTime(2026, 12, 17, 20, 0, 0, DateTimeKind.Utc),
            Arguments = JsonSerializer.Serialize(new SyntheticDatasetExecutionArguments()),
            ProgressMessage = "Queued"
        };

        try
        {
            await handler.ExecuteAsync(queued, CancellationToken.None);
            throw new InvalidOperationException("A stale synthetic execution was accepted after the tenant became live.");
        }
        catch (SyntheticDatasetNotAllowedException exception)
        {
            Assert(exception.Message == SyntheticDatasetNotAllowedException.SafeMessage,
                "The worker refusal did not use the bounded synthetic-policy message.");
        }

        Assert(policy.DemandCount == 1
               && policy.Operation == "execution"
               && policy.InitiatedBy == "TEST",
            "The worker did not revalidate the queued execution with its initiating user immediately before work.");
        Assert(queued.ProgressMessage == "Queued",
            "The stale queued execution advanced into destructive progress before worker policy refusal.");

        return assertions;
    }

    private sealed class LiveAtExecutionPolicy : ISyntheticDatasetPolicy
    {
        public int DemandCount { get; private set; }
        public string? Operation { get; private set; }
        public string? InitiatedBy { get; private set; }

        public Task<bool> IsAllowedAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(false);

        public Task DemandAllowedAsync(string operation, string? initiatedBy = null,
            CancellationToken cancellationToken = default)
        {
            DemandCount++;
            Operation = operation;
            InitiatedBy = initiatedBy;
            throw new SyntheticDatasetNotAllowedException();
        }
    }
}
