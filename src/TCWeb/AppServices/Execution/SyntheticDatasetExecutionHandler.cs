using System;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.FileProviders;
using TradeControl.Web.Data;
using TradeControl.Web.Mail;
using TradeControl.Web.Models;
using TradeControl.Web.Tenancy;

namespace TradeControl.Web.AppServices.Execution
{
    public class SyntheticDatasetExecutionHandler : IExecutionHandler
    {
        readonly NodeContext NodeContext;
        readonly IExecutionRuntimeState ExecutionRuntimeState;
        readonly IFileProvider FileProvider;
        readonly IBusinessClock BusinessClock;
        readonly ISyntheticDatasetPolicy SyntheticDatasetPolicy;

        public SyntheticDatasetExecutionHandler(NodeContext nodeContext,
            IExecutionRuntimeState executionRuntimeState,
            IFileProvider fileProvider,
            IBusinessClock businessClock,
            ISyntheticDatasetPolicy syntheticDatasetPolicy)
        {
            NodeContext = nodeContext;
            ExecutionRuntimeState = executionRuntimeState;
            FileProvider = fileProvider;
            BusinessClock = businessClock;
            SyntheticDatasetPolicy = syntheticDatasetPolicy;
        }

        public NodeEnum.ExecutionType ExecutionType => NodeEnum.ExecutionType.SyntheticDataset;

        public async Task ExecuteAsync(App_tbExecution execution, CancellationToken cancellationToken)
        {
            var arguments = JsonSerializer.Deserialize<SyntheticDatasetExecutionArguments>(execution.Arguments ?? string.Empty);

            if (arguments == null)
                throw new InvalidOperationException("Execution arguments are missing or invalid.");

            await SyntheticDatasetPolicy.DemandAllowedAsync(
                "execution", execution.QueuedBy, cancellationToken);

            execution.ProgressMessage = "Installing synthetic dataset...";
            ExecutionRuntimeState.UpdateProgress(execution.ExecutionCode, execution.ProgressMessage);
            await NodeContext.SaveChangesAsync(cancellationToken);

            await NodeContext.GenerateSyntheticDataset(
                isCompany: arguments.IsCompany,
                useStdCompanyTemplate: arguments.UseStdCompanyTemplate,
                isVatRegistered: arguments.IsVatRegistered,
                misOrdersPerMonth: arguments.MisOrdersPerMonth,
                monthsForward: arguments.MonthsForward,
                priceRatio: arguments.PriceRatio,
                quantityRatio: arguments.QuantityRatio,
                floatRatio: arguments.FloatRatio,
                asOfDate: BusinessClock.TodayDateTime,
                companyIncorporationDate: arguments.CompanyIncorporationDate);

            var templateManager = new TemplateManager(NodeContext, FileProvider);
            await templateManager.InitialiseBootstrap();

            var initiatedBy = string.IsNullOrWhiteSpace(execution.QueuedBy)
                ? "unattributed"
                : execution.QueuedBy;
            await NodeContext.EventLog(
                NodeEnum.EventType.IsInformation,
                $"Synthetic dataset bootstrap completed. Execution={execution.ExecutionCode}; InitiatedBy={initiatedBy}; QueuedOn={execution.QueuedOn:O}.",
                execution.QueuedBy);

            execution.ProgressMessage = "Synthetic dataset installed.";
            ExecutionRuntimeState.UpdateProgress(execution.ExecutionCode, execution.ProgressMessage);
            await NodeContext.SaveChangesAsync(cancellationToken);
        }
    }
}
