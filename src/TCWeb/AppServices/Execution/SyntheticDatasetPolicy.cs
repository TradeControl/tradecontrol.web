using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using TradeControl.Web.Data;

namespace TradeControl.Web.AppServices.Execution
{
    public interface ISyntheticDatasetPolicy
    {
        Task<bool> IsAllowedAsync(CancellationToken cancellationToken = default);
        Task DemandAllowedAsync(string operation, string initiatedBy = null,
            CancellationToken cancellationToken = default);
    }

    public sealed class SyntheticDatasetNotAllowedException : InvalidOperationException
    {
        public const string SafeMessage =
            "Synthetic dataset generation is available only for a commissioned demonstration tenant.";

        public SyntheticDatasetNotAllowedException() : base(SafeMessage)
        {
        }
    }

    public sealed class SyntheticDatasetPolicy : ISyntheticDatasetPolicy
    {
        readonly NodeContext NodeContext;

        public SyntheticDatasetPolicy(NodeContext nodeContext)
        {
            NodeContext = nodeContext;
        }

        public async Task<bool> IsAllowedAsync(CancellationToken cancellationToken = default)
        {
            var classifications = await NodeContext.App_tbOptions
                .AsNoTracking()
                .Select(options => options.IsLive)
                .Take(2)
                .ToListAsync(cancellationToken);

            return classifications.Count == 1 && !classifications[0];
        }

        public async Task DemandAllowedAsync(string operation, string initiatedBy = null,
            CancellationToken cancellationToken = default)
        {
            if (await IsAllowedAsync(cancellationToken))
                return;

            try
            {
                await NodeContext.EventLog(NodeEnum.EventType.IsWarning,
                    $"Synthetic dataset {operation} refused because the tenant classification does not permit it.",
                    initiatedBy);
            }
            catch
            {
                // The policy refusal remains authoritative even if audit logging is unavailable.
            }

            throw new SyntheticDatasetNotAllowedException();
        }
    }
}
