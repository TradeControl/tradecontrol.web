using System;
using System.Net.Http;
using Azure.Identity;
using Azure.Storage.Blobs;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using TradeControl.Tax.UK.Adapters.Submission.TransactionEngine;
using TradeControl.Web.AppServices.Execution;
using TradeControl.Web.AppServices.CategoryTree;
using TradeControl.Web.AppServices.InvoiceRegister;
using TradeControl.Web.AppServices.TaxHub;
using TradeControl.Web.AppServices.TaxHub.CompaniesHouse;
using TradeControl.Web.AppServices.TaxHub.CorporationTax;
using TradeControl.Web.AppServices.TaxHub.Vat;
using TradeControl.Web.Tenancy;
using TradeControl.Web.Mail;
using TradeControl.Web.AppServices.BackupRecovery;
using TradeControl.Web.AppServices.DatabaseCapacity;
using TradeControl.Web.AppServices.SupportWorkflow;
using Azure.Core;

namespace TradeControl.Web.AppServices
{
    /// <summary>
    /// Dependency injection registration helpers for Blazor-related features.
    /// Keep Blazor-related service wiring centralized to avoid scattering module-specific registrations in <c>Startup</c>.
    /// </summary>
    public static class ServiceCollectionExtensions
    {
        public static IServiceCollection AddAppServices(this IServiceCollection services,
            IConfiguration configuration)
        {
            services.AddOptions<SupportWorkflowOptions>()
                .Bind(configuration.GetSection(SupportWorkflowOptions.SectionName))
                .Validate(options => !string.IsNullOrWhiteSpace(options.CatalogueConnectionStringName),
                    "The support workflow catalogue connection name is required.")
                .Validate(options => options.NotificationMaximumAttempts is >= 1 and <= 10,
                    "Support notification attempts must be between 1 and 10.")
                .Validate(options => options.NotificationRetryDelaySeconds is >= 30 and <= 3600,
                    "Support notification retry delay must be between 30 and 3600 seconds.")
                .Validate(options => options.NotificationClaimLeaseSeconds is >= 60 and <= 3600
                    && options.NotificationClaimLeaseSeconds >= options.NotificationRetryDelaySeconds,
                    "Support notification claim lease must be between 60 and 3600 seconds and no shorter than the retry delay.")
                .Validate(options => options.NotificationWorkerPollSeconds is >= 10 and <= 300,
                    "Support notification polling must be between 10 and 300 seconds.")
                .ValidateOnStart();
            services.AddScoped<ISupportRequestService, SupportRequestService>();
            services.AddScoped<SupportNotificationRetryService>();
            services.AddHostedService<SupportNotificationRetryWorker>();
            services.AddOptions<DatabaseCapacityOptions>()
                .Bind(configuration.GetSection(DatabaseCapacityOptions.SectionName))
                .Validate(options => options.BasicSafetyThresholdGb is > 0 and <= 1.6m,
                    "The Basic safety threshold must be greater than zero and no more than 1.6 GB.")
                .Validate(options => options.WorkerPollSeconds is >= 5 and <= 300,
                    "The database capacity polling interval must be between 5 and 300 seconds.")
                .Validate(options => !options.Azure.Enabled
                    || (!string.IsNullOrWhiteSpace(options.Azure.CatalogueConnectionStringName)
                        && Uri.TryCreate(options.Azure.ManagementEndpoint, UriKind.Absolute, out _)
                        && options.Azure.BasicDailyGbp > 0 && options.Azure.S0DailyGbp > 0
                        && options.Azure.S1DailyGbp > 0 && options.Azure.S2DailyGbp > 0),
                    "Enabled Azure database capacity requires a catalogue connection, endpoint and positive Basic/S0/S1/S2 rates.")
                .ValidateOnStart();
            services.AddOptions<BackupRecoveryOptions>()
                .Bind(configuration.GetSection(BackupRecoveryOptions.SectionName))
                .Validate(options => options.RecoveryPointObjectiveMinutes is null or > 0,
                    "The recovery point objective must be a positive number of minutes.")
                .Validate(options => options.RecoveryTimeObjectiveMinutes is null or > 0,
                    "The recovery time objective must be a positive number of minutes.")
                .Validate(options => options.LastSuccessfulExerciseDurationMinutes is null or > 0,
                    "The last recovery exercise duration must be a positive number of minutes.")
                .Validate(options => options.LastSuccessfulExercisePointAgeMinutes is null or >= 0,
                    "The last recovery exercise point age cannot be negative.")
                .Validate(options =>
                    new object?[]
                    {
                        options.LastSuccessfulExerciseAtUtc,
                        options.LastSuccessfulExerciseDurationMinutes,
                        options.LastSuccessfulExercisePointAgeMinutes
                    }.All(value => value is null)
                    || new object?[]
                    {
                        options.LastSuccessfulExerciseAtUtc,
                        options.LastSuccessfulExerciseDurationMinutes,
                        options.LastSuccessfulExercisePointAgeMinutes
                    }.All(value => value is not null),
                    "Published recovery exercise evidence requires its completion time, duration and recovery-point age together.")
                .Validate(options => options.NextExerciseDueAtUtc is null
                    || options.LastSuccessfulExerciseAtUtc is null
                    || options.NextExerciseDueAtUtc > options.LastSuccessfulExerciseAtUtc,
                    "The next recovery exercise must be due after the last successful exercise.")
                .ValidateOnStart();
            services.AddScoped<IDatabaseInformationReader, SqlDatabaseInformationReader>();
            services.AddScoped<IDatabaseCapacityProtection, DatabaseCapacityProtection>();
            services.AddSingleton<IDatabaseCapacityDashboardCache, DatabaseCapacityDashboardCache>();
            services.AddSingleton<DatabaseCapacityRequestCoordinator>();
            services.AddScoped<IDatabaseCapacityService, DatabaseCapacityService>();
            services.AddScoped<DatabaseCapacityRequestProcessor>();
            if (configuration.GetValue<bool>($"{DatabaseCapacityOptions.SectionName}:Azure:Enabled"))
            {
                services.AddSingleton<TokenCredential>(_ => new DefaultAzureCredential(
                    new DefaultAzureCredentialOptions { ExcludeInteractiveBrowserCredential = true }));
                services.AddHttpClient<AzureDatabaseCapacityProvider>();
                services.AddHttpClient<AzureBackupRecoveryProvider>();
                services.AddScoped<IAzureDatabaseCapacityTargetResolver,
                    CatalogueAzureDatabaseCapacityTargetResolver>();
                services.AddScoped<IDatabaseCapacityRequestStore, CatalogueDatabaseCapacityRequestStore>();
                services.AddScoped<IDatabaseCapacityProvider>(provider =>
                    provider.GetRequiredService<AzureDatabaseCapacityProvider>());
                services.AddScoped<IBackupRecoveryProvider>(provider =>
                    provider.GetRequiredService<AzureBackupRecoveryProvider>());
                services.AddHostedService<DatabaseCapacityWorker>();
            }
            else
            {
                services.AddScoped<IDatabaseCapacityRequestStore, NotManagedDatabaseCapacityRequestStore>();
                services.AddScoped<IDatabaseCapacityProvider, NotManagedDatabaseCapacityProvider>();
                services.AddScoped<IBackupRecoveryProvider, NotManagedBackupRecoveryProvider>();
            }
            services.AddOptions<CorporationTaxTransactionEngineOptions>()
                .Bind(configuration.GetSection(CorporationTaxTransactionEngineOptions.SectionName))
                .Validate(options => options.TimeoutSeconds is >= 1 and <= 600,
                    "Corporation Tax Transaction Engine timeout must be between 1 and 600 seconds.")
                .Validate(options => !options.IsEnabled
                    || (!string.IsNullOrWhiteSpace(options.Product)
                        && !string.IsNullOrWhiteSpace(options.ProductVersion)
                        && !string.IsNullOrWhiteSpace(options.VendorId)),
                    "Enabled Corporation Tax submission requires a bounded product identity.")
                .ValidateOnStart();
            services.AddSingleton<CorporationTaxFakeAuthorityState>();
            services.AddTransient<CorporationTaxFakeAuthorityHandler>();
            services.AddHttpClient(CorporationTaxTransactionEngineService.HttpClientName)
                .ConfigurePrimaryHttpMessageHandler(provider =>
                    configuration.GetValue<CorporationTaxTransactionEngineMode>(
                        $"{CorporationTaxTransactionEngineOptions.SectionName}:Mode")
                        == CorporationTaxTransactionEngineMode.DevelopmentFake
                        ? provider.GetRequiredService<CorporationTaxFakeAuthorityHandler>()
                        : new SocketsHttpHandler
                        {
                            AllowAutoRedirect = false,
                            AutomaticDecompression = System.Net.DecompressionMethods.None,
                            UseCookies = false
                        });
            services.Configure<TenantHostingOptions>(configuration.GetSection(TenantHostingOptions.SectionName));
            services.AddOptions<PlatformEmailOptions>()
                .Bind(configuration.GetSection(PlatformEmailOptions.SectionName))
                .Validate(options => !options.Enabled || options.IsValid(),
                    "Enabled platform email requires an authenticated SMTP host, credentials, sender and mandatory TLS mode.")
                .ValidateOnStart();
            services.AddSingleton<IPlatformEmailSender, PlatformSmtpEmailSender>();
            services.AddSingleton<ICatalogueTenantSource, SqlCatalogueTenantSource>();
            services.AddSingleton<ITenantDirectory>(provider =>
            {
                var options = provider.GetRequiredService<IOptions<TenantHostingOptions>>().Value;
                if (options.SharedHostEnabled)
                {
                    if (options.DirectorySource != TenantDirectorySource.Catalogue)
                        throw new InvalidOperationException(
                            "Shared-host mode requires the catalogue tenant directory.");
                    return ActivatorUtilities.CreateInstance<CatalogueTenantDirectory>(provider);
                }

                if (options.DirectorySource != TenantDirectorySource.Configuration)
                    throw new InvalidOperationException(
                        "Single-tenant mode requires the configured tenant directory.");
                return ActivatorUtilities.CreateInstance<ConfiguredTenantDirectory>(provider);
            });
            services.AddSingleton<TenantAmbientContext>();
            services.AddScoped<ITenantContext, TenantContext>();
            services.AddScoped<IDbContextFactory<Data.NodeContext>, TenantNodeContextFactory>();
            services.AddScoped<IBusinessClock, BusinessClock>();
            services.AddScoped<ITemplateTreeProvider, TemplateTreeProvider>();
            services.AddScoped<ITemplateInvoicesService, TemplateInvoicesService>();
            services.AddScoped<ITemplateSystemService, TemplateSystemService>();
            services.AddScoped<IInvoiceTypeLookup, InvoiceTypeLookup>();
            services.AddScoped<ITaxConfiguratorService, TaxConfiguratorService>();
            services.AddScoped<ITaxHubService, TaxHubService>();
            services.AddScoped<ICompaniesHouseReadinessService, CompaniesHouseReadinessService>();
            services.AddSingleton<ICompaniesHouseDraftPdfRenderer, CompaniesHouseDraftPdfRenderer>();
            services.AddSingleton<ICompaniesHouseFilingAuthorisationPolicy,
                CompaniesHouseFilingAuthorisationPolicy>();
            services.AddScoped<ICompaniesHouseWorkflowIdentityAccessor,
                CompaniesHouseWorkflowIdentityAccessor>();
            if (configuration.GetValue<CompaniesHousePersistenceMode>(
                    $"{CompaniesHouseProductHostOptions.SectionName}:PersistenceMode")
                == CompaniesHousePersistenceMode.AzureManaged)
            {
                services.AddSingleton(provider =>
                {
                    var options = provider.GetRequiredService<IOptions<CompaniesHouseProductHostOptions>>().Value;
                    var credential = new DefaultAzureCredential(new DefaultAzureCredentialOptions
                    {
                        ExcludeInteractiveBrowserCredential = true
                    });
                    var service = new BlobServiceClient(new Uri(options.EvidenceBlobServiceUri!), credential);
                    return service.GetBlobContainerClient(options.EvidenceContainerName);
                });
                services.AddScoped<AzureCompaniesHousePersistence>();
                services.AddScoped<ICompaniesHouseWorkflowStore>(provider =>
                    provider.GetRequiredService<AzureCompaniesHousePersistence>());
                services.AddScoped<ICompaniesHouseProtectedContentStore>(provider =>
                    provider.GetRequiredService<AzureCompaniesHousePersistence>());
                services.AddScoped<ICompaniesHousePersistenceProbe>(provider =>
                    provider.GetRequiredService<AzureCompaniesHousePersistence>());
                services.AddScoped<ICompaniesHousePreparationReviewService,
                    CompaniesHousePreparationReviewService>();
                services.AddScoped<ICompaniesHouseAccountsSnapshotService,
                    CompaniesHouseAccountsSnapshotService>();
                services.AddScoped<ICompaniesHouseSubmissionStagingService,
                    CompaniesHouseSubmissionStagingService>();
                services.AddScoped<ICompaniesHouseFilingContinuationService,
                    CompaniesHouseFilingContinuationService>();
                services.AddScoped<ICorporationTaxFilingScopeResolver,
                    CorporationTaxFilingScopeResolver>();
                services.AddScoped<ICorporationTaxReviewStore,
                    AzureCorporationTaxReviewStore>();
                services.AddScoped<ICorporationTaxCalculationReviewService,
                    CorporationTaxCalculationReviewService>();
                services.AddScoped<ICorporationTaxPreparationStore,
                    AzureCorporationTaxPreparationStore>();
                services.AddScoped<ICorporationTaxPreparationService,
                    CorporationTaxPreparationService>();
                services.AddScoped<ICorporationTaxApprovalStore,
                    AzureCorporationTaxApprovalStore>();
                services.AddScoped<ICorporationTaxApprovalService,
                    CorporationTaxApprovalService>();
                services.AddScoped<ITransactionEngineConversationStore,
                    AzureCorporationTaxTransactionStore>();
                services.AddScoped<TradeControl.Tax.UK.Adapters.Submission.Audit.ISubmissionContentStore,
                    CorporationTaxTransactionEngineContentStore>();
                services.AddScoped<ICorporationTaxTransactionEngineService,
                    CorporationTaxTransactionEngineService>();
                var transactionEngineMode = configuration.GetValue<CorporationTaxTransactionEngineMode>(
                    $"{CorporationTaxTransactionEngineOptions.SectionName}:Mode");
                if (transactionEngineMode == CorporationTaxTransactionEngineMode.DevelopmentFake
                    || transactionEngineMode == CorporationTaxTransactionEngineMode.Production
                        && configuration.GetValue<bool>(
                            $"{CorporationTaxTransactionEngineOptions.SectionName}:FamilyGateEnabled"))
                    services.AddHostedService<CorporationTaxTransactionEngineWorker>();
                var companiesHouseDispatchMode = configuration.GetValue<CompaniesHouseDispatchMode>(
                    $"{CompaniesHouseProductHostOptions.SectionName}:DispatchMode");
                if (companiesHouseDispatchMode is CompaniesHouseDispatchMode.OfficialTestSingleSend
                    or CompaniesHouseDispatchMode.ProductionSingleSend)
                {
                    services.AddScoped<ICompaniesHouseAuthorityIdentifierSource,
                        AzureCompaniesHouseAuthorityIdentifierSource>();
                    if (companiesHouseDispatchMode == CompaniesHouseDispatchMode.OfficialTestSingleSend)
                    {
                        services.AddSingleton<ICompaniesHouseSubmissionMaterializer,
                            CompaniesHouseOfficialTestSubmissionMaterializer>();
                        services.AddSingleton<ICompaniesHouseSubmissionExchange,
                            CompaniesHouseOfficialTestSubmissionExchange>();
                        services.AddSingleton<ICompaniesHouseStatusRequestMaterializer,
                            CompaniesHouseOfficialTestStatusRequestMaterializer>();
                        services.AddSingleton<ICompaniesHouseStatusExchange,
                            CompaniesHouseOfficialTestStatusExchange>();
                    }
                    else
                    {
                        services.AddSingleton<ICompaniesHouseSubmissionMaterializer,
                            CompaniesHouseProductionSubmissionMaterializer>();
                        services.AddSingleton<ICompaniesHouseSubmissionExchange,
                            CompaniesHouseProductionSubmissionExchange>();
                        services.AddSingleton<ICompaniesHouseStatusRequestMaterializer,
                            CompaniesHouseProductionStatusRequestMaterializer>();
                        services.AddSingleton<ICompaniesHouseStatusExchange,
                            CompaniesHouseProductionStatusExchange>();
                    }
                    services.AddScoped<ITenantFilingLockService,
                        CatalogueTenantFilingLockService>();
                    services.AddScoped<ICompaniesHouseSubmissionDispatchService,
                        CompaniesHouseSubmissionDispatchService>();
                    services.AddSingleton<ICompaniesHouseStatusTransactionIdSource,
                        CompaniesHouseStatusTransactionIdSource>();
                    services.AddScoped<ICompaniesHouseSubmissionStatusService,
                        CompaniesHouseSubmissionStatusService>();
                }
                else
                {
                    services.AddScoped<ICompaniesHouseSubmissionStatusService,
                        DisabledCompaniesHouseSubmissionStatusService>();
                }
            }
            else
            {
                services.AddScoped<ICompaniesHousePreparationReviewService,
                    DisabledCompaniesHousePreparationReviewService>();
                services.AddScoped<ICompaniesHouseFilingContinuationService,
                    DisabledCompaniesHouseFilingContinuationService>();
                services.AddScoped<ICorporationTaxFilingScopeResolver,
                    DisabledCorporationTaxFilingScopeResolver>();
                services.AddScoped<ICorporationTaxCalculationReviewService,
                    DisabledCorporationTaxCalculationReviewService>();
                services.AddScoped<ICompaniesHouseSubmissionStatusService,
                    DisabledCompaniesHouseSubmissionStatusService>();
            }
            services.AddHttpContextAccessor();
            services.AddScoped<IVatWorkflowIdentityAccessor, VatWorkflowIdentityAccessor>();
            services.AddScoped<IVatSubmissionGate, VatSubmissionGate>();
            services.AddSingleton<IVatAuthorityDispatchContextFactory, VatAuthorityDispatchContextFactory>();
            services.AddSingleton<TimeProvider>(TimeProvider.System);
            services.AddSingleton<IVatFraudContextReferenceStore, VatFraudContextReferenceStore>();
            if (configuration.GetValue<VatPersistenceMode>(
                    $"{VatProductHostOptions.SectionName}:PersistenceMode") == VatPersistenceMode.AzureManaged)
            {
                services.AddScoped(provider =>
                {
                    var options = provider.GetRequiredService<IOptions<VatProductHostOptions>>().Value;
                    var credential = new DefaultAzureCredential(new DefaultAzureCredentialOptions
                    {
                        ExcludeInteractiveBrowserCredential = true
                    });
                    var service = new BlobServiceClient(new Uri(options.EvidenceBlobServiceUri!), credential);
                    var container = service.GetBlobContainerClient(options.EvidenceContainerName);
                    return new AzureVatPersistence(container,
                        provider.GetRequiredService<Microsoft.AspNetCore.DataProtection.IDataProtectionProvider>(),
                        provider.GetRequiredService<TimeProvider>());
                });
                services.AddScoped<IVatPersistenceProbe>(provider =>
                    provider.GetRequiredService<AzureVatPersistence>());
            }
            services.AddScoped<VatHmrcConnectionService>();
            services.AddScoped<IVatHmrcConnectionService>(provider =>
                provider.GetRequiredService<VatHmrcConnectionService>());
            services.AddScoped<IVatFraudHeaderValidationService>(provider =>
                provider.GetRequiredService<VatHmrcConnectionService>());
            services.AddScoped<IVatAuthorityObligationSource>(provider =>
                provider.GetRequiredService<VatHmrcConnectionService>());
            services.AddScoped<IVatAuthorityReturnReadbackSource>(provider =>
                provider.GetRequiredService<VatHmrcConnectionService>());
            services.AddScoped<IVatFraudContextCapture, VatFraudContextCapture>();
            services.AddSingleton<VatObligationReconciler>();
            services.AddScoped<IVatObligationWorkspaceService, VatObligationWorkspaceService>();
            services.AddScoped<ICategoryTreeStatutoryEvidenceSource,
                CategoryTreeStatutoryEvidenceSource>();
            services.AddScoped<ICategoryTreeSubmissionLockService,
                CategoryTreeSubmissionLockService>();
            services.AddScoped<IVatReturnReviewService, VatReturnReviewService>();
            services.AddScoped<IVatApprovedReturnResolver>(provider =>
                provider.GetRequiredService<IVatReturnReviewService>() as IVatApprovedReturnResolver
                ?? throw new InvalidOperationException("The VAT approval resolver is unavailable."));
            services.AddScoped<IVatApprovalEvidenceSource>(provider =>
                provider.GetRequiredService<IVatReturnReviewService>() as IVatApprovalEvidenceSource
                ?? throw new InvalidOperationException("The VAT approval evidence source is unavailable."));
            if (configuration.GetValue<bool>($"{VatProductHostOptions.SectionName}:Enabled")
                && configuration.GetValue<bool>($"{VatProductHostOptions.SectionName}:ReviewEnabled")
                && configuration.GetValue<VatPersistenceMode>(
                    $"{VatProductHostOptions.SectionName}:PersistenceMode") is VatPersistenceMode.DevelopmentFiles
                    or VatPersistenceMode.AzureManaged)
                services.AddScoped<IVatFilingHistoryService, VatFilingHistoryService>();
            else
                services.AddScoped<IVatFilingHistoryService, DisabledVatFilingHistoryService>();
            services.AddScoped<IVatAuthorityReturnSubmission>(provider =>
                provider.GetRequiredService<VatHmrcConnectionService>());
            services.AddScoped<IVatReturnSubmissionService, VatReturnSubmissionService>();
            services.AddSingleton<IVatFilingAuthorisationPolicy, VatFilingAuthorisationPolicy>();
            services.AddScoped<ISubjectBrowserService, SubjectBrowserService>();
            services.AddScoped<ISubjectEnquiryService, SubjectEnquiryService>();
            services.AddScoped<ICashManagerService, CashManagerService>();
            services.AddScoped<ICategoryTreeChangeControlService, CategoryTreeChangeControlService>();
            // The statement and its payment editor are sibling Blazor components and can load
            // concurrently. Give each service its own tenant context instead of sharing the
            // circuit-scoped NodeContext (DbContext does not support concurrent operations).
            services.AddScoped<ICashNamespaceResolver>(provider =>
                new CashNamespaceResolver(
                    provider.GetRequiredService<IDbContextFactory<Data.NodeContext>>().CreateDbContext()));
            services.AddScoped<ICashStatementQueryService>(provider =>
                new CashStatementQueryService(
                    provider.GetRequiredService<IDbContextFactory<Data.NodeContext>>().CreateDbContext(),
                    provider.GetRequiredService<ICashNamespaceResolver>()));
            services.AddScoped<ICashStatementPaymentMaintenanceService>(provider =>
                new CashStatementPaymentMaintenanceService(
                    provider.GetRequiredService<IDbContextFactory<Data.NodeContext>>().CreateDbContext()));
            services.AddOptions<CashStatementGenerationOptions>()
                .Bind(configuration.GetSection(CashStatementGenerationOptions.SectionName))
                .ValidateOnStart();
            services.AddSingleton<IValidateOptions<CashStatementGenerationOptions>,
                CashStatementGenerationOptionsValidator>();
            services.AddSingleton<CashStatementGenerationGate>();
            services.AddScoped<ICashStatementSourceResolver, ConfiguredCashStatementSourceResolver>();
            services.AddScoped<ICashStatementExporter, CashStatementExporter>();
            services.AddScoped<ICashStatementFailureReporter, NodeCashStatementFailureReporter>();
            services.AddScoped<ICashStatementGenerationService, CashStatementGenerationService>();
            services.AddScoped<ICashPaymentsWorkspaceService, CashPaymentsWorkspaceService>();
            services.AddScoped<ICashAssetsWorkspaceService, CashAssetsWorkspaceService>();
            services.AddScoped<ICashTransfersWorkspaceService, CashTransfersWorkspaceService>();
            services.AddScoped<ICashAccountMaintenanceService, CashAccountMaintenanceService>();
            services.AddScoped<IInvoiceRegisterQueryBuilder, InvoiceRegisterQueryBuilder>();
            services.AddScoped<IInvoiceFormattingService, InvoiceFormattingService>();
            services.AddScoped<IInvoiceRegisterLookupService, InvoiceRegisterLookupService>();
            services.AddScoped<IInvoiceRegisterService, InvoiceRegisterService>();
            services.AddScoped<IInvoiceRegisterWorkflowService, InvoiceRegisterWorkflowService>();
            services.AddScoped<ICustomerExitDataSource, EfCustomerExitDataSource>();
            services.AddScoped<ICustomerExitAudit, CustomerExitAudit>();
            services.AddScoped<ICustomerExitArchiveService, CustomerExitArchiveService>();

            services.AddSingleton<ExecutionRuntimeStore>();
            services.AddScoped<IExecutionRuntimeState, ExecutionRuntimeState>();
            services.AddScoped<ISyntheticDatasetPolicy, SyntheticDatasetPolicy>();
            services.AddScoped<IExecutionQueue, ExecutionQueue>();
            services.AddScoped<IExecutionHandler, SyntheticDatasetExecutionHandler>();
            services.AddHostedService<ExecutionWorker>();

            return services;
        }
    }
}
