using System;
using System.ComponentModel.DataAnnotations;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using TradeControl.Web.AppServices.Execution;
using TradeControl.Web.Data;
using TradeControl.Web.Models;
using TradeControl.Web.AppServices.DatabaseCapacity;
using TradeControl.Web.Authorization;

namespace TradeControl.Web.Pages
{
    [AllowAnonymous]
    public class IndexModel : DI_BasePageModel
    {
        readonly IConfiguration Configuration;
        readonly IExecutionRuntimeState ExecutionRuntimeState;
        readonly IDatabaseCapacityService DatabaseCapacityService;
        readonly IDatabaseCapacityProvider DatabaseCapacityProvider;

        [BindProperty]
        public App_vwIdentity App_Identity { get; set; }

        [BindProperty]
        [Display(Name = "Current Period")]
        public string CurrentPeriod { get; set; }

        [BindProperty]
        [Display(Name = "Web Version")]
        public string WebVersion { get; set; }

        [BindProperty]
        [Display(Name = "Node Version")]
        public string SqlNodeVersion { get; set; }

        public bool ShowDatabaseDetails => User.IsInRole(Constants.AdministratorsRole);
        public string? DatabaseName { get; private set; }
        public string? DatabaseVersion { get; private set; }

        public bool IsDatabaseMaintenanceActive { get; set; }

        public string DatabaseMaintenanceMessage { get; set; }

        public string MaintenanceExecutionCode { get; set; }
        public DatabaseCapacityDashboard DatabaseCapacity { get; private set; }
        public bool ShowDatabaseCapacity => User.IsInRole(Constants.AdministratorsRole)
            && DatabaseCapacityProvider.SupportsScaling;

        public IndexModel(NodeContext context, IConfiguration configuration,
            IExecutionRuntimeState executionRuntimeState,
            IDatabaseCapacityService databaseCapacityService,
            IDatabaseCapacityProvider databaseCapacityProvider) : base(context)
        {
            Configuration = configuration;
            ExecutionRuntimeState = executionRuntimeState;
            DatabaseCapacityService = databaseCapacityService;
            DatabaseCapacityProvider = databaseCapacityProvider;
        }

        public async Task<IActionResult> OnGetAsync()
        {
            if (TryShowDatabaseMaintenancePage())
                return Page();

            try
            {
                await SetViewData();

                if (ShowDatabaseCapacity)
                {
                    try { DatabaseCapacity = await DatabaseCapacityService.GetDashboardAsync(User); }
                    catch { DatabaseCapacity = null; }
                }

                App_Identity = await NodeContext.App_Identity.OrderBy(i => i.UserName).SingleOrDefaultAsync();

                if (App_Identity == null)
                {
                    NodeSettings nodeSettings = new NodeSettings(NodeContext);

                    if (nodeSettings.IsFirstUse)
                    {
                        if (!string.IsNullOrWhiteSpace(
                            Configuration["Hosting:BootstrapAdministratorEmail"]))
                        {
                            return RedirectToPage("/Account/Register",
                                new { area = "Identity" });
                        }

                        await NodeContext.InitializeNode();
                    }

                    if (!nodeSettings.IsCommissioned)
                        return RedirectToPage("/Admin/Manager/Index");
                    else
                        throw new Exception("Initialisation error");
                }
                else
                {
                    if (User.Identity?.IsAuthenticated == true)
                    {
                        FinancialPeriods periods = new(NodeContext);
                        CurrentPeriod = $"{periods.ActiveYearDesc}-{periods.ActiveMonthName}";
                        SqlNodeVersion = Configuration.GetSection("Settings")["SqlNodeVersion"];
                        WebVersion = Configuration.GetSection("Settings")["WebVersion"];

                        if (ShowDatabaseDetails)
                        {
                            DatabaseName = NodeContext.Database.GetDbConnection().Database;
                            DatabaseVersion = await NodeContext.App_Version
                                .Select(version => version.VersionString)
                                .SingleOrDefaultAsync();
                        }
                    }
                    return Page();
                }
            }
            catch (SqlException) when (TryShowDatabaseMaintenancePage())
            {
                return Page();
            }
            catch (Exception e)
            {
                await NodeContext.ErrorLog(e);
                throw;
            }

        }

        bool TryShowDatabaseMaintenancePage()
        {
            if (!ExecutionRuntimeState.TryGetActiveDatabaseMaintenance(out var execution))
                return false;

            IsDatabaseMaintenanceActive = true;
            MaintenanceExecutionCode = execution.ExecutionCode;
            DatabaseMaintenanceMessage = string.IsNullOrWhiteSpace(execution.ProgressMessage)
                ? "Synthetic demo data installation is re-initialising the database."
                : execution.ProgressMessage;

            ViewData["CompanyName"] = "Trade Control";
            return true;
        }
    }
}
