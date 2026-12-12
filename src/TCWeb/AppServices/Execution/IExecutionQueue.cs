using System.Threading.Tasks;
using System.Security.Claims;
using TradeControl.Web.Data;

namespace TradeControl.Web.AppServices.Execution
{
    public interface IExecutionQueue
    {
        Task<string> EnqueueAsync(NodeEnum.ExecutionType executionType, string arguments,
            ClaimsPrincipal principal, string queuedBy = null);
    }
}
