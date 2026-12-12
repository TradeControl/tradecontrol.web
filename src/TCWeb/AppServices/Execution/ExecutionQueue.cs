using System;
using System.Security;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using TradeControl.Web.Authorization;
using TradeControl.Web.Data;
using TradeControl.Web.Models;

namespace TradeControl.Web.AppServices.Execution
{
    public class ExecutionQueue : IExecutionQueue
    {
        readonly NodeContext NodeContext;
        readonly IExecutionRuntimeState ExecutionRuntimeState;
        readonly ISyntheticDatasetPolicy SyntheticDatasetPolicy;

        public ExecutionQueue(NodeContext nodeContext, IExecutionRuntimeState executionRuntimeState,
            ISyntheticDatasetPolicy syntheticDatasetPolicy)
        {
            NodeContext = nodeContext;
            ExecutionRuntimeState = executionRuntimeState;
            SyntheticDatasetPolicy = syntheticDatasetPolicy;
        }

        public async Task<string> EnqueueAsync(NodeEnum.ExecutionType executionType, string arguments,
            ClaimsPrincipal principal, string queuedBy = null)
        {
            if (executionType == NodeEnum.ExecutionType.SyntheticDataset)
            {
                if (principal?.Identity?.IsAuthenticated != true
                    || !principal.IsInRole(Constants.AdministratorsRole))
                    throw new SecurityException("Administrator permission is required to generate synthetic data.");

                await SyntheticDatasetPolicy.DemandAllowedAsync("queue request", queuedBy);
            }

            string executionCode;

            do
            {
                executionCode = string.Concat("EX", Guid.NewGuid().ToString("N").Substring(0, 18));
            }
            while (await NodeContext.App_tbExecutions.AnyAsync(e => e.ExecutionCode == executionCode));

            var execution = new App_tbExecution {
                ExecutionCode = executionCode,
                ExecutionType = executionType.ToString(),
                ExecutionStatusCode = (short)NodeEnum.ExecutionStatus.Pending,
                QueuedBy = string.IsNullOrWhiteSpace(queuedBy) ? null : queuedBy,
                QueuedOn = DateTime.Now,
                Arguments = arguments,
                ProgressMessage = "Queued"
            };

            NodeContext.App_tbExecutions.Add(execution);
            await NodeContext.SaveChangesAsync();

            ExecutionRuntimeState.SetQueued(
                execution.ExecutionCode,
                executionType,
                execution.QueuedOn,
                execution.ProgressMessage);

            return executionCode;
        }
    }
}
