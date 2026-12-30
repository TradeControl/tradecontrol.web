using System.Xml.Linq;
using System.Text;
using System.Text.Json;
using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Net;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using TradeControl.Web.AppServices.TaxHub.CompaniesHouse;
using TradeControl.Web.AppServices.TaxHub.CorporationTax;
using TradeControl.Web.AppServices.TaxHub;
using TradeControl.Web.AppServices.TaxHub.Vat;
using TradeControl.Web.AppServices.CategoryTree;
using TradeControl.Web.Authorization;
using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using TradeControl.Web.Controllers;
using TradeControl.Web.Data;
using TradeControl.Web.Models;
using TradeControl.Web.Tenancy;
using TradeControl.Web.Pages.Tax.Hub.Models;
using TradeControl.Tax.UK.Hmrc.Vat.v1_0.Returns;
using TradeControl.Tax.UK.Application.DataProvision;
using TradeControl.Tax.UK.Application.Preparation;
using TradeControl.Tax.UK.Application.StatutoryEvidence;
using TradeControl.Tax.UK.CompaniesHouse.Accounts.Tis6_0;
using TradeControl.Web.AppServices;
using TradeControl.Web.AppServices.DatabaseCapacity;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Azure.Core;

if (await ApplicantRestartProof.TryRunChildAsync(args))
    return;

var assertions = 0;
void Assert(bool condition, string message)
{
    assertions++;
    if (!condition) throw new InvalidOperationException(message);
}

async Task AssertThrowsAsync<TException>(Func<Task> action, string message)
    where TException : Exception
{
    assertions++;
    try
    {
        await action();
    }
    catch (TException)
    {
        return;
    }
    throw new InvalidOperationException(message);
}

void AssertThrows<TException>(Action action, string message)
    where TException : Exception
{
    assertions++;
    try
    {
        action();
    }
    catch (TException)
    {
        return;
    }
    throw new InvalidOperationException(message);
}

var root = FindRoot(AppContext.BaseDirectory);
var nonAzureServices = new ServiceCollection();
var nonAzureSettings = new Dictionary<string, string?>
{
    ["DatabaseCapacity:Azure:Enabled"] = "false",
    ["Tenancy:DefaultTenantReference"] = "11111111-1111-1111-1111-111111111111",
    ["Tenancy:DefaultConnectionStringName"] = "TCNodeContext",
    ["ConnectionStrings:TCNodeContext"] = "Server=(local);Database=unused;Integrated Security=true;TrustServerCertificate=true"
};
var nonAzureConfiguration = new ConfigurationBuilder().AddInMemoryCollection(
    nonAzureSettings).Build();
nonAzureServices.AddAppServices(nonAzureConfiguration);
Assert(nonAzureServices.Any(item => item.ServiceType == typeof(IDatabaseCapacityProvider)
        && item.ImplementationType == typeof(NotManagedDatabaseCapacityProvider)),
    "A non-Azure deployment did not register the explicit not-managed capacity provider.");
Assert(!nonAzureServices.Any(item => item.ServiceType == typeof(TokenCredential)
        || item.ImplementationType == typeof(DatabaseCapacityWorker)),
    "A non-Azure deployment registered Azure credentials or capacity polling.");
using (var nonAzureHost = new HostBuilder()
    .ConfigureAppConfiguration(builder => builder.AddInMemoryCollection(nonAzureSettings))
    .ConfigureServices((context, services) => services.AddAppServices(context.Configuration))
    .Build())
{
    await nonAzureHost.StartAsync();
    using var scope = nonAzureHost.Services.CreateScope();
    Assert(scope.ServiceProvider.GetRequiredService<IDatabaseCapacityProvider>()
            is NotManagedDatabaseCapacityProvider,
        "A non-Azure host could not start and resolve the not-managed capacity capability.");
    await nonAzureHost.StopAsync();
}

var capacityAdmin = new ClaimsPrincipal(new ClaimsIdentity(
    [new Claim(ClaimTypes.Name, "capacity-admin"),
     new Claim(ClaimTypes.NameIdentifier, "22222222-2222-2222-2222-222222222222"),
     new Claim(ClaimTypes.Role, Constants.AdministratorsRole)],
    "tests"));
var capacityInformation = new StubDatabaseInformationReader(
    new DatabaseInformation(0.24m, 0.50m, 2m, DatabaseHealthState.Healthy,
        new DateTimeOffset(2026, 12, 10, 14, 20, 0, TimeSpan.Zero)));
var capacityStore = new StubDatabaseCapacityRequestStore();
var capacityProtection = new StubDatabaseCapacityProtection();
var capacityCache = new StubDatabaseCapacityDashboardCache();
using var capacityTenant = new TenantContext();
capacityTenant.Bind(new TenantDescriptor(Guid.NewGuid(), "capacity.example.test", "Capacity Test",
    "Server=(local);Database=capacity-test;Integrated Security=true;TrustServerCertificate=true"));
var unmanagedCapacityService = new DatabaseCapacityService(capacityInformation,
    new NotManagedDatabaseCapacityProvider(), capacityStore,
    capacityProtection, capacityCache, capacityTenant,
    Options.Create(new DatabaseCapacityOptions()));
var unmanagedDashboard = await unmanagedCapacityService.GetDashboardAsync(capacityAdmin);
Assert(!unmanagedDashboard.Provider.IsManaged && unmanagedDashboard.BasicEligible
       && unmanagedDashboard.Database.UsedGb == 0.24m,
    "Provider-neutral size, health or the not-managed capability state was not preserved.");
await AssertThrowsAsync<System.Security.SecurityException>(() => unmanagedCapacityService.GetDashboardAsync(
        new ClaimsPrincipal(new ClaimsIdentity())),
    "A non-admin principal received database capacity details.");
var capacityBrowserContractNames = typeof(DatabaseCapacityDashboard).GetProperties()
    .Concat(typeof(ProviderCapacityStatus).GetProperties())
    .Concat(typeof(CapacityRequest).GetProperties())
    .Concat(typeof(DatabaseCapacityProfileDefinition).GetProperties())
    .Select(property => property.Name).ToArray();
Assert(!capacityBrowserContractNames.Any(name => name.Contains("Subscription", StringComparison.OrdinalIgnoreCase)
        || name.Contains("ResourceGroup", StringComparison.OrdinalIgnoreCase)
        || name.Contains("ServerName", StringComparison.OrdinalIgnoreCase)
        || name.Contains("DatabaseName", StringComparison.OrdinalIgnoreCase)
        || name.Contains("OperationReference", StringComparison.OrdinalIgnoreCase)),
    "A provider-specific Azure resource or operation identifier reached the capacity browser contract.");
await AssertThrowsAsync<InvalidOperationException>(() => unmanagedCapacityService.RequestAsync(
        capacityAdmin, DatabaseCapacityProfile.S0),
    "A forged scaling request was accepted without a scaling capability.");

var managedCapacityProvider = new StubDatabaseCapacityProvider(DatabaseCapacityProfile.Basic);
using (var azureS0 = JsonDocument.Parse("""
    {"sku":{"name":"Standard","tier":"Standard"},
     "properties":{"currentServiceObjectiveName":"S0","status":"Online","maxSizeBytes":10737418240}}
    """))
{
    Assert(AzureDatabaseCapacityProvider.ParseProfile(azureS0.RootElement)
            == DatabaseCapacityProfile.S0,
        "Azure SQL S0 was not resolved from currentServiceObjectiveName when sku.name was Standard.");
    Assert(AzureDatabaseCapacityProvider.ParseMaximumBytes(azureS0.RootElement)
            == DatabaseCapacityLimits.ToBytes(10),
        "Azure SQL maxSizeBytes was not resolved into the capacity contract.");
}
foreach (var expectedProfile in new[] { DatabaseCapacityProfile.S1, DatabaseCapacityProfile.S2 })
{
    using var azureStandard = JsonDocument.Parse(
        $"{{\"sku\":{{\"name\":\"Standard\",\"tier\":\"Standard\"}},"
        + $"\"properties\":{{\"currentServiceObjectiveName\":\"{expectedProfile}\","
        + "\"status\":\"Online\",\"maxSizeBytes\":21474836480}}");
    Assert(AzureDatabaseCapacityProvider.ParseProfile(azureStandard.RootElement) == expectedProfile,
        $"Azure SQL {expectedProfile} was not resolved from currentServiceObjectiveName.");
}
var managedCapacityService = new DatabaseCapacityService(capacityInformation,
    managedCapacityProvider, capacityStore, capacityProtection, capacityCache, capacityTenant,
    Options.Create(new DatabaseCapacityOptions()));
var scaleUp = await managedCapacityService.RequestAsync(capacityAdmin, DatabaseCapacityProfile.S0, 10);
Assert(scaleUp.PreviousProfile == DatabaseCapacityProfile.Basic
       && scaleUp.TargetProfile == DatabaseCapacityProfile.S0
       && scaleUp.PreviousMaximumBytes == DatabaseCapacityLimits.BasicMaximumBytes
       && scaleUp.TargetMaximumBytes == DatabaseCapacityLimits.ToBytes(10)
       && scaleUp.SealedHourlyGbp == 0.4613m / 24m,
    "The Basic-to-S0 request did not seal its selected size, shadow rate or profile transition.");
await AssertThrowsAsync<InvalidOperationException>(() => managedCapacityService.RequestAsync(
        capacityAdmin, DatabaseCapacityProfile.S0, 10),
    "A duplicate capacity request was accepted while another request was active.");
var capacityProcessor = new DatabaseCapacityRequestProcessor(capacityStore,
    managedCapacityProvider, capacityInformation, capacityProtection,
    Options.Create(new DatabaseCapacityOptions()), new DatabaseCapacityRequestCoordinator());
await capacityProcessor.ProcessOnceAsync();
await capacityProcessor.ProcessOnceAsync();
capacityInformation.Value = capacityInformation.Value with { MaximumGb = 10m };
await capacityProcessor.ProcessOnceAsync();
Assert(capacityStore.LastState == DatabaseCapacityRequestState.Completed
       && managedCapacityProvider.CurrentProfile == DatabaseCapacityProfile.S0
       && managedCapacityProvider.MaximumBytes == DatabaseCapacityLimits.ToBytes(10),
    "The combined Basic-to-S0 size request was not polled and post-change verified.");
var sizeIncrease = await managedCapacityService.RequestAsync(
    capacityAdmin, DatabaseCapacityProfile.S0, 20);
Assert(sizeIncrease.PreviousProfile == DatabaseCapacityProfile.S0
       && sizeIncrease.TargetProfile == DatabaseCapacityProfile.S0
       && sizeIncrease.PreviousMaximumBytes == DatabaseCapacityLimits.ToBytes(10)
       && sizeIncrease.TargetMaximumBytes == DatabaseCapacityLimits.ToBytes(20),
    "The S0 size increase was not recorded as a durable capacity target.");
await capacityProcessor.ProcessOnceAsync();
await capacityProcessor.ProcessOnceAsync();
capacityInformation.Value = capacityInformation.Value with { MaximumGb = 20m };
await capacityProcessor.ProcessOnceAsync();
Assert(capacityStore.LastState == DatabaseCapacityRequestState.Completed
       && managedCapacityProvider.MaximumBytes == DatabaseCapacityLimits.ToBytes(20),
    "The S0 size request completed without Azure polling and post-change SQL size verification.");
var scaleToS1 = await managedCapacityService.RequestAsync(
    capacityAdmin, DatabaseCapacityProfile.S1, 20);
Assert(scaleToS1.PreviousProfile == DatabaseCapacityProfile.S0
       && scaleToS1.TargetProfile == DatabaseCapacityProfile.S1
       && scaleToS1.TargetMaximumBytes == DatabaseCapacityLimits.ToBytes(20)
       && scaleToS1.SealedHourlyGbp == 0.9226m / 24m,
    "The S0-to-S1 request did not seal its profile, size and shadow rate.");
await capacityProcessor.ProcessOnceAsync();
await capacityProcessor.ProcessOnceAsync();
await capacityProcessor.ProcessOnceAsync();
Assert(capacityStore.LastState == DatabaseCapacityRequestState.Completed
       && managedCapacityProvider.CurrentProfile == DatabaseCapacityProfile.S1,
    "The durable S0-to-S1 request was not polled and post-change verified.");
var scaleToS2 = await managedCapacityService.RequestAsync(
    capacityAdmin, DatabaseCapacityProfile.S2, 50);
Assert(scaleToS2.PreviousProfile == DatabaseCapacityProfile.S1
       && scaleToS2.TargetProfile == DatabaseCapacityProfile.S2
       && scaleToS2.TargetMaximumBytes == DatabaseCapacityLimits.ToBytes(50)
       && scaleToS2.SealedHourlyGbp == 2.3066m / 24m,
    "The S1-to-S2 request did not seal its profile, size and shadow rate.");
await capacityProcessor.ProcessOnceAsync();
await capacityProcessor.ProcessOnceAsync();
capacityInformation.Value = capacityInformation.Value with { MaximumGb = 50m };
await capacityProcessor.ProcessOnceAsync();
Assert(capacityStore.LastState == DatabaseCapacityRequestState.Completed
       && managedCapacityProvider.CurrentProfile == DatabaseCapacityProfile.S2
       && managedCapacityProvider.MaximumBytes == DatabaseCapacityLimits.ToBytes(50),
    "The durable S1-to-S2 request was not polled and post-change verified.");
var scaleDown = await managedCapacityService.RequestAsync(capacityAdmin, DatabaseCapacityProfile.Basic);
Assert(scaleDown.PreviousProfile == DatabaseCapacityProfile.S2
       && scaleDown.TargetProfile == DatabaseCapacityProfile.Basic,
    "The S2-to-Basic checkpoint request was not accepted for an eligible database.");
await capacityProcessor.ProcessOnceAsync();
await capacityProcessor.ProcessOnceAsync();
capacityInformation.Value = capacityInformation.Value with { MaximumGb = 2m };
await capacityProcessor.ProcessOnceAsync();
Assert(capacityStore.LastState == DatabaseCapacityRequestState.Completed
       && managedCapacityProvider.CurrentProfile == DatabaseCapacityProfile.Basic,
    "The durable S0-to-Basic request was not polled and post-change verified.");
var effectivePeriods = await capacityStore.ListEffectivePeriodsAsync();
Assert(effectivePeriods.Count == 6
       && effectivePeriods.Count(period => period.EffectiveToUtc is null) == 1
       && effectivePeriods.Single(period => period.EffectiveToUtc is null).Profile
          == DatabaseCapacityProfile.Basic,
    "Completed profile and size changes did not form a single reconstructable effective-capacity timeline.");
await AssertThrowsAsync<InvalidOperationException>(() => managedCapacityService.RequestAsync(
        capacityAdmin, DatabaseCapacityProfile.S0, 8),
    "An Azure-unsupported 8 GB S0 request was accepted instead of being rejected before submission.");
managedCapacityProvider.CurrentProfile = DatabaseCapacityProfile.S0;
var overThresholdService = new DatabaseCapacityService(
    new StubDatabaseInformationReader(new DatabaseInformation(1.51m, 1.75m, 10m,
        DatabaseHealthState.Healthy, DateTimeOffset.UtcNow)), managedCapacityProvider,
    capacityStore, capacityProtection, capacityCache, capacityTenant,
    Options.Create(new DatabaseCapacityOptions()));
await AssertThrowsAsync<InvalidOperationException>(() => overThresholdService.RequestAsync(
        capacityAdmin, DatabaseCapacityProfile.Basic),
    "A Basic demotion was accepted above the configured safety threshold.");
managedCapacityProvider.CurrentProfile = DatabaseCapacityProfile.S0;
managedCapacityProvider.MaximumBytes = DatabaseCapacityLimits.ToBytes(10);
var allocatedCapacityService = new DatabaseCapacityService(
    new StubDatabaseInformationReader(new DatabaseInformation(3m, 6m, 10m,
        DatabaseHealthState.Healthy, DateTimeOffset.UtcNow)), managedCapacityProvider,
    capacityStore, capacityProtection, capacityCache, capacityTenant,
    Options.Create(new DatabaseCapacityOptions()));
await AssertThrowsAsync<InvalidOperationException>(() => allocatedCapacityService.RequestAsync(
        capacityAdmin, DatabaseCapacityProfile.S0, 5),
    "An S0 size reduction was accepted below the allocated database file space.");
capacityProtection.BlockReason = "A protected statutory filing or reconciliation is currently active.";
await AssertThrowsAsync<InvalidOperationException>(() => managedCapacityService.RequestAsync(
        capacityAdmin, DatabaseCapacityProfile.S0),
    "A profile change was accepted while a protected statutory operation was active.");
capacityProtection.BlockReason = null;

var cachedDashboard = await managedCapacityService.GetDashboardAsync(capacityAdmin);
var fallbackService = new DatabaseCapacityService(
    new FailingDatabaseInformationReader(), managedCapacityProvider, capacityStore,
    capacityProtection, capacityCache, capacityTenant, Options.Create(new DatabaseCapacityOptions
        { ChangesEnabled = false }));
var fallbackDashboard = await fallbackService.GetDashboardAsync(capacityAdmin);
Assert(!cachedDashboard.IsFallback && fallbackDashboard.IsFallback
       && fallbackDashboard.IsStale(DateTimeOffset.UtcNow)
       && fallbackDashboard.Database == cachedDashboard.Database
       && !fallbackDashboard.ChangesEnabled,
    "A transient capacity read failure did not preserve and explicitly stale the last known dashboard.");

var concurrentStore = new StubDatabaseCapacityRequestStore();
var concurrentProvider = new StubDatabaseCapacityProvider(DatabaseCapacityProfile.Basic);
var concurrentService = new DatabaseCapacityService(capacityInformation, concurrentProvider,
    concurrentStore, capacityProtection, new StubDatabaseCapacityDashboardCache(), capacityTenant,
    Options.Create(new DatabaseCapacityOptions()));
await concurrentService.RequestAsync(capacityAdmin, DatabaseCapacityProfile.S0);
var sharedCoordinator = new DatabaseCapacityRequestCoordinator();
var firstWorker = new DatabaseCapacityRequestProcessor(concurrentStore, concurrentProvider,
    capacityInformation, capacityProtection, Options.Create(new DatabaseCapacityOptions()), sharedCoordinator);
var secondWorker = new DatabaseCapacityRequestProcessor(concurrentStore, concurrentProvider,
    capacityInformation, capacityProtection, Options.Create(new DatabaseCapacityOptions()), sharedCoordinator);
await Task.WhenAll(firstWorker.ProcessOnceAsync(), secondWorker.ProcessOnceAsync());
Assert(concurrentProvider.BeginScaleCalls == 1,
    "Two concurrent capacity workers submitted the same Azure scale request more than once.");

var capacityRecoveryStore = new StubDatabaseCapacityRequestStore();
var recoveryProvider = new StubDatabaseCapacityProvider(DatabaseCapacityProfile.Basic)
    { OperationState = ProviderOperationState.InProgress };
var recoveryService = new DatabaseCapacityService(capacityInformation, recoveryProvider,
    capacityRecoveryStore, capacityProtection, new StubDatabaseCapacityDashboardCache(), capacityTenant,
    Options.Create(new DatabaseCapacityOptions()));
await recoveryService.RequestAsync(capacityAdmin, DatabaseCapacityProfile.S0);
await capacityRecoveryStore.TryClaimAsync();
var restartedWorker = new DatabaseCapacityRequestProcessor(capacityRecoveryStore, recoveryProvider,
    capacityInformation, capacityProtection, Options.Create(new DatabaseCapacityOptions()),
    new DatabaseCapacityRequestCoordinator());
await restartedWorker.ProcessOnceAsync();
Assert(recoveryProvider.BeginScaleCalls == 0
       && capacityRecoveryStore.LastState == DatabaseCapacityRequestState.Scaling,
    "A restarted worker resubmitted while Azure already reported scaling in progress.");
recoveryProvider.CurrentProfile = DatabaseCapacityProfile.S0;
recoveryProvider.OperationState = ProviderOperationState.Ready;
await restartedWorker.ProcessOnceAsync();
Assert(recoveryProvider.BeginScaleCalls == 0
       && capacityRecoveryStore.LastState == DatabaseCapacityRequestState.Verifying,
    "A restarted worker did not reconcile an already-applied Azure profile before submission.");

var disabledProvider = new StubDatabaseCapacityProvider(DatabaseCapacityProfile.Basic);
var disabledOptions = Options.Create(new DatabaseCapacityOptions
{
    ChangesEnabled = false,
    ChangesDisabledReason = "Capacity changes are paused for an operator review."
});
var disabledStore = new StubDatabaseCapacityRequestStore();
var disabledService = new DatabaseCapacityService(capacityInformation, disabledProvider,
    disabledStore, capacityProtection, new StubDatabaseCapacityDashboardCache(), capacityTenant,
    disabledOptions);
var disabledDashboard = await disabledService.GetDashboardAsync(capacityAdmin);
Assert(!disabledDashboard.ChangesEnabled
       && disabledDashboard.ChangesDisabledReason == "Capacity changes are paused for an operator review.",
    "The operator capacity kill switch was not visible as a read-only dashboard state.");
await AssertThrowsAsync<InvalidOperationException>(() => disabledService.RequestAsync(
        capacityAdmin, DatabaseCapacityProfile.S0),
    "The operator capacity kill switch did not reject a new request server-side.");

var queuedKillSwitchOptions = new DatabaseCapacityOptions { ChangesEnabled = true };
var queuedKillSwitchStore = new StubDatabaseCapacityRequestStore();
var queuedKillSwitchProvider = new StubDatabaseCapacityProvider(DatabaseCapacityProfile.Basic);
var queuedKillSwitchService = new DatabaseCapacityService(capacityInformation,
    queuedKillSwitchProvider, queuedKillSwitchStore, capacityProtection,
    new StubDatabaseCapacityDashboardCache(), capacityTenant, Options.Create(queuedKillSwitchOptions));
await queuedKillSwitchService.RequestAsync(capacityAdmin, DatabaseCapacityProfile.S0);
queuedKillSwitchOptions.ChangesEnabled = false;
var queuedKillSwitchWorker = new DatabaseCapacityRequestProcessor(queuedKillSwitchStore,
    queuedKillSwitchProvider, capacityInformation, capacityProtection,
    Options.Create(queuedKillSwitchOptions), new DatabaseCapacityRequestCoordinator());
await queuedKillSwitchWorker.ProcessOnceAsync();
var queuedKillSwitchHistory = await queuedKillSwitchStore.ListAsync(10);
Assert(queuedKillSwitchProvider.BeginScaleCalls == 0
       && queuedKillSwitchStore.LastState == DatabaseCapacityRequestState.Failed
       && queuedKillSwitchHistory.Single().FailureCode == "OperatorKillSwitchActive"
       && (await queuedKillSwitchStore.ListEffectivePeriodsAsync()).Count == 1,
    "The operator kill switch did not stop a queued request before Azure submission without accruing a target period.");

var throttledStore = new StubDatabaseCapacityRequestStore();
var throttledProvider = new StubDatabaseCapacityProvider(DatabaseCapacityProfile.Basic);
throttledProvider.BeginScaleFailures.Enqueue(new HttpRequestException(
    "Injected Azure throttle.", null, HttpStatusCode.TooManyRequests));
var throttledService = new DatabaseCapacityService(capacityInformation, throttledProvider,
    throttledStore, capacityProtection, new StubDatabaseCapacityDashboardCache(), capacityTenant,
    Options.Create(new DatabaseCapacityOptions()));
var throttledRequest = await throttledService.RequestAsync(capacityAdmin, DatabaseCapacityProfile.S0);
throttledProvider.S0DailyGbp = 9.99m;
var throttledWorker = new DatabaseCapacityRequestProcessor(throttledStore, throttledProvider,
    capacityInformation, capacityProtection, Options.Create(new DatabaseCapacityOptions()),
    new DatabaseCapacityRequestCoordinator());
await throttledWorker.ProcessOnceAsync();
Assert(throttledProvider.BeginScaleCalls == 1
       && throttledStore.LastState == DatabaseCapacityRequestState.Scaling,
    "An Azure throttle did not leave the durable request safely retryable.");
await throttledWorker.ProcessOnceAsync();
await throttledWorker.ProcessOnceAsync();
await throttledWorker.ProcessOnceAsync();
var throttledPeriods = await throttledStore.ListEffectivePeriodsAsync();
Assert(throttledProvider.BeginScaleCalls == 2
       && throttledStore.LastState == DatabaseCapacityRequestState.Completed
       && throttledPeriods.Single(period => period.EffectiveToUtc is null).HourlyGbp
          == throttledRequest.SealedHourlyGbp,
    "A throttled request was duplicated, failed to recover, or lost its request-time sealed rate.");

var rejectedStore = new StubDatabaseCapacityRequestStore();
var rejectedProvider = new StubDatabaseCapacityProvider(DatabaseCapacityProfile.Basic);
rejectedProvider.BeginScaleFailures.Enqueue(new HttpRequestException(
    "Injected Azure rejection.", null, HttpStatusCode.BadRequest));
var rejectedService = new DatabaseCapacityService(capacityInformation, rejectedProvider,
    rejectedStore, capacityProtection, new StubDatabaseCapacityDashboardCache(), capacityTenant,
    Options.Create(new DatabaseCapacityOptions()));
await rejectedService.RequestAsync(capacityAdmin, DatabaseCapacityProfile.S0);
var rejectedWorker = new DatabaseCapacityRequestProcessor(rejectedStore, rejectedProvider,
    capacityInformation, capacityProtection, Options.Create(new DatabaseCapacityOptions()),
    new DatabaseCapacityRequestCoordinator());
await rejectedWorker.ProcessOnceAsync();
Assert(rejectedStore.LastState == DatabaseCapacityRequestState.Failed
       && (await rejectedStore.ListEffectivePeriodsAsync()).Count == 1,
    "A provider rejection created a target capacity period or remained active.");

var verificationStore = new StubDatabaseCapacityRequestStore();
var verificationProvider = new StubDatabaseCapacityProvider(DatabaseCapacityProfile.Basic);
var verificationInformation = new StubDatabaseInformationReader(capacityInformation.Value);
var verificationOptions = Options.Create(new DatabaseCapacityOptions
    { VerificationTimeoutMinutes = 0 });
var verificationService = new DatabaseCapacityService(verificationInformation,
    verificationProvider, verificationStore, capacityProtection,
    new StubDatabaseCapacityDashboardCache(), capacityTenant, verificationOptions);
await verificationService.RequestAsync(capacityAdmin, DatabaseCapacityProfile.S0, 10);
var verificationWorker = new DatabaseCapacityRequestProcessor(verificationStore,
    verificationProvider, verificationInformation, capacityProtection, verificationOptions,
    new DatabaseCapacityRequestCoordinator());
await verificationWorker.ProcessOnceAsync();
await verificationWorker.ProcessOnceAsync();
await verificationWorker.ProcessOnceAsync();
var verificationHistory = await verificationStore.ListAsync(10);
Assert(verificationStore.LastState == DatabaseCapacityRequestState.Failed
       && verificationHistory.Single().FailureCode == "VerificationTimedOut"
       && (await verificationStore.ListEffectivePeriodsAsync()).Count == 1,
    "Post-change verification timeout did not fail closed without accruing the target period.");

var lateProtectionStore = new StubDatabaseCapacityRequestStore();
var lateProtectionProvider = new StubDatabaseCapacityProvider(DatabaseCapacityProfile.Basic);
var lateProtection = new StubDatabaseCapacityProtection();
var lateProtectionService = new DatabaseCapacityService(capacityInformation, lateProtectionProvider,
    lateProtectionStore, lateProtection, new StubDatabaseCapacityDashboardCache(), capacityTenant,
    Options.Create(new DatabaseCapacityOptions()));
await lateProtectionService.RequestAsync(capacityAdmin, DatabaseCapacityProfile.S0);
lateProtection.BlockReason = "A protected operation became active after the request was queued.";
var lateProtectionWorker = new DatabaseCapacityRequestProcessor(lateProtectionStore,
    lateProtectionProvider, capacityInformation, lateProtection,
    Options.Create(new DatabaseCapacityOptions()), new DatabaseCapacityRequestCoordinator());
await lateProtectionWorker.ProcessOnceAsync();
Assert(lateProtectionProvider.BeginScaleCalls == 0
       && lateProtectionStore.LastState == DatabaseCapacityRequestState.Failed,
    "The worker submitted an Azure change after a protected operation became active.");

var markedStore = new StubDatabaseCapacityRequestStore();
var markedProvider = new StubDatabaseCapacityProvider(DatabaseCapacityProfile.Basic);
var markedService = new DatabaseCapacityService(capacityInformation, markedProvider,
    markedStore, capacityProtection, new StubDatabaseCapacityDashboardCache(), capacityTenant,
    Options.Create(new DatabaseCapacityOptions()));
var markedRequest = await markedService.RequestAsync(capacityAdmin, DatabaseCapacityProfile.S0);
await markedStore.TryClaimAsync();
await markedStore.MarkSubmittingAsync(markedRequest.RequestId);
var markedWorker = new DatabaseCapacityRequestProcessor(markedStore, markedProvider,
    capacityInformation, capacityProtection, Options.Create(new DatabaseCapacityOptions()),
    new DatabaseCapacityRequestCoordinator());
await markedWorker.ProcessOnceAsync();
Assert(markedProvider.BeginScaleCalls == 0
       && markedStore.LastState == DatabaseCapacityRequestState.Scaling,
    "A restarted worker blindly resubmitted after the durable provider-submission marker was set.");
var expiredWorker = new DatabaseCapacityRequestProcessor(markedStore, markedProvider,
    capacityInformation, capacityProtection,
    Options.Create(new DatabaseCapacityOptions { ScalingTimeoutMinutes = 0 }),
    new DatabaseCapacityRequestCoordinator());
await expiredWorker.ProcessOnceAsync();
Assert(markedStore.LastState == DatabaseCapacityRequestState.ReconciliationRequired,
    "An ambiguous provider submission did not become a bounded reconciliation case.");

var ledgerAsOf = new DateTimeOffset(2026, 12, 11, 13, 30, 0, TimeSpan.Zero);
var ledger = CapacityShadowLedger.From(
[
    new CapacityEffectivePeriod(Guid.NewGuid(), null, DatabaseCapacityProfile.Basic,
        DatabaseCapacityLimits.BasicMaximumBytes,
        new DateTimeOffset(2026, 12, 11, 10, 0, 0, TimeSpan.Zero),
        new DateTimeOffset(2026, 12, 11, 11, 0, 0, TimeSpan.Zero), 0.01m,
        new DateOnly(2026, 12, 10), "test", "UK South", "GBP"),
    new CapacityEffectivePeriod(Guid.NewGuid(), Guid.NewGuid(), DatabaseCapacityProfile.Basic,
        DatabaseCapacityLimits.BasicMaximumBytes,
        new DateTimeOffset(2026, 12, 11, 11, 0, 0, TimeSpan.Zero),
        new DateTimeOffset(2026, 12, 11, 12, 0, 0, TimeSpan.Zero), 0.01m,
        new DateOnly(2026, 12, 10), "test", "UK South", "GBP"),
    new CapacityEffectivePeriod(Guid.NewGuid(), Guid.NewGuid(), DatabaseCapacityProfile.S0,
        DatabaseCapacityLimits.ToBytes(10),
        new DateTimeOffset(2026, 12, 11, 12, 0, 0, TimeSpan.Zero), null, 0.02m,
        new DateOnly(2026, 12, 10), "test", "UK South", "GBP")
], ledgerAsOf);
Assert(ledger.TrackedFromUtc == new DateTimeOffset(2026, 12, 11, 10, 0, 0, TimeSpan.Zero)
       && ledger.ProfileHours == 3.5m && ledger.ShadowCostGbp == 0.05m
       && ledger.Periods.Count == 2
       && ledger.Periods[1].EffectiveFromUtc
          == new DateTimeOffset(2026, 12, 11, 10, 0, 0, TimeSpan.Zero)
       && ledger.Periods[1].EffectiveToUtc
          == new DateTimeOffset(2026, 12, 11, 12, 0, 0, TimeSpan.Zero),
    "The shadow ledger did not reconstruct exact cost or merge compatible adjacent periods.");

var activeObservationStore = new StubDatabaseCapacityRequestStore();
var activeObservationProvider = new StubDatabaseCapacityProvider(DatabaseCapacityProfile.Basic);
var activeObservationService = new DatabaseCapacityService(capacityInformation,
    activeObservationProvider, activeObservationStore, capacityProtection,
    new StubDatabaseCapacityDashboardCache(), capacityTenant,
    Options.Create(new DatabaseCapacityOptions()));
await activeObservationService.RequestAsync(capacityAdmin, DatabaseCapacityProfile.S0);
activeObservationProvider.CurrentProfile = DatabaseCapacityProfile.S0;
await activeObservationService.GetDashboardAsync(capacityAdmin);
Assert(activeObservationStore.EnsureEffectivePeriodCalls == 0,
    "Dashboard polling opened a provisional effective period while a durable request was active.");
var capacityPanelSource = File.ReadAllText(Path.Combine(root, "src", "TCWeb", "Pages", "Admin",
    "Manager", "Components", "CapacityAzurePanel.razor"));
Assert(capacityPanelSource.Contains("PeriodicTimer(LiveRefreshInterval)", StringComparison.Ordinal)
       && capacityPanelSource.Contains("@implements IAsyncDisposable", StringComparison.Ordinal)
       && capacityPanelSource.Contains("StopPolling();", StringComparison.Ordinal),
    "The capacity workspace does not poll live operation state or stop polling with its component lifecycle.");
Assert(capacityPanelSource.Contains("aria-live=\"polite\"", StringComparison.Ordinal)
       && capacityPanelSource.Contains("DatabaseCapacityRequestState.Verifying", StringComparison.Ordinal)
       && capacityPanelSource.Contains("Updates automatically every 2 seconds.", StringComparison.Ordinal),
    "The capacity workspace does not present accessible live progress through post-change verification.");
Assert(capacityPanelSource.Contains("type=\"range\"", StringComparison.Ordinal)
       && capacityPanelSource.Contains("@bind:event=\"oninput\"", StringComparison.Ordinal)
       && capacityPanelSource.Contains("database-capacity-profile", StringComparison.Ordinal)
       && capacityPanelSource.Contains("AvailableStandardProfiles", StringComparison.Ordinal)
       && capacityPanelSource.Contains("Scale to {_selectedTargetProfile} at", StringComparison.Ordinal)
       && capacityPanelSource.Contains("Apply {SelectedMaximumGb} GB limit", StringComparison.Ordinal)
       && capacityPanelSource.Contains("StandardMaximumSizeOptionsGb", StringComparison.Ordinal),
    "The capacity workspace does not expose guarded S0/S1/S2 profile and size controls on mobile and desktop layouts.");
Assert(capacityPanelSource.Contains("Azure rejected an unsupported {request.TargetProfile} size", StringComparison.Ordinal)
       && capacityPanelSource.Contains("FailureExplanation(item)", StringComparison.Ordinal),
    "Failed capacity requests do not explain their provider outcome in request history.");
Assert(capacityPanelSource.Contains("Shadow capacity ledger", StringComparison.Ordinal)
       && capacityPanelSource.Contains("ShadowLedger.Periods", StringComparison.Ordinal)
       && capacityPanelSource.Contains("not a customer charge", StringComparison.Ordinal),
    "The capacity workspace does not expose the reconstructable internal shadow-cost ledger.");
Assert(capacityPanelSource.Contains("Capacity changes are paused.", StringComparison.Ordinal)
       && capacityPanelSource.Contains("OperatorKillSwitchActive", StringComparison.Ordinal)
       && capacityPanelSource.Contains("_dashboard.ChangesEnabled", StringComparison.Ordinal),
    "The capacity workspace does not expose and enforce the operator kill switch.");
var homePageSource = File.ReadAllText(Path.Combine(root, "src", "TCWeb", "Pages", "Index.cshtml"));
var homePageModelSource = File.ReadAllText(Path.Combine(root, "src", "TCWeb", "Pages", "Index.cshtml.cs"));
var anonymousHomeSource = File.ReadAllText(Path.Combine(root, "src", "TCWeb", "Pages", "Shared",
    "_AnonymousHome.cshtml"));
var managerShellSource = File.ReadAllText(Path.Combine(root, "src", "TCWeb", "Pages", "Admin",
    "Manager", "ManagerShell.razor"));
var managerTreeSource = File.ReadAllText(Path.Combine(root, "src", "TCWeb", "Pages", "Admin",
    "Manager", "ManagerTreeHost.razor"));
var setupPanelSource = File.ReadAllText(Path.Combine(root, "src", "TCWeb", "Pages", "Admin",
    "Manager", "Components", "SetupPanel.razor"));
var demoDataPanelSource = File.ReadAllText(Path.Combine(root, "src", "TCWeb", "Pages", "Admin",
    "Manager", "Components", "DemoDataPanel.razor"));
var syntheticPolicySource = File.ReadAllText(Path.Combine(root, "src", "TCWeb", "AppServices",
    "Execution", "SyntheticDatasetPolicy.cs"));
var nodeContextProcSource = File.ReadAllText(Path.Combine(root, "src", "TCWeb", "Data", "NodeContextProc.cs"));
var executionQueueSource = File.ReadAllText(Path.Combine(root, "src", "TCWeb", "AppServices",
    "Execution", "ExecutionQueue.cs"));
var backupRecoveryModelsSource = File.ReadAllText(Path.Combine(root, "src", "TCWeb", "AppServices",
    "RecoveryConfidence", "BackupRecoveryModels.cs"));
var notManagedBackupRecoverySource = File.ReadAllText(Path.Combine(root, "src", "TCWeb", "AppServices",
    "RecoveryConfidence", "NotManagedBackupRecoveryProvider.cs"));
var azureBackupRecoverySource = File.ReadAllText(Path.Combine(root, "src", "TCWeb", "AppServices",
    "RecoveryConfidence", "AzureBackupRecoveryProvider.cs"));
var backupRecoveryPanelSource = File.ReadAllText(Path.Combine(root, "src", "TCWeb", "Pages", "Admin",
    "Manager", "Components", "BackupRecoveryPanel.razor"));
var supportRequestServiceSource = File.ReadAllText(Path.Combine(root, "src", "TCWeb", "AppServices",
    "SupportWorkflow", "SupportRequestService.cs"));
var supportRetryServiceSource = File.ReadAllText(Path.Combine(root, "src", "TCWeb", "AppServices",
    "SupportWorkflow", "SupportNotificationRetryService.cs"));
var supportRetryWorkerSource = File.ReadAllText(Path.Combine(root, "src", "TCWeb", "AppServices",
    "SupportWorkflow", "SupportNotificationRetryWorker.cs"));
var durableNotificationWorkflowSource = File.ReadAllText(Path.Combine(root, "src", "TCWeb", "AppServices",
    "SupportWorkflow", "DurableNotificationWorkflow.cs"));
var supportWorkflowModelsSource = File.ReadAllText(Path.Combine(root, "src", "TCWeb", "AppServices",
    "SupportWorkflow", "SupportWorkflowModels.cs"));
var eventViewerPanelSource = File.ReadAllText(Path.Combine(root, "src", "TCWeb", "Pages", "Admin",
    "Manager", "Components", "EventViewerPanel.razor"));
var appSettingsSource = File.ReadAllText(Path.Combine(root, "src", "TCWeb", "appsettings.json"));
var backupServiceCollectionSource = File.ReadAllText(Path.Combine(root, "src", "TCWeb", "AppServices",
    "ServiceCollectionExtensions.cs"));
var capacitySafetySource = File.ReadAllText(Path.Combine(root, "src", "TCWeb", "AppServices",
    "DatabaseCapacity", "DatabaseCapacitySafety.cs"));
Assert(homePageSource.Contains(
           "<details class=\"tc-section\" name=\"home-workspace-panel\" open>",
           StringComparison.Ordinal)
       && homePageSource.Contains("<summary class=\"h6 mb-0\">Database capacity</summary>", StringComparison.Ordinal),
    "The first available homepage panel is not expanded by default.");
Assert(homePageSource.Contains("id=\"home-workspace\"", StringComparison.Ordinal)
       && homePageSource.Contains("aria-label=\"Home workspace\"", StringComparison.Ordinal)
       && homePageSource.Contains("<summary class=\"h6 mb-0\">Business details</summary>", StringComparison.Ordinal)
       && homePageSource.Split("name=\"home-workspace-panel\"", StringSplitOptions.None).Length == 3
       && homePageSource.Contains("open=\"@(!Model.ShowDatabaseCapacity)\"", StringComparison.Ordinal),
    "The authenticated homepage does not keep its panels in a single-open group or expand Business details when it is first.");
Assert(homePageSource.Contains("User.Identity?.IsAuthenticated != true", StringComparison.Ordinal)
       && homePageSource.Contains("<partial name=\"_AnonymousHome\" />", StringComparison.Ordinal)
       && homePageModelSource.Contains("User.Identity?.IsAuthenticated == true", StringComparison.Ordinal),
    "The homepage does not separate its anonymous welcome from authenticated operational data.");
Assert(!anonymousHomeSource.Contains("EmailAddress", StringComparison.Ordinal)
       && !anonymousHomeSource.Contains("PhoneNumber", StringComparison.Ordinal)
       && !anonymousHomeSource.Contains("CurrentPeriod", StringComparison.Ordinal)
       && !anonymousHomeSource.Contains("WebVersion", StringComparison.Ordinal)
       && !anonymousHomeSource.Contains("SqlNodeVersion", StringComparison.Ordinal)
       && anonymousHomeSource.Contains("https://tradecontrol.github.io/about/", StringComparison.Ordinal)
       && anonymousHomeSource.Contains("https://tradecontrol.github.io/system/", StringComparison.Ordinal)
       && anonymousHomeSource.Contains("https://tradecontrol.github.io/docs/gallery/", StringComparison.Ordinal)
       && !anonymousHomeSource.Contains("Bring everyday operations", StringComparison.Ordinal)
       && !anonymousHomeSource.Contains("Why Trade Control?", StringComparison.Ordinal)
       && anonymousHomeSource.Contains("col-12 col-lg-7", StringComparison.Ordinal),
    "The anonymous homepage exposes operational data or lacks responsive public guidance.");
Assert(homePageModelSource.Contains("DatabaseCapacityProvider.SupportsScaling", StringComparison.Ordinal)
       && managerShellSource.Contains("ShowDatabaseCapacity => DatabaseCapacityProvider.SupportsScaling", StringComparison.Ordinal)
       && managerTreeSource.Contains("@if (ShowDatabaseCapacity)", StringComparison.Ordinal),
    "Non-Azure deployments do not hide the homepage and Admin Manager capacity surfaces.");
Assert(backupRecoveryModelsSource.Contains("interface IBackupRecoveryProvider", StringComparison.Ordinal)
       && backupRecoveryModelsSource.Contains("EarliestRecoverableAtUtc", StringComparison.Ordinal)
       && backupRecoveryModelsSource.Contains("LatestRecoverableAtUtc", StringComparison.Ordinal)
       && backupRecoveryModelsSource.Contains("BackupStorageRedundancy", StringComparison.Ordinal)
       && backupRecoveryModelsSource.Contains("LongTermRestorePointsUtc", StringComparison.Ordinal)
       && backupRecoveryModelsSource.Contains("RecoveryServiceEvidence", StringComparison.Ordinal)
       && backupRecoveryModelsSource.Contains("RecoveryPointObjectiveMinutes", StringComparison.Ordinal)
       && backupRecoveryModelsSource.Contains("LastSuccessfulExerciseDurationMinutes", StringComparison.Ordinal),
    "Backup and recovery evidence is not provider-neutral or does not represent a continuous recovery window.");
Assert(notManagedBackupRecoverySource.Contains("SupportsEvidence => false", StringComparison.Ordinal)
       && backupServiceCollectionSource.Contains("IBackupRecoveryProvider, NotManagedBackupRecoveryProvider", StringComparison.Ordinal)
       && managerShellSource.Contains("ShowBackupRecovery => BackupRecoveryProvider.SupportsEvidence", StringComparison.Ordinal)
       && managerTreeSource.Contains("@if (ShowDatabaseCapacity || ShowBackupRecovery)", StringComparison.Ordinal)
       && managerTreeSource.Contains("@if (ShowBackupRecovery)", StringComparison.Ordinal),
    "Non-Azure deployments initialise or expose the managed backup and recovery workspace.");
Assert(azureBackupRecoverySource.Contains("backupShortTermRetentionPolicies/default", StringComparison.Ordinal)
       && azureBackupRecoverySource.Contains("backupLongTermRetentionPolicies/default", StringComparison.Ordinal)
       && azureBackupRecoverySource.Contains("longTermRetentionBackups", StringComparison.Ordinal)
       && azureBackupRecoverySource.Contains("backupTime", StringComparison.Ordinal)
       && azureBackupRecoverySource.Contains("earliestRestoreDate", StringComparison.Ordinal)
       && azureBackupRecoverySource.Contains("currentBackupStorageRedundancy", StringComparison.Ordinal)
       && azureBackupRecoverySource.Contains("the exact latest point is not returned", StringComparison.Ordinal)
       && !azureBackupRecoverySource.Contains("earliest.HasValue ? observedAtUtc : null", StringComparison.Ordinal)
       && azureBackupRecoverySource.Contains("https://management.azure.com/.default", StringComparison.Ordinal),
    "The Azure recovery adapter does not read recovery evidence through the managed identity boundary.");
Assert(backupRecoveryPanelSource.Contains("restoration remains an operator-controlled service", StringComparison.Ordinal)
       && backupRecoveryPanelSource.Contains("does not grant restore or cutover rights", StringComparison.Ordinal)
       && backupRecoveryPanelSource.Contains("Long-term retained backups", StringComparison.Ordinal)
       && backupRecoveryPanelSource.Contains("continuous recovery window above is not a schedule of snapshots", StringComparison.Ordinal)
       && backupRecoveryPanelSource.Contains("Recovery service confidence", StringComparison.Ordinal)
       && backupRecoveryPanelSource.Contains("Objectives are service targets", StringComparison.Ordinal)
       && backupRecoveryPanelSource.Contains("production cutover still requires operator validation and approval", StringComparison.Ordinal)
       && backupRecoveryPanelSource.Contains("SubmitRecoveryAsync", StringComparison.Ordinal)
       && backupRecoveryPanelSource.Contains("Support request history", StringComparison.Ordinal)
       && !backupRecoveryPanelSource.Contains("BeginRestore", StringComparison.Ordinal),
    "The recovery workspace exposes restore authority or does not use the durable support workflow.");
Assert(supportWorkflowModelsSource.Contains("interface ISupportRequestService", StringComparison.Ordinal)
       && supportWorkflowModelsSource.Contains("RecoverySupportRequestInput", StringComparison.Ordinal)
       && supportRequestServiceSource.Contains("INSERT Catalogue.SupportRequest", StringComparison.Ordinal)
       && supportRequestServiceSource.Contains("INSERT Catalogue.RecoveryRequest", StringComparison.Ordinal)
       && supportRequestServiceSource.Contains("INSERT Catalogue.SupportRequestEventEvidence", StringComparison.Ordinal)
       && supportRequestServiceSource.Contains("DurableNotificationWorkflow.CommitThenNotifyAsync", StringComparison.Ordinal)
       && durableNotificationWorkflowSource.IndexOf("var committedValue = await commit", StringComparison.Ordinal)
          < durableNotificationWorkflowSource.IndexOf("await send", StringComparison.Ordinal),
    "Support requests are not durably recorded with typed evidence before notification is attempted.");
Assert(supportRequestServiceSource.Contains("WHERE r.TenantReference = @tenant", StringComparison.Ordinal)
       && supportRequestServiceSource.Contains("Add(command, \"@tenant\", tenantContext.RequiredTenant.TenantId)",
           StringComparison.Ordinal),
    "Support request history is not constrained to the catalogue tenant resolved for the current host.");
Assert(supportRequestServiceSource.Contains("OUTER APPLY", StringComparison.Ordinal)
       && supportRequestServiceSource.Contains("transition.PublicNote IS NOT NULL", StringComparison.Ordinal)
       && backupRecoveryPanelSource.Contains("request.LatestPublicNote", StringComparison.Ordinal)
       && backupRecoveryPanelSource.Contains("Updated @FormatTime(request.UpdatedAtUtc)", StringComparison.Ordinal),
    "Tenant recovery history does not expose the latest safe operator progress note and update time.");
Assert(supportRetryServiceSource.Contains("UPDLOCK, READPAST, ROWLOCK", StringComparison.Ordinal)
       && supportRetryServiceSource.Contains("notification.AttemptCount < @maximumAttempts", StringComparison.Ordinal)
       && supportRetryServiceSource.Contains("-@claimLeaseSeconds", StringComparison.Ordinal)
       && supportRetryServiceSource.Contains("request.TenantReference = @tenant", StringComparison.Ordinal)
       && supportRetryServiceSource.Contains("AND RowVersion = @rowVersion", StringComparison.Ordinal)
       && supportRetryServiceSource.Contains("Catalogue.SupportRequestEventEvidence", StringComparison.Ordinal)
       && supportRetryServiceSource.Contains("Catalogue.RecoveryRequest", StringComparison.Ordinal),
    "Support notification retry is not tenant-scoped, bounded, atomically claimed or reconstructed from durable evidence.");
Assert(supportRetryWorkerSource.Contains("tenants.ListEnabled()", StringComparison.Ordinal)
       && supportRetryWorkerSource.Contains("GetRequiredService<ITenantContext>().Bind(tenant)", StringComparison.Ordinal)
       && supportRetryWorkerSource.Contains("settings.NotificationRetryEnabled", StringComparison.Ordinal)
       && supportRetryWorkerSource.Contains("Support notification retry worker is disabled", StringComparison.Ordinal)
       && backupServiceCollectionSource.Contains("AddHostedService<SupportNotificationRetryWorker>()", StringComparison.Ordinal)
       && backupRecoveryPanelSource.Contains("NotificationAttemptsText", StringComparison.Ordinal),
    "The support retry worker is not explicitly enabled, tenant-bound or visible through bounded attempt counts.");
Assert(backupRecoveryPanelSource.Contains("col-12 col-lg-6", StringComparison.Ordinal)
       && backupRecoveryPanelSource.Contains("col-12 col-lg-3", StringComparison.Ordinal)
       && backupRecoveryPanelSource.Contains("Support request history cards", StringComparison.Ordinal)
       && backupRecoveryPanelSource.Contains("d-lg-none d-flex flex-column gap-2", StringComparison.Ordinal)
       && backupRecoveryPanelSource.Contains("table-responsive d-none d-lg-block", StringComparison.Ordinal)
       && backupRecoveryPanelSource.Contains("Latest progress", StringComparison.Ordinal),
    "The recovery evidence, request form or history does not retain its mobile-safe layout boundary.");
Assert(supportRequestServiceSource.Contains("EventMessageTruncated", StringComparison.Ordinal)
       && supportRequestServiceSource.Contains("Snapshot(eventMessage, 4000)", StringComparison.Ordinal)
       && !supportRequestServiceSource.Contains("Bounded(entry.EventMessage, 4000", StringComparison.Ordinal),
    "Long Event Viewer evidence is rejected instead of being retained with an explicit truncation marker.");
Assert(eventViewerPanelSource.Contains("ISupportRequestService", StringComparison.Ordinal)
       && eventViewerPanelSource.Contains("SubmitEventAsync", StringComparison.Ordinal)
       && !eventViewerPanelSource.Contains("MailSupport", StringComparison.Ordinal)
       && !eventViewerPanelSource.Contains("SupportEmailAddress", StringComparison.Ordinal)
       && !appSettingsSource.Contains("SupportEmailAddress", StringComparison.Ordinal),
    "Event Viewer still bypasses the shared durable support workflow or uses a source-controlled recipient.");
Assert(eventViewerPanelSource.Contains("if (IsBusy)", StringComparison.Ordinal)
       && eventViewerPanelSource.Contains("disabled=\"@IsBusy\"", StringComparison.Ordinal),
    "Event Viewer reload controls can overlap database operations on the scoped context.");
Assert(setupPanelSource.Contains("Create live business", StringComparison.Ordinal)
       && setupPanelSource.Contains("Create demonstration business", StringComparison.Ordinal)
       && setupPanelSource.Contains("SelectCommissioningMode(true)", StringComparison.Ordinal)
       && setupPanelSource.Contains("SelectCommissioningMode(false)", StringComparison.Ordinal)
       && setupPanelSource.Contains("Live business data is protected", StringComparison.Ordinal)
       && setupPanelSource.Contains("Go live with clean business", StringComparison.Ordinal)
       && setupPanelSource.Contains("Going live starts with clean business data", StringComparison.Ordinal)
       && setupPanelSource.Contains("The demonstration organisations and transactions will be permanently removed", StringComparison.Ordinal)
       && setupPanelSource.Contains("/Admin/Manager/Index?node=DemoData", StringComparison.Ordinal)
       && !setupPanelSource.Contains("id=\"isLiveBusiness\"", StringComparison.Ordinal)
       && setupPanelSource.Contains("@if (IsInitialSetup)", StringComparison.Ordinal)
       && setupPanelSource.Contains("public bool IsLive { get; set; } = true;", StringComparison.Ordinal)
       && setupPanelSource.Contains("isLive: _editor.IsLive", StringComparison.Ordinal),
    "Initial commissioning no longer defaults and persists the explicit live/demo tenant classification.");
Assert(managerShellSource.Contains("ShowSyntheticDemoData => _isAdministrator && _syntheticDatasetAllowed && !IsInitialSetup", StringComparison.Ordinal)
       && managerShellSource.Contains("await SyntheticDatasetPolicy.IsAllowedAsync()", StringComparison.Ordinal)
       && managerShellSource.Contains("IsInRole(Constants.AdministratorsRole)", StringComparison.Ordinal)
       && managerShellSource.Contains("_selected = ManagerTreeHost.ManagerNode.Setup", StringComparison.Ordinal)
       && managerTreeSource.Contains("_setupExpanded && ShowSyntheticDemoData", StringComparison.Ordinal)
       && managerTreeSource.Contains("if (!ShowSyntheticDemoData && _selected == ManagerNode.DemoData)", StringComparison.Ordinal),
    "Live tenants can still expose or directly select the Synthetic Demo Data workspace.");
Assert(demoDataPanelSource.Contains("SyntheticDatasetPolicy.DemandAllowedAsync(\"queue request\"", StringComparison.Ordinal)
       && demoDataPanelSource.Contains("Your signed-in account is no longer registered for this business", StringComparison.Ordinal)
       && demoDataPanelSource.Contains("not linked to an enabled business profile", StringComparison.Ordinal)
       && nodeContextProcSource.Contains("_userName.Value is string userName ? userName : string.Empty", StringComparison.Ordinal)
       && executionQueueSource.Contains("executionType == NodeEnum.ExecutionType.SyntheticDataset", StringComparison.Ordinal)
       && executionQueueSource.Contains("principal.IsInRole(Constants.AdministratorsRole)", StringComparison.Ordinal)
       && executionQueueSource.Contains("SyntheticDatasetPolicy.DemandAllowedAsync(\"queue request\"", StringComparison.Ordinal)
       && syntheticPolicySource.Contains("classifications.Count == 1 && !classifications[0]", StringComparison.Ordinal)
       && syntheticPolicySource.Contains("NodeEnum.EventType.IsWarning", StringComparison.Ordinal),
    "Synthetic dataset queue admission no longer fails closed or records policy refusals independently of the Razor component.");
Assert(capacitySafetySource.Contains("TryGetActiveDatabaseMaintenance", StringComparison.Ordinal)
       && capacitySafetySource.Contains("SubmissionLockReference != null", StringComparison.Ordinal),
    "Capacity scaling is not guarded by database maintenance and statutory submission locks.");
Assert(CorporationTaxSupportedScopeDeclaration.Version == "TC-CT-SCOPE-1"
    && CorporationTaxSupportedScopeDeclaration.Sha256.Length == 64,
    "The Corporation Tax supported-scope declaration is not versioned and fingerprinted.");
AssertThrows<InvalidOperationException>(() =>
        CorporationTaxSupportedScopeDeclaration.RequireConfirmed(false),
    "Corporation Tax document preparation accepted an unconfirmed supported filing scope.");
CorporationTaxSupportedScopeDeclaration.RequireConfirmed(true);
var ctPlan = new CorporationTaxFilingPlanIdentity("tenant-a", new string('A', 64),
    new string('B', 64), new DateOnly(2025, 7, 1), new DateOnly(2026, 6, 30));
var sameCtPlan = new CorporationTaxFilingPlanIdentity("tenant-a", new string('A', 64),
    new string('B', 64), new DateOnly(2025, 7, 1), new DateOnly(2026, 6, 30));
var secondCtPeriod = new CorporationTaxFilingPlanIdentity("tenant-a", new string('A', 64),
    new string('B', 64), new DateOnly(2026, 7, 1), new DateOnly(2027, 6, 30));
Assert(ctPlan.LogicalIdentity == sameCtPlan.LogicalIdentity
    && ctPlan.LogicalIdentity != secondCtPeriod.LogicalIdentity,
    "Corporation Tax filing-plan identity is not deterministic or does not distinguish CT periods.");
AssertThrows<ArgumentException>(() => new CorporationTaxFilingPlanIdentity("tenant-a",
        new string('A', 64), new string('B', 64), new DateOnly(2025, 7, 1), new DateOnly(2026, 7, 1)),
    "A Corporation Tax filing plan accepted a period longer than twelve months.");
var longAccountsPeriods = CorporationTaxFilingScopeResolver.CreatePeriods("tenant-a",
    new string('A', 64), new string('B', 64),
    new DateOnly(2025, 6, 1), new DateOnly(2026, 6, 30));
Assert(longAccountsPeriods.Count == 2
    && longAccountsPeriods[0].PeriodStart == new DateOnly(2025, 6, 1)
    && longAccountsPeriods[0].PeriodEnd == new DateOnly(2026, 5, 31)
    && longAccountsPeriods[1].PeriodStart == new DateOnly(2026, 6, 1)
    && longAccountsPeriods[1].PeriodEnd == new DateOnly(2026, 6, 30)
    && longAccountsPeriods[0].LogicalIdentity != longAccountsPeriods[1].LogicalIdentity,
    "A long accepted accounts period does not produce two distinct contiguous CT filing identities.");
AssertThrows<InvalidOperationException>(() => CorporationTaxFilingScopeResolver.CreatePeriods(
        "tenant-a", new string('A', 64), new string('B', 64),
        new DateOnly(2024, 1, 1), new DateOnly(2026, 1, 1)),
    "An accounts period requiring more than two Corporation Tax returns entered the supported filing scope.");
var longAccountsReadiness = new TaxHubCompaniesHouseReadiness
{
    FilingInputs = new()
    {
        PeriodStart = new DateOnly(2025, 6, 1),
        PeriodEnd = new DateOnly(2026, 6, 30),
        IsFirstAccountsPeriod = true
    }
};
Assert(TaxHubService.TryResolveAccountsEvidencePeriodStart(longAccountsReadiness,
        out var longAccountsEvidenceStart)
    && longAccountsEvidenceStart == new DateTime(2025, 6, 1),
    "First-accounts evidence reverted to the financial-year start instead of the incorporation-date boundary.");
Assert(!TaxHubService.TryResolveAccountsEvidencePeriodStart(new TaxHubCompaniesHouseReadiness(),
        out _),
    "Accounts evidence did not fail closed when the statutory period start was unavailable.");
var tenantAmbient = new TenantAmbientContext();
using (var tenantContext = new TenantContext(tenantAmbient))
{
    const string tenantConnection = "Server=tenant-factory;Database=tenant-factory;Integrated Security=True;TrustServerCertificate=True";
    tenantContext.Bind(new TenantDescriptor(Guid.NewGuid(), "tenant-factory.example", "TenantFactory",
        tenantConnection));
    var nodeFactory = new TenantNodeContextFactory(tenantContext);
    await using var firstNodeContext = await nodeFactory.CreateDbContextAsync();
    await using var secondNodeContext = await nodeFactory.CreateDbContextAsync();
    Assert(!ReferenceEquals(firstNodeContext, secondNodeContext)
        && firstNodeContext.Database.GetConnectionString()?.Contains("tenant-factory",
            StringComparison.Ordinal) == true
        && secondNodeContext.Database.GetConnectionString()?.Contains("tenant-factory",
            StringComparison.Ordinal) == true,
        "Concurrent tenant operations do not receive independent tenant-bound node contexts.");
}
var webProject = Path.Combine(root, "src", "TCWeb", "TCWeb.csproj");
var webReferences = ProjectReferences(webProject);
var errorPage = File.ReadAllText(Path.Combine(root, "src", "TCWeb", "Pages", "Error.cshtml"));
Assert(errorPage.Contains("/Admin/Manager/Index?node=EventViewer", StringComparison.Ordinal)
    && !errorPage.Contains("/Admin/EventLog/Index", StringComparison.Ordinal),
    "The application error page does not link to the current Event Viewer route.");
Assert(TradeControl.Web.Pages.Cash.Manager.Components.CashManagerPostedPaymentSearchResult
        .CalculateCapitalValue(40000m, 0.20m, 2) == 33333.33m,
    "VAT-inclusive source payments are not capitalised at their net-of-tax value.");
Assert(TradeControl.Web.Pages.Cash.Manager.Components.CashManagerPostedPaymentSearchResult
        .CalculateCapitalValue(5000m, 0.20m, 2) == 4166.67m,
    "The White Van VAT-inclusive source payment is not capitalised at its net-of-tax value.");
Assert(webReferences.Any(reference => reference.Contains("Tax.UK.Application", StringComparison.Ordinal)),
    "TCWeb does not reference the Tax Hub Application boundary.");
Assert(webReferences.Any(reference => reference.Contains("Adapters.TradeControl", StringComparison.Ordinal)),
    "TCWeb does not reference the Trade Control adapter.");
Assert(webReferences.Any(reference => reference.Contains("Adapters.Submission", StringComparison.Ordinal)),
    "TCWeb does not reference the Submission adapter.");
Assert(webReferences.All(reference => !reference.Contains("WebHarness", StringComparison.OrdinalIgnoreCase)),
    "TCWeb must not reference the diagnostic WebHarness.");
assertions += await CashStatementServiceTests.RunAsync();
assertions += CategoryTreeContractTests.Run();
var lockedPublishedCapabilities = CategoryTreeCapabilityContract.Resolve(
    NodeEnum.CategoryVersionStatus.Published, isActive: true, isAdministrator: true,
    hasSubmissionLock: true, predecessorIsStale: false, hasCurrentValidation: true);
Assert(!lockedPublishedCapabilities.CanEditTree
    && !lockedPublishedCapabilities.CanCloneActive
    && !lockedPublishedCapabilities.CanValidate,
    "A submission-locked Published Category Tree still exposes mutation capabilities.");
var unlockedPublishedCapabilities = CategoryTreeCapabilityContract.Resolve(
    NodeEnum.CategoryVersionStatus.Published, isActive: true, isAdministrator: true,
    hasSubmissionLock: false, predecessorIsStale: false, hasCurrentValidation: true);
Assert(unlockedPublishedCapabilities.CanEditTree
    && unlockedPublishedCapabilities.CanCloneActive
    && unlockedPublishedCapabilities.CanValidate,
    "An unlocked active Published Category Tree is not editable.");
assertions += await TenantIsolationTests.RunAsync();
assertions += await PlatformHostPipelineTests.RunAsync();
assertions += await SqlApplicantInvitationStoreTests.RunAsync(args);
assertions += BusinessClockTests.Run();
assertions += TenantFileProviderTests.Run();
assertions += await FileUploadValidationTests.RunAsync();
assertions += TenantAssetDownloadTests.Run();
assertions += await CustomerExitArchiveTests.RunAsync();
assertions += TemplateBootstrapTests.Run(root);
assertions += PlatformEmailTests.Run(root);
assertions += await DurableNotificationWorkflowTests.RunAsync();
assertions += await SyntheticDatasetExecutionHandlerTests.RunAsync();
assertions += await OAuthBrokerTests.RunAsync();

var workflowContract = typeof(IVatProductWorkflow);
var prohibitedContractNamespaces = new[]
{
    "Microsoft.AspNetCore", "Microsoft.EntityFrameworkCore", "Microsoft.AspNetCore.Mvc",
    "MudBlazor", "TradeControl.Web.Model"
};
var contractTypes = workflowContract.GetMethods()
    .SelectMany(method => method.GetParameters().Select(parameter => parameter.ParameterType)
        .Append(method.ReturnType))
    .Append(workflowContract);
Assert(contractTypes.All(type => prohibitedContractNamespaces.All(prohibited =>
        !(type.Namespace ?? string.Empty).StartsWith(prohibited, StringComparison.Ordinal))),
    "The VAT workflow contract contains a host, UI, MVC or EF type.");
var prohibitedInputNames = new[] { "tenant", "body", "box1", "box2", "box3", "box4", "box5", "box6", "box7", "box8", "box9" };
Assert(workflowContract.GetMethods().SelectMany(method => method.GetParameters()).All(parameter =>
        prohibitedInputNames.All(prohibited => !parameter.Name!.Contains(prohibited, StringComparison.OrdinalIgnoreCase))),
    "The VAT workflow accepts caller-supplied tenant identity, request bodies or VAT boxes.");

var companiesHouseWorkflowContract = typeof(ICompaniesHouseProductWorkflow);
var companiesHouseContractTypes = companiesHouseWorkflowContract.GetMethods()
    .SelectMany(method => method.GetParameters().Select(parameter => parameter.ParameterType)
        .Append(method.ReturnType))
    .Append(companiesHouseWorkflowContract);
Assert(companiesHouseContractTypes.All(type => prohibitedContractNamespaces.All(prohibited =>
        !(type.Namespace ?? string.Empty).StartsWith(prohibited, StringComparison.Ordinal))),
    "The Companies House workflow contract contains a host, UI, MVC or EF type.");
var prohibitedCompaniesHouseInputs = new[]
{
    "tenant", "credential", "authentication", "presenter", "package", "xml", "ixbrl", "body",
    "companyNumber"
};
Assert(companiesHouseWorkflowContract.GetMethods().SelectMany(method => method.GetParameters()).All(parameter =>
        prohibitedCompaniesHouseInputs.All(prohibited =>
            !parameter.Name!.Contains(prohibited, StringComparison.OrdinalIgnoreCase))),
    "The Companies House workflow accepts caller-supplied identity, credentials or statutory content.");
Assert(typeof(CompaniesHouseProductHostOptions).GetProperties().All(property =>
        prohibitedCompaniesHouseInputs.Where(value => value is "credential" or "authentication" or "presenter"
            or "companyNumber").All(prohibited =>
                !property.Name.Contains(prohibited, StringComparison.OrdinalIgnoreCase))),
    "The TCWeb Companies House options expose protected transport inputs.");

var taxHubProjects = Directory.GetFiles(Path.Combine(root, "src", "tax-hub", "src"), "*.csproj",
    SearchOption.AllDirectories);
foreach (var project in taxHubProjects.Where(path => !path.Contains("WebHarness", StringComparison.OrdinalIgnoreCase)))
    Assert(ProjectReferences(project).All(reference => !reference.Contains("TCWeb", StringComparison.OrdinalIgnoreCase)),
        $"Tax Hub project '{Path.GetFileName(project)}' must not depend on TCWeb.");

var development = new TestHostEnvironment(Environments.Development);
var production = new TestHostEnvironment(Environments.Production);
var developmentValidator = new VatProductHostOptionsValidator(development);
var productionValidator = new VatProductHostOptionsValidator(production);
var companiesHouseDevelopmentValidator = new CompaniesHouseProductHostOptionsValidator(development);
var companiesHouseProductionValidator = new CompaniesHouseProductHostOptionsValidator(production);

Assert(companiesHouseDevelopmentValidator.Validate(null, new CompaniesHouseProductHostOptions()).Succeeded,
    "The disabled Companies House product boundary must permit an unconfigured host.");
var companiesHouseDevelopment = ValidCompaniesHouseDevelopmentOptions();
Assert(companiesHouseDevelopmentValidator.Validate(null, companiesHouseDevelopment).Succeeded,
    "A send-disabled Companies House host with an absolute development store should validate in Development.");
Assert(companiesHouseDevelopment.DispatchMode == CompaniesHouseDispatchMode.SendDisabled,
    "Companies House development defaults must remain send-disabled.");
Assert(companiesHouseProductionValidator.Validate(null, companiesHouseDevelopment).Failed,
    "A Companies House development file store was accepted outside Development.");
companiesHouseDevelopment.DevelopmentStoreRoot = ".local/tax-hub/companies-house";
Assert(companiesHouseDevelopmentValidator.Validate(null, companiesHouseDevelopment).Failed,
    "A relative Companies House development store path was accepted.");
var companiesHouseProduction = new CompaniesHouseProductHostOptions
{
    Enabled = true,
    AuthorityEnvironment = CompaniesHouseAuthorityEnvironment.Production,
    PersistenceMode = CompaniesHousePersistenceMode.AzureManaged,
    DispatchMode = CompaniesHouseDispatchMode.SendDisabled,
    TenantReference = Guid.NewGuid().ToString(),
    KeyVaultUri = new Uri("https://example.vault.azure.net/"),
    WorkflowConnectionName = "TaxHubWorkflow",
    EvidenceBlobServiceUri = "https://example.blob.core.windows.net/"
};
Assert(companiesHouseProductionValidator.Validate(null, companiesHouseProduction).Succeeded,
    "The reviewed Azure-managed Companies House persistence boundary was rejected.");
companiesHouseProduction.DispatchMode = CompaniesHouseDispatchMode.ProductionSingleSend;
companiesHouseProduction.ProductionSubmissionSequenceFloor = 1;
Assert(companiesHouseProductionValidator.Validate(null, companiesHouseProduction).Succeeded,
    "The reviewed production single-send boundary was rejected.");
companiesHouseProduction.AuthorityEnvironment = CompaniesHouseAuthorityEnvironment.OfficialTest;
Assert(companiesHouseProductionValidator.Validate(null, companiesHouseProduction).Failed,
    "Production dispatch was accepted against the official-test authority environment.");
companiesHouseProduction.AuthorityEnvironment = CompaniesHouseAuthorityEnvironment.Production;
companiesHouseProduction.ProductionSubmissionSequenceFloor = 100000;
Assert(companiesHouseProductionValidator.Validate(null, companiesHouseProduction).Failed,
    "Production dispatch accepted an exhausted submission-sequence floor.");
companiesHouseProduction.ProductionSubmissionSequenceFloor = 1;
var companiesHouseOfficialTest = new CompaniesHouseProductHostOptions
{
    Enabled = true,
    AuthorityEnvironment = CompaniesHouseAuthorityEnvironment.OfficialTest,
    PersistenceMode = CompaniesHousePersistenceMode.AzureManaged,
    DispatchMode = CompaniesHouseDispatchMode.OfficialTestSingleSend,
    TenantReference = Guid.NewGuid().ToString(),
    KeyVaultUri = new Uri("https://example.vault.azure.net/"),
    WorkflowConnectionName = "TaxHubWorkflow",
    EvidenceBlobServiceUri = "https://example.blob.core.windows.net/",
    OfficialTestSubmissionSequenceFloor = 17
};
Assert(companiesHouseProductionValidator.Validate(null, companiesHouseOfficialTest).Succeeded,
    "The reviewed official-test-only single-send composition was rejected.");
companiesHouseOfficialTest.AuthorityEnvironment = CompaniesHouseAuthorityEnvironment.Production;
Assert(companiesHouseProductionValidator.Validate(null, companiesHouseOfficialTest).Failed,
    "Official-test dispatch was accepted against the production authority environment.");
companiesHouseProduction.EvidenceContainerName = "Invalid_Container";
Assert(companiesHouseProductionValidator.Validate(null, companiesHouseProduction).Failed,
    "An invalid Companies House evidence-container name was accepted.");
var companiesHouseDefaults = new CompaniesHouseProductHostOptions
{
    Enabled = true,
    PersistenceMode = CompaniesHousePersistenceMode.DevelopmentFiles
};
new CompaniesHouseProductDevelopmentDefaults(new TestHostEnvironment(Environments.Development)
{
    ContentRootPath = Path.Combine(root, "src", "TCWeb")
}).PostConfigure(null, companiesHouseDefaults);
Assert(companiesHouseDefaults.DevelopmentStoreRoot is not null
    && Path.IsPathFullyQualified(companiesHouseDefaults.DevelopmentStoreRoot)
    && companiesHouseDefaults.DevelopmentStoreRoot.EndsWith(
        Path.Combine(".local", "tax-hub", "tcweb", "companies-house"), StringComparison.Ordinal),
    "Local development did not derive a git-ignored Companies House evidence-store path.");
Assert(CompaniesHouseProductPolicy.RetainUntil(new DateTimeOffset(2026, 10, 8, 12, 0, 0, TimeSpan.Zero))
        == new DateOnly(2033, 10, 8),
    "The reviewed Companies House evidence-retention rule changed.");
var companyIdentity = CompaniesHouseFilingIdentity.Company("tenant-a", " 01234567 ");
var logicalFilingIdentity = CompaniesHouseFilingIdentity.Logical("tenant-a", companyIdentity,
    new DateOnly(2025, 10, 1), new DateOnly(2026, 9, 30),
    CompaniesHouseProductPolicy.SupportedFilingProfile);
var amendmentIdentity = CompaniesHouseFilingIdentity.Amendment(
    logicalFilingIdentity, "chc1-accepted-original");
Assert(companyIdentity == CompaniesHouseFilingIdentity.Company("tenant-a", "01234567")
       && logicalFilingIdentity == CompaniesHouseFilingIdentity.Logical("tenant-a", companyIdentity,
           new DateOnly(2025, 10, 1), new DateOnly(2026, 9, 30),
           CompaniesHouseProductPolicy.SupportedFilingProfile)
       && logicalFilingIdentity != CompaniesHouseFilingIdentity.Logical("tenant-a", companyIdentity,
           new DateOnly(2026, 10, 1), new DateOnly(2027, 9, 30),
           CompaniesHouseProductPolicy.SupportedFilingProfile)
       && amendmentIdentity == CompaniesHouseFilingIdentity.Amendment(
           logicalFilingIdentity, "chc1-accepted-original")
       && amendmentIdentity != logicalFilingIdentity,
    "Companies House company/period filing identities are not deterministic and period-specific.");
var stagingTenant = Guid.NewGuid().ToString();
var stagingDocumentSha = new string('A', 64);
var stagingPackageSha = new string('B', 64);
var stagingFullAccounts = Encoding.UTF8.GetBytes("full-accounts");
var stagingFullAccountsSha = Convert.ToHexString(SHA256.HashData(stagingFullAccounts));
var stagingReviewedInputSha = new string('E', 64);
var stagingCategoryTree = new TradeControl.Tax.UK.Application.StatutoryEvidence.CategoryTreeSealEvidence(
    "CV00000001", "trade-control-category-tree-v1", new string('F', 64), 11501);
var stagingAccountsSnapshotSha = CompaniesHouseAccountsSnapshot.Create(
    new string('C', 64), new DateOnly(2025, 10, 1), new DateOnly(2026, 9, 30),
    CompaniesHouseProductPolicy.SupportedFilingProfile, "snapshot", stagingReviewedInputSha,
    stagingDocumentSha, stagingFullAccountsSha, stagingCategoryTree);
Assert(stagingAccountsSnapshotSha != CompaniesHouseAccountsSnapshot.Create(
        new string('C', 64), new DateOnly(2025, 10, 1), new DateOnly(2026, 9, 30),
        CompaniesHouseProductPolicy.SupportedFilingProfile, "snapshot", stagingReviewedInputSha,
        stagingDocumentSha, stagingFullAccountsSha,
        stagingCategoryTree with { VersionId = "CV00000002" }),
    "A Category Tree version change did not change the CH/CT accounts snapshot proof.");
var stagingPreparation = new CompaniesHousePreparationRecord(
    "chp1-stage", stagingTenant, "HOME", "SA", new string('C', 64), "••••4567",
    new DateOnly(2025, 10, 1), new DateOnly(2026, 9, 30),
    CompaniesHouseProductPolicy.SupportedFilingProfile, "TradeControl", "UK-CO-ACCTS-2026",
    "snapshot", stagingDocumentSha, stagingPackageSha, "document", "package",
    DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddHours(1),
    ReviewedInputSha256: stagingReviewedInputSha,
    FullAccountsSha256: stagingFullAccountsSha,
    ProtectedFullAccountsReference: "full-accounts",
    AccountsSnapshotSha256: stagingAccountsSnapshotSha,
    CategoryTree: stagingCategoryTree);
var stagingApproval = new CompaniesHouseApprovalRecord(
    "cha1-stage", stagingPreparation.Reference, stagingTenant, "subject", "SA",
    new string('D', 64), stagingPreparation.CompanyIdentitySha256,
    stagingPreparation.PeriodStart, stagingPreparation.PeriodEnd, stagingPreparation.FilingProfile,
    CompaniesHouseApprovalDeclaration.Version, CompaniesHouseApprovalDeclaration.Sha256,
    stagingPreparation.SourceSystem, stagingPreparation.DatasetKey, stagingPreparation.SnapshotToken,
    stagingDocumentSha, stagingPackageSha, true, DateTimeOffset.UtcNow,
    stagingFullAccountsSha, stagingAccountsSnapshotSha, stagingCategoryTree);
var stagingStore = new StubCompaniesHouseWorkflowStore(stagingPreparation, stagingApproval);
var stagingContent = new StubCompaniesHouseProtectedContentStore(new Dictionary<string, byte[]>
{
    ["document"] = Encoding.UTF8.GetBytes("document"),
    ["package"] = Encoding.UTF8.GetBytes("package"),
    ["full-accounts"] = stagingFullAccounts
});
var stagingHttp = new HttpContextAccessor { HttpContext = new DefaultHttpContext() };
stagingHttp.HttpContext.User = Principal(Constants.AdministratorsRole);
var stagingCategoryTreeSource = new StubCategoryTreeStatutoryEvidenceSource(stagingCategoryTree);
var stagingSubmissionLocks = new StubCategoryTreeSubmissionLockService();
var stagingService = new CompaniesHouseSubmissionStagingService(
    new StubCompaniesHouseWorkflowIdentityAccessor(new(stagingTenant, "subject", "SA", "HOME")),
    stagingStore, stagingContent, stagingCategoryTreeSource, stagingSubmissionLocks,
    new CompaniesHouseFilingAuthorisationPolicy(), stagingHttp,
    Options.Create(new CompaniesHouseProductHostOptions
    {
        Enabled = true,
        DispatchMode = CompaniesHouseDispatchMode.SendDisabled
    }), TimeProvider.System);
var driftedCategoryTreeStaging = new CompaniesHouseSubmissionStagingService(
    new StubCompaniesHouseWorkflowIdentityAccessor(new(stagingTenant, "subject", "SA", "HOME")),
    new StubCompaniesHouseWorkflowStore(stagingPreparation, stagingApproval), stagingContent,
    new StubCategoryTreeStatutoryEvidenceSource(
        stagingCategoryTree with { VersionId = "CV00000002" }), stagingSubmissionLocks,
    new CompaniesHouseFilingAuthorisationPolicy(), stagingHttp,
    Options.Create(new CompaniesHouseProductHostOptions
    {
        Enabled = true,
        DispatchMode = CompaniesHouseDispatchMode.SendDisabled
    }), TimeProvider.System);
await AssertThrowsAsync<InvalidOperationException>(
    () => driftedCategoryTreeStaging.StageApprovedAsync(stagingApproval.Reference),
    "Companies House staging accepted an active Category Tree pointer change after approval.");
var restoredBehindStore = new StubCompaniesHouseWorkflowStore(stagingPreparation, stagingApproval);
var restoredBehindContent = new StubCompaniesHouseProtectedContentStore(new Dictionary<string, byte[]>
{
    ["document"] = Encoding.UTF8.GetBytes("document"),
    ["package"] = Encoding.UTF8.GetBytes("package"),
    ["full-accounts"] = stagingFullAccounts
});
var restoredBehindStaging = new CompaniesHouseSubmissionStagingService(
    new StubCompaniesHouseWorkflowIdentityAccessor(new(stagingTenant, "subject", "SA", "HOME")),
    restoredBehindStore, restoredBehindContent,
    new StubCategoryTreeStatutoryEvidenceSource(
        stagingCategoryTree with
        {
            VersionId = "CV00000000",
            CanonicalSha256 = new string('0', 64),
            CanonicalByteLength = 11000
        }),
    new StubCategoryTreeSubmissionLockService(), new CompaniesHouseFilingAuthorisationPolicy(), stagingHttp,
    Options.Create(new CompaniesHouseProductHostOptions
    {
        Enabled = true,
        DispatchMode = CompaniesHouseDispatchMode.SendDisabled
    }), TimeProvider.System);
await AssertThrowsAsync<InvalidOperationException>(
    () => restoredBehindStaging.StageApprovedAsync(stagingApproval.Reference),
    "Companies House staging accepted a restored-behind Category Tree over newer retained seal evidence.");
var restoredBehindSnapshot = await new CompaniesHouseAccountsSnapshotService(
        new StubCompaniesHouseWorkflowIdentityAccessor(new(stagingTenant, "subject", "SA", "HOME")),
        restoredBehindStore, restoredBehindContent)
    .ReadApprovedAsync(stagingApproval.Reference);
Assert(restoredBehindSnapshot.CategoryTree == stagingCategoryTree
       && restoredBehindSnapshot.AccountsSnapshotSha256 == stagingAccountsSnapshotSha,
    "A restored-behind node rewrote the externally retained Category Tree seal evidence.");
var accountsSnapshotService = new CompaniesHouseAccountsSnapshotService(
    new StubCompaniesHouseWorkflowIdentityAccessor(new(stagingTenant, "subject", "SA", "HOME")),
    stagingStore, stagingContent);
var approvedAccountsSnapshot = await accountsSnapshotService.ReadApprovedAsync(stagingApproval.Reference);
Assert(approvedAccountsSnapshot.AccountsSnapshotSha256 == stagingAccountsSnapshotSha
       && approvedAccountsSnapshot.FullAccountsSha256 == stagingFullAccountsSha
       && approvedAccountsSnapshot.CategoryTree == stagingCategoryTree
       && approvedAccountsSnapshot.FullAccountsBytes.SequenceEqual(stagingFullAccounts),
    "The approved Companies House snapshot did not return the exact cryptographically paired full accounts.");
var legacySnapshotService = new CompaniesHouseAccountsSnapshotService(
    new StubCompaniesHouseWorkflowIdentityAccessor(new(stagingTenant, "subject", "SA", "HOME")),
    new StubCompaniesHouseWorkflowStore(
        stagingPreparation with
        {
            FullAccountsSha256 = null,
            ProtectedFullAccountsReference = null,
            AccountsSnapshotSha256 = null
        },
        stagingApproval with { FullAccountsSha256 = null, AccountsSnapshotSha256 = null }),
    stagingContent);
await AssertThrowsAsync<InvalidOperationException>(
    () => legacySnapshotService.ReadApprovedAsync(stagingApproval.Reference),
    "A legacy Companies House approval without paired CH/CT evidence was accepted.");
var tamperedSnapshotService = new CompaniesHouseAccountsSnapshotService(
    new StubCompaniesHouseWorkflowIdentityAccessor(new(stagingTenant, "subject", "SA", "HOME")),
    new StubCompaniesHouseWorkflowStore(
        stagingPreparation with { AccountsSnapshotSha256 = new string('F', 64) },
        stagingApproval with { AccountsSnapshotSha256 = new string('F', 64) }),
    stagingContent);
await AssertThrowsAsync<InvalidOperationException>(
    () => tamperedSnapshotService.ReadApprovedAsync(stagingApproval.Reference),
    "A tampered CH/CT accounts snapshot proof was accepted.");
var stagedFirst = await stagingService.StageApprovedAsync(stagingApproval.Reference);
var stagedAgain = await stagingService.StageApprovedAsync(stagingApproval.Reference);
var lockedStore = new StubCompaniesHouseWorkflowStore(stagingPreparation, stagingApproval);
var lockedContent = new StubCompaniesHouseProtectedContentStore(new Dictionary<string, byte[]>
{
    ["document"] = Encoding.UTF8.GetBytes("document"),
    ["package"] = Encoding.UTF8.GetBytes("package"),
    ["full-accounts"] = stagingFullAccounts
});
var lockedConversation = await new CompaniesHouseSubmissionStagingService(
    new StubCompaniesHouseWorkflowIdentityAccessor(new(stagingTenant, "subject", "SA", "HOME")),
    lockedStore, lockedContent, stagingCategoryTreeSource,
    new StubCategoryTreeSubmissionLockService(), new CompaniesHouseFilingAuthorisationPolicy(), stagingHttp,
    Options.Create(new CompaniesHouseProductHostOptions
    {
        Enabled = true,
        DispatchMode = CompaniesHouseDispatchMode.SendDisabled
    }), TimeProvider.System).StageApprovedAsync(stagingApproval.Reference);
var lockedGate = new StubTenantFilingLockService(allowClaim: false);
var lockedExchange = new StubCompaniesHouseSubmissionExchange("LOCKED000001");
var lockedDispatch = new CompaniesHouseSubmissionDispatchService(
    new StubCompaniesHouseWorkflowIdentityAccessor(new(stagingTenant, "subject", "SA", "HOME")),
    lockedStore, lockedContent, stagingCategoryTreeSource,
    new StubCategoryTreeSubmissionLockService(), lockedGate,
    new CompaniesHouseFilingAuthorisationPolicy(), stagingHttp,
    new StubCompaniesHouseAuthorityIdentifierSource(new("R00000", "LOCKED000001")),
    new StubCompaniesHouseSubmissionMaterializer(), lockedExchange, TimeProvider.System);
await AssertThrowsAsync<InvalidOperationException>(
    () => lockedDispatch.DispatchAsync(lockedConversation.ConversationReference),
    "A tenant filing lock did not deny Companies House dispatch.");
Assert(lockedGate.ClaimCount == 1 && lockedExchange.ExchangeCount == 0
       && lockedStore.TryBeginDispatchCount == 0,
    "A locked tenant reached the durable dispatch claim or external Companies House transport.");
await AssertThrowsAsync<InvalidOperationException>(
    () => accountsSnapshotService.ReadAcceptedForCorporationTaxAsync(stagingApproval.Reference),
    "A prepared but unaccepted Companies House conversation released the CT accounts hand-off.");
var recordingExchange = new StubCompaniesHouseSubmissionExchange("RECORDED0001");
var dispatchService = new CompaniesHouseSubmissionDispatchService(
    new StubCompaniesHouseWorkflowIdentityAccessor(new(stagingTenant, "subject", "SA", "HOME")),
    stagingStore, stagingContent, stagingCategoryTreeSource, stagingSubmissionLocks,
    new StubTenantFilingLockService(), new CompaniesHouseFilingAuthorisationPolicy(), stagingHttp,
    new StubCompaniesHouseAuthorityIdentifierSource(new("R00001", "RECORDED0001")),
    new StubCompaniesHouseSubmissionMaterializer(), recordingExchange, TimeProvider.System);
var dispatched = await dispatchService.DispatchAsync(stagedFirst.ConversationReference);
var dispatchedAgain = await dispatchService.DispatchAsync(stagedFirst.ConversationReference);
stagingStore.SetState(CompaniesHouseConversationState.Accepted);
var acceptedAccountsSnapshot = await accountsSnapshotService
    .ReadAcceptedForCorporationTaxAsync(stagingApproval.Reference);
var simulatedAcceptanceStore = new StubCompaniesHouseWorkflowStore(stagingPreparation, stagingApproval);
await simulatedAcceptanceStore.UpsertConversationAsync(stagingStore.ActiveConversation! with
{
    AcceptanceSimulated = true,
    AcceptanceSimulatedAtUtc = DateTimeOffset.UtcNow,
    AcceptanceSimulatedBy = "test-operator"
});
var simulatedAcceptanceSnapshotService = new CompaniesHouseAccountsSnapshotService(
    new StubCompaniesHouseWorkflowIdentityAccessor(new(stagingTenant, "subject", "SA", "HOME")),
    simulatedAcceptanceStore, stagingContent);
await AssertThrowsAsync<InvalidOperationException>(
    () => simulatedAcceptanceSnapshotService.ReadAcceptedForCorporationTaxAsync(stagingApproval.Reference),
    "A simulated Companies House acceptance released the Corporation Tax accounts hand-off.");
var simulatedDevelopmentSnapshot = await simulatedAcceptanceSnapshotService
    .ReadAcceptedForCorporationTaxAsync(stagingApproval.Reference, allowOfficialTestSimulation: true);
var simulatedContinuationRequest = new TaxHubCorporationTaxContinuation(
    stagingApproval.Reference, stagingStore.ActiveConversation!.Reference,
    stagingApproval.PeriodStart, stagingApproval.PeriodEnd,
    stagingApproval.AccountsSnapshotSha256!, AcceptanceSimulated: true);
var simulatedResolver = new CorporationTaxFilingScopeResolver(
    simulatedAcceptanceSnapshotService,
    new StubCompaniesHouseWorkflowIdentityAccessor(new(stagingTenant, "subject", "SA", "HOME")),
    Options.Create(new CompaniesHouseProductHostOptions
    {
        AuthorityEnvironment = CompaniesHouseAuthorityEnvironment.OfficialTest,
        DispatchMode = CompaniesHouseDispatchMode.OfficialTestSingleSend
    }));
var simulatedContinuation = await simulatedResolver.ResolveAsync(simulatedContinuationRequest);
var productionResolver = new CorporationTaxFilingScopeResolver(
    simulatedAcceptanceSnapshotService,
    new StubCompaniesHouseWorkflowIdentityAccessor(new(stagingTenant, "subject", "SA", "HOME")),
    Options.Create(new CompaniesHouseProductHostOptions
    {
        AuthorityEnvironment = CompaniesHouseAuthorityEnvironment.Production,
        DispatchMode = CompaniesHouseDispatchMode.SendDisabled
    }));
await AssertThrowsAsync<InvalidOperationException>(
    () => productionResolver.ResolveAsync(simulatedContinuationRequest),
    "A simulated Companies House acceptance opened a Corporation Tax scope outside the official-test host.");
var stagedAfterTerminal = await stagingService.StageApprovedAsync(stagingApproval.Reference);
Assert(stagedFirst.State == CompaniesHouseConversationState.Prepared
       && stagedFirst.ConversationReference == stagedAgain.ConversationReference
       && dispatched.State == CompaniesHouseConversationState.Acknowledged
       && dispatchedAgain.State == CompaniesHouseConversationState.Acknowledged
       && dispatched.SubmissionNumber == "R00001"
       && acceptedAccountsSnapshot.ConversationReference == stagedFirst.ConversationReference
       && acceptedAccountsSnapshot.Accounts.AccountsSnapshotSha256 == stagingAccountsSnapshotSha
       && simulatedDevelopmentSnapshot.AcceptanceSimulated
       && simulatedDevelopmentSnapshot.Accounts.AccountsSnapshotSha256 == stagingAccountsSnapshotSha
       && simulatedContinuation.AcceptanceSimulated
       && simulatedContinuation.Periods?.Count == 1
       && recordingExchange.ExchangeCount == 1
       && stagedAfterTerminal.State == CompaniesHouseConversationState.Accepted
       && stagedAfterTerminal.ConversationReference == stagedFirst.ConversationReference
       && stagingStore.UpsertCount == 2
       && stagingStore.TryBeginDispatchCount == 1
       && stagingContent.ReadCount == 8
       && stagingContent.WriteCount == 2
       && stagingStore.ActiveConversation?.AuthorityTransactionId == "RECORDED0001",
    "The recording lifecycle did not retain exact evidence, claim once, separate acknowledgement, or prevent replay.");

var recoveryPreparation = stagingPreparation with
{
    Reference = "chp1-recovery",
    CompanyIdentitySha256 = new string('E', 64),
    ProtectedDocumentReference = "recovery-document",
    ProtectedPackageReference = "recovery-package"
};
var recoveryApproval = stagingApproval with
{
    Reference = "cha1-recovery",
    PreparationReference = recoveryPreparation.Reference,
    CompanyIdentitySha256 = recoveryPreparation.CompanyIdentitySha256,
    LogicalFilingIdentity = new string('F', 64)
};
var recoveryStore = new StubCompaniesHouseWorkflowStore(recoveryPreparation, recoveryApproval);
var recoveryContent = new StubCompaniesHouseProtectedContentStore(new Dictionary<string, byte[]>
{
    ["recovery-document"] = Encoding.UTF8.GetBytes("recovery-document"),
    ["recovery-package"] = Encoding.UTF8.GetBytes("recovery-package")
});
var recoveryStaging = new CompaniesHouseSubmissionStagingService(
    new StubCompaniesHouseWorkflowIdentityAccessor(new(stagingTenant, "subject", "SA", "HOME")),
    recoveryStore, recoveryContent, stagingCategoryTreeSource, stagingSubmissionLocks,
    new CompaniesHouseFilingAuthorisationPolicy(), stagingHttp,
    Options.Create(new CompaniesHouseProductHostOptions
    {
        Enabled = true,
        DispatchMode = CompaniesHouseDispatchMode.SendDisabled
    }), TimeProvider.System);
var recoveryConversation = await recoveryStaging.StageApprovedAsync(recoveryApproval.Reference);
var ambiguousExchange = new StubCompaniesHouseSubmissionExchange("RECORDED0002", fail: true);
var recoveryDispatch = new CompaniesHouseSubmissionDispatchService(
    new StubCompaniesHouseWorkflowIdentityAccessor(new(stagingTenant, "subject", "SA", "HOME")),
    recoveryStore, recoveryContent, stagingCategoryTreeSource, stagingSubmissionLocks,
    new StubTenantFilingLockService(), new CompaniesHouseFilingAuthorisationPolicy(), stagingHttp,
    new StubCompaniesHouseAuthorityIdentifierSource(new("R00002", "RECORDED0002")),
    new StubCompaniesHouseSubmissionMaterializer(), ambiguousExchange, TimeProvider.System);
var uncertain = await recoveryDispatch.DispatchAsync(recoveryConversation.ConversationReference);
var uncertainAgain = await recoveryDispatch.DispatchAsync(recoveryConversation.ConversationReference);
Assert(uncertain.State == CompaniesHouseConversationState.Dispatching
       && uncertain.RecoveryRequired && uncertain.SupportReference is not null
       && uncertainAgain.ConversationReference == uncertain.ConversationReference
       && ambiguousExchange.ExchangeCount == 1
       && recoveryStore.TryBeginDispatchCount == 1,
    "An ambiguous Companies House exchange was not retained as recovery-required or was replayed.");

var statusPreparation = stagingPreparation with
{
    Reference = "chp1-status",
    CompanyIdentitySha256 = new string('1', 64),
    ProtectedDocumentReference = "status-document",
    ProtectedPackageReference = "status-package"
};
var statusApproval = stagingApproval with
{
    Reference = "cha1-status",
    PreparationReference = statusPreparation.Reference,
    CompanyIdentitySha256 = statusPreparation.CompanyIdentitySha256,
    LogicalFilingIdentity = new string('2', 64)
};
var statusStore = new StubCompaniesHouseWorkflowStore(statusPreparation, statusApproval);
var statusContent = new StubCompaniesHouseProtectedContentStore(new Dictionary<string, byte[]>
{
    ["status-document"] = Encoding.UTF8.GetBytes("status-document"),
    ["status-package"] = Encoding.UTF8.GetBytes("status-package")
});
var statusStaging = new CompaniesHouseSubmissionStagingService(
    new StubCompaniesHouseWorkflowIdentityAccessor(new(stagingTenant, "subject", "SA", "HOME")),
    statusStore, statusContent, stagingCategoryTreeSource, stagingSubmissionLocks,
    new CompaniesHouseFilingAuthorisationPolicy(), stagingHttp,
    Options.Create(new CompaniesHouseProductHostOptions
    {
        Enabled = true,
        DispatchMode = CompaniesHouseDispatchMode.SendDisabled
    }), TimeProvider.System);
var statusConversation = await statusStaging.StageApprovedAsync(statusApproval.Reference);
var statusDispatch = new CompaniesHouseSubmissionDispatchService(
    new StubCompaniesHouseWorkflowIdentityAccessor(new(stagingTenant, "subject", "SA", "HOME")),
    statusStore, statusContent, stagingCategoryTreeSource, stagingSubmissionLocks,
    new StubTenantFilingLockService(), new CompaniesHouseFilingAuthorisationPolicy(), stagingHttp,
    new StubCompaniesHouseAuthorityIdentifierSource(new("R00003", "RECORDED0003")),
    new StubCompaniesHouseSubmissionMaterializer(),
    new StubCompaniesHouseSubmissionExchange("RECORDED0003"), TimeProvider.System);
var statusAcknowledgement = await statusDispatch.DispatchAsync(statusConversation.ConversationReference);
var originalRequestSha = statusStore.ActiveConversation!.LastRequestSha256;
var statusExchange = new StubCompaniesHouseStatusExchange("E0000064947-R00003",
    CompaniesHouseSubmissionStatusCode.Pending, CompaniesHouseSubmissionStatusCode.Accept);
var statusService = new CompaniesHouseSubmissionStatusService(
    new StubCompaniesHouseWorkflowIdentityAccessor(new(stagingTenant, "subject", "SA", "HOME")),
    statusStore, statusContent, new CompaniesHouseFilingAuthorisationPolicy(), stagingHttp,
    new StubCompaniesHouseStatusTransactionIdSource("STATUS0001", "STATUS0002"),
    new StubCompaniesHouseStatusRequestMaterializer(), statusExchange, stagingSubmissionLocks,
    Options.Create(new CompaniesHouseProductHostOptions
    {
        Enabled = true,
        AuthorityEnvironment = CompaniesHouseAuthorityEnvironment.OfficialTest,
        DispatchMode = CompaniesHouseDispatchMode.OfficialTestSingleSend
    }),
    TimeProvider.System);
var pendingStatus = await statusService.CheckAsync(statusAcknowledgement.ConversationReference);
var acceptedStatus = await statusService.CheckAsync(statusAcknowledgement.ConversationReference);
var acceptedAgain = await statusService.CheckAsync(statusAcknowledgement.ConversationReference);
Assert(pendingStatus.State == CompaniesHouseConversationState.Pending
       && acceptedStatus.State == CompaniesHouseConversationState.Accepted
       && acceptedAgain.State == CompaniesHouseConversationState.Accepted
       && statusExchange.ExchangeCount == 2
       && statusStore.TryBeginStatusCheckCount == 2
       && statusStore.ActiveConversation?.StatusChecks?.Count == 2
       && statusStore.ActiveConversation.StatusChecks.All(check =>
           check.CheckState == CompaniesHouseStatusCheckState.Completed
           && check.ResponseSha256 is not null && check.ProtectedResponseReference is not null)
       && statusStore.ActiveConversation.LastRequestSha256 == originalRequestSha
       && !statusStore.ActiveConversation.StatusAcknowledgementRequired
       && !statusStore.ActiveConversation.StatusAcknowledged,
    "Specific Companies House status checks did not preserve the filing exchange, progress Pending to Accepted, or stop after the terminal result.");
var completedLocksBeforeSimulation = stagingSubmissionLocks.CompleteCount;
statusStore.SetState(CompaniesHouseConversationState.Pending);
var simulatedStatus = await statusService.SimulateAcceptanceAsync(
    statusAcknowledgement.ConversationReference);
Assert(simulatedStatus.State == CompaniesHouseConversationState.Accepted
       && statusStore.ActiveConversation?.AcceptanceSimulated == true
       && statusStore.ActiveConversation.AcceptanceSimulatedAtUtc.HasValue
       && statusStore.ActiveConversation.AcceptanceSimulatedBy == "SA"
       && stagingSubmissionLocks.CompleteCount == completedLocksBeforeSimulation + 1,
    "The official-test acceptance simulation did not durably identify itself or complete the Category Tree submission lock.");
Assert(new CompaniesHouseProductHostOptions
       {
           AuthorityEnvironment = CompaniesHouseAuthorityEnvironment.OfficialTest,
           DispatchMode = CompaniesHouseDispatchMode.OfficialTestSingleSend
       }.CanSimulateOfficialTestAcceptance
       && !new CompaniesHouseProductHostOptions
       {
           AuthorityEnvironment = CompaniesHouseAuthorityEnvironment.Production,
           DispatchMode = CompaniesHouseDispatchMode.SendDisabled
       }.CanSimulateOfficialTestAcceptance,
    "The hard-coded Companies House acceptance simulation boundary is not restricted to official-test single-send mode.");
Assert(CompaniesHouseReadinessService.MaskCompanyNumber("01234567") == "••••4567",
    "Companies House readiness did not bound the company number shown in the browser model.");
Assert(CompaniesHouseReadinessService.MaskCompanyNumber("  SC123456  ") == "••••3456",
    "Companies House readiness did not normalize and bound an alphanumeric company number.");
Assert(CompaniesHouseReadinessService.NormalizeCompanyNumber("123456") == "00123456"
       && CompaniesHouseReadinessService.NormalizeCompanyNumber(" sc123456 ") == "SC123456",
    "Companies House readiness did not canonicalise numeric registrations or preserve prefixed registrations.");
Assert(CompaniesHouseReadinessService.AreAllPeriodsClosed(
        Enumerable.Repeat((short)NodeEnum.CashStatus.Closed, 12)),
    "Companies House readiness rejected a year whose periods are all closed.");
Assert(CompaniesHouseReadinessService.AreAllPeriodsClosed(
        [(short)NodeEnum.CashStatus.Closed, (short)NodeEnum.CashStatus.Archived]),
    "Companies House readiness rejected archived periods as closed history.");
Assert(!CompaniesHouseReadinessService.AreAllPeriodsClosed(
        [
            (short)NodeEnum.CashStatus.Closed,
            (short)NodeEnum.CashStatus.Current,
            (short)NodeEnum.CashStatus.Forecast
        ]),
    "Companies House readiness accepted a year containing current or forecast periods.");
var octoberYearBounds = CompaniesHouseReadinessService.ResolvePeriodBounds([
    new DateTime(2027, 1, 1), new DateTime(2026, 10, 1), new DateTime(2027, 9, 1)]);
Assert(octoberYearBounds.PeriodStart == new DateTime(2026, 10, 1)
       && octoberYearBounds.LastPeriodStart == new DateTime(2027, 9, 1)
       && octoberYearBounds.PeriodEnd == new DateTime(2027, 9, 30),
    "Companies House readiness reverted to calendar-month ordering for an October financial year.");
var firstAccountsPeriod = CompaniesHouseReadinessService.ResolveAccountsPeriod(
    new DateOnly(2025, 7, 1), new DateOnly(2026, 6, 30), new DateOnly(2025, 6, 1));
Assert(firstAccountsPeriod.PeriodStart == new DateOnly(2025, 6, 1)
       && firstAccountsPeriod.IsFirstAccountsPeriod,
    "Companies House readiness did not derive the natural 13-month first-accounts period from incorporation.");
var subsequentAccountsPeriod = CompaniesHouseReadinessService.ResolveAccountsPeriod(
    new DateOnly(2026, 7, 1), new DateOnly(2027, 6, 30), new DateOnly(2025, 6, 1));
Assert(subsequentAccountsPeriod.PeriodStart == new DateOnly(2026, 7, 1)
       && !subsequentAccountsPeriod.IsFirstAccountsPeriod,
    "Companies House readiness incorrectly reused incorporation for subsequent accounts.");
var maximumFirstAccountsPeriod = CompaniesHouseReadinessService.ResolveAccountsPeriod(
    new DateOnly(2025, 7, 1), new DateOnly(2026, 6, 30), new DateOnly(2025, 1, 1));
Assert(maximumFirstAccountsPeriod.PeriodStart == new DateOnly(2025, 1, 1)
       && maximumFirstAccountsPeriod.IsFirstAccountsPeriod,
    "Companies House readiness rejected the exact 18-month first-accounts boundary.");
Assert(CompaniesHouseReadinessService.TryParseCompanyIncorporationDate("2025-06-01",
           out var parsedIncorporationDate)
       && parsedIncorporationDate == new DateOnly(2025, 6, 1)
       && !CompaniesHouseReadinessService.TryParseCompanyIncorporationDate("01/06/2025", out _),
    "Companies House readiness did not enforce the canonical incorporation-date representation.");
var statutoryVersion = new SourceVersion("test", "01", null);
var nonVatContext = new StatutoryContextSnapshot(
    new("HOME", "Example Ltd", 0, "GB", "EW", "GBP", "01234567", null,
        "Example activity", 1, "Trading", "Registered", "Registered", [statutoryVersion]),
    [],
    [
        new("accounts", "STATUTORY-ACCOUNTS", "COMPANIES-HOUSE", "UK-CO-ACCTS-2026", null,
            true, "test", statutoryVersion),
        new("vat", "VAT", "HMRC", "HMRC-VAT", null, false, "test", statutoryVersion)
    ],
    [new("vat", "UNRELATED", "Text", "unreviewed", false, false, "test", statutoryVersion)],
    new(new DateOnly(2025, 10, 1), new DateOnly(2026, 9, 30)));
Assert(CompaniesHouseReadinessService.VerifyCompaniesHouseContext(nonVatContext, "accounts").Count == 0,
    "A non-VAT company or unrelated tax profile blocked Companies House readiness.");
var validFilingInputs = new TradeControl.Web.Pages.Tax.Hub.Models.TaxHubCompaniesHouseFilingInputDraft
{
    PeriodEnd = new DateOnly(2026, 9, 30),
    ApprovedOn = new DateTime(2026, 10, 8),
    SigningDirectorName = "Example Director",
    PrincipalActivity = "Software development",
    AccountingPolicies = "FRS 105 historical-cost basis.",
    AverageEmployees = 2,
    ConfirmsNoMaterialCommitmentsOrContingencies = true
};
Assert(new TradeControl.Web.Pages.Tax.Hub.Models.TaxHubCompaniesHouseFilingInputDraft()
        .ConfirmsNoMaterialCommitmentsOrContingencies == true,
    "The ordinary first-release filing eligibility answer does not default to confirmed none.");
var filingInputComponent = File.ReadAllText(Path.Combine(root, "src", "TCWeb", "Pages", "Tax", "Hub",
    "Components", "TaxHubCompaniesHouseFilingInputs.razor"));
var companiesHousePreparationReviewSource = File.ReadAllText(Path.Combine(root, "src", "TCWeb", "AppServices",
    "TaxHub", "CompaniesHouse", "CompaniesHousePreparationReviewService.cs"));
var accountsWorkflowComponent = File.ReadAllText(Path.Combine(root, "src", "TCWeb", "Pages", "Tax", "Hub",
    "Components", "TaxHubAccountsWorkspace.razor"));
Assert(accountsWorkflowComponent.Contains("Simulate Acceptance", StringComparison.Ordinal)
       && accountsWorkflowComponent.Contains("btn btn-danger", StringComparison.Ordinal)
       && accountsWorkflowComponent.Contains("remains Published but is temporarily read-only", StringComparison.Ordinal)
       && accountsWorkflowComponent.Contains("Companies House did not return this acceptance", StringComparison.Ordinal),
    "The official-test filing UI does not disclose the pending Category Tree lock and simulated acceptance boundary.");
Assert(accountsWorkflowComponent.Contains("FindAsync(principal,", StringComparison.Ordinal)
       && accountsWorkflowComponent.Contains("CheckAsync(principal,", StringComparison.Ordinal)
       && accountsWorkflowComponent.Contains("SimulateAcceptanceAsync(principal,", StringComparison.Ordinal)
       && filingInputComponent.Contains("ResumeAsync(principal,", StringComparison.Ordinal)
       && filingInputComponent.Contains("PrepareAmendedAsync(principal,", StringComparison.Ordinal)
       && filingInputComponent.Contains("ApproveAsync(principal,", StringComparison.Ordinal)
       && filingInputComponent.Contains("StageApprovedAsync(principal,", StringComparison.Ordinal)
       && filingInputComponent.Contains("DispatchAsync(principal,", StringComparison.Ordinal),
    "Interactive Companies House operations do not carry the authenticated Blazor principal explicitly.");
Assert(new[] { "Opening balance", "Advances or credits", "Repayments", "Closing balance", "Add director" }
        .All(filingInputComponent.Contains),
    "The director movement schedule does not explain its four period-summary values.");
Assert(filingInputComponent.Contains("CompaniesHousePreparationInvalidatedException", StringComparison.Ordinal)
       && filingInputComponent.Contains("_prepared = null;", StringComparison.Ordinal),
    "A conclusively invalidated Companies House preparation does not return the UI to a safe re-preparation state.");
Assert(typeof(ICompaniesHouseWorkflowStore).GetMethod("TryInvalidatePreparationAsync") is not null,
    "The Companies House workflow store cannot durably record a conclusive pre-dispatch invalidation.");
Assert(typeof(ICompaniesHouseWorkflowStore).GetMethod("GetLatestResumablePreparationAsync") is not null
       && typeof(ICompaniesHousePreparationReviewService).GetMethods()
           .Any(method => method.Name == "ResumeAsync")
       && typeof(ICompaniesHousePreparationReviewService).GetMethods()
           .Any(method => method.Name == "DiscardAsync"),
    "A Companies House preparation cannot be resumed after reload or explicitly discarded before approval.");
Assert(filingInputComponent.Contains("_approval = resumed.Approval", StringComparison.Ordinal)
       && companiesHousePreparationReviewSource.Contains("GetApprovalForPreparationAsync", StringComparison.Ordinal)
       && companiesHousePreparationReviewSource.Contains("ToApprovalReview(approval)", StringComparison.Ordinal),
    "An approved but unsubmitted Companies House preparation cannot resume its one-time dispatch after restart.");
Assert(filingInputComponent.Contains("Discard prepared draft", StringComparison.Ordinal)
       && filingInputComponent.Contains("Discard draft and release reservation", StringComparison.Ordinal)
       && filingInputComponent.Contains("Available only before approval", StringComparison.Ordinal)
       && filingInputComponent.Contains("Readiness.IsEligible}", StringComparison.Ordinal)
       && filingInputComponent.Contains("CompaniesHouseDraftDiscardUnavailable", StringComparison.Ordinal)
       && filingInputComponent.Contains("Reload the filing journey to check the retained draft", StringComparison.Ordinal)
       && filingInputComponent.Contains("_preparedInputsChanged", StringComparison.Ordinal),
    "The filing journey does not expose a safe pre-approval draft-discard and Category Tree release path.");
Assert(CompaniesHouseFilingInputReview.Validate(validFilingInputs, new DateOnly(2026, 10, 8)).Count == 0,
    "A valid reviewed Companies House filing-input draft was rejected.");
validFilingInputs.DirectorAdvances.Add(new()
{
    DirectorName = "Example Director", OpeningBalance = 10m, Advances = 5m,
    Repayments = 3m, ClosingBalance = 11m, Terms = "Repayable on demand"
});
Assert(CompaniesHouseFilingInputReview.Validate(validFilingInputs, new DateOnly(2026, 10, 8))
        .Any(error => error.Contains("does not reconcile", StringComparison.Ordinal)),
    "A non-reconciling director-advance disclosure was accepted.");
validFilingInputs.DirectorAdvances.Clear();
validFilingInputs.ConfirmsNoMaterialCommitmentsOrContingencies = false;
Assert(CompaniesHouseFilingInputReview.Validate(validFilingInputs, new DateOnly(2026, 10, 8))
        .Any(error => error.Contains("outside the first-release", StringComparison.Ordinal)),
    "A company with commitments or contingencies was accepted by the Accounts Mode filing gate.");
validFilingInputs.ConfirmsNoMaterialCommitmentsOrContingencies = null;
Assert(CompaniesHouseFilingInputReview.Validate(validFilingInputs, new DateOnly(2026, 10, 8))
        .Any(error => error.StartsWith("Confirm whether", StringComparison.Ordinal)),
    "An unanswered commitments/contingencies eligibility decision was accepted.");
validFilingInputs.ConfirmsNoMaterialCommitmentsOrContingencies = true;
var prohibitedBalanceSheetOverrides = new[]
{
    "PrepaymentsAndAccruedIncome", "ComparativePrepaymentsAndAccruedIncome",
    "Provisions", "ComparativeProvisions",
    "AccrualsAndDeferredIncome", "ComparativeAccrualsAndDeferredIncome"
};
Assert(typeof(TradeControl.Web.Pages.Tax.Hub.Models.TaxHubCompaniesHouseFilingInputDraft).GetProperties()
        .All(property => !prohibitedBalanceSheetOverrides.Contains(property.Name, StringComparer.Ordinal)),
    "The browser filing-input model permits a balance-sheet value to override source accounting evidence.");
Assert(typeof(TradeControl.Web.Pages.Tax.Hub.Models.TaxHubCompaniesHouseFilingInputDraft).GetProperties()
        .All(property => prohibitedCompaniesHouseInputs.All(prohibited =>
            !property.Name.Contains(prohibited, StringComparison.OrdinalIgnoreCase))),
    "The reviewed filing-input model accepts identity, credentials or transport content.");
Assert(typeof(ICompaniesHouseReadinessService).GetMethods()
        .SelectMany(method => method.GetParameters())
        .All(parameter => prohibitedCompaniesHouseInputs.All(prohibited =>
            !parameter.Name!.Contains(prohibited, StringComparison.OrdinalIgnoreCase))),
    "The Companies House readiness boundary accepts caller-supplied identity, credentials or statutory content.");
var readinessProperties = typeof(TradeControl.Web.Pages.Tax.Hub.Models.TaxHubCompaniesHouseReadiness)
    .GetProperties();
Assert(readinessProperties.All(property => new[] { "xml", "ixbrl", "credential", "authentication", "presenter" }
        .All(prohibited => !property.Name.Contains(prohibited, StringComparison.OrdinalIgnoreCase))),
    "The Companies House readiness browser model exposes protected or unrestricted content.");
Assert(readinessProperties.Any(property => property.Name == "ExternalRequestMade")
       && readinessProperties.Any(property => property.Name == "IsExactDocumentPrepared"),
    "The readiness browser model does not distinguish assessment from preparation and external exchange.");
var preparationContract = typeof(ICompaniesHousePreparationReviewService);
Assert(preparationContract.GetMethods().SelectMany(method => method.GetParameters())
        .All(parameter => prohibitedCompaniesHouseInputs.All(prohibited =>
            !parameter.Name!.Contains(prohibited, StringComparison.OrdinalIgnoreCase))),
    "The exact-document review boundary accepts caller-supplied identity, credentials or statutory content.");
Assert(filingInputComponent.Contains("Prepare exact accounts", StringComparison.Ordinal)
       && filingInputComponent.Contains("Prepared — not approved or filed", StringComparison.Ordinal)
       && filingInputComponent.Contains("Download filing XHTML", StringComparison.Ordinal)
       && filingInputComponent.Contains("Download draft PDF", StringComparison.Ordinal)
       && filingInputComponent.Contains("Download official-test submitted PDF", StringComparison.Ordinal)
       && filingInputComponent.Contains("OFFICIAL TEST — NOT LIVE FILED", StringComparison.Ordinal)
       && filingInputComponent.Contains("Approve accounts — does not file", StringComparison.Ordinal)
       && filingInputComponent.Contains("Approved — not filed", StringComparison.Ordinal)
       && !filingInputComponent.Contains(">Submit<", StringComparison.Ordinal),
    "The Phase 7.4 UI does not clearly separate exact preparation from approval and submission.");
var approvalPolicy = new CompaniesHouseFilingAuthorisationPolicy();
var administrator = new ClaimsPrincipal(new ClaimsIdentity([
    new Claim(ClaimTypes.NameIdentifier, "admin"),
    new Claim(ClaimTypes.Role, Constants.AdministratorsRole)
], "test"));
var ordinaryUser = new ClaimsPrincipal(new ClaimsIdentity([
    new Claim(ClaimTypes.NameIdentifier, "user")
], "test"));
Assert(approvalPolicy.CanApproveAccounts(administrator)
       && !approvalPolicy.CanApproveAccounts(ordinaryUser)
       && CompaniesHouseApprovalDeclaration.Sha256.Length == 64,
    "Companies House approval lost its privileged-role or versioned-declaration boundary.");
var companiesHouseReviewController = File.ReadAllText(Path.Combine(root, "src", "TCWeb", "Controllers",
    "TaxHubCompaniesHouseController.cs"));
Assert(companiesHouseReviewController.Contains("frame-ancestors 'self'", StringComparison.Ordinal)
       && companiesHouseReviewController.Contains("no-store", StringComparison.Ordinal)
       && companiesHouseReviewController.Contains("Preparation/{reference}/Download", StringComparison.Ordinal)
       && companiesHouseReviewController.Contains("companies-house-accounts-draft.xhtml", StringComparison.Ordinal)
       && filingInputComponent.Contains("sandbox=\"\" referrerpolicy=\"no-referrer\"", StringComparison.Ordinal),
    "The retained Companies House document endpoint lost its safe inline-review controls.");
var retainedDownloadBytes = new byte[] { 0x3c, 0x68, 0x74, 0x6d, 0x6c, 0x3e };
var retainedPdfBytes = new byte[] { 0x25, 0x50, 0x44, 0x46 };
var downloadController = new TaxHubCompaniesHouseController(
    new StubCompaniesHousePreparationReviewService(retainedDownloadBytes),
    new StubCompaniesHouseDraftPdfRenderer(retainedPdfBytes),
    Options.Create(new CompaniesHouseProductHostOptions
    {
        AuthorityEnvironment = CompaniesHouseAuthorityEnvironment.OfficialTest
    }))
{
    ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
};
var downloadResult = await downloadController.Download("chp1-test", CancellationToken.None)
    as FileContentResult;
Assert(downloadResult is not null
       && downloadResult.FileContents.SequenceEqual(retainedDownloadBytes)
       && downloadResult.ContentType == "application/xhtml+xml"
       && downloadResult.FileDownloadName == "companies-house-accounts-draft.xhtml"
       && downloadController.Response.Headers.CacheControl == "no-store, max-age=0",
    "The accounts-draft download does not return the exact retained bytes as a non-cacheable XHTML attachment.");
var pdfDownloadResult = await downloadController.DraftPdf("chp1-test", CancellationToken.None)
    as FileContentResult;
Assert(pdfDownloadResult is not null
       && pdfDownloadResult.FileContents.SequenceEqual(retainedPdfBytes)
       && pdfDownloadResult.ContentType == "application/pdf"
       && pdfDownloadResult.FileDownloadName == "companies-house-accounts-draft.pdf"
       && downloadController.Response.Headers["X-Source-Document-SHA256"] == "TEST-DIGEST",
    "The draft-PDF route does not bind its derivative to the retained source document.");
var submittedPdfDownloadResult = await downloadController.OfficialTestSubmissionPdf(
        "chp1-test", CancellationToken.None) as FileContentResult;
Assert(submittedPdfDownloadResult is not null
       && submittedPdfDownloadResult.FileContents.SequenceEqual(retainedPdfBytes)
       && submittedPdfDownloadResult.ContentType == "application/pdf"
       && submittedPdfDownloadResult.FileDownloadName ==
          "companies-house-accounts-official-test-S00017.pdf"
       && downloadController.Response.Headers["X-Companies-House-Evidence-Class"] ==
          "OFFICIAL TEST - NOT LIVE FILED",
    "The post-dispatch PDF route is not constrained to clearly labelled official-test evidence.");
var pdfFixture = """
<?xml version="1.0" encoding="utf-8"?>
<html xmlns="http://www.w3.org/1999/xhtml"><body><div class="accounts-document">
<h1>Example Limited</h1><p class="identity">Registered number: 01234567</p>
<h2>Filleted micro-entity accounts</h2><h2>Balance sheet as at 2026-09-30</h2>
<table class="accounts"><thead><tr><th></th><th>2026 £'s</th><th>2025 £'s</th></tr></thead>
<tbody><tr><td>Fixed assets</td><td>6,800.00</td><td>3,000.00</td></tr>
<tr class="total"><td>Capital and reserves</td><td>455,817.79</td><td>318,406.91</td></tr></tbody></table>
<div class="statements"><h2>Statements</h2><p>These accounts have been prepared in accordance with the micro-entity provisions.</p></div>
<div class="filing-information"><h2>Accounts information</h2><ul><li>Accounts type: Filleted accounts</li></ul></div>
</div></body></html>
""";
var renderedPdf = new CompaniesHouseDraftPdfRenderer().Render(
    Encoding.UTF8.GetBytes(pdfFixture), new string('A', 64));
Assert(renderedPdf.Length > 1000 && Encoding.ASCII.GetString(renderedPdf, 0, 5) == "%PDF-",
    "The draft-PDF renderer did not produce a substantive PDF document.");
var renderedSubmittedPdf = new CompaniesHouseDraftPdfRenderer().RenderOfficialTestSubmission(
    Encoding.UTF8.GetBytes(pdfFixture), new string('A', 64), "S00017",
    new DateTimeOffset(2026, 10, 12, 12, 0, 0, TimeSpan.Zero));
Assert(renderedSubmittedPdf.Length > 1000
       && Encoding.ASCII.GetString(renderedSubmittedPdf, 0, 5) == "%PDF-",
    "The official-test submitted-copy renderer did not produce a substantive PDF document.");
var pdfOutputArgument = args.FirstOrDefault(value => value.StartsWith("--pdf-output=", StringComparison.Ordinal));
if (pdfOutputArgument is not null)
{
    var pdfOutputPath = Path.GetFullPath(pdfOutputArgument["--pdf-output=".Length..]);
    Directory.CreateDirectory(Path.GetDirectoryName(pdfOutputPath)!);
    var pdfSourceArgument = args.FirstOrDefault(value => value.StartsWith("--pdf-source=", StringComparison.Ordinal));
    if (pdfSourceArgument is null)
    {
        File.WriteAllBytes(pdfOutputPath, renderedPdf);
    }
    else
    {
        var sourceBytes = File.ReadAllBytes(Path.GetFullPath(pdfSourceArgument["--pdf-source=".Length..]));
        var sourceDigest = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(sourceBytes));
        var submittedNumberArgument = args.FirstOrDefault(value =>
            value.StartsWith("--official-test-submission=", StringComparison.Ordinal));
        var pdfBytes = submittedNumberArgument is null
            ? new CompaniesHouseDraftPdfRenderer().Render(sourceBytes, sourceDigest)
            : new CompaniesHouseDraftPdfRenderer().RenderOfficialTestSubmission(sourceBytes, sourceDigest,
                submittedNumberArgument["--official-test-submission=".Length..], DateTimeOffset.UtcNow);
        File.WriteAllBytes(pdfOutputPath, pdfBytes);
    }
}
var taxHubShell = File.ReadAllText(Path.Combine(root, "src", "TCWeb", "Pages", "Tax", "Hub",
    "TaxHubShell.razor"));
Assert(taxHubShell.Contains("_state?.SelectedWorkspace == TaxHubWorkspace.Accounts", StringComparison.Ordinal)
       && taxHubShell.Contains("LastOrDefault()?.StartOn", StringComparison.Ordinal),
    "The Accounts workspace no longer selects the chosen financial year's final period.");
var taxHubService = File.ReadAllText(Path.Combine(root, "src", "TCWeb", "AppServices", "TaxHub",
    "TaxHubService.cs"));
var taxHubAccountsValidationGrid = File.ReadAllText(Path.Combine(root, "src", "TCWeb", "Pages", "Tax", "Hub",
    "Components", "TaxHubAccountsValidationGrid.razor"));
var taxHubResultModels = File.ReadAllText(Path.Combine(root, "src", "TCWeb", "Pages", "Tax", "Hub",
    "Models", "TaxHubResult.cs"));
Assert(taxHubService.Contains("t.YearNumber == selectedYear && t.StartOn == periodStartOn.Value",
           StringComparison.Ordinal)
       && taxHubService.Contains("does not belong to the selected financial year", StringComparison.Ordinal),
    "The Accounts service accepts a period from a different financial year.");
var companiesHouseReviewService = File.ReadAllText(Path.Combine(root, "src", "TCWeb", "AppServices",
    "TaxHub", "CompaniesHouse", "CompaniesHousePreparationReviewService.cs"));
var companiesHouseReadinessService = File.ReadAllText(Path.Combine(root, "src", "TCWeb", "AppServices",
    "TaxHub", "CompaniesHouse", "CompaniesHouseReadinessService.cs"));
var corporationTaxSourceReader = File.ReadAllText(Path.Combine(root, "src", "tax-hub", "src",
    "TradeControl.Tax.UK.Adapters.TradeControl", "Readers", "TcCorporationTaxSourceReader.cs"));
var corporationTaxBusinessReader = File.ReadAllText(Path.Combine(root, "src", "tax-hub", "src",
    "TradeControl.Tax.UK.Adapters.TradeControl", "Readers", "TcBusinessTaxReader.cs"));
var firstAccountsCorporationTaxFunction = File.ReadAllText(Path.Combine(root, "src", "sqlnode", "src",
    "tcNodeDb4", "Cash", "Functions", "fnTaxCorpFirstAccountsLiabilityUKByVersion.sql"));
var companiesHouseContinuationService = File.ReadAllText(Path.Combine(root, "src", "TCWeb", "AppServices",
    "TaxHub", "CompaniesHouse", "CompaniesHouseFilingContinuationService.cs"));
var appServiceRegistration = File.ReadAllText(Path.Combine(root, "src", "TCWeb", "AppServices",
    "ServiceCollectionExtensions.cs"));
Assert(companiesHouseReviewService.Contains("text/html; charset=utf-8", StringComparison.Ordinal),
    "The exact retained Companies House document is not exposed through a browser-renderable review media type.");
Assert(companiesHouseReviewService.Contains("CanApproveAccounts", StringComparison.Ordinal)
       && companiesHouseReviewService.Contains("reviewed-input", StringComparison.Ordinal)
       && companiesHouseReviewService.Contains("VerifyCurrentCandidateAsync", StringComparison.Ordinal)
       && companiesHouseReviewService.Contains("identity.AspNetSubjectReference", StringComparison.Ordinal)
       && companiesHouseReviewService.Contains("CompaniesHouseApprovalDeclaration.Sha256", StringComparison.Ordinal),
    "Companies House immutable approval lost role, principal, retained-input, stale-source or declaration binding.");
Assert(companiesHouseReviewService.Contains("Continue that filing instead of preparing another submission",
           StringComparison.Ordinal)
       && companiesHouseContinuationService.Contains("ListConversationsAsync", StringComparison.Ordinal)
       && companiesHouseContinuationService.Contains("conversation.DocumentSha256", StringComparison.Ordinal)
       && companiesHouseContinuationService.Contains("conversation.PackageSha256", StringComparison.Ordinal)
       && companiesHouseContinuationService.Contains("approval.AccountsSnapshotSha256", StringComparison.Ordinal),
    "Companies House preparation no longer blocks duplicate period filings or rehydrates digest-bound continuation state.");
Assert(companiesHouseReadinessService.Contains("var contextAsOfDate = periodEnd;", StringComparison.Ordinal)
       && companiesHouseReviewService.Contains("var asOfDate = period.Current.End;", StringComparison.Ordinal)
       && companiesHouseContinuationService.Contains(".ReadAsync(identityAsOf, cancellationToken)",
           StringComparison.Ordinal),
    "Companies House statutory context is not anchored to the accounting period under review.");
Assert(taxHubService.Contains("selectedEquityVariance", StringComparison.Ordinal)
       && taxHubService.Contains("selectedPeriod,\r\n                    selectedEquityVariance",
           StringComparison.Ordinal)
       && companiesHouseReadinessService.Contains("decimal? equityVariance",
           StringComparison.Ordinal),
    "The filing workspace recalculates the Equity Bridge instead of reusing its validation result.");
Assert(taxHubService.Contains("cashStatusCode == (short)NodeEnum.CashStatus.Closed", StringComparison.Ordinal)
       && taxHubService.Contains("isClosed ? GetValidationStatus(variance) : \"OPEN\"", StringComparison.Ordinal)
       && taxHubService.Contains("var openCount = rows.Count(t => t.Status == \"OPEN\")", StringComparison.Ordinal)
       && taxHubService.Contains("var assessedCount = passCount + warnCount + failCount", StringComparison.Ordinal)
       && taxHubResultModels.Contains("public int OpenCount", StringComparison.Ordinal)
       && taxHubAccountsValidationGrid.Contains("Open years are provisional", StringComparison.Ordinal)
       && taxHubAccountsValidationGrid.Contains("\"OPEN\" => Color.Info", StringComparison.Ordinal),
    "Open accounting years are no longer clearly provisional or are still counted as Equity Bridge filing failures.");
Assert(appServiceRegistration.Contains("ICompaniesHouseSubmissionStagingService", StringComparison.Ordinal)
       && appServiceRegistration.Contains("CompaniesHouseDispatchMode.OfficialTestSingleSend", StringComparison.Ordinal)
       && appServiceRegistration.Contains("ICompaniesHouseSubmissionDispatchService", StringComparison.Ordinal)
       && appServiceRegistration.Contains("ICompaniesHouseFilingContinuationService", StringComparison.Ordinal)
       && appServiceRegistration.Contains("ICompaniesHouseSubmissionStatusService", StringComparison.Ordinal)
       && appServiceRegistration.Contains("CompaniesHouseOfficialTestStatusRequestMaterializer", StringComparison.Ordinal),
    "The reviewed staging, official-test dispatcher or specific-submission status composition is unavailable.");
var companiesHousePreparer = File.ReadAllText(Path.Combine(root, "src", "tax-hub", "src",
    "TradeControl.Tax.UK.Application", "Preparation", "CompaniesHouseAccountsPreparer.cs"));
Assert(companiesHousePreparer.Contains("CH-TRANSPORT-MATERIALISATION-REQUIRED", StringComparison.Ordinal)
       && !companiesHousePreparer.Contains("CH-PENDING-DEVELOPER-TEST", StringComparison.Ordinal),
    "The exact preparation path still claims developer-test acceptance is pending or lost its transport boundary.");
Assert(typeof(AzureCompaniesHousePersistence).GetInterfaces().Contains(typeof(ICompaniesHouseWorkflowStore))
       && typeof(AzureCompaniesHousePersistence).GetInterfaces()
           .Contains(typeof(ICompaniesHouseProtectedContentStore)),
    "The Azure composition does not provide both workflow metadata and protected-content boundaries.");

Assert(developmentValidator.Validate(null, new VatProductHostOptions()).Succeeded,
    "The disabled product boundary must permit an unconfigured host.");
var disabledVatHistory = new DisabledVatFilingHistoryService();
Assert((await disabledVatHistory.GetAsync()).Count == 0,
    "A disabled VAT host must expose an empty filing history without constructing a persistence store.");
await AssertThrowsAsync<VatReturnReviewException>(
    () => disabledVatHistory.ReconcileAsync("attempt"),
    "A disabled VAT host must fail reconciliation closed with a safe product error.");

var sandbox = ValidDevelopmentOptions();
Assert(developmentValidator.Validate(null, sandbox).Succeeded,
    "A sandbox host with an absolute development store should validate in Development.");
var historicalSandbox = ValidDevelopmentOptions();
historicalSandbox.SandboxObligationAsOfDate = new DateOnly(2017, 6, 30);
Assert(developmentValidator.Validate(null, historicalSandbox).Succeeded,
    "A DevelopmentFiles sandbox host rejected its controlled historical obligation anchor.");
Assert(productionValidator.Validate(null, historicalSandbox).Failed,
    "A historical sandbox obligation anchor was accepted outside Development.");
historicalSandbox.AllowIncompleteSandboxFraudHeaders = true;
Assert(developmentValidator.Validate(null, historicalSandbox).Succeeded,
    "The reviewed DevelopmentFiles sandbox warning mode was rejected in Development.");
Assert(productionValidator.Validate(null, historicalSandbox).Failed,
    "Incomplete sandbox fraud evidence was accepted outside Development.");
Assert(sandbox.OAuthCallbackPath == "/TaxHub/HmrcCallback",
    "The fixed rooted callback path changed; it must validate consistently on Windows and Linux.");
var unsafeCallback = ValidDevelopmentOptions();
unsafeCallback.OAuthCallbackPath = "//attacker.example/callback";
Assert(developmentValidator.Validate(null, unsafeCallback).Failed,
    "A network-path callback was accepted by the product host.");

var environmentSecrets = ValidDevelopmentOptions();
environmentSecrets.SandboxSecretSource = VatSandboxSecretSource.EnvironmentVariables;
environmentSecrets.DevelopmentClientSettingsPath = null;
Assert(developmentValidator.Validate(null, environmentSecrets).Succeeded,
    "A hosted sandbox cannot select protected environment client credentials.");

var developmentHost = new TestHostEnvironment(Environments.Development)
{
    ContentRootPath = Path.Combine(root, "src", "TCWeb")
};
var localDefaults = new VatProductHostOptions
{
    Enabled = true,
    PersistenceMode = VatPersistenceMode.DevelopmentFiles
};
new VatProductDevelopmentDefaults(developmentHost).PostConfigure(null, localDefaults);
var localStoreRoot = localDefaults.DevelopmentStoreRoot;
var localClientSettings = localDefaults.DevelopmentClientSettingsPath;
Assert(localStoreRoot is not null && localClientSettings is not null
    && Path.IsPathFullyQualified(localStoreRoot)
    && Path.IsPathFullyQualified(localClientSettings)
    && localStoreRoot.Contains(Path.Combine(".local", "tax-hub", "tcweb"), StringComparison.Ordinal)
    && localClientSettings.EndsWith(
        Path.Combine(".local", "vat_mtd_client_test-master", "mtd-client-vat", "clientsettings.json"),
        StringComparison.Ordinal),
    "Local development did not derive its ignored store and credential paths from the repository root.");
Assert(productionValidator.Validate(null, sandbox).Failed,
    "A development file store must fail outside Development.");

sandbox.DevelopmentStoreRoot = ".local/tax-hub";
Assert(developmentValidator.Validate(null, sandbox).Failed,
    "A relative development store path must fail closed.");

sandbox = ValidDevelopmentOptions();
sandbox.FraudPublicTlsAddresses = ["127.0.0.1"];
Assert(developmentValidator.Validate(null, sandbox).Failed,
    "A non-public fraud-prevention TLS hop was accepted by product composition.");

sandbox = ValidDevelopmentOptions();
sandbox.AuthorityEnvironment = VatAuthorityEnvironment.Production;
Assert(developmentValidator.Validate(null, sandbox).Failed,
    "Production HMRC composition must remain unavailable in Phase 6.0.");

var azure = new VatProductHostOptions
{
    Enabled = true,
    ReviewEnabled = true,
    AuthorityEnvironment = VatAuthorityEnvironment.Sandbox,
    PersistenceMode = VatPersistenceMode.AzureManaged,
    TenantReference = Guid.NewGuid().ToString(),
    PublicOrigin = new Uri("https://tcweb.example.test/"),
    SandboxSecretSource = VatSandboxSecretSource.EnvironmentVariables,
    FraudPublicTlsAddresses = ["198.51.100.10"],
    KeyVaultUri = new Uri("https://example.vault.azure.net/"),
    WorkflowConnectionName = "TaxHubWorkflow",
    EvidenceBlobServiceUri = "https://example.blob.core.windows.net/"
};
Assert(productionValidator.Validate(null, azure).Succeeded,
    "The Azure-managed sandbox connection and read-only journey was rejected.");
azure.AllowIncompleteSandboxFraudHeaders = true;
Assert(productionValidator.Validate(null, azure).Succeeded,
    "The reviewed Azure-managed sandbox warning mode was rejected.");
azure.OAuthCallbackMode = VatOAuthCallbackMode.Brokered;
azure.OAuthBrokerStartUri = new Uri("https://auth.tradecontrol.co.uk/oauth/start");
azure.OAuthBrokerCallbackUri = new Uri("https://auth.tradecontrol.co.uk/TaxHub/HmrcCallback");
Assert(productionValidator.Validate(null, azure).Succeeded,
    "A fixed-host brokered OAuth configuration was rejected.");
azure.OAuthBrokerCallbackUri = new Uri("https://attacker.example/TaxHub/HmrcCallback");
Assert(productionValidator.Validate(null, azure).Failed,
    "Broker start and callback endpoints on different hosts were accepted.");
azure.OAuthBrokerCallbackUri = new Uri("https://auth.tradecontrol.co.uk/TaxHub/HmrcCallback");
azure.SubmissionEnabled = true;
Assert(productionValidator.Validate(null, azure).Succeeded,
    "The explicit Azure-managed HMRC sandbox accreditation dispatch composition was rejected.");
azure.FraudCaptureEnabled = false;
Assert(productionValidator.Validate(null, azure).Failed,
    "Sandbox dispatch was accepted without fresh fraud-prevention evidence capture.");
azure.FraudCaptureEnabled = true;
azure.AuthorityEnvironment = VatAuthorityEnvironment.Production;
Assert(productionValidator.Validate(null, azure).Failed,
    "The accreditation dispatch gate was accepted against the production HMRC authority environment.");

var lockedTenantContext = new TenantContext();
lockedTenantContext.Bind(new TenantDescriptor(Guid.NewGuid(), "locked.example.test", "LockedTenant",
    "Server=(local);Database=locked;Trusted_Connection=True;", "Europe/London",
    TimeZoneInfo.FindSystemTimeZoneById("Europe/London"), vatSubmissionEnabled: false));
var openEnvironment = Microsoft.Extensions.Options.Options.Create(new VatProductHostOptions
    { SubmissionEnabled = true });
Assert(!new VatSubmissionGate(openEnvironment, lockedTenantContext).IsEnabled,
    "The shared environment gate bypassed a locked tenant VAT submission switch.");

var openTenantContext = new TenantContext();
openTenantContext.Bind(new TenantDescriptor(Guid.NewGuid(), "open.example.test", "OpenTenant",
    "Server=(local);Database=open;Trusted_Connection=True;", "Europe/London",
    TimeZoneInfo.FindSystemTimeZoneById("Europe/London"), vatSubmissionEnabled: true));
var lockedEnvironment = Microsoft.Extensions.Options.Options.Create(new VatProductHostOptions
    { SubmissionEnabled = false });
Assert(!new VatSubmissionGate(lockedEnvironment, openTenantContext).IsEnabled,
    "A tenant VAT submission switch bypassed the locked environment gate.");
Assert(new VatSubmissionGate(openEnvironment, openTenantContext).IsEnabled,
    "The explicitly enabled sandbox environment and tenant did not open the VAT submission gate.");

var tenant = Guid.NewGuid().ToString();
var identity = new VatWorkflowIdentity(tenant, "aspnet-subject", "internal-actor", "HOME");
var authority = new VatAuthorityPrincipal(tenant, "hmrc-principal");
var context = new VatAuthorityDispatchContextFactory().Create(identity, authority,
    "approval", "facts", "logical", "18A2");
Assert(context.TenantReference == tenant && context.ActorReference == "internal-actor"
    && context.AuthorisationPrincipalReference == "hmrc-principal",
    "The authority context did not preserve the server-derived identities.");

var crossTenantRejected = false;
try
{
    _ = new VatAuthorityDispatchContextFactory().Create(identity,
        new VatAuthorityPrincipal(Guid.NewGuid().ToString(), "other-principal"), "approval", "facts");
}
catch (UnauthorizedAccessException)
{
    crossTenantRejected = true;
}
Assert(crossTenantRejected, "A cross-tenant HMRC principal was accepted.");

var filingPolicy = new VatFilingAuthorisationPolicy();
Assert(filingPolicy.CanManageHmrcConnection(Principal(Constants.AdministratorsRole)),
    "An administrator was denied the initial HMRC connection policy.");
Assert(filingPolicy.CanManageHmrcConnection(Principal(Constants.ManagersRole)),
    "A manager was denied the initial HMRC connection policy.");
Assert(!filingPolicy.CanManageHmrcConnection(Principal("Users")),
    "A general user was permitted to change the HMRC connection.");
Assert(!filingPolicy.CanManageHmrcConnection(new ClaimsPrincipal(new ClaimsIdentity())),
    "An unauthenticated principal was permitted to change the HMRC connection.");

var hmrcController = typeof(TaxHubHmrcController);
Assert(hmrcController.GetCustomAttributes(typeof(AuthorizeAttribute), inherit: true).Length == 1,
    "The TCWeb HMRC product endpoints are not protected by ASP.NET Identity.");
var callback = hmrcController.GetMethod(nameof(TaxHubHmrcController.Callback))!;
Assert(callback.GetParameters().All(parameter => !parameter.Name!.Contains("return", StringComparison.OrdinalIgnoreCase)),
    "The fixed HMRC callback accepts a caller-controlled return target.");
var disconnect = hmrcController.GetMethod(nameof(TaxHubHmrcController.Disconnect))!;
Assert(disconnect.GetCustomAttributes(typeof(HttpPostAttribute), inherit: true).Length == 1,
    "Disconnect HMRC is not a protected state-changing POST.");
var browserProperties = typeof(VatBrowserFacts).GetProperties().Select(property => property.Name).ToArray();
Assert(new[] { "Tenant", "Principal", "Actor", "UserIds", "Remote", "Forwarded" }
        .All(name => browserProperties.All(property => !property.Contains(name, StringComparison.OrdinalIgnoreCase))),
    "The browser facts contract accepts a protected server-derived identity or ingress fact.");
Assert(typeof(IVatHmrcConnectionService).GetMethods().All(method =>
        !method.ReturnType.Name.Contains("Token", StringComparison.OrdinalIgnoreCase)),
    "The TCWeb HMRC connection boundary exposes bearer-token material.");

var window = VatObligationWorkspaceService.SearchWindow(new DateOnly(2026, 9, 28));
Assert(window.From == new DateOnly(2025, 9, 28) && window.To == new DateOnly(2026, 9, 28)
    && window.To.DayNumber - window.From.DayNumber == 365,
    "The inclusive HMRC obligation search window is not bounded to 366 calendar days.");
var historicalWindow = VatObligationWorkspaceService.SearchWindow(new DateOnly(2017, 6, 30));
Assert(historicalWindow.From == new DateOnly(2016, 6, 30)
    && historicalWindow.To == new DateOnly(2017, 6, 30),
    "The controlled sandbox anchor did not produce the same bounded obligation window.");
var obligationReconciler = new VatObligationReconciler();
var obligationRows = obligationReconciler.Reconcile(
    [
        new("#123", new(2026, 7, 1), new(2026, 9, 30), new(2026, 11, 7), "O"),
        new("18A1", new(2026, 4, 1), new(2026, 6, 30), new(2026, 8, 7), "F", new(2026, 8, 6)),
        new("18A0", new(2026, 1, 1), new(2026, 3, 31), new(2026, 5, 7), "O")
    ],
    [
        new(new(2026, 7, 1), new(2026, 9, 30)),
        new(new(2026, 4, 1), new(2026, 6, 30)),
        new(new(2025, 10, 1), new(2025, 12, 31))
    ]);
Assert(obligationRows.Count == 4
    && obligationRows[0].PeriodKey == "#123" && obligationRows[0].CanReview
    && obligationRows.Any(item => item.PeriodKey == "18A0"
        && item.MatchState == VatObligationMatchState.OpenLocalPeriodMissing)
    && obligationRows.Any(item => item.PeriodKey == "18A1"
        && item.MatchState == VatObligationMatchState.Fulfilled && item.Received == new DateOnly(2026, 8, 6))
    && obligationRows.Any(item => item.PeriodKey is null
        && item.MatchState == VatObligationMatchState.LocalWithoutAuthorityObligation),
    "Authority/local VAT obligation reconciliation did not preserve all required match states.");
Assert(obligationReconciler.Reconcile([], []).Count == 0,
    "An empty authority/local obligation result did not remain empty.");
Assert(typeof(IVatObligationWorkspaceService).GetMethod(nameof(IVatObligationWorkspaceService.GetAsync))!
        .GetParameters().All(parameter => parameter.ParameterType == typeof(CancellationToken)),
    "The product obligation boundary accepts a browser-supplied VRN, period key or date range.");
Assert(VatObligationWorkspaceService.SyntheticPlaceholderVrn == "999000001",
    "The product obligation boundary no longer blocks the synthetic placeholder VRN.");
var obligationComponent = File.ReadAllText(Path.Combine(root, "src", "TCWeb", "Pages", "Tax", "Hub",
    "Components", "TaxHubVatObligations.razor"));
Assert(new[] { "Retrieving authority obligations", "returned no VAT obligations", "Refresh HMRC",
        "Review return", "History/readback", "Already submitted to HMRC",
        "separate from local forecast dates" }
    .All(obligationComponent.Contains),
    "The VAT obligations UI lost a required loading, empty, retry, review, readback or forecast distinction.");
Assert(!obligationComponent.Contains("@bind", StringComparison.OrdinalIgnoreCase),
    "The authority-obligation surface introduced editable browser fields.");
var vatWorkspaceComponent = File.ReadAllText(Path.Combine(root, "src", "TCWeb", "Pages", "Tax", "Hub",
    "Components", "TaxHubVatWorkspace.razor"));
Assert(vatWorkspaceComponent.Contains("@if (VatFilingEnabled)", StringComparison.Ordinal),
    "A non-VAT scenario can render the HMRC VAT filing journey.");
Assert(vatWorkspaceComponent.IndexOf("VAT Statement", StringComparison.Ordinal)
        < vatWorkspaceComponent.IndexOf("HMRC Obligations", StringComparison.Ordinal),
    "The HMRC obligations surface displaced the original VAT workspace as the default tab.");
Assert(vatWorkspaceComponent.Contains("IsMobile", StringComparison.Ordinal)
    && vatWorkspaceComponent.Contains("\"HMRC\" : \"HMRC Obligations\"", StringComparison.Ordinal),
    "The VAT tab labels no longer adapt to the mobile workspace.");
var taxHubShellComponent = File.ReadAllText(Path.Combine(root, "src", "TCWeb", "Pages", "Tax", "Hub",
    "TaxHubShell.razor"));
var mobileGridStart = taxHubShellComponent.IndexOf("<TaxHubGrid", StringComparison.Ordinal);
var mobileGridEnd = taxHubShellComponent.IndexOf("/>", mobileGridStart, StringComparison.Ordinal);
Assert(mobileGridStart >= 0 && mobileGridEnd > mobileGridStart
    && taxHubShellComponent[mobileGridStart..mobileGridEnd].Contains("VatFilingEnabled=\"@ShowHmrcConnection\"", StringComparison.Ordinal),
    "The mobile Tax Hub no longer exposes the HMRC VAT filing workspace when configured.");
foreach (var vatGridFile in new[]
{
    "TaxHubVatStatementGrid.razor",
    "TaxHubVatTotalsGrid.razor",
    "TaxHubVatPeriodsGrid.razor"
})
{
    var vatGrid = File.ReadAllText(Path.Combine(root, "src", "TCWeb", "Pages", "Tax", "Hub", "Components", vatGridFile));
    Assert(vatGrid.Contains("Breakpoint=\"Breakpoint.Md\"", StringComparison.Ordinal)
        && !vatGrid.Contains("Breakpoint=\"Breakpoint.None\"", StringComparison.Ordinal),
        $"{vatGridFile} no longer enables MudBlazor's responsive card layout.");
}
foreach (var responsiveGridFile in new[]
{
    "TaxHubObligationsGrid.razor",
    "TaxHubCorporationTaxAnnualGrid.razor",
    "TaxHubSoleTraderTaxAnnualGrid.razor",
    "TaxHubBusinessTaxStatementGrid.razor",
    "TaxHubBusinessTaxLossesGrid.razor",
    "TaxHubBusinessTaxSubmissionGrid.razor",
    "TaxHubBusinessTaxPayloadGrid.razor",
    "TaxHubProfitAndLossGrid.razor",
    "TaxHubProfitAndLossDetailGrid.razor",
    "TaxHubBalanceSheetGrid.razor"
})
{
    var responsiveGrid = File.ReadAllText(Path.Combine(root, "src", "TCWeb", "Pages", "Tax", "Hub", "Components", responsiveGridFile));
    Assert(responsiveGrid.Contains("Breakpoint=\"Breakpoint.Md\"", StringComparison.Ordinal)
        && !responsiveGrid.Contains("Breakpoint=\"Breakpoint.None\"", StringComparison.Ordinal),
        $"{responsiveGridFile} no longer enables MudBlazor's responsive card layout.");
}
var businessTaxWorkspaceComponent = File.ReadAllText(Path.Combine(root, "src", "TCWeb", "Pages", "Tax", "Hub",
    "Components", "TaxHubBusinessTaxWorkspace.razor"));
var corporationTaxCalculationReviewService = File.ReadAllText(Path.Combine(root, "src", "TCWeb", "AppServices",
    "TaxHub", "CorporationTax", "CorporationTaxCalculationReviewService.cs"));
var corporationTaxReviewPersistence = File.ReadAllText(Path.Combine(root, "src", "TCWeb", "AppServices",
    "TaxHub", "CorporationTax", "CorporationTaxReviewPersistence.cs"));
var corporationTaxPreparationService = File.ReadAllText(Path.Combine(root, "src", "TCWeb", "AppServices",
    "TaxHub", "CorporationTax", "CorporationTaxPreparationService.cs"));
var corporationTaxPreparationPersistence = File.ReadAllText(Path.Combine(root, "src", "TCWeb", "AppServices",
    "TaxHub", "CorporationTax", "CorporationTaxPreparationPersistence.cs"));
var corporationTaxApprovalService = File.ReadAllText(Path.Combine(root, "src", "TCWeb", "AppServices",
    "TaxHub", "CorporationTax", "CorporationTaxApprovalService.cs"));
var corporationTaxApprovalPersistence = File.ReadAllText(Path.Combine(root, "src", "TCWeb", "AppServices",
    "TaxHub", "CorporationTax", "CorporationTaxApprovalPersistence.cs"));
var corporationTaxTransactionService = File.ReadAllText(Path.Combine(root, "src", "TCWeb", "AppServices",
    "TaxHub", "CorporationTax", "CorporationTaxTransactionEngineService.cs"));
var corporationTaxTransactionPersistence = File.ReadAllText(Path.Combine(root, "src", "TCWeb", "AppServices",
    "TaxHub", "CorporationTax", "CorporationTaxTransactionEnginePersistence.cs"));
var corporationTaxTransactionContent = File.ReadAllText(Path.Combine(root, "src", "TCWeb", "AppServices",
    "TaxHub", "CorporationTax", "CorporationTaxTransactionEngineContentStore.cs"));
var corporationTaxTransactionWorker = File.ReadAllText(Path.Combine(root, "src", "TCWeb", "AppServices",
    "TaxHub", "CorporationTax", "CorporationTaxTransactionEngineWorker.cs"));
var corporationTaxPresentation = File.ReadAllText(Path.Combine(root, "src", "TCWeb", "AppServices",
    "TaxHub", "CorporationTax", "CorporationTaxSubmissionPresentation.cs"));
var corporationTaxFakeAuthority = File.ReadAllText(Path.Combine(root, "src", "TCWeb", "AppServices",
    "TaxHub", "CorporationTax", "CorporationTaxFakeAuthority.cs"));
var corporationTaxPreparationComponent = File.ReadAllText(Path.Combine(root, "src", "TCWeb", "Pages", "Tax", "Hub",
    "Components", "TaxHubCorporationTaxPreparation.razor"));
var corporationTaxSubmissionComponent = File.ReadAllText(Path.Combine(root, "src", "TCWeb", "Pages", "Tax", "Hub",
    "Components", "TaxHubCorporationTaxSubmission.razor"));
var corporationTaxDashboardComponent = File.ReadAllText(Path.Combine(root, "src", "TCWeb", "Pages", "Tax", "Hub",
    "Components", "TaxHubCorporationTaxDashboardStatus.razor"));
var corporationTaxPreparationController = File.ReadAllText(Path.Combine(root, "src", "TCWeb", "Controllers",
    "TaxHubCorporationTaxController.cs"));
var corporationTaxPeriodReviewComponent = File.ReadAllText(Path.Combine(root, "src", "TCWeb", "Pages", "Tax", "Hub",
    "Components", "TaxHubCorporationTaxPeriodReview.razor"));
var corporationTaxReviewSchema = File.ReadAllText(Path.Combine(root, "src", "tax-hub", "src", "Database", "Tax",
    "CorporationTaxReview.sql"));
var accountsWorkspaceComponent = File.ReadAllText(Path.Combine(root, "src", "TCWeb", "Pages", "Tax", "Hub",
    "Components", "TaxHubAccountsWorkspace.razor"));
var profitAndLossGridComponent = File.ReadAllText(Path.Combine(root, "src", "TCWeb", "Pages", "Tax", "Hub",
    "Components", "TaxHubProfitAndLossGrid.razor"));
Assert(businessTaxWorkspaceComponent.Contains("Text=\"Overview\"", StringComparison.Ordinal)
    && businessTaxWorkspaceComponent.Contains("Text=\"Calculation\"", StringComparison.Ordinal)
    && businessTaxWorkspaceComponent.Contains("IsMobile ? \"Losses\" : \"Losses and adjustments\"", StringComparison.Ordinal)
    && businessTaxWorkspaceComponent.Contains("IsMobile ? \"File\" : \"File return\"", StringComparison.Ordinal)
    && accountsWorkspaceComponent.Contains("IsMobile ? \"Annual\"", StringComparison.Ordinal)
    && accountsWorkspaceComponent.Contains("IsMobile ? \"Balance\"", StringComparison.Ordinal),
    "Corporation Tax or Accounts no longer provides the intended information architecture and compact mobile labels.");
Assert(businessTaxWorkspaceComponent.Contains("Calculation notes", StringComparison.Ordinal)
    && businessTaxWorkspaceComponent.Contains("_showCalculationNotes", StringComparison.Ordinal)
    && businessTaxWorkspaceComponent.Contains("monthly period selector does not", StringComparison.Ordinal)
    && !businessTaxWorkspaceComponent.Contains("Annual tax calculation", StringComparison.Ordinal)
    && !businessTaxWorkspaceComponent.Contains("Losses carried forward", StringComparison.Ordinal)
    && !businessTaxWorkspaceComponent.Contains("File your Company Tax Return", StringComparison.Ordinal)
    && businessTaxWorkspaceComponent.Contains("TaxHubCorporationTaxAnnualGrid", StringComparison.Ordinal)
    && businessTaxWorkspaceComponent.Contains("TaxHubSoleTraderTaxAnnualGrid", StringComparison.Ordinal)
    && businessTaxWorkspaceComponent.Contains("Sole-trader tax planning is in development", StringComparison.Ordinal)
    && taxHubService.Contains("Cash.vwTaxCorpLiabilityUK", StringComparison.Ordinal)
    && taxHubService.Contains("Cash.vwTaxBizComputationByYear", StringComparison.Ordinal)
    && !taxHubService.Contains("Cash_TaxBizTotals", StringComparison.Ordinal)
    && !File.Exists(Path.Combine(root, "src", "TCWeb", "Pages", "Tax", "Hub", "Components",
        "TaxHubBusinessTaxTotalsGrid.razor"))
    && !File.Exists(Path.Combine(root, "src", "sqlnode", "src", "tcNodeDb4", "Cash", "Views",
        "vwTaxBizTotals.sql")),
    "The Calculation tab no longer presents the annual company and sole-trader contracts or has restored the obsolete monthly wrapper.");
var corporationTaxAnnualGrid = File.ReadAllText(Path.Combine(root, "src", "TCWeb", "Pages", "Tax", "Hub",
    "Components", "TaxHubCorporationTaxAnnualGrid.razor"));
Assert(corporationTaxAnnualGrid.Contains("AccountingProfitBeforeTax", StringComparison.Ordinal)
    && corporationTaxAnnualGrid.Contains("Accounting profit before tax", StringComparison.Ordinal)
    && corporationTaxAnnualGrid.Contains("DepreciationAddBack", StringComparison.Ordinal)
    && corporationTaxAnnualGrid.Contains("Depreciation add-back", StringComparison.Ordinal)
    && taxHubService.Contains("AddBacks.AccountingDepreciation", StringComparison.Ordinal),
    "The annual Corporation Tax presentation no longer separates accounting profit before tax from its depreciation add-back.");
Assert(businessTaxWorkspaceComponent.Contains("_canViewTechnicalDetails", StringComparison.Ordinal)
    && businessTaxWorkspaceComponent.Contains("Constants.ManagersRole", StringComparison.Ordinal)
    && businessTaxWorkspaceComponent.Contains("Constants.AdministratorsRole", StringComparison.Ordinal)
    && businessTaxWorkspaceComponent.Contains("Close diagnostics", StringComparison.Ordinal)
    && businessTaxWorkspaceComponent.Contains("aria-expanded=\"@_showDiagnostics\"", StringComparison.Ordinal)
    && businessTaxWorkspaceComponent.Contains("_showDiagnostics && _canViewTechnicalDetails", StringComparison.Ordinal)
    && !businessTaxWorkspaceComponent.Contains("Planning figures respond", StringComparison.Ordinal)
    && !businessTaxWorkspaceComponent.Contains("Technical details", StringComparison.Ordinal),
    "Raw Corporation Tax mapping data is no longer a closed-by-default privileged Diagnostics surface.");
Assert(taxHubService.Contains("bool includeTechnicalDetails = false", StringComparison.Ordinal)
    && taxHubService.Contains("if (includeTechnicalDetails)", StringComparison.Ordinal)
    && taxHubShell.Contains("_canViewTaxTechnicalDetails", StringComparison.Ordinal),
    "Ordinary users can still receive raw Corporation Tax mapping data in component state.");
Assert(taxHubService.Contains("totalsQuery = totalsQuery.Where(t => t.StartOn == periodStartOn.Value)",
        StringComparison.Ordinal)
    && !taxHubService.Contains("statementQuery = statementQuery.Where", StringComparison.Ordinal)
    && taxHubService.Contains("Statement StartOn is the Corporation Tax liability payment date",
        StringComparison.Ordinal),
    "Tax Hub filters no longer preserve the distinct VAT-period and Corporation Tax cash-statement semantics.");
Assert(businessTaxWorkspaceComponent.Contains("Development preparation and validation are available above", StringComparison.Ordinal)
    && businessTaxWorkspaceComponent.Contains("cannot authorise a genuine HMRC submission", StringComparison.Ordinal)
    && businessTaxWorkspaceComponent.Contains("exact full accounts accepted by Companies House", StringComparison.Ordinal)
    && businessTaxWorkspaceComponent.Contains("recalculated from Trade Control transactions", StringComparison.Ordinal)
    && businessTaxWorkspaceComponent.Contains("any later mismatch will stop the filing for review", StringComparison.Ordinal)
    && businessTaxWorkspaceComponent.Contains("ListAsync(principal,", StringComparison.Ordinal)
    && businessTaxWorkspaceComponent.Contains("CancellationTokenSource(TimeSpan.FromSeconds(45))",
        StringComparison.Ordinal)
    && businessTaxWorkspaceComponent.Contains("The accepted-accounts check is temporarily unavailable",
        StringComparison.Ordinal)
    && businessTaxWorkspaceComponent.Contains("RetryContinuationAsync", StringComparison.Ordinal)
    && businessTaxWorkspaceComponent.Contains("Try again", StringComparison.Ordinal)
    && businessTaxWorkspaceComponent.Contains("_acceptedAccounts.Count == 1", StringComparison.Ordinal)
    && businessTaxWorkspaceComponent.Contains("Use these accounts", StringComparison.Ordinal)
    && businessTaxWorkspaceComponent.Contains("Continuation.FullAccountsSha256", StringComparison.Ordinal),
    "The CT-D1 filing surface no longer states its fail-closed accepted-accounts boundary.");
Assert(businessTaxWorkspaceComponent.Contains("Companies House has acknowledged the accounts — acceptance is still pending",
        StringComparison.Ordinal)
    && businessTaxWorkspaceComponent.Contains("Submission number", StringComparison.Ordinal)
    && businessTaxWorkspaceComponent.Contains("Accounts period", StringComparison.Ordinal)
    && businessTaxWorkspaceComponent.Contains("Acknowledgement confirms receipt only", StringComparison.Ordinal)
    && businessTaxWorkspaceComponent.Contains("Companies House acceptance is simulated — CT remains locked",
        StringComparison.Ordinal)
    && businessTaxWorkspaceComponent.Contains("Do not submit another set of accounts", StringComparison.Ordinal)
    && businessTaxWorkspaceComponent.Contains("_companiesHouseFilings", StringComparison.Ordinal)
    && businessTaxWorkspaceComponent.Contains("MatchesSelectedFinancialYear(value)", StringComparison.Ordinal)
    && businessTaxWorkspaceComponent.Contains("filing.AccountsPeriodEnd == selectedEnd", StringComparison.Ordinal)
    && !businessTaxWorkspaceComponent.Contains("filing.AccountsPeriodStart == selectedStart", StringComparison.Ordinal)
    && businessTaxWorkspaceComponent.Contains("they do not match the selected financial year", StringComparison.Ordinal)
    && taxHubService.Contains("SelectedFinancialYearStart = selectedFinancialYearStart", StringComparison.Ordinal)
    && taxHubService.Contains("SelectedFinancialYearEnd = selectedFinancialYearEnd", StringComparison.Ordinal),
    "The CT filing gate no longer explains the actual Companies House filing state and next action.");
Assert(accountsWorkspaceComponent.Contains("Continue to Corporation Tax", StringComparison.Ordinal)
    && accountsWorkspaceComponent.Contains("Continue with CT development", StringComparison.Ordinal)
    && accountsWorkspaceComponent.Contains("accepted.AcceptanceSimulated", StringComparison.Ordinal)
    && accountsWorkspaceComponent.Contains("AccountsSnapshotSha256", StringComparison.Ordinal)
    && taxHubShell.Contains("ContinueToCorporationTaxAsync", StringComparison.Ordinal)
    && taxHubShell.Contains("CorporationTaxFilingScopeResolver.ResolveAsync", StringComparison.Ordinal)
    && businessTaxWorkspaceComponent.Contains("Accepted company accounts selected", StringComparison.Ordinal)
    && businessTaxWorkspaceComponent.Contains("Development CT journey — Companies House acceptance was simulated",
        StringComparison.Ordinal),
    "Accepted Companies House evidence no longer continues safely into the appropriately labelled Corporation Tax journey.");
Assert(corporationTaxCalculationReviewService.Contains("ReadAcceptedForCorporationTaxAsync", StringComparison.Ordinal)
    && corporationTaxCalculationReviewService.Contains("TcCorporationTaxSourceReader", StringComparison.Ordinal)
    && corporationTaxCalculationReviewService.Contains("ReadCorporationTaxLiabilityAsync", StringComparison.Ordinal)
    && corporationTaxCalculationReviewService.Contains("AcceptedAccountsTotals.Read", StringComparison.Ordinal)
    && corporationTaxCalculationReviewService.Contains("ReconciliationTolerance", StringComparison.Ordinal)
    && corporationTaxCalculationReviewService.Contains("accepted.AcceptanceSimulated != continuation.AcceptanceSimulated",
        StringComparison.Ordinal)
    && businessTaxWorkspaceComponent.Contains("Current transactions compared with the exact accepted accounts snapshot",
        StringComparison.Ordinal)
    && businessTaxWorkspaceComponent.Contains("Accounting profit before tax", StringComparison.Ordinal)
    && businessTaxWorkspaceComponent.Contains("Corporation Tax charge", StringComparison.Ordinal)
    && businessTaxWorkspaceComponent.Contains("Calculation evidence", StringComparison.Ordinal)
    && businessTaxWorkspaceComponent.Contains("Corporation Tax preparation is blocked", StringComparison.Ordinal)
    && businessTaxWorkspaceComponent.Contains("do not change the tax calculation merely to reproduce them",
        StringComparison.Ordinal)
    && businessTaxWorkspaceComponent.Contains("A new valid accounts snapshot is required",
        StringComparison.Ordinal),
    "CT-D3 no longer compares the fixed accounts evidence with the Objective 3 transaction-derived calculation.");
Assert(corporationTaxCalculationReviewService.Contains("SavePeriodAsync", StringComparison.Ordinal)
    && corporationTaxCalculationReviewService.Contains("proposedReview", StringComparison.Ordinal)
    && corporationTaxCalculationReviewService.Contains("var proposed = await BuildAsync", StringComparison.Ordinal)
    && corporationTaxCalculationReviewService.Contains("proposed.Reconciliation.IsReconciled", StringComparison.Ordinal)
    && corporationTaxCalculationReviewService.Contains("periodsNotReady", StringComparison.Ordinal)
    && corporationTaxCalculationReviewService.Contains("complete accounts-period calculation does not reconcile", StringComparison.Ordinal)
    && corporationTaxCalculationReviewService.IndexOf("var proposed = await BuildAsync", StringComparison.Ordinal)
        < corporationTaxCalculationReviewService.IndexOf("TrySaveAsync(saved", StringComparison.Ordinal)
    && corporationTaxCalculationReviewService.Contains("SourceSha256", StringComparison.Ordinal)
    && corporationTaxCalculationReviewService.Contains("InputSha256", StringComparison.Ordinal)
    && corporationTaxCalculationReviewService.Contains("IsReviewed: true, IsStale: false", StringComparison.Ordinal)
    && corporationTaxCalculationReviewService.Contains("AdministratorsRole", StringComparison.Ordinal)
    && corporationTaxCalculationReviewService.Contains("ManagersRole", StringComparison.Ordinal)
    && corporationTaxReviewPersistence.Contains("IsolationLevel.Serializable", StringComparison.Ordinal)
    && corporationTaxReviewPersistence.Contains("expectedRevision", StringComparison.Ordinal)
    && corporationTaxReviewSchema.Contains("Tax.CorporationTaxReview", StringComparison.Ordinal)
    && corporationTaxReviewSchema.Contains("ReviewedBy", StringComparison.Ordinal)
    && corporationTaxReviewSchema.Contains("SourceSha256", StringComparison.Ordinal)
    && corporationTaxPeriodReviewComponent.Contains("Reviewed filing inputs", StringComparison.Ordinal)
    && corporationTaxPeriodReviewComponent.Contains("Review and save", StringComparison.Ordinal)
    && corporationTaxPeriodReviewComponent.Contains("Company loans to participators apply (CT600A)", StringComparison.Ordinal)
    && businessTaxWorkspaceComponent.Contains("SavePeriodReviewAsync", StringComparison.Ordinal),
    "CT-D3 no longer preserves attributable reviewed inputs or fails closed when their source becomes stale.");
Assert(corporationTaxPreparationService.Contains("CorporationTaxPreparer", StringComparison.Ordinal)
    && corporationTaxPreparationService.Contains("CorporationTaxPopulator", StringComparison.Ordinal)
    && corporationTaxPreparationService.Contains("TcCorporationTaxSourceReader", StringComparison.Ordinal)
    && corporationTaxPreparationService.Contains("PreparedArtifactStatus.Preview", StringComparison.Ordinal)
    && corporationTaxPreparationService.Contains("ReadAcceptedForCorporationTaxAsync", StringComparison.Ordinal)
    && corporationTaxPreparationService.Contains("ReadReviewedUtrAsync", StringComparison.Ordinal)
    && corporationTaxPreparationService.Contains("registration.IsReviewed", StringComparison.Ordinal)
    && corporationTaxPreparationService.Contains("ReturnDetailsSha256", StringComparison.Ordinal)
    && corporationTaxPreparationService.Contains(
        "CorporationTaxSupportedScopeDeclaration.RequireConfirmed", StringComparison.Ordinal)
    && corporationTaxPreparationService.Contains("ScopeDeclarationText", StringComparison.Ordinal)
    && !corporationTaxPreparationPersistence.Contains("UPDATE Tax.CorporationTaxPreparation",
        StringComparison.OrdinalIgnoreCase)
    && corporationTaxPreparationController.Contains("no-store, max-age=0", StringComparison.Ordinal)
    && corporationTaxPreparationController.Contains("Managers,Administrators", StringComparison.Ordinal)
    && corporationTaxPreparationComponent.Contains("Preview ready", StringComparison.Ordinal)
    && corporationTaxPreparationComponent.Contains("This creates review copies only", StringComparison.Ordinal)
    && corporationTaxPreparationComponent.Contains("It does not approve, submit or contact HMRC",
        StringComparison.Ordinal)
    && businessTaxWorkspaceComponent.Contains("TaxHubCorporationTaxPreparation", StringComparison.Ordinal),
    "CT-D4 no longer freezes Objective 3 preview bytes behind the reviewed, privileged and fail-closed boundary.");
Assert(corporationTaxApprovalService.Contains("CT600-RETURN-APPROVAL-1", StringComparison.Ordinal)
    && corporationTaxApprovalService.Contains("DocumentManifestSha256", StringComparison.Ordinal)
    && corporationTaxApprovalService.Contains("ApprovalSha256", StringComparison.Ordinal)
    && corporationTaxApprovalService.Contains("preparation.ScopeDeclarationVersion",
        StringComparison.Ordinal)
    && corporationTaxApprovalService.Contains("preparation.ScopeDeclarationText",
        StringComparison.Ordinal)
    && corporationTaxApprovalService.Contains("preparation.ScopeDeclarationSha256",
        StringComparison.Ordinal)
    && corporationTaxApprovalService.Contains("VerifyRetainedContentAsync", StringComparison.Ordinal)
    && corporationTaxApprovalService.Contains("await RequireCurrentAsync", StringComparison.Ordinal)
    && corporationTaxApprovalService.Contains("PreparedArtifactStatus.Preview", StringComparison.Ordinal)
    && corporationTaxApprovalService.Contains("Corporation Tax approval requires Administrator or Manager permission",
        StringComparison.Ordinal)
    && corporationTaxApprovalPersistence.Contains("IsolationLevel.Serializable", StringComparison.Ordinal)
    && corporationTaxApprovalPersistence.Contains("AddOrGetAsync", StringComparison.Ordinal)
    && !corporationTaxApprovalPersistence.Contains("UPDATE Tax.CorporationTaxApproval",
        StringComparison.OrdinalIgnoreCase)
    && corporationTaxPreparationComponent.Contains("Declaration and approval", StringComparison.Ordinal)
    && corporationTaxPreparationComponent.Contains("Approve exact return — does not submit", StringComparison.Ordinal)
    && corporationTaxPreparationComponent.Contains("Approved and retained — not submitted to HMRC", StringComparison.Ordinal)
    && corporationTaxPreparationComponent.Contains("Next: submit the approved return to HMRC", StringComparison.Ordinal)
    && corporationTaxPreparationComponent.Contains("OnApprovalStateChanged", StringComparison.Ordinal)
    && businessTaxWorkspaceComponent.Contains("Approval complete — submission is next", StringComparison.Ordinal)
    && businessTaxWorkspaceComponent.Contains("_ when _hasApprovedReturn => \"Approved\"", StringComparison.Ordinal),
    "CT-D5 no longer binds a privileged legal declaration to the exact current retained documents without dispatch.");
var corporationTaxSubmitStart = corporationTaxTransactionService.IndexOf(
    "public async Task<CorporationTaxTransactionStatus> SubmitApprovedOnceAsync",
    StringComparison.Ordinal);
var corporationTaxCurrentGate = corporationTaxTransactionService.IndexOf(
    "current.IsCurrent", corporationTaxSubmitStart, StringComparison.Ordinal);
var corporationTaxConversationLookup = corporationTaxTransactionService.IndexOf(
    "conversationStore.GetForLogicalSubmissionAsync", corporationTaxSubmitStart,
    StringComparison.Ordinal);
var corporationTaxConversationPrepare = corporationTaxTransactionService.IndexOf(
    "coordinator.PrepareAsync", corporationTaxSubmitStart, StringComparison.Ordinal);
Assert(corporationTaxTransactionService.Contains("FamilyGateEnabled", StringComparison.Ordinal)
    && corporationTaxTransactionService.Contains("CorporationTaxTransactionEngineMode.Disabled", StringComparison.Ordinal)
    && corporationTaxTransactionService.Contains("PreparedArtifactStatus.SubmissionReady", StringComparison.Ordinal)
    && corporationTaxTransactionService.Contains("approvals.GetAsync", StringComparison.Ordinal)
    && corporationTaxTransactionService.Contains("current.IsCurrent", StringComparison.Ordinal)
    && corporationTaxTransactionService.Contains(
        "The approved Corporation Tax return is no longer current. Nothing was sent.",
        StringComparison.Ordinal)
    && corporationTaxCurrentGate >= corporationTaxSubmitStart
    && corporationTaxCurrentGate < corporationTaxConversationLookup
    && corporationTaxConversationLookup < corporationTaxConversationPrepare
    && corporationTaxSubmissionComponent.Contains("_error = exception.Message", StringComparison.Ordinal)
    && corporationTaxTransactionService.Contains(
        "Guid.NewGuid().ToString(\"N\").ToUpperInvariant()", StringComparison.Ordinal)
    && corporationTaxTransactionService.Contains("SubmissionUncertain before the first HTTP byte", StringComparison.Ordinal)
    && corporationTaxTransactionService.Contains("CorporationTaxProduction", StringComparison.Ordinal)
    && corporationTaxTransactionService.Contains("CorporationTaxGatewayCredentials", StringComparison.Ordinal)
    && corporationTaxTransactionService.Contains("public override string ToString()", StringComparison.Ordinal)
    && corporationTaxTransactionPersistence.Contains("IsolationLevel.Serializable", StringComparison.Ordinal)
    && corporationTaxTransactionPersistence.Contains("GetForLogicalSubmissionAsync", StringComparison.Ordinal)
    && corporationTaxTransactionPersistence.Contains(
        "LogicalSubmissionReference = @logical;", StringComparison.Ordinal)
    && corporationTaxTransactionPersistence.Contains("PollNotBeforeUtc <= @now", StringComparison.Ordinal)
    && corporationTaxTransactionContent.Contains("ICompaniesHouseProtectedContentStore", StringComparison.Ordinal)
    && corporationTaxTransactionContent.Contains("IDataProtectionProvider", StringComparison.Ordinal)
    && corporationTaxTransactionContent.Contains(".Protect(", StringComparison.Ordinal)
    && corporationTaxTransactionContent.Contains(".Unprotect(", StringComparison.Ordinal)
    && corporationTaxTransactionContent.Contains("ct-transaction-payload", StringComparison.Ordinal)
    && corporationTaxTransactionWorker.Contains("BackgroundService", StringComparison.Ordinal)
    && corporationTaxTransactionWorker.Contains("PollOnceAsync", StringComparison.Ordinal)
    && corporationTaxTransactionWorker.Contains("DeleteOnceAsync", StringComparison.Ordinal)
    && !corporationTaxTransactionWorker.Contains("RecoverOnceAsync", StringComparison.Ordinal)
    && corporationTaxFakeAuthority.Contains("Development-only in-process Transaction Engine double", StringComparison.Ordinal)
    && corporationTaxFakeAuthority.Contains("X-TradeControl-Fake-Authority", StringComparison.Ordinal)
    && corporationTaxSubmissionComponent.Contains("Development simulation", StringComparison.Ordinal)
    && corporationTaxPresentation.Contains(
        "Received — awaiting fake-authority outcome", StringComparison.Ordinal)
    && corporationTaxSubmissionComponent.Contains("autocomplete=\"current-password\"", StringComparison.Ordinal)
    && corporationTaxSubmissionComponent.Contains("_password = string.Empty", StringComparison.Ordinal),
    "CT-D6 no longer preserves the closed production gate, one-send claim, protected evidence or browser-independent polling boundary.");
Assert(corporationTaxTransactionService.Contains("ReadOutcomeAsync", StringComparison.Ordinal)
    && corporationTaxTransactionService.Contains("SHA256.HashData(content)", StringComparison.Ordinal)
    && corporationTaxTransactionService.Contains("SupportReference", StringComparison.Ordinal)
    && corporationTaxTransactionPersistence.Contains("ListForOwnerAsync", StringComparison.Ordinal)
    && corporationTaxTransactionPersistence.Contains("ORDER BY UpdatedAtUtc DESC", StringComparison.Ordinal)
    && corporationTaxPreparationController.Contains("Conversation/{reference}/outcome", StringComparison.Ordinal)
    && corporationTaxPreparationController.Contains("X-Corporation-Tax-Outcome-SHA256", StringComparison.Ordinal)
    && corporationTaxPreparationController.Contains("no-store, max-age=0", StringComparison.Ordinal)
    && corporationTaxPresentation.Contains("Return accepted", StringComparison.Ordinal)
    && corporationTaxPresentation.Contains("Return rejected", StringComparison.Ordinal)
    && corporationTaxSubmissionComponent.Contains("Recover submission status", StringComparison.Ordinal)
    && corporationTaxPresentation.Contains("Download receipt", StringComparison.Ordinal)
    && corporationTaxSubmissionComponent.Contains("Support reference", StringComparison.Ordinal)
    && corporationTaxSubmissionComponent.Contains("OnStatusChanged", StringComparison.Ordinal)
    && corporationTaxPreparationComponent.Contains("OnSubmissionStatusChanged", StringComparison.Ordinal)
    && businessTaxWorkspaceComponent.Contains("_submissionSummary.StatusLabel", StringComparison.Ordinal)
    && businessTaxWorkspaceComponent.Contains("_submissionSummary.Message", StringComparison.Ordinal)
    && corporationTaxDashboardComponent.Contains("GetLatestAsync", StringComparison.Ordinal)
    && corporationTaxDashboardComponent.Contains("Do not submit the return again", StringComparison.Ordinal)
    && corporationTaxDashboardComponent.Contains("Corporation Tax return accepted", StringComparison.Ordinal),
    "CT-D7 no longer provides safe outcome readback, receipt access, support references or dashboard next actions.");
Assert(companiesHouseReviewService.Contains("ReadTaxOnProfitAsync", StringComparison.Ordinal)
    && companiesHouseReviewService.Contains("CorporationTaxPeriodAllocation.Split", StringComparison.Ordinal)
    && companiesHouseReviewService.Contains("ReadCorporationTaxLiabilityAsync", StringComparison.Ordinal)
    && companiesHouseReviewService.Contains("ReadFirstAccountsCorporationTaxLiabilityAsync", StringComparison.Ordinal)
    && companiesHouseReviewService.Contains("accountsPeriod.Start == incorporationDate", StringComparison.Ordinal)
    && companiesHouseReviewService.Contains("openingLoss = liability.ClosingLoss", StringComparison.Ordinal)
    && companiesHouseReviewService.Contains("liability.IsFilingReady", StringComparison.Ordinal)
    && companiesHouseReviewService.Contains("taxOnProfit += liability.TaxDue", StringComparison.Ordinal)
    && companiesHouseReviewService.Contains("new(companyNumber, true, true, taxOnProfit, comparativeTaxOnProfit",
        StringComparison.Ordinal)
    && !companiesHouseReviewService.Contains("new(companyNumber, true, true, 0m, period.Comparative is null ? null : 0m",
        StringComparison.Ordinal),
    "Companies House preparation no longer derives its current and comparative tax-on-profit facts from the filing-ready CT liability.");
Assert(corporationTaxSourceReader.Contains("value.ReportingTypeCode == StatutoryAccountsReportingType", StringComparison.Ordinal)
    && corporationTaxSourceReader.Contains("value.AuthorityCode == CompaniesHouseAuthority", StringComparison.Ordinal)
    && corporationTaxSourceReader.Contains("value.ProfileCode == accountsProfile?.ProfileCode", StringComparison.Ordinal)
    && corporationTaxSourceReader.Contains("accountsPeriod.Start", StringComparison.Ordinal)
    && corporationTaxSourceReader.Contains("ReadFirstAccountsCorporationTaxLiabilityAsync", StringComparison.Ordinal)
    && corporationTaxSourceReader.Contains("openingLoss = liability.ClosingLoss", StringComparison.Ordinal)
    && corporationTaxBusinessReader.Contains("Cash.fnTaxCorpFirstAccountsLiabilityUKByVersion", StringComparison.Ordinal)
    && firstAccountsCorporationTaxFunction.Contains("WHERE code.CashTypeCode < 3", StringComparison.Ordinal)
    && firstAccountsCorporationTaxFunction.Contains("payment.PaidInValue - payment.PaidOutValue", StringComparison.Ordinal)
    && firstAccountsCorporationTaxFunction.Contains("account.AccountTypeCode = 2", StringComparison.Ordinal)
    && firstAccountsCorporationTaxFunction.Contains("AccountingDepreciation", StringComparison.Ordinal)
    && firstAccountsCorporationTaxFunction.Contains("profit.AccountingResult + depreciation.AccountingDepreciation", StringComparison.Ordinal)
    && corporationTaxSourceReader.Contains("liability.AccountingDepreciation", StringComparison.Ordinal)
    && firstAccountsCorporationTaxFunction.Contains("Cash.fnTaxCorpMarginalReliefUK", StringComparison.Ordinal)
    && firstAccountsCorporationTaxFunction.Contains("@OpeningLoss", StringComparison.Ordinal)
    && firstAccountsCorporationTaxFunction.Contains("IsAccrualReady = CONVERT(bit, 0)", StringComparison.Ordinal),
    "The exceptional first-accounts CT path no longer remains incorporation-bound, loss-sequential, filing-only or aligned with normal transaction and marginal-relief semantics.");
Assert(corporationTaxCalculationReviewService.Contains(
        "incorporationDate == continuation.AccountsPeriodStart", StringComparison.Ordinal)
    && corporationTaxCalculationReviewService.Contains(
        "ReadFirstAccountsCorporationTaxLiabilityAsync", StringComparison.Ordinal)
    && corporationTaxCalculationReviewService.Contains(
        "openingLoss = liability.ClosingLoss", StringComparison.Ordinal)
    && corporationTaxCalculationReviewService.Contains(
        "ReadCorporationTaxLiabilityAsync", StringComparison.Ordinal),
    "The File Return calculation review no longer selects the isolated first-accounts liability path while preserving the normal annual path.");
Assert(accountsWorkspaceComponent.Contains("ActivePanelIndexChanged=\"LoadSectionAsync\"", StringComparison.Ordinal)
    && accountsWorkspaceComponent.Contains("_loadedSections.Contains(section)", StringComparison.Ordinal)
    && accountsWorkspaceComponent.Contains("TaxHubAccountsWorkspaceSection.Filing", StringComparison.Ordinal)
    && accountsWorkspaceComponent.Contains("ServiceScopeFactory.CreateAsyncScope()", StringComparison.Ordinal)
    && accountsWorkspaceComponent.Contains("GetRequiredService<ITaxHubService>()", StringComparison.Ordinal)
    && accountsWorkspaceComponent.Contains("GetRequiredService<ICompaniesHouseFilingContinuationService>()",
        StringComparison.Ordinal)
    && accountsWorkspaceComponent.Contains("GetRequiredService<ICompaniesHouseSubmissionStatusService>()",
        StringComparison.Ordinal),
    "Accounts no longer loads and caches its expensive report sections on demand using an isolated database scope.");
var periodsPanelComponent = File.ReadAllText(Path.Combine(root, "src", "TCWeb", "Pages", "Admin", "Manager",
    "Components", "PeriodsPanel.razor"));
var periodCloseProcedure = File.ReadAllText(Path.Combine(root, "src", "sqlnode", "src", "tcNodeDb4", "App",
    "Stored Procedures", "proc_PeriodClose.sql"));
Assert(periodsPanelComponent.Contains("CanCloseActivePeriodAsync", StringComparison.Ordinal)
    && periodsPanelComponent.Contains("PaymentStatusCode == (short)NodeEnum.PaymentStatus.Unposted",
        StringComparison.Ordinal)
    && periodsPanelComponent.Contains("Post or delete them before Period End.", StringComparison.Ordinal)
    && periodCloseProcedure.Contains("payment.PaymentStatusCode = 1", StringComparison.Ordinal)
    && periodCloseProcedure.Contains("CASE cash_category.CashPolarityCode", StringComparison.Ordinal)
    && periodCloseProcedure.Contains("JOIN Cash.vwCodeActive AS cash_code", StringComparison.Ordinal)
    && periodCloseProcedure.Contains("ON payment.CashCode = cash_code.CashCode",
        StringComparison.Ordinal)
    && periodCloseProcedure.Contains("JOIN Cash.vwCategoryActive AS cash_category", StringComparison.Ordinal)
    && periodCloseProcedure.Contains("@ClosedStatusCode", StringComparison.Ordinal)
    && periodCloseProcedure.Contains(
        "THROW 51001, 'Period End cannot run because no active accounting period exists.', 1;",
        StringComparison.Ordinal),
    "Period End no longer blocks unposted payments, excludes them from asset summaries or normalizes posted asset polarity.");
Assert(profitAndLossGridComponent.Contains("<HierarchyColumn", StringComparison.Ordinal)
       && profitAndLossGridComponent.Contains("<ChildRowContent>", StringComparison.Ordinal)
       && profitAndLossGridComponent.Contains("Collapse cash-code detail", StringComparison.Ordinal)
       && profitAndLossGridComponent.Contains("ToggleDetailAsync(context.Item, context.Open)", StringComparison.Ordinal)
       && profitAndLossGridComponent.Contains("CollapseAllHierarchy", StringComparison.Ordinal)
       && profitAndLossGridComponent.Contains("ToggleHierarchyVisibilityAsync(item)", StringComparison.Ordinal)
       && profitAndLossGridComponent.Contains("@onclick:stopPropagation=\"true\"", StringComparison.Ordinal)
       && profitAndLossGridComponent.Contains("ButtonDisabledFunc=\"@HasNoDetail\"", StringComparison.Ordinal)
       && accountsWorkspaceComponent.Contains("Sections=\"@Workspace.AnnualDetails\"", StringComparison.Ordinal)
       && accountsWorkspaceComponent.Contains("Sections=\"@Workspace.MonthlyDetails\"", StringComparison.Ordinal)
       && !accountsWorkspaceComponent.Contains("<h2 class=\"h5 mb-1\">Cash Code Details</h2>", StringComparison.Ordinal),
    "Accounts no longer presents annual and monthly cash-code details as one-row-at-a-time hierarchy children.");
Assert(accountsWorkspaceComponent.Contains("OFFICIAL TEST — NOT A LIVE FILING", StringComparison.Ordinal)
       && accountsWorkspaceComponent.Contains("live package reference is not configured", StringComparison.Ordinal)
       && filingInputComponent.Contains("OFFICIAL TEST — NOT LIVE", StringComparison.Ordinal),
    "The filing journey no longer makes its official-test-only environment unmistakable.");
var dashboardObligationsGrid = File.ReadAllText(Path.Combine(root, "src", "TCWeb", "Pages", "Tax", "Hub",
    "Components", "TaxHubObligationsGrid.razor"));
var dashboardComponent = File.ReadAllText(Path.Combine(root, "src", "TCWeb", "Pages", "Tax", "Hub",
    "Components", "TaxHubDashboard.razor"));
Assert(dashboardObligationsGrid.Contains("@if (Items.Count > 10)", StringComparison.Ordinal)
    && dashboardObligationsGrid.Contains("RowsPerPage=\"10\"", StringComparison.Ordinal),
    "The Dashboard obligations summary always renders a pager or lost its bounded page size.");
Assert(dashboardComponent.Contains("A VAT filing needs confirmation", StringComparison.Ordinal)
    && dashboardComponent.Contains("Do not submit the return again", StringComparison.Ordinal)
    && dashboardComponent.Contains("Reconcile with HMRC", StringComparison.Ordinal)
    && dashboardComponent.Contains("OnAfterRenderAsync", StringComparison.Ordinal),
    "The Dashboard no longer restores actionable filing-reconciliation guidance after reconnect or restart.");
Assert(taxHubShellComponent.Contains("_initialWorkspacePending = true", StringComparison.Ordinal)
    && taxHubShellComponent.Contains("OnAfterRenderAsync", StringComparison.Ordinal)
     && taxHubShellComponent.Contains("if (!_initialWorkspacePending)", StringComparison.Ordinal)
     && !taxHubShellComponent.Contains("if (!firstRender || !_initialWorkspacePending)", StringComparison.Ordinal)
    && taxHubShellComponent.Contains("LoadDashboardAssuranceAsync", StringComparison.Ordinal)
    && taxHubShellComponent.Contains("_isWorkspaceLoading = false", StringComparison.Ordinal),
    "The Tax Hub no longer loads a restored pending Dashboard independently of Blazor's first-render transition.");
Assert(dashboardComponent.Contains("AccountsLoading", StringComparison.Ordinal)
    && dashboardComponent.Contains("Loading Accounts Validation", StringComparison.Ordinal)
    && dashboardComponent.Contains("PayloadAuditLoading", StringComparison.Ordinal)
    && dashboardComponent.Contains("Loading Payload Audit", StringComparison.Ordinal)
    && dashboardComponent.Contains("Accounts Validation is unavailable", StringComparison.Ordinal),
    "The Dashboard no longer presents independent loading and failure states for assurance data.");
Assert(taxHubService.Contains("public async Task<TaxHubDashboardCard> GetAccountsValidationCardAsync()", StringComparison.Ordinal)
    && taxHubService.Contains("public async Task<TaxHubPayloadAuditSummary> GetPayloadAuditSummaryAsync()", StringComparison.Ordinal),
    "The Tax Hub service no longer exposes the sequential Dashboard assurance boundaries.");
var taxHubGridComponent = File.ReadAllText(Path.Combine(root, "src", "TCWeb", "Pages", "Tax", "Hub",
    "Components", "TaxHubGrid.razor"));
var taxHubCss = File.ReadAllText(Path.Combine(root, "src", "TCWeb", "wwwroot", "css", "modules", "taxHub.css"));
Assert(taxHubGridComponent.Contains("tc-tax-hub-grid-dashboard", StringComparison.Ordinal)
    && taxHubCss.Contains(".tc-tax-hub-grid-dashboard", StringComparison.Ordinal)
    && taxHubCss.Contains("overflow-x: hidden", StringComparison.Ordinal),
    "The Dashboard can inherit the register workspace's horizontal scroller.");
Assert(taxHubCss.Contains(
        ".tc-tax-hub:not(.tc-tax-hub-mobile) .tc-tax-hub-corporation-tax-annual-grid .mud-table-root",
        StringComparison.Ordinal)
    && taxHubCss.Contains(
        ".tc-tax-hub:not(.tc-tax-hub-mobile) .tc-tax-hub-sole-trader-tax-annual-grid .mud-table-root",
        StringComparison.Ordinal)
    && taxHubCss.Contains("table-layout: auto", StringComparison.Ordinal),
    "Annual tax calculations retain their fixed desktop width after crossing the responsive breakpoint.");
Assert(corporationTaxPreparationComponent.Contains("ct-supported-scope-confirmation",
        StringComparison.Ordinal)
    && corporationTaxPreparationComponent.Contains("CorporationTaxSupportedScopeDeclaration.Text",
        StringComparison.Ordinal)
    && corporationTaxPreparationComponent.Contains("_scopeConfirmed",
        StringComparison.Ordinal),
    "The Corporation Tax preparation journey no longer requires the supported-scope declaration.");
Assert(obligationComponent.Contains("tc-vat-obligations-list", StringComparison.Ordinal)
    && obligationComponent.Contains("data-label=\"Status\"", StringComparison.Ordinal),
    "The HMRC obligation rows no longer provide their mobile card labels.");
var obligationService = File.ReadAllText(Path.Combine(root, "src", "TCWeb", "AppServices", "TaxHub", "Vat",
    "VatObligationWorkspaceService.cs"));
Assert(obligationService.Contains("nodeContext.EventLog", StringComparison.Ordinal)
    && obligationService.Contains("nodeContext.ErrorLog", StringComparison.Ordinal)
    && obligationService.Contains("readback.ExistsAsync", StringComparison.Ordinal)
    && obligationService.Contains("AuthorityReturnAlreadyFiled", StringComparison.Ordinal)
    && obligationService.Contains("Cash.vwTaxVatIdentity", StringComparison.Ordinal)
    && obligationService.Contains("Support reference:", StringComparison.Ordinal),
    "The obligations workspace lost VAT identity validation, authority preflight or Event Log diagnostics.");
var reportingProfilePanel = File.ReadAllText(Path.Combine(root, "src", "TCWeb", "Pages", "Admin",
    "Manager", "Components", "ReportingProfilePanel.razor"));
Assert(reportingProfilePanel.Contains("VAT registration number", StringComparison.Ordinal)
    && reportingProfilePanel.Contains("_subjectVatNumber", StringComparison.Ordinal)
    && reportingProfilePanel.Contains("Maintained in the reporting subject's organisation details", StringComparison.Ordinal),
    "Indirect-tax reporting still exposes an ambiguous independently editable authority reference.");
Assert(reportingProfilePanel.Contains("Company number", StringComparison.Ordinal)
    && reportingProfilePanel.Contains("_subjectCompanyNumber", StringComparison.Ordinal)
    && reportingProfilePanel.Contains("six-character Companies House authentication code is a protected filing credential", StringComparison.Ordinal)
    && reportingProfilePanel.Contains("This 10-digit UTR is the HMRC company reference", StringComparison.Ordinal)
    && reportingProfilePanel.Contains("ShowGenericAuthorityReference", StringComparison.Ordinal),
    "Reporting profiles do not clearly distinguish public authority identifiers from filing, activation or payment credentials.");
Assert(reportingProfilePanel.Contains("This profile cannot be saved yet.", StringComparison.Ordinal)
    && reportingProfilePanel.Contains("Values entered below are not retained", StringComparison.Ordinal)
    && reportingProfilePanel.Contains("disabled=\"@(!CanSave)\"", StringComparison.Ordinal)
    && reportingProfilePanel.Contains("SourceRequiredButMissing", StringComparison.Ordinal),
    "A reporting profile can appear saveable when its required statutory Tax Source has not been commissioned.");
var balanceSheetProjection = File.ReadAllText(Path.Combine(root, "src", "sqlnode", "src", "tcNodeDb4",
    "Cash", "Functions", "fnTaxBizBalanceSheet.sql"));
Assert(balanceSheetProjection.Contains("CASE mapping.TagCode", StringComparison.Ordinal)
    && balanceSheetProjection.Contains("BalanceSheet.CreditorsDueAfterOneYear", StringComparison.Ordinal)
    && !balanceSheetProjection.Contains("CASE mapping.MappingRoot", StringComparison.Ordinal),
    "The statutory balance-sheet maturity classification is coupled to a Category Tree root instead of Tax Tag semantics.");
Assert(reportingProfilePanel.Contains("a.JurisdictionCode==_jurisdiction", StringComparison.Ordinal)
    && !reportingProfilePanel.Contains("applicableCodes.Contains", StringComparison.Ordinal),
    "The reporting-profile editor cannot create the first profile because available types depend on existing profiles.");
var profileSaveSql = File.ReadAllText(Path.Combine(root, "src", "sqlnode", "src", "tcNodeDb4", "Cash",
    "Stored Procedures", "proc_ReportingProfileSave.sql"));
var readinessSql = File.ReadAllText(Path.Combine(root, "src", "sqlnode", "src", "tcNodeDb4", "App",
    "Functions", "fnStatutoryContextReadiness.sql"));
Assert(profileSaveSql.Contains("SET @AuthorityReference = @SubjectVatNumber", StringComparison.Ordinal)
    && readinessSql.Contains("VAT-IDENTITY-MISMATCH", StringComparison.Ordinal)
    && readinessSql.Contains("Cash.vwTaxVatIdentity", StringComparison.Ordinal),
    "The database no longer derives or validates the indirect-tax VAT identity from the reporting subject.");
var reportingTypeSql = File.ReadAllText(Path.Combine(root, "src", "sqlnode", "src", "tcNodeDb4", "App",
    "Tables", "tbReportingType.sql"));
Assert(reportingTypeSql.Contains("[ReportingTypeCode] SMALLINT", StringComparison.Ordinal)
    && reportingTypeSql.Contains("[ReportingTypeName] NVARCHAR", StringComparison.Ordinal),
    "The reporting-type catalogue no longer follows the numeric enum schema convention.");
var alignmentSql = File.ReadAllText(Path.Combine(root, "src", "sqlnode", "src", "tcNodeDb4", "App",
    "Stored Procedures", "proc_DatasetSyntheticMIS_VatSandboxAlign.sql"));
Assert(alignmentSql.Contains("ValueSourceCode = N'SYNTHETIC'", StringComparison.Ordinal)
    && alignmentSql.Contains("Cash.vwTaxVatSubmission", StringComparison.Ordinal)
    && alignmentSql.Contains("Cash.proc_ReportingProfileSave", StringComparison.Ordinal)
    && alignmentSql.Contains("UPDATE Subject.tbVirtual", StringComparison.Ordinal)
    && alignmentSql.Contains("@ValidFrom > @ObligationStart", StringComparison.Ordinal)
    && alignmentSql.Contains("@SandboxVrn = N'999000001'", StringComparison.Ordinal),
    "The disposable VAT alignment guard, historical profile coverage or authoritative calculation/configuration boundary changed.");
var syntheticBootstrapSql = File.ReadAllText(Path.Combine(root, "src", "sqlnode", "src", "tcNodeDb4", "App",
    "Stored Procedures", "proc_DatasetSyntheticMIS_Bootstrap.sql"));
var syntheticProcedureSql = File.ReadAllText(Path.Combine(root, "src", "sqlnode", "src", "tcNodeDb4", "App",
    "Stored Procedures", "proc_DatasetSyntheticMIS.sql"));
var optionsSql = File.ReadAllText(Path.Combine(root, "src", "sqlnode", "src", "tcNodeDb4", "App",
    "Tables", "tbOptions.sql"));
var nodeBusinessInitSql = File.ReadAllText(Path.Combine(root, "src", "sqlnode", "src", "tcNodeDb4", "App",
    "Stored Procedures", "proc_NodeBusinessInit.sql"));
var optionsModelSource = File.ReadAllText(Path.Combine(root, "src", "TCWeb", "Models", "App_tbOption.cs"));
var nodeDatabaseProject = File.ReadAllText(Path.Combine(root, "src", "sqlnode", "src", "tcNodeDb4",
    "tcNodeDb4.sqlproj"));
var postDeploymentSql = File.ReadAllText(Path.Combine(root, "src", "sqlnode", "src", "tcNodeDb4",
    "Script.PostDeployment.sql"));
var nodeSettingsSource = File.ReadAllText(Path.Combine(root, "src", "TCWeb", "Data", "NodeSettings.cs"));
var syntheticHorizonSql = File.ReadAllText(Path.Combine(root, "src", "sqlnode", "src", "tcNodeDb4", "Tests",
    "SyntheticDatasetCompletedYearHorizon.sql"));
var commissioningReadinessSql = File.ReadAllText(Path.Combine(root, "src", "sqlnode", "src", "tcNodeDb4", "Tests",
    "NodeCommissioningReadiness.sql"));
Assert(syntheticBootstrapSql.Contains("@ReserveAccount = ra.AccountName", StringComparison.Ordinal)
    && !syntheticBootstrapSql.Contains("@ReserveAccount = ra.AccountCode", StringComparison.Ordinal),
    "Synthetic reinitialisation maps the reserve account code into its display-name parameter.");
var syntheticPrecheckAt = syntheticProcedureSql.IndexOf("THROW 51321", StringComparison.Ordinal);
var syntheticTransactionAt = syntheticProcedureSql.IndexOf("BEGIN TRAN", StringComparison.Ordinal);
var syntheticBootstrapAt = syntheticProcedureSql.IndexOf("EXEC App.proc_DatasetSyntheticMIS_Bootstrap", StringComparison.Ordinal);
var syntheticPostcheckAt = syntheticProcedureSql.IndexOf("THROW 51322", StringComparison.Ordinal);
var syntheticContinuationAt = syntheticProcedureSql.IndexOf("EXEC App.proc_DatasetSyntheticMIS_StatutoryProfile", StringComparison.Ordinal);
var bootstrapResetAt = syntheticBootstrapSql.IndexOf("EXEC App.proc_NodeDataInit", StringComparison.Ordinal);
var bootstrapRecommissionAt = syntheticBootstrapSql.IndexOf("EXEC App.proc_NodeBusinessInit", bootstrapResetAt,
    StringComparison.Ordinal);
Assert(optionsSql.Contains("[IsLive]             BIT            CONSTRAINT [DF_App_tbOptions_IsLive] DEFAULT ((1)) NOT NULL", StringComparison.Ordinal)
       && optionsModelSource.Contains("public bool IsLive { get; set; }", StringComparison.Ordinal)
       && nodeBusinessInitSql.Contains("@IsLive BIT = 1", StringComparison.Ordinal)
       && nodeBusinessInitSql.Contains("\t\t@IsLive,", StringComparison.Ordinal)
       && postDeploymentSql.Contains("@SQLBuild INT = 27", StringComparison.Ordinal),
    "The authoritative tenant classification is not mapped end to end or no longer fails safe as live.");
Assert(syntheticPrecheckAt >= 0 && syntheticPrecheckAt < syntheticTransactionAt
       && syntheticBootstrapAt > syntheticTransactionAt
       && syntheticPostcheckAt > syntheticBootstrapAt
       && syntheticContinuationAt > syntheticPostcheckAt
       && syntheticBootstrapSql.Contains("THROW 51323", StringComparison.Ordinal)
       && syntheticBootstrapSql.Contains("JOIN dbo.AspNetUsers asp", StringComparison.Ordinal)
       && syntheticBootstrapSql.Contains("WHERE u.IsEnabled <> 0", StringComparison.Ordinal)
       && syntheticBootstrapSql.Contains("ORDER BY u.IsAdministrator DESC", StringComparison.Ordinal)
       && syntheticBootstrapSql.Contains("no enabled business profile is linked to an Identity user", StringComparison.Ordinal)
       && !syntheticBootstrapSql.Contains("IF NOT EXISTS (SELECT 1 FROM Usr.vwCredentials)", StringComparison.Ordinal)
       && syntheticProcedureSql.Contains("EXEC App.proc_ErrorLog;\r\n\t\tTHROW;", StringComparison.Ordinal)
       && bootstrapResetAt >= 0
       && bootstrapRecommissionAt > bootstrapResetAt
       && syntheticBootstrapSql.IndexOf("@IsLive = 0", bootstrapRecommissionAt, StringComparison.Ordinal) > bootstrapRecommissionAt,
    "Synthetic generation is not guarded before reset, during direct bootstrap and again before post-bootstrap continuation.");
Assert(!optionsSql.Contains("IsInitialised", StringComparison.Ordinal)
    && nodeSettingsSource.Contains("public bool IsCommissioned", StringComparison.Ordinal)
    && nodeSettingsSource.Contains("options.CategoryVersionId equals version.VersionId", StringComparison.Ordinal)
    && !nodeDatabaseProject.Contains("<PreDeploy", StringComparison.Ordinal)
    && !postDeploymentSql.Contains("proc_Initialised", StringComparison.Ordinal)
    && !postDeploymentSql.Contains("proc_DatasetSyntheticMIS_Bootstrap", StringComparison.Ordinal)
    && syntheticHorizonSql.Contains("active commissioned Category Tree", StringComparison.Ordinal)
    && commissioningReadinessSql.Contains("classified as commissioned", StringComparison.Ordinal)
    && commissioningReadinessSql.Contains("was not classified as commissioned", StringComparison.Ordinal)
    && commissioningReadinessSql.Contains("ROLLBACK TRANSACTION", StringComparison.Ordinal)
    && !File.Exists(Path.Combine(root, "src", "sqlnode", "src", "tcNodeDb4", "App", "Stored Procedures", "proc_Initialised.sql")),
    "Node commissioning readiness is no longer derived from the active Category Tree.");
var syntheticBootstrapHandler = File.ReadAllText(Path.Combine(root, "src", "TCWeb", "AppServices", "Execution",
    "SyntheticDatasetExecutionHandler.cs"));
var executionWorkerSource = File.ReadAllText(Path.Combine(root, "src", "TCWeb", "AppServices", "Execution",
    "ExecutionWorker.cs"));
var eventLogSql = File.ReadAllText(Path.Combine(root, "src", "sqlnode", "src", "tcNodeDb4", "App",
    "Stored Procedures", "proc_EventLog.sql"));
var eventLogViewSql = File.ReadAllText(Path.Combine(root, "src", "sqlnode", "src", "tcNodeDb4", "App",
    "Views", "vwEventLog.sql"));
var eventLogCleardownSql = File.ReadAllText(Path.Combine(root, "src", "sqlnode", "src", "tcNodeDb4", "App",
    "Stored Procedures", "proc_EventLogCleardown.sql"));
var eventViewerPanel = File.ReadAllText(Path.Combine(root, "src", "TCWeb", "Pages", "Admin", "Manager",
    "Components", "EventViewerPanel.razor"));
var nodeAdmin = File.ReadAllText(Path.Combine(root, "src", "TCWeb", "Data", "NodeAdmin.cs"));
Assert(syntheticBootstrapHandler.Contains("Synthetic dataset bootstrap completed", StringComparison.Ordinal)
    && syntheticBootstrapHandler.Contains("execution.ExecutionCode", StringComparison.Ordinal)
    && syntheticBootstrapHandler.Contains("execution.QueuedBy", StringComparison.Ordinal)
    && syntheticBootstrapHandler.Contains("execution.QueuedOn", StringComparison.Ordinal)
    && eventLogSql.Contains("@InsertedBy NVARCHAR(50) = NULL", StringComparison.Ordinal)
    && eventLogSql.Contains("@EventInsertedBy", StringComparison.Ordinal),
    "Synthetic bootstrap no longer writes an attributable, timestamped Event Log record.");
Assert(syntheticBootstrapHandler.Contains("SyntheticDatasetPolicy.DemandAllowedAsync", StringComparison.Ordinal)
       && executionWorkerSource.Contains("SyntheticDatasetNotAllowedException.SafeMessage", StringComparison.Ordinal)
       && executionWorkerSource.Contains("Synthetic dataset request refused.", StringComparison.Ordinal),
    "The background worker no longer revalidates eligibility or exposes a safe policy-refusal outcome.");
Assert(eventLogViewSql.Contains("COALESCE([user].UserName, eventLog.InsertedBy) AS InsertedBy", StringComparison.Ordinal)
    && eventLogViewSql.Contains("LEFT JOIN Usr.tbUser", StringComparison.Ordinal),
    "The Event Viewer exposes internal user IDs instead of resolving available user names.");
Assert(eventLogCleardownSql.Contains("@CutoffOn DATETIME", StringComparison.Ordinal)
    && eventLogCleardownSql.Contains("@DeletedCount INT OUTPUT", StringComparison.Ordinal)
    && eventLogCleardownSql.Contains("LoggedOn <= @CutoffOn", StringComparison.Ordinal)
    && eventLogCleardownSql.Contains("Event log entries permanently deleted", StringComparison.Ordinal)
    && !eventLogCleardownSql.Contains("@RetentionDays", StringComparison.Ordinal)
    && nodeAdmin.Contains("EventLogDeleteThrough", StringComparison.Ordinal)
    && nodeAdmin.Contains("@DeletedCount OUTPUT", StringComparison.Ordinal)
    && eventViewerPanel.Contains("Delete selected and older entries", StringComparison.Ordinal)
    && eventViewerPanel.Contains("This does not create an archive copy.", StringComparison.Ordinal)
    && eventViewerPanel.Contains("Permanently deleted {deletedCount.Value}", StringComparison.Ordinal)
    && !eventViewerPanel.Contains("Archive older entries", StringComparison.Ordinal),
    "Event Log cleanup is ambiguously presented as archival, uses an approximate cutoff or provides no counted completion feedback.");
var nodeDataInitSql = File.ReadAllText(Path.Combine(root, "src", "sqlnode", "src", "tcNodeDb4", "App",
    "Stored Procedures", "proc_NodeDataInit.sql"));
var liveResetGuardAt = nodeDataInitSql.IndexOf("THROW 51324", StringComparison.Ordinal);
var nodeResetTransactionAt = nodeDataInitSql.IndexOf("BEGIN TRAN", StringComparison.Ordinal);
var optionsResetAt = nodeDataInitSql.IndexOf("DELETE FROM App.tbOptions", StringComparison.Ordinal);
var versionNormalisationAt = nodeDataInitSql.IndexOf("UPDATE Cash.tbCategoryVersion", optionsResetAt,
    StringComparison.Ordinal);
var rootResetAt = nodeDataInitSql.IndexOf("DELETE FROM Cash.tbCategoryRoot", StringComparison.Ordinal);
var draftNormalisationAt = nodeDataInitSql.IndexOf("VersionStatusCode = 0", versionNormalisationAt,
    StringComparison.Ordinal);
var effectiveFromResetAt = nodeDataInitSql.IndexOf("EffectiveFromOn = NULL", versionNormalisationAt,
    StringComparison.Ordinal);
var effectiveToResetAt = nodeDataInitSql.IndexOf("EffectiveToOn = NULL", versionNormalisationAt,
    StringComparison.Ordinal);
var lockReferenceResetAt = nodeDataInitSql.IndexOf("SubmissionLockReference = NULL", versionNormalisationAt,
    StringComparison.Ordinal);
var lockHashResetAt = nodeDataInitSql.IndexOf("SubmissionLockSha256 = NULL", versionNormalisationAt,
    StringComparison.Ordinal);
var lockTimestampResetAt = nodeDataInitSql.IndexOf("SubmissionLockedOn = NULL", versionNormalisationAt,
    StringComparison.Ordinal);
Assert(!nodeDataInitSql.Contains("App.tbInstall", StringComparison.Ordinal)
    && !nodeDataInitSql.Contains("@SQLBuild", StringComparison.Ordinal)
    && nodeDataInitSql.Contains("@ClearOperationalHistory bit = 0", StringComparison.Ordinal)
    && nodeDataInitSql.Contains("IF @ClearOperationalHistory <> 0", StringComparison.Ordinal)
    && nodeDataInitSql.Contains("DELETE FROM App.tbExecution", StringComparison.Ordinal)
    && nodeDataInitSql.Contains("DELETE FROM App.tbEventLog", StringComparison.Ordinal)
    && nodeDataInitSql.Contains("WHERE RegisterName NOT IN", StringComparison.Ordinal)
    && nodeDataInitSql.Contains("UPDATE App.tbRegister", StringComparison.Ordinal)
    && nodeDataInitSql.Contains("UPDATE Invoice.tbType", StringComparison.Ordinal)
    && !nodeDataInitSql.Contains("DELETE FROM Invoice.tbType", StringComparison.Ordinal)
    && nodeDataInitSql.Contains("EXEC App.proc_ErrorLog;\r\n\tTHROW;", StringComparison.Ordinal)
    && setupPanelSource.Contains("InitializeNode(clearOperationalHistory: _editor.IsLive)", StringComparison.Ordinal)
    && liveResetGuardAt >= 0 && liveResetGuardAt < nodeResetTransactionAt
    && optionsResetAt >= 0
    && versionNormalisationAt > optionsResetAt
    && rootResetAt > versionNormalisationAt
    && draftNormalisationAt > versionNormalisationAt && draftNormalisationAt < rootResetAt
    && effectiveFromResetAt > versionNormalisationAt && effectiveFromResetAt < rootResetAt
    && effectiveToResetAt > versionNormalisationAt && effectiveToResetAt < rootResetAt
    && lockReferenceResetAt > versionNormalisationAt && lockReferenceResetAt < rootResetAt
    && lockHashResetAt > versionNormalisationAt && lockHashResetAt < rootResetAt
    && lockTimestampResetAt > versionNormalisationAt && lockTimestampResetAt < rootResetAt,
    "Full-node reset can bypass the live-tenant guard, issue a schema build or delete immutable retained versions without first invalidating their submission locks.");
var categoryTreeMigrationPath = Path.Combine(root, "src", "sqlnode", "src", "tcNodeDb4", "Scripts",
    "DB4 cat change control migration script.sql");
var categoryTreeMigrationBytes = File.ReadAllBytes(categoryTreeMigrationPath);
Assert(categoryTreeMigrationBytes.Length >= 3
    && categoryTreeMigrationBytes[0] == 0xEF
    && categoryTreeMigrationBytes[1] == 0xBB
    && categoryTreeMigrationBytes[2] == 0xBF,
    "The SQLCMD Category Tree migration must retain its UTF-8 BOM so Unicode template text is not decoded as Windows-1252.");
var categoryTotalsView = File.ReadAllText(Path.Combine(root, "src", "sqlnode", "src", "tcNodeDb4", "Cash",
    "Views", "vwCategoryTotals.sql"));
var categoryTreeMigration = File.ReadAllText(categoryTreeMigrationPath);
var cashFlowCategoryRepository = File.ReadAllText(Path.Combine(root, "src", "TCExports", "src",
    "TCExports.Generator", "Data", "SqlServerCashFlowRepository.Categories.cs"));
var cashStatementBuilder = File.ReadAllText(Path.Combine(root, "src", "TCExports", "src",
    "TCExports.Generator", "CashStatement", "CashStatementBuilder.cs"));
var cashFlowPeriodRepository = File.ReadAllText(Path.Combine(root, "src", "TCExports", "src",
    "TCExports.Generator", "Data", "SqlServerCashFlowRepository.Periods.cs"));
var categoryVersionTable = File.ReadAllText(Path.Combine(root, "src", "sqlnode", "src", "tcNodeDb4", "Cash",
    "Tables", "tbCategoryVersion.sql"));
var categoryVersionPublish = File.ReadAllText(Path.Combine(root, "src", "sqlnode", "src", "tcNodeDb4", "Cash",
    "Stored Procedures", "proc_CategoryVersionPublish.sql"));
Assert(categoryTotalsView.Contains("FROM Cash.vwCategoryActive", StringComparison.Ordinal)
    && !categoryTotalsView.Contains("FROM Cash.tbCategory", StringComparison.Ordinal)
    && categoryTreeMigration.Contains("ALTER VIEW [Cash].[vwCategoryTotals]", StringComparison.Ordinal)
    && categoryTreeMigration.Contains("FROM Cash.vwCategoryActive", StringComparison.Ordinal)
    && cashFlowCategoryRepository.Contains("Cash.fnCategoryVersionResolve",
        StringComparison.Ordinal)
    && cashFlowCategoryRepository.Contains("Cash.fnFlowCategoryByVersion",
        StringComparison.Ordinal)
    && !cashFlowCategoryRepository.Contains("Cash.vwCategoryActive", StringComparison.Ordinal)
    && !cashFlowCategoryRepository.Contains("Cash.vwCodeActive", StringComparison.Ordinal)
    && !cashFlowCategoryRepository.Contains("Cash.vwCategoryTotals", StringComparison.Ordinal)
    && cashFlowCategoryRepository.Contains("CommandType.Text", StringComparison.Ordinal)
    && !cashFlowCategoryRepository.Contains("WITH version_context", StringComparison.OrdinalIgnoreCase)
    && !cashFlowCategoryRepository.Contains("CROSS APPLY", StringComparison.OrdinalIgnoreCase)
    && !cashFlowCategoryRepository.Contains("UNION ALL", StringComparison.OrdinalIgnoreCase)
    && !cashFlowCategoryRepository.Contains("FROM Cash.tbCategory", StringComparison.OrdinalIgnoreCase)
    && !cashFlowCategoryRepository.Contains("JOIN Cash.tbCategory", StringComparison.OrdinalIgnoreCase)
    && !cashFlowCategoryRepository.Contains("UPDATE App.tbOptions", StringComparison.OrdinalIgnoreCase)
    && !cashStatementBuilder.Contains("CATEGORY_VERSION_OPTIONAL_PROJECTION_MISMATCH",
        StringComparison.Ordinal)
    && !cashStatementBuilder.Contains("CATEGORY_VERSION_CASH_CODE_UNMAPPED",
        StringComparison.Ordinal)
    && categoryTreeMigration.Contains(
        "CREATE OR ALTER FUNCTION Cash.fnCategoryVersionProjectionMismatches",
        StringComparison.Ordinal)
    && categoryTreeMigration.Contains(
        "CREATE OR ALTER FUNCTION Cash.fnCategoryVersionUnmappedCashCodes",
        StringComparison.Ordinal),
    "The Cash Statement category-total or token-resolution boundary can still combine multiple Category Tree versions.");
Assert(categoryVersionTable.Contains("[EffectiveFromOn] DATE", StringComparison.Ordinal)
    && categoryVersionTable.Contains("[EffectiveToOn] DATE", StringComparison.Ordinal)
    && categoryVersionPublish.Contains("@EffectiveFromOn = EffectiveFromOn", StringComparison.Ordinal)
    && categoryVersionPublish.Contains("EffectiveToOn = DATEADD(DAY, -1, @EffectiveFromOn)",
        StringComparison.Ordinal)
    && !categoryVersionPublish[..categoryVersionPublish.IndexOf(")", StringComparison.Ordinal)]
        .Contains("@EffectiveFromOn", StringComparison.Ordinal)
    && cashFlowCategoryRepository.Contains("Cash.fnCategoryVersionTimeline()", StringComparison.Ordinal)
    && cashFlowPeriodRepository.Contains("App.fnStatementPeriods()", StringComparison.Ordinal)
    && categoryTreeMigration.Contains("CREATE OR ALTER FUNCTION Cash.fnCategoryVersionTimeline()",
        StringComparison.Ordinal)
    && categoryTreeMigration.Contains("CREATE OR ALTER FUNCTION App.fnStatementPeriods()",
        StringComparison.Ordinal),
    "Category Tree effectivity is not an inclusive SQL-managed date interval or period attribution bypasses its authoritative functions.");
var cashStatementPage = File.ReadAllText(Path.Combine(root, "src", "TCWeb", "Pages", "Cash", "Accounts",
    "CashStatement.cshtml"));
var cashStatementPageModel = File.ReadAllText(Path.Combine(root, "src", "TCWeb", "Pages", "Cash", "Accounts",
    "CashStatement.cshtml.cs"));
var cashStatementSettings = File.ReadAllText(Path.Combine(root, "src", "TCExports", "src",
    "TCExports.Generator", "CashStatement", "CashStatementSettingsData.cs"));
var cashStatementXlsxRenderer = File.ReadAllText(Path.Combine(root, "src", "TCExports", "src",
    "TCExports.Generator", "Excel", "CashStatementXlsxRenderer.cs"));
var cashStatementOdsRenderer = File.ReadAllText(Path.Combine(root, "src", "TCExports", "src",
    "TCExports.Generator", "Ods", "CashStatementOdsRenderer.cs"));
Assert(cashStatementPage.Contains("asp-for=\"CategoryVersionId\"", StringComparison.Ordinal)
    && cashStatementPage.Contains("Active —", StringComparison.Ordinal)
    && cashStatementPage.Contains("<details class=\"cash-category-version\"", StringComparison.Ordinal)
    && cashStatementPage.Contains("open=\"@showCategoryVersionSelector\"", StringComparison.Ordinal)
    && cashStatementPage.Contains("does not change the active Category Tree", StringComparison.Ordinal)
    && cashStatementPageModel.Contains("[BindProperty] public string? CategoryVersionId", StringComparison.Ordinal)
    && cashStatementPageModel.Contains("CategoryVersionStatus.Published", StringComparison.Ordinal)
    && cashStatementPageModel.Contains("CategoryVersionStatus.Submitted", StringComparison.Ordinal)
    && cashStatementPageModel.Contains("CategoryVersionStatus.Archived", StringComparison.Ordinal)
    && !cashStatementPageModel.Contains("CategoryVersionStatus.Draft", StringComparison.Ordinal)
    && cashStatementPageModel.Contains("ModelState.AddModelError(nameof(CategoryVersionId)", StringComparison.Ordinal)
    && cashStatementPageModel.Contains("string.IsNullOrWhiteSpace(CategoryVersionId) ? null", StringComparison.Ordinal),
    "The Cash Statement selector is not Active-default, eligible-version-only, or fail-closed at the page boundary.");
Assert(cashStatementSettings.Contains("AddVersion(settings, \"Selected\"", StringComparison.Ordinal)
    && cashStatementSettings.Contains("AddVersion(settings, \"Active\"", StringComparison.Ordinal)
    && cashStatementSettings.Contains("canonical SHA-256", StringComparison.Ordinal)
    && cashStatementSettings.Contains("Not validated since latest tree change", StringComparison.Ordinal)
    && cashStatementSettings.Contains("DiffersFromSelectedVersion", StringComparison.Ordinal)
    && cashStatementXlsxRenderer.Contains("CashStatementSettingsDataBuilder.Build", StringComparison.Ordinal)
    && cashStatementOdsRenderer.Contains("CashStatementSettingsDataBuilder.Build", StringComparison.Ordinal),
    "XLSX and ODS Settings do not share Category Tree evidence and differing-period metadata.");
var restoreDomainUsersAt = syntheticBootstrapSql.IndexOf("INSERT INTO Usr.tbUser", StringComparison.Ordinal);
var restoreIdentityUsersAt = syntheticBootstrapSql.IndexOf("INSERT INTO dbo.AspNetUsers", StringComparison.Ordinal);
Assert(syntheticBootstrapSql.Contains("SELECT * INTO #Keep_AspNetUsers FROM dbo.AspNetUsers;", StringComparison.Ordinal)
    && !syntheticBootstrapSql.Contains("#Keep_AspNetUsers FROM dbo.AspNetUsers WHERE", StringComparison.Ordinal)
    && syntheticBootstrapSql.Contains("#Keep_UsrUsers", StringComparison.Ordinal)
    && syntheticBootstrapSql.Contains("#Keep_AspNetUserRoles", StringComparison.Ordinal)
    && syntheticBootstrapSql.Contains("#Keep_AspNetUserClaims", StringComparison.Ordinal)
    && syntheticBootstrapSql.Contains("#Keep_AspNetUserLogins", StringComparison.Ordinal)
    && syntheticBootstrapSql.Contains("#Keep_AspNetUserTokens", StringComparison.Ordinal)
    && restoreDomainUsersAt >= 0
    && restoreIdentityUsersAt > restoreDomainUsersAt
    && syntheticBootstrapSql.Contains("PhoneNumberConfirmed = source.PhoneNumberConfirmed", StringComparison.Ordinal)
    && syntheticBootstrapSql.Contains("tenant user directory was not restored exactly", StringComparison.Ordinal),
    "Synthetic recommissioning no longer preserves and verifies the complete tenant user directory before restoring Identity.");
var syntheticMonthConsumers = new[]
{
    "proc_DatasetSyntheticMIS_ProjectPay.sql",
    "proc_DatasetSyntheticMIS_PayMisc.sql",
    "proc_DatasetSyntheticMIS_PayWages.sql",
    "proc_DatasetSyntheticMIS_Expenses.sql"
};
Assert(syntheticMonthConsumers.All(fileName => File.ReadAllText(Path.Combine(root, "src", "sqlnode", "src",
        "tcNodeDb4", "App", "Stored Procedures", fileName))
    .Contains("OPTION (MAXRECURSION 0)", StringComparison.Ordinal)),
    "A synthetic month-expansion consumer can still fail beyond SQL Server's default 100 recursion levels.");

var returnReview = File.ReadAllText(Path.Combine(root, "src", "TCWeb", "Pages", "Tax", "Hub",
    "Components", "TaxHubVatReturnReview.razor"));
var obligationsPanel = File.ReadAllText(Path.Combine(root, "src", "TCWeb", "Pages", "Tax", "Hub",
    "Components", "TaxHubVatObligations.razor"));
Assert(obligationsPanel.Contains("item.CanReview && VatHost.Value.ReviewEnabled", StringComparison.Ordinal)
    && obligationsPanel.Contains("_selected is not null && VatHost.Value.ReviewEnabled", StringComparison.Ordinal)
    && obligationsPanel.Contains("Return review is currently locked", StringComparison.Ordinal),
    "The VAT obligations panel no longer has an independent preparation-and-review gate.");
Assert(appServiceRegistration.Contains("VatPersistenceMode.DevelopmentFiles", StringComparison.Ordinal)
    && appServiceRegistration.Contains("or VatPersistenceMode.AzureManaged", StringComparison.Ordinal)
    && appServiceRegistration.Contains("IVatFilingHistoryService, VatFilingHistoryService", StringComparison.Ordinal),
    "Azure-managed composition did not activate filing history over durable dispatch evidence.");
var sharedLayout = File.ReadAllText(Path.Combine(root, "src", "TCWeb", "Pages", "Shared", "_Layout.cshtml"));
Assert(sharedLayout.Contains("@inject UserManager<TradeControlWebUser> UserManager", StringComparison.Ordinal)
    && sharedLayout.Contains("@inject NodeContext NodeContext", StringComparison.Ordinal)
    && !sharedLayout.Contains("CreateScope()", StringComparison.Ordinal),
    "The shared layout creates a detached dependency scope that can lose the resolved tenant during Tax Hub prerendering.");
Assert(returnReview.Contains("The values below are read from the immutable prepared request", StringComparison.Ordinal)
    && returnReview.Contains("following day as the exclusive period boundary", StringComparison.Ordinal)
    && returnReview.Contains("Approve return — does not submit", StringComparison.Ordinal)
    && returnReview.Contains("Not yet submitted to HMRC", StringComparison.Ordinal)
    && returnReview.Contains("Final step — submit to HMRC", StringComparison.Ordinal)
    && returnReview.Contains("aria-label=\"Prepared VAT return values\"", StringComparison.Ordinal)
    && returnReview.Contains("alert alert-success py-2\" role=\"status\"", StringComparison.Ordinal)
    && returnReview.Contains("FindingClass(finding.Severity) py-2\" role=\"alert\"", StringComparison.Ordinal),
    "The Phase 6.3 exact-review boundary or separate submit gate is no longer explicit in the UI.");
Assert(returnReview.Contains("!SubmissionGate.IsEnabled", StringComparison.Ordinal)
    && returnReview.Contains("Approved and retained — not submitted to HMRC", StringComparison.Ordinal),
    "An approved accreditation candidate can expose the HMRC submission action while its tenant dispatch gate is disabled.");
Assert(returnReview.Contains("@bind=\"_confirmed\"", StringComparison.Ordinal)
    && !returnReview.Contains("checked=", StringComparison.OrdinalIgnoreCase)
    && returnReview.Contains("_warningsAcknowledged", StringComparison.Ordinal),
    "The legal declaration or warning acknowledgement is not explicit and unchecked by default.");
Assert(!returnReview.Contains("<input", StringComparison.OrdinalIgnoreCase)
        || !returnReview.Contains("VatDueSales", StringComparison.Ordinal),
    "The exact VAT boxes appear to be editable or reconstructed in the browser.");
var reviewService = File.ReadAllText(Path.Combine(root, "src", "TCWeb", "AppServices", "TaxHub", "Vat",
    "VatReturnReviewService.cs"));
Assert(reviewService.Contains("new VatReturnPreparer", StringComparison.Ordinal)
    && reviewService.Contains("Cash.vwTaxVatSubmission", StringComparison.Ordinal) == false
    && reviewService.Contains("FindReusableReviewAsync", StringComparison.Ordinal)
    && reviewService.Contains("OrderByDescending(item => item.Approval is not null)", StringComparison.Ordinal)
    && reviewService.Contains("current.Request.BodySha256 != candidate.PreparedSha256", StringComparison.Ordinal)
    && reviewService.Contains("source.SnapshotToken != candidate.SnapshotToken", StringComparison.Ordinal),
    "VAT approval no longer reuses the Objective 3 preparer or rejects a stale exact candidate.");
Assert(reviewService.Contains("_filingPolicy.CanManageHmrcConnection", StringComparison.Ordinal)
    && reviewService.Contains("TenantReference == identity.TenantReference", StringComparison.Ordinal)
    && reviewService.Contains("PrincipalReference == identity.AspNetSubjectReference", StringComparison.Ordinal)
    && reviewService.Contains("ActorReference == identity.ActorReference", StringComparison.Ordinal),
    "VAT approval lost its filing-role or server-derived tenant/principal/actor boundary.");
Assert(reviewService.Contains("FileSubmissionContentStore", StringComparison.Ordinal)
    && reviewService.Contains("PreparedSha256", StringComparison.Ordinal)
    && reviewService.Contains("DeclarationSha256", StringComparison.Ordinal)
    && reviewService.Contains("nodeContext.ErrorLog", StringComparison.Ordinal),
    "The exact body, declaration evidence, digest, or Event Log support path is missing.");
var declaration = File.ReadAllText(Path.Combine(root, "src", "TCWeb", "AppServices", "TaxHub", "Vat",
    "Declarations", "hmrc-vat-business-2026-09-30.txt")).Trim();
Assert(declaration == "When you submit this VAT information you are making a legal declaration that the information is true and complete. A false declaration can result in prosecution.",
    "The versioned HMRC VAT business declaration changed without an explicit version change.");
Assert(typeof(IVatReturnReviewService).GetMethod(nameof(IVatReturnReviewService.ApproveAsync))!
        .GetParameters().All(parameter => !parameter.Name!.Contains("body", StringComparison.OrdinalIgnoreCase)
            && !parameter.Name.Contains("tenant", StringComparison.OrdinalIgnoreCase)
            && !parameter.Name.Contains("actor", StringComparison.OrdinalIgnoreCase)),
    "The approval boundary accepts a caller-supplied body or protected identity.");
var exactReturn = new VatReturnRequest
{
    PeriodKey = "18A2", VatDueSales = 101.23m, VatDueAcquisitions = 2.34m,
    TotalVatDue = 103.57m, VatReclaimedCurrPeriod = 40.12m, NetVatDue = 63.45m,
    TotalValueSalesExVat = 1001m, TotalValuePurchasesExVat = 402m,
    TotalValueGoodsSuppliedExVat = 3m, TotalAcquisitionsExVat = 4m, Finalised = true
};
var exactBoxes = VatReturnReviewService.ProjectBoxes(exactReturn);
Assert(exactBoxes.Select(box => box.Number).SequenceEqual(Enumerable.Range(1, 9))
    && exactBoxes.Select(box => box.Value).SequenceEqual(
        ["101.23", "2.34", "103.57", "40.12", "63.45", "1001", "402", "3", "4"]),
    "The review projection does not reproduce all nine prepared VAT values exactly and invariantly.");
var evidence = new VatSourceEvidenceSnapshot("database-a", "HOME", 42, "4.1.16", new string('A', 64),
    [new(new DateOnly(2026, 6, 1), 0.05m, "Supplier rounding evidence")]);
Assert(evidence.SameBoundaryAndContent(evidence with { }),
    "An unchanged VAT evidence boundary was treated as concurrent mutation.");
Assert(evidence.SameBoundaryAndContent(evidence with { AccountingEventId = 43 })
    && !evidence.SameBoundaryAndContent(evidence with { SourceInventorySha256 = new string('B', 64) })
    && !evidence.SameBoundaryAndContent(evidence with
        { Adjustments = [new(new DateOnly(2026, 6, 1), 0.05m, "Changed explanation")] }),
    "VAT preparation either treated an unrelated database row-version as a tax mutation or failed to detect scoped source/adjustment mutation.");
var evidenceReader = File.ReadAllText(Path.Combine(root, "src", "TCWeb", "AppServices", "TaxHub", "Vat",
    "VatSourceEvidenceReader.cs"));
Assert(evidenceReader.Contains("App.proc_VatSourceEvidence", StringComparison.Ordinal)
    && reviewService.Contains("evidenceBefore.SameBoundaryAndContent(evidenceAfter)", StringComparison.Ordinal)
    && reviewService.Contains("JsonSerializer.Deserialize<VatReturnRequest>(bodyBytes.Span, VatBodyJson)", StringComparison.Ordinal)
    && reviewService.Contains("PropertyNameCaseInsensitive = true", StringComparison.Ordinal)
    && reviewService.Contains("VatStatutorySeal.Verify", StringComparison.Ordinal)
    && reviewService.Contains("DatabaseInstanceReference != candidate.DatabaseInstanceReference", StringComparison.Ordinal)
    && !reviewService.Contains("AccountingEventId != candidate.AccountingEventId", StringComparison.Ordinal)
    && reviewService.Contains("SourceInventorySha256 != candidate.SourceInventorySha256", StringComparison.Ordinal)
    && reviewService.Contains("changed since this review was prepared", StringComparison.Ordinal),
    "VAT preparation lost its scoped source guard, durable database identity, or retained seal verification, or again treated an unrelated row-version as a tax mutation.");
Assert(returnReview.Contains("Submit VAT return to HMRC", StringComparison.Ordinal)
    && returnReview.Contains("@bind=\"_submitConfirmed\"", StringComparison.Ordinal)
    && returnReview.Split("taxHubHmrc.captureClientFacts", StringSplitOptions.None).Length - 1 >= 2
    && returnReview.Contains("if (SubmissionGate.IsEnabled)", StringComparison.Ordinal)
    && returnReview.Contains("AuthorityErrors", StringComparison.Ordinal)
    && returnReview.Contains("VatAuthorityUserMessages.Submission", StringComparison.Ordinal),
    "The approval/submit controls, rejection detail, fresh fraud capture or unknown-outcome warning are missing.");
var submissionService = File.ReadAllText(Path.Combine(root, "src", "TCWeb", "AppServices", "TaxHub", "Vat",
    "VatReturnSubmissionService.cs"));
Assert(submissionService.Contains("IVatApprovedReturnResolver", StringComparison.Ordinal)
    && submissionService.Contains("VatSubmissionResultState.OutcomeUnknown", StringComparison.Ordinal)
    && submissionService.Contains("Succeeded when dispatched.Receipt is not null", StringComparison.Ordinal)
    && submissionService.Contains("Automatic replay remains blocked pending reconciliation", StringComparison.Ordinal)
    && submissionService.Contains("nodeContext.EventLog", StringComparison.Ordinal)
    && submissionService.Contains("dispatched.Errors", StringComparison.Ordinal)
    && !submissionService.Contains("HttpClient", StringComparison.Ordinal)
    && !submissionService.Contains("JsonSerializer", StringComparison.Ordinal),
    "TCWeb submission bypasses the durable approval/gateway boundary or lacks safe outcome diagnostics.");
var connectionService = File.ReadAllText(Path.Combine(root, "src", "TCWeb", "AppServices", "TaxHub", "Vat",
    "VatHmrcConnectionService.cs"));
Assert(connectionService.Contains("_gateway.SendAsync(approved.Request", StringComparison.Ordinal)
    && connectionService.Contains("if (!_submissionGate.IsEnabled)", StringComparison.Ordinal)
    && connectionService.Contains("vat-return-preflight", StringComparison.Ordinal)
    && connectionService.Contains("ActiveSubmissionAttemptException", StringComparison.Ordinal)
    && connectionService.Contains("VatReturnReconciliation.Compare", StringComparison.Ordinal)
    && connectionService.Contains("ParseAuthorityErrors", StringComparison.Ordinal)
    && connectionService.Contains("FRAUD-CONTEXT-REQUIRED", StringComparison.Ordinal),
    "Approved dispatch lost duplicate prevention, exact readback reconciliation or fresh fraud evidence.");
var azureVatPersistence = File.ReadAllText(Path.Combine(root, "src", "TCWeb", "AppServices", "TaxHub", "Vat",
    "AzureVatPersistence.cs"));
Assert(azureVatPersistence.Contains("var isWrite = method is not \"GET\" and not \"HEAD\"", StringComparison.Ordinal)
    && azureVatPersistence.Contains("var blocking = isWrite ?", StringComparison.Ordinal)
    && azureVatPersistence.Contains("item.IsWrite && item.BlocksReplay", StringComparison.Ordinal),
    "Azure VAT persistence incorrectly applies submission replay protection to read-only HMRC enquiries.");
Assert(reviewService.Contains("AzureVatPersistence? azurePersistence", StringComparison.Ordinal)
    && reviewService.Contains("_azurePersistence.AddReviewCandidateAsync", StringComparison.Ordinal)
    && reviewService.Contains("_azurePersistence.AddReviewApprovalAsync", StringComparison.Ordinal)
    && azureVatPersistence.Contains("vat/v1/reviews/", StringComparison.Ordinal)
    && azureVatPersistence.Contains("GetReviewCandidateAsync", StringComparison.Ordinal)
    && azureVatPersistence.Contains("GetReviewApprovalAsync", StringComparison.Ordinal),
    "Azure-managed VAT preparation and approval evidence is not retained in the protected tenant store.");
Assert(reviewService.Contains("WithVerifiedBody(bytes)", StringComparison.Ordinal)
    && reviewService.Contains("GetApprovalAsync", StringComparison.Ordinal)
    && reviewService.Contains("approval.PreparedSha256 != candidate.PreparedSha256", StringComparison.Ordinal),
    "Submission no longer resolves and verifies the durable approval and retained exact bytes.");
var filingHistory = File.ReadAllText(Path.Combine(root, "src", "TCWeb", "AppServices", "TaxHub", "Vat",
    "VatFilingHistoryService.cs"));
var filingHistoryView = File.ReadAllText(Path.Combine(root, "src", "TCWeb", "Pages", "Tax", "Hub",
    "Components", "TaxHubVatFilingHistory.razor"));
Assert(filingHistory.Contains("attempts.ListTenantAsync(identity.TenantReference", StringComparison.Ordinal)
    && filingHistory.Contains("filingPolicy.CanManageHmrcConnection", StringComparison.Ordinal)
    && filingHistory.Contains("attempt.PrincipalReference", StringComparison.Ordinal)
    && filingHistory.Contains("SHA256.HashData(bytes)", StringComparison.Ordinal)
    && filingHistory.Contains("IsVisible(approved, currentVrnDigest", StringComparison.Ordinal)
    && filingHistory.Contains("vat.returns.submit", StringComparison.Ordinal),
    "VAT filing history is not scoped to the server-derived tenant/principal or does not verify dispatched bytes.");
Assert(filingHistory.Contains("AzureVatPersistence? azurePersistence = null", StringComparison.Ordinal)
    && filingHistory.Contains("return (azurePersistence, azurePersistence);", StringComparison.Ordinal),
    "Azure-managed filing history did not select the durable attempt and content stores.");
Assert(filingHistoryView.Contains("VAT filing history", StringComparison.Ordinal)
    && filingHistoryView.Contains("Approved return and audit references", StringComparison.Ordinal)
    && filingHistoryView.Contains("Prepared SHA-256", StringComparison.Ordinal)
    && filingHistoryView.Contains("MaskedVrn", StringComparison.Ordinal)
    && filingHistoryView.Contains("All nine retrieved VAT values exactly match", StringComparison.Ordinal)
    && filingHistoryView.Contains("Do not repeat an uncertain submission", StringComparison.Ordinal)
    && filingHistoryView.Contains("Reconcile with HMRC", StringComparison.Ordinal)
    && filingHistoryView.Split("role=\"status\"", StringSplitOptions.None).Length - 1 >= 4
    && filingHistoryView.Contains("aria-label=\"VAT readback differences\"", StringComparison.Ordinal)
    && filingHistoryView.Contains("aria-label=\"Approved VAT return values\"", StringComparison.Ordinal)
    && filingHistoryView.Contains("taxHubHmrc.captureClientFacts", StringComparison.Ordinal)
    && filingHistoryView.Contains("selected Tax Hub period", StringComparison.Ordinal)
    && !filingHistoryView.Contains("SafePayloadReference", StringComparison.Ordinal)
    && !filingHistoryView.Contains("SafeResponseReference", StringComparison.Ordinal),
    "The ordinary filing-history view lost its evidence summary, masked identity or protected-content boundary.");
Assert(connectionService.Contains("RecordReconciliationAsync", StringComparison.Ordinal)
    && connectionService.Contains("ReconcileApprovedAsync", StringComparison.Ordinal)
    && connectionService.Contains("VatReturnReconciliation.Compare", StringComparison.Ordinal)
    && connectionService.Contains("HMRC-SUCCESS-RECONCILED", StringComparison.Ordinal),
    "Exact authority readback is not durably attached to the immutable filing attempt.");
var visibleApproval = new VatApprovalEvidence("approval", "18A2", new DateOnly(2017, 4, 1),
    new DateOnly(2017, 6, 30), "*****8554", "actor", "VRN-DIGEST", "BODY-DIGEST",
    DateTimeOffset.UtcNow, [], true);
Assert(VatFilingHistoryService.IsVisible(visibleApproval, "VRN-DIGEST", new DateOnly(2017, 6, 30),
        new DateOnly(2017, 4, 1), new DateOnly(2018, 3, 31))
    && !VatFilingHistoryService.IsVisible(visibleApproval, "OLD-VRN", new DateOnly(2017, 6, 30), null, null)
    && !VatFilingHistoryService.IsVisible(visibleApproval, "VRN-DIGEST", new DateOnly(2017, 7, 1), null, null)
    && !VatFilingHistoryService.IsVisible(visibleApproval, "VRN-DIGEST", new DateOnly(2017, 6, 30),
        new DateOnly(2015, 4, 1), new DateOnly(2016, 3, 31)),
    "Filing history did not enforce current VAT identity, adoption date and selected period boundaries.");

Assert(VatAuthorityUserMessages.Obligations("HMRC-CLIENT_OR_AGENT_NOT_AUTHORISED")
        .Contains("correct organisation account", StringComparison.OrdinalIgnoreCase)
    && VatAuthorityUserMessages.Obligations("HMRC-HTTP-429")
        .Contains("Wait", StringComparison.OrdinalIgnoreCase)
    && VatAuthorityUserMessages.Obligations("HMRC-SCHEDULED_MAINTENANCE")
        .Contains("temporarily unavailable", StringComparison.OrdinalIgnoreCase),
    "Documented HMRC obligation failures no longer have actionable, non-technical user guidance.");
var duplicateMessage = VatAuthorityUserMessages.Submission(new(VatSubmissionResultState.Rejected,
    "HMRC-BUSINESS_ERROR", "attempt", 403,
    AuthorityErrors: [new("DUPLICATE_SUBMISSION", "The period was already filed.")]));
Assert(duplicateMessage.Contains("already been filed", StringComparison.OrdinalIgnoreCase)
    && duplicateMessage.Contains("Do not submit", StringComparison.OrdinalIgnoreCase),
    "A duplicate HMRC submission no longer fails safely with reconciliation guidance.");
var connectionView = File.ReadAllText(Path.Combine(root, "src", "TCWeb", "Pages", "Tax", "Hub",
    "Components", "TaxHubHmrcConnection.razor"));
Assert(connectionView.Contains("correct-errors-in-your-vat-return", StringComparison.Ordinal)
    && connectionView.Contains("www.gov.uk/pay-vat", StringComparison.Ordinal)
    && connectionView.Contains("Validate fraud headers", StringComparison.Ordinal)
    && connectionView.Contains("VAT-CONNECTION-TEMPORARILY-UNAVAILABLE", StringComparison.Ordinal)
    && connectionView.Contains("Retry status", StringComparison.Ordinal)
    && connectionView.Contains("No connection was removed", StringComparison.Ordinal)
    && connectionView.Contains("VatConnectionStatusUnavailable", StringComparison.Ordinal),
    "The VAT connection panel lost required HMRC journey guidance or deployed fraud validation.");
var workflowIdentitySource = File.ReadAllText(Path.Combine(root, "src", "TCWeb", "AppServices", "TaxHub", "Vat",
    "VatWorkflowIdentity.cs"));
Assert(workflowIdentitySource.Contains("IDbContextFactory<NodeContext>", StringComparison.Ordinal)
    && workflowIdentitySource.Contains("CreateDbContextAsync", StringComparison.Ordinal),
    "The VAT workflow identity boundary can share a circuit-scoped NodeContext across concurrent components.");
var hmrcControllerSource = File.ReadAllText(Path.Combine(root, "src", "TCWeb", "Controllers",
    "TaxHubHmrcController.cs"));
Assert(hmrcControllerSource.Contains("FraudPrevention/Validate", StringComparison.Ordinal)
    && hmrcControllerSource.Contains("IVatFraudHeaderValidationService", StringComparison.Ordinal),
    "TCWeb no longer validates fraud headers through its own deployed product composition.");
var subjectEvidenceContract = typeof(SubjectBalanceEvidenceSnapshot);
Assert(subjectEvidenceContract.Namespace == "TradeControl.Tax.UK.Application.DataProvision"
    && subjectEvidenceContract.GetProperties().All(property => new[]
        { "CompaniesHouse", "Hmrc", "Credential", "Declaration", "Submission" }
        .All(prohibited => !property.Name.Contains(prohibited, StringComparison.OrdinalIgnoreCase))),
    "The year-end Subject evidence contract is not authority-neutral.");
Assert(typeof(Subjects).GetMethod(nameof(Subjects.YearEndBalanceSnapshotAsync))?.ReturnType
       == typeof(Task<SubjectBalanceEvidenceSnapshot>),
    "Subjects is no longer the intermediary for the year-end balance evidence contract.");
using (var translationContext = new NodeContext(new DbContextOptionsBuilder<NodeContext>()
           .UseSqlServer("Server=translation-only;Database=translation-only;Integrated Security=True;TrustServerCertificate=True")
           .Options))
{
    var optionsEntity = translationContext.Model.FindEntityType(typeof(App_tbOption));
    var cashCodeEntity = translationContext.Model.FindEntityType(typeof(Cash_tbCode));
    var categoryEntity = translationContext.Model.FindEntityType(typeof(Cash_tbCategory));
    var totalEntity = translationContext.Model.FindEntityType(typeof(Cash_tbCategoryTotal));
    var mapEntity = translationContext.Model.FindEntityType(typeof(Cash_tbCategoryCodeMap));
    var rootEntity = translationContext.Model.FindEntityType(typeof(Cash_tbCategoryRoot));
    var versionEntity = translationContext.Model.FindEntityType(typeof(Cash_tbCategoryVersion));
    var expressionEntity = translationContext.Model.FindEntityType(typeof(Cash_tbCategoryExp));
    Assert(optionsEntity is not null
        && optionsEntity.FindProperty(nameof(App_tbOption.CategoryVersionId)) is not null
        && optionsEntity.FindProperty(nameof(App_tbOption.NetProfitCode)) is null
        && optionsEntity.FindProperty(nameof(App_tbOption.VatCategoryCode)) is null,
        "The EF model must map the active CategoryVersionId and must not query retired App.tbOptions root columns.");
    Assert(cashCodeEntity is not null
        && cashCodeEntity.FindProperty(nameof(Cash_tbCode.CategoryCode)) is null
        && cashCodeEntity.GetForeignKeys().All(foreignKey => foreignKey.PrincipalEntityType.ClrType != typeof(Cash_tbCategory)),
        "The EF model must not query or relate through the retired Cash.tbCode.CategoryCode column.");
    Assert(categoryEntity?.FindPrimaryKey()?.Properties.Select(property => property.Name)
            .SequenceEqual([nameof(Cash_tbCategory.VersionId), nameof(Cash_tbCategory.CategoryCode)]) == true
        && categoryEntity.FindProperty("RowVer") is null
        && categoryEntity.FindProperty(nameof(Cash_tbCategory.CashPolarityCode))?.IsNullable == false
        && categoryEntity.FindProperty(nameof(Cash_tbCategory.CashTypeCode))?.IsNullable == false,
        "Cash.tbCategory is not mapped with its version-owned key, required classifications and excluded SQL RowVer.");
    Assert(totalEntity?.FindPrimaryKey()?.Properties.Select(property => property.Name)
            .SequenceEqual([nameof(Cash_tbCategoryTotal.VersionId), nameof(Cash_tbCategoryTotal.ParentCode),
                nameof(Cash_tbCategoryTotal.ChildCode)]) == true
        && totalEntity.FindProperty("RowVer") is null,
        "Cash.tbCategoryTotal is not mapped with its version-owned key and excluded SQL RowVer.");
    Assert(mapEntity?.FindPrimaryKey()?.Properties.Select(property => property.Name)
            .SequenceEqual([nameof(Cash_tbCategoryCodeMap.VersionId), nameof(Cash_tbCategoryCodeMap.CashCode)]) == true
        && mapEntity.FindProperty("RowVer") is null,
        "Cash.tbCategoryCodeMap is not mapped with its version-owned key and excluded SQL RowVer.");
    Assert(rootEntity?.FindPrimaryKey()?.Properties.Select(property => property.Name)
            .SequenceEqual([nameof(Cash_tbCategoryRoot.VersionId), nameof(Cash_tbCategoryRoot.RootTypeCode)]) == true
        && rootEntity.FindProperty("RowVer") is null,
        "Cash.tbCategoryRoot is not mapped with its version-owned key and excluded SQL RowVer.");
    Assert(versionEntity?.FindProperty("RowVer") is null,
        "Cash.tbCategoryVersion must not expose SQL RowVer through EF.");
    Assert(expressionEntity is not null
        && expressionEntity.GetForeignKeys().All(foreignKey => foreignKey.PrincipalEntityType.ClrType != typeof(Cash_tbCategory))
        && expressionEntity.FindProperty("RowVer") is null,
        "Cash.tbCategoryExp must remain current formula metadata without a category foreign key or EF RowVer.");

    var versionedCodeQuery = (from map in translationContext.Cash_tbCategoryCodeMaps
                              join code in translationContext.Cash_tbCodes
                                  on map.CashCode equals code.CashCode
                              join category in translationContext.Cash_tbCategories
                                  on new { map.VersionId, map.CategoryCode }
                                  equals new { category.VersionId, category.CategoryCode }
                              where map.VersionId == "CV00000001"
                              select new { code.CashCode, category.CategoryCode })
        .ToQueryString();
    Assert(versionedCodeQuery.Contains("tbCategoryCodeMap", StringComparison.Ordinal)
        && versionedCodeQuery.Contains("VersionId", StringComparison.Ordinal)
        && !versionedCodeQuery.Contains("[c].[CategoryCode] = [c0].[CategoryCode]", StringComparison.Ordinal),
        "The explicit-version Cash Code query does not use the version-owned mapping boundary.");

    var translatedSummary = translationContext.SubjectDatedBalances(new DateTime(2026, 9, 30))
        .GroupBy(_ => 1)
        .Select(group => new
        {
            DebtorCount = group.Count(row => row.PositionCode == (short)SubjectBalancePosition.OwedToUs),
            CreditorCount = group.Count(row => row.PositionCode == (short)SubjectBalancePosition.OwedByUs),
            DebtorTotal = group.Where(row => row.PositionCode == (short)SubjectBalancePosition.OwedToUs)
                .Sum(row => row.HumanBalance),
            CreditorTotal = group.Where(row => row.PositionCode == (short)SubjectBalancePosition.OwedByUs)
                .Sum(row => row.HumanBalance)
        })
        .ToQueryString();
    Assert(translatedSummary.Contains("fnDatedBalances", StringComparison.Ordinal)
        && translatedSummary.Contains("COUNT", StringComparison.OrdinalIgnoreCase)
        && translatedSummary.Contains("SUM", StringComparison.OrdinalIgnoreCase),
        "The SQL Server provider cannot translate the bounded Subject evidence summary query.");
}
var primaryRootHandlerSource = File.ReadAllText(Path.Combine(root, "src", "TCWeb", "Pages", "Cash",
    "CategoryTree", "CategoryTreeModel.PrimaryRoot.cs"));
Assert(primaryRootHandlerSource.Contains("CategoryTreeService.SetRootAsync", StringComparison.Ordinal)
    && !primaryRootHandlerSource.Contains("NetProfitCode", StringComparison.Ordinal)
    && !primaryRootHandlerSource.Contains("VatCategoryCode", StringComparison.Ordinal),
    "The primary-root handler bypasses the Category Tree command boundary or uses retired options roots.");
var categoryTreePageSource = File.ReadAllText(Path.Combine(root, "src", "TCWeb", "Pages", "Cash",
    "CategoryTree", "Index.cshtml"));
var categoryTreeScriptSource = File.ReadAllText(Path.Combine(root, "src", "TCWeb", "wwwroot", "js",
    "categoryTree.js"));
Assert(categoryTreePageSource.Contains("data-version-id", StringComparison.Ordinal)
    && categoryTreeScriptSource.Contains("payload.versionId", StringComparison.Ordinal)
    && !categoryTreePageSource.Contains("data-row-version", StringComparison.Ordinal)
    && !categoryTreeScriptSource.Contains("expectedRowVersion", StringComparison.Ordinal),
    "Category Tree JavaScript must carry version identity without exposing SQL RowVer.");
var editCategoryHandlerSource = File.ReadAllText(Path.Combine(root, "src", "TCWeb", "Pages", "Cash",
    "CategoryTree", "EditCategory.cshtml.cs"));
Assert(editCategoryHandlerSource.Contains("CategoryTreeService.SaveCategoryAsync", StringComparison.Ordinal)
    && editCategoryHandlerSource.Contains("c.VersionId == VersionId", StringComparison.Ordinal)
    && !editCategoryHandlerSource.Contains("SaveChangesAsync", StringComparison.Ordinal),
    "The category-edit handler bypasses the versioned Category Tree command boundary.");
var categoryTreeHandlerDirectory = Path.Combine(root, "src", "TCWeb", "Pages", "Cash", "CategoryTree");
var versionedMutationHandlers = new[]
{
    "AddCashCode.cshtml.cs",
    "AddCategory.cshtml.cs",
    "CategoryTreeMode.move.cs",
    "CategoryTreeModel.ReorderSiblings.cs",
    "CategoryTreeModel.TypeOrdering.cs",
    "CreateCashCode.cshtml.cs",
    "CreateCategory.cshtml.cs",
    "CreateExpression.cshtml.cs",
    "CreateTotal.cshtml.cs",
    "DeleteCashCode.cshtml.cs",
    "DeleteExpression.cshtml.cs",
    "EditCashCode.cshtml.cs",
    "EditExpression.cshtml.cs",
    "EditTotal.cshtml.cs",
    "Index.cshtml.cs",
    "Move.cshtml.cs"
};
foreach (var handler in versionedMutationHandlers)
{
    var source = File.ReadAllText(Path.Combine(categoryTreeHandlerDirectory, handler));
    Assert(source.Contains("VersionId", StringComparison.Ordinal)
        && !source.Contains("SaveChangesAsync", StringComparison.Ordinal)
        && !source.Contains("ExecuteUpdateAsync", StringComparison.Ordinal)
        && !source.Contains("ExecuteDeleteAsync", StringComparison.Ordinal),
        $"{handler} is not version-explicit or still bypasses the Category Tree command service.");
}
var maintenanceHandlerSource = File.ReadAllText(Path.Combine(categoryTreeHandlerDirectory,
    "CategoryTreeModel.Maintenance.cs"));
Assert(maintenanceHandlerSource.Contains("CategoryTreeService.ApplyBatchAsync", StringComparison.Ordinal)
    && maintenanceHandlerSource.Contains("CategoryTreeService.MoveCashCodeAsync", StringComparison.Ordinal)
    && maintenanceHandlerSource.Contains("CategoryTreeService.DeleteCashCodeAsync(versionId, cashCode",
        StringComparison.Ordinal)
    && !maintenanceHandlerSource.Contains("ExecuteUpdateAsync", StringComparison.Ordinal)
    && !maintenanceHandlerSource.Contains("ExecuteDeleteAsync", StringComparison.Ordinal)
    && maintenanceHandlerSource.Split("SaveChangesAsync", StringSplitOptions.None).Length - 1 == 1,
    "The retained tree maintenance handlers bypass the command boundary; only BI expression error reset may write directly.");
var categoryTreeServiceSource = File.ReadAllText(Path.Combine(root, "src", "TCWeb", "AppServices",
    "CategoryTree", "CategoryTreeChangeControlService.cs"));
Assert(categoryTreeServiceSource.Contains("ApplyBatchAsync", StringComparison.Ordinal)
    && categoryTreeServiceSource.Contains("IsolationLevel.Serializable", StringComparison.Ordinal)
    && categoryTreeServiceSource.Contains("UPDLOCK, HOLDLOCK", StringComparison.Ordinal)
    && categoryTreeServiceSource.Contains("CoalesceBatchEditEventsAsync", StringComparison.Ordinal)
    && categoryTreeServiceSource.Contains("VersionEventId > @EventBoundary", StringComparison.Ordinal)
    && categoryTreeServiceSource.Contains("EnsureActivePublishedVersionAsync", StringComparison.Ordinal)
    && categoryTreeServiceSource.Contains(
        "DeleteCashCodeAsync(string versionId, string cashCode", StringComparison.Ordinal),
    "Composite Category Tree mutations are not locked or do not produce one consolidated audit event.");
var categoryTreeFeedbackSource = File.ReadAllText(Path.Combine(root, "src", "TCWeb", "AppServices",
    "CategoryTree", "CategoryTreeCommandFeedback.cs"));
Assert(categoryTreeFeedbackSource.Contains("sqlException.Number is 1205 or 1222 or 3960",
        StringComparison.Ordinal)
    && categoryTreeFeedbackSource.Contains("sqlException.Number is >= 51000 and <= 51999",
        StringComparison.Ordinal)
    && maintenanceHandlerSource.Contains("CategoryTreeCommandFeedback.From(exception)",
        StringComparison.Ordinal),
    "Category Tree conflicts, guarded-state failures and lock errors do not have consistent feedback.");
var versionPreservingPages = new[]
{
    "AddCashCode.cshtml.cs",
    "AddCategory.cshtml.cs",
    "CreateCashCode.cshtml.cs",
    "CreateCategory.cshtml.cs",
    "CreateExpression.cshtml.cs",
    "CreateTotal.cshtml.cs",
    "DeleteCashCode.cshtml.cs",
    "DeleteExpression.cshtml.cs",
    "EditCashCode.cshtml.cs",
    "EditCategory.cshtml.cs",
    "EditExpression.cshtml.cs",
    "EditTotal.cshtml.cs",
    "Move.cshtml.cs"
};
foreach (var page in versionPreservingPages)
{
    var source = File.ReadAllText(Path.Combine(categoryTreeHandlerDirectory, page));
    Assert(source.Contains("versionId = VersionId", StringComparison.Ordinal),
        $"{page} can return to a different Category Tree version after editing.");
}
var categoryTreeBuildSource = File.ReadAllText(Path.Combine(categoryTreeHandlerDirectory,
    "CategoryTreeModel.Build.cs"));
var categoryTreeDetailsSource = File.ReadAllText(Path.Combine(categoryTreeHandlerDirectory,
    "Details.cshtml.cs"));
var categoryTreeVersionWorkspace = File.ReadAllText(Path.Combine(categoryTreeHandlerDirectory,
    "_CategoryTreeVersionWorkspace.cshtml"));
Assert(categoryTreeBuildSource.Contains("Category Tree\"", StringComparison.Ordinal)
    && categoryTreeDetailsSource.Contains("NodeType = \"versionWorkspace\"", StringComparison.Ordinal)
    && categoryTreeDetailsSource.Contains("BuildVersionWorkspaceAsync", StringComparison.Ordinal)
    && categoryTreeVersionWorkspace.Contains("Active version", StringComparison.Ordinal)
    && categoryTreeVersionWorkspace.Contains("Draft proposals", StringComparison.Ordinal)
    && categoryTreeVersionWorkspace.Contains("Operational and historical versions", StringComparison.Ordinal),
    "The Category Tree root does not expose the accepted version workspace structure.");
var categoryTreeLifecycleSource = File.ReadAllText(Path.Combine(categoryTreeHandlerDirectory,
    "CategoryTreeModel.Lifecycle.cs"));
Assert(categoryTreeServiceSource.Contains("GetReviewAsync", StringComparison.Ordinal)
    && categoryTreeServiceSource.Contains("expectedActiveVersionId", StringComparison.Ordinal)
    && categoryTreeLifecycleSource.Contains("CloneActiveAsync(expectedActiveVersionId",
        StringComparison.Ordinal)
    && categoryTreeLifecycleSource.Contains("RefreshDraftAsync(versionId", StringComparison.Ordinal)
    && categoryTreeLifecycleSource.Contains("ValidateAsync(versionId", StringComparison.Ordinal)
    && categoryTreeLifecycleSource.Contains("PublishAsync(versionId", StringComparison.Ordinal)
    && categoryTreeLifecycleSource.Contains("DiscardDraftAsync(versionId", StringComparison.Ordinal),
    "Category Tree lifecycle actions do not use the guarded change-control service.");
Assert(categoryTreeVersionWorkspace.Contains("Create successor Draft", StringComparison.Ordinal)
    && categoryTreeVersionWorkspace.Contains("value=\"@active.Description\"", StringComparison.Ordinal)
    && categoryTreeVersionWorkspace.Contains("d-flex flex-wrap align-items-start gap-2",
        StringComparison.Ordinal)
    && categoryTreeVersionWorkspace.Contains("Review changes against", StringComparison.Ordinal)
    && categoryTreeVersionWorkspace.Contains("Lifecycle event history", StringComparison.Ordinal)
    && categoryTreeVersionWorkspace.Contains("expectedPredecessorVersionId", StringComparison.Ordinal)
    && categoryTreeVersionWorkspace.Contains("No operational statement has used it",
        StringComparison.Ordinal),
    "The version workspace is missing exact lifecycle confirmations, review or event history.");
var applyQuerySelectionIndex = categoryTreeScriptSource.IndexOf("function applyQuerySelection()",
    StringComparison.Ordinal);
var rootSelectionIndex = categoryTreeScriptSource.IndexOf("if (selectKey === ROOT_KEY)",
    Math.Max(0, applyQuerySelectionIndex), StringComparison.Ordinal);
var queryKeyVariantsIndex = categoryTreeScriptSource.IndexOf("function keyVariants(key)",
    Math.Max(0, applyQuerySelectionIndex), StringComparison.Ordinal);
var rootDetailsLoadIndex = categoryTreeScriptSource.IndexOf("loadDetails(requestedRoot)",
    Math.Max(0, rootSelectionIndex), StringComparison.Ordinal);
Assert(applyQuerySelectionIndex >= 0
    && rootSelectionIndex > applyQuerySelectionIndex
    && queryKeyVariantsIndex > rootSelectionIndex
    && rootDetailsLoadIndex > rootSelectionIndex
    && rootDetailsLoadIndex < queryKeyVariantsIndex,
    "Explicit version navigation does not directly load the Category Tree root workspace.");
Assert(categoryTreeVersionWorkspace.Contains("data-bs-target=\"#categoryTreeVersionsPanel\"",
        StringComparison.Ordinal)
    && categoryTreeVersionWorkspace.Contains("data-bs-target=\"#categoryTreeEventsPanel\"",
        StringComparison.Ordinal)
    && categoryTreeVersionWorkspace.Contains("data-event-page-panel", StringComparison.Ordinal)
    && categoryTreeScriptSource.Contains("[data-event-page-target]", StringComparison.Ordinal),
    "The Category Tree version workspace does not separate or page lifecycle history.");
Assert(categoryTreePageSource.Contains("spinner-border text-primary", StringComparison.Ordinal)
    && categoryTreePageSource.Contains("Loading Category Tree details", StringComparison.Ordinal)
    && categoryTreeScriptSource.Contains("if (tree && tree.getActiveNode())",
        StringComparison.Ordinal),
    "The initial Category Tree detail pane does not retain its loading indicator until selection.");
var createCashCodeViewSource = File.ReadAllText(Path.Combine(categoryTreeHandlerDirectory,
    "CreateCashCode.cshtml"));
var createCashCodeModelSource = File.ReadAllText(Path.Combine(categoryTreeHandlerDirectory,
    "CreateCashCode.cshtml.cs"));
var categoryDetailsCardSource = File.ReadAllText(Path.Combine(categoryTreeHandlerDirectory,
    "_CategoryDetailsCard.cshtml"));
var categoryTreePrimaryRootSource = File.ReadAllText(Path.Combine(categoryTreeHandlerDirectory,
    "CategoryTreeModel.PrimaryRoot.cs"));
Assert(categoryTreePageSource.Contains("data-supports-relevant-distributions", StringComparison.Ordinal)
    && categoryDetailsCardSource.Contains(
        "Model.SupportsRelevantDistributions && !Model.IsRelevantDistributionsRoot",
        StringComparison.Ordinal)
    && categoryTreePrimaryRootSource.Contains(
        "normalized == \"DISTRIBUTIONS\" && !await SupportsRelevantDistributionsAsync()",
        StringComparison.Ordinal)
    && categoryTreeScriptSource.Contains(
        "isAdmin && supportsRelevantDistributions, \"setDistributionsRoot\"",
        StringComparison.Ordinal),
    "Sole-trader Category Trees can expose or assign the company-only Relevant Distributions root.");
Assert(categoryTreeDetailsSource.Contains("distributionsHierarchy.Contains(effectiveParentKey)",
        StringComparison.Ordinal)
    && categoryDetailsCardSource.Contains("Model.IsRelevantDistributionsHierarchy",
        StringComparison.Ordinal)
    && categoryDetailsCardSource.Contains("Relevant Distributions Hierarchy",
        StringComparison.Ordinal),
    "Relevant Distributions hierarchy context does not receive a recursive root marker.");
Assert(!categoryTreePageSource.Contains("data-active-version-id", StringComparison.Ordinal)
    && !categoryTreeScriptSource.Contains("openCashCodeCreateInActiveTree", StringComparison.Ordinal)
    && categoryTreeScriptSource.Contains("Cash Codes can only be created in the active Published tree",
        StringComparison.Ordinal)
    && categoryTreeScriptSource.Contains("active Published tree only", StringComparison.Ordinal)
    && categoryDetailsCardSource.Contains("Available only in the active Published tree.",
        StringComparison.Ordinal),
    "Non-operational workspaces do not visibly disable Cash Code creation at the version boundary.");
Assert(createCashCodeViewSource.Contains("id=\"createCashCodeResult\"", StringComparison.Ordinal)
    && createCashCodeViewSource.Contains("data-key=\"@Model.NewKey\"", StringComparison.Ordinal)
    && createCashCodeViewSource.Contains("data-parent=\"@Model.CategoryCode\"", StringComparison.Ordinal)
    && createCashCodeModelSource.Contains("ModelState.Remove(nameof(CategoryCode))",
        StringComparison.Ordinal)
    && createCashCodeModelSource.Contains("title = $\"{CashCode} - {CashDescription}\"",
        StringComparison.Ordinal)
    && categoryTreeScriptSource.Contains("if (remove || (sel && !getTree().getNodeByKey(sel)))",
        StringComparison.Ordinal),
    "Embedded Cash Code create/delete results are not reconciled into the visible tree.");
Assert(categoryTreeScriptSource.Contains("nodesUrl = appendQuery(nodesUrl, \"versionId\"",
        StringComparison.Ordinal)
    && categoryTreeScriptSource.Contains("detailsUrl = appendQuery(detailsUrl, \"versionId\"",
        StringComparison.Ordinal)
    && categoryTreeVersionWorkspace.Contains("new { versionId, select = CategoryTreeModel.RootNodeKey }",
        StringComparison.Ordinal),
    "Version selection is not persisted through tree node/detail reads and explicit workspace URLs.");
var categoryTreePageScriptSource = File.ReadAllText(Path.Combine(root, "src", "TCWeb", "wwwroot",
    "js", "categoryTree.page.js"));
var categoryTreeEmbeddedScriptSource = File.ReadAllText(Path.Combine(root, "src", "TCWeb", "wwwroot",
    "js", "categoryTree.embedded.js"));
Assert(categoryTreePageSource.Contains("_CategoryTreeVersionBanner", StringComparison.Ordinal)
    && categoryTreePageSource.Contains("data-can-edit-tree", StringComparison.Ordinal)
    && categoryTreePageSource.Contains("data-can-manage-cash-codes", StringComparison.Ordinal)
    && categoryTreePageSource.Contains("data-tenant-id", StringComparison.Ordinal)
    && categoryTreePageScriptSource.Contains("versionId: cfgEl.dataset.versionId", StringComparison.Ordinal)
    && categoryTreePageScriptSource.Contains("tenantId: cfgEl.dataset.tenantId", StringComparison.Ordinal)
    && categoryTreePageScriptSource.Contains("isAdmin: cfgEl.dataset.canEditTree",
        StringComparison.Ordinal),
    "The persistent version banner or server-calculated client capability/state context is missing.");
Assert(categoryTreeScriptSource.Contains("selectedTenantId", StringComparison.Ordinal)
    && categoryTreeScriptSource.Contains("selectedVersionId", StringComparison.Ordinal)
    && categoryTreeScriptSource.Contains("canManageCashCodes", StringComparison.Ordinal)
    && categoryTreeEmbeddedScriptSource.Contains("_nodesUrl = _nodesUrl ? _workspaceUrl(_nodesUrl)",
        StringComparison.Ordinal),
    "Category Tree state or auxiliary reads are not namespaced by tenant and selected version.");
var categoryTreeSharedScriptSource = File.ReadAllText(Path.Combine(root, "src", "TCWeb", "wwwroot",
    "js", "categoryTree.shared.js"));
var categoryTreeEmbeddedScriptSourceText = File.ReadAllText(Path.Combine(root, "src", "TCWeb",
    "wwwroot", "js", "categoryTree.embedded.js"));
var createCategoryFormSource = File.ReadAllText(Path.Combine(categoryTreeHandlerDirectory,
    "CreateCategory.cshtml"));
var editTotalFormSource = File.ReadAllText(Path.Combine(categoryTreeHandlerDirectory,
    "EditTotal.cshtml"));
var categoryTreeMoveHandlerSource = File.ReadAllText(Path.Combine(categoryTreeHandlerDirectory,
    "CategoryTreeMode.move.cs"));
Assert(categoryTreeScriptSource.Split("data: payload", StringSplitOptions.None).Length - 1 >= 2
    && categoryTreeScriptSource.Contains("payload.versionId = cfg.dataset.versionId",
        StringComparison.Ordinal)
    && categoryTreeEmbeddedScriptSourceText.Contains("fd.set(\"VersionId\"",
        StringComparison.Ordinal),
    "Category Tree JSON or embedded-form mutations can omit the selected VersionId.");
Assert(categoryTreeSharedScriptSource.Contains("function currentVersionId()", StringComparison.Ordinal)
    && categoryTreeSharedScriptSource.Contains("else if (ctx.isTotal)", StringComparison.Ordinal)
    && categoryTreeSharedScriptSource.Contains("nav(\"EditTotal\"", StringComparison.Ordinal)
    && createCategoryFormSource.Contains("asp-for=\"VersionId\"", StringComparison.Ordinal)
    && editTotalFormSource.Contains("asp-for=\"VersionId\"", StringComparison.Ordinal)
    && !createCategoryFormSource.Contains("asp-route-version-id", StringComparison.Ordinal),
    "Full-page Total editing or Category creation does not preserve the selected version.");
Assert(categoryTreeScriptSource.Contains("!kinds.isCat && !kinds.isCode", StringComparison.Ordinal)
    && categoryTreeScriptSource.Contains("isCashCodeMove ? 0 : CATEGORYTYPE_CASHTOTAL",
        StringComparison.Ordinal)
    && categoryTreeMoveHandlerSource.Contains("key.StartsWith(\"code:\"",
        StringComparison.Ordinal)
    && categoryTreeMoveHandlerSource.Contains("CategoryTreeService.MoveCashCodeAsync",
        StringComparison.Ordinal),
    "Cash Code drag-and-drop is not connected to the version-owned mapping command.");
var categoryTreeMoveScriptSource = File.ReadAllText(Path.Combine(root, "src", "TCWeb", "wwwroot",
    "js", "categoryTree.move.js"));
var categoryTreeDeleteScriptSource = File.ReadAllText(Path.Combine(root, "src", "TCWeb", "wwwroot",
    "js", "categoryTree.delete.js"));
Assert(categoryTreeBuildSource.Contains(
        "lazy = c.CategoryTypeCode == (short)NodeEnum.CategoryType.CashTotal",
        StringComparison.Ordinal),
    "An empty newly-created Total is not retained as a Category drag-and-drop container.");
Assert(categoryTreeMoveScriptSource.Contains("appendQuery(durl, \"embed\", \"1\")",
        StringComparison.Ordinal)
    && categoryTreeMoveScriptSource.Contains("var startsNow = buildTotalsStarts(tree)",
        StringComparison.Ordinal)
    && categoryTreeMoveScriptSource.Contains("liveMovedNode.moveTo(parentNode, \"child\")",
        StringComparison.Ordinal)
    && !categoryTreeMoveScriptSource.Contains("tree.reload(", StringComparison.Ordinal)
    && !categoryTreeMoveScriptSource.Contains("reloadAnchors(tree)", StringComparison.Ordinal),
    "Context-menu Move can inject a full layout or discard the moved-node selection.");
Assert(categoryTreeScriptSource.Contains(
        "? [\"before\", \"after\", \"over\"]", StringComparison.Ordinal),
    "A leaf Total beneath the same parent cannot accept a Category child drop.");
var deleteCashCodeScriptStart = categoryTreeDeleteScriptSource.IndexOf(
    "function handleDeleteCashCode()", StringComparison.Ordinal);
var deleteCategoryScriptStart = categoryTreeDeleteScriptSource.IndexOf(
    "function handleDeleteCategory()", StringComparison.Ordinal);
var deleteTotalScriptStart = categoryTreeDeleteScriptSource.IndexOf(
    "function handleDeleteTotal()", StringComparison.Ordinal);
var deleteCashCodeScript = categoryTreeDeleteScriptSource[deleteCashCodeScriptStart..deleteCategoryScriptStart];
var deleteCategoryScript = categoryTreeDeleteScriptSource[deleteCategoryScriptStart..deleteTotalScriptStart];
var deleteTotalScript = categoryTreeDeleteScriptSource[deleteTotalScriptStart..];
var versionInputSelector =
    "form.querySelector('input[name=\"versionId\"], input[name=\"VersionId\"]')";
Assert(deleteCashCodeScript.Contains(versionInputSelector, StringComparison.Ordinal)
    && deleteCashCodeScript.Contains("fd.append(\"versionId\"", StringComparison.Ordinal)
    && deleteCategoryScript.Contains(
        "form.querySelector('input[name=\"versionId\"], input[name=\"VersionId\"]')",
        StringComparison.Ordinal)
    && deleteCategoryScript.Contains("fd.append(\"versionId\"", StringComparison.Ordinal)
    && deleteTotalScript.Contains(versionInputSelector, StringComparison.Ordinal)
    && deleteTotalScript.Contains("fd.append(\"versionId\"", StringComparison.Ordinal),
    "Cash Code, Category or Total deletion does not post the selected Category Tree version.");
var categoryTreeCssSource = File.ReadAllText(Path.Combine(root, "src", "TCWeb", "wwwroot", "css",
    "components", "categoryTree.css"));
Assert(categoryTreeScriptSource.Contains("bi bi-clock-history'></i> Versions", StringComparison.Ordinal)
    && categoryTreeVersionWorkspace.Contains("list-group list-group-flush d-md-none",
        StringComparison.Ordinal)
    && categoryTreeCssSource.Contains("span.fancytree-expander", StringComparison.Ordinal)
    && categoryTreeCssSource.Contains("border-left: 1px solid", StringComparison.Ordinal),
    "Mobile root navigation, responsive version history or visible tree hierarchy affordances are missing.");
var deleteCategorySource = File.ReadAllText(Path.Combine(categoryTreeHandlerDirectory,
    "DeleteCategory.cshtml.cs"));
var deleteTotalSource = File.ReadAllText(Path.Combine(categoryTreeHandlerDirectory,
    "DeleteTotal.cshtml.cs"));
Assert(deleteCategorySource.Contains("c.VersionId == VersionId", StringComparison.Ordinal)
    && deleteTotalSource.Contains("c.VersionId == VersionId", StringComparison.Ordinal)
    && deleteTotalSource.Contains("x.VersionId == VersionId", StringComparison.Ordinal),
    "JavaScript-disabled delete confirmation reads are not scoped to the selected version.");
var accountsWorkspaceView = File.ReadAllText(Path.Combine(root, "src", "TCWeb", "Pages", "Tax", "Hub",
    "Components", "TaxHubAccountsWorkspace.razor"));
var yearEndReviewView = File.ReadAllText(Path.Combine(root, "src", "TCWeb", "Pages", "Tax", "Hub",
    "Components", "TaxHubCompaniesHouseEvidenceReview.razor"));
var filingInputsView = File.ReadAllText(Path.Combine(root, "src", "TCWeb", "Pages", "Tax", "Hub",
    "Components", "TaxHubCompaniesHouseFilingInputs.razor"));
var taxHubServiceSource = File.ReadAllText(Path.Combine(root, "src", "TCWeb", "AppServices", "TaxHub",
    "TaxHubService.cs"));
var cashAssetsServiceSource = File.ReadAllText(Path.Combine(root, "src", "TCWeb", "AppServices",
    "CashAssetsWorkspaceService.cs"));
var cashStatementPaymentMaintenanceSource = File.ReadAllText(Path.Combine(root, "src", "TCWeb", "AppServices",
    "CashStatementPaymentMaintenanceService.cs"));
var assetEntryWorkspaceSource = File.ReadAllText(Path.Combine(root, "src", "TCWeb", "Pages", "Cash",
    "Manager", "Components", "AssetEntryWorkspace.razor"));
var cashManagerPage = File.ReadAllText(Path.Combine(root, "src", "TCWeb", "Pages", "Cash", "Manager",
    "Index.cshtml"));
var cashManagerPageModel = File.ReadAllText(Path.Combine(root, "src", "TCWeb", "Pages", "Cash", "Manager",
    "Index.cshtml.cs"));
var cashManagerShell = File.ReadAllText(Path.Combine(root, "src", "TCWeb", "Pages", "Cash", "Manager",
    "CashManagerShell.razor"));
var cashManagerServiceSource = File.ReadAllText(Path.Combine(root, "src", "TCWeb", "AppServices",
    "CashManagerService.cs"));
var serviceCollectionSource = File.ReadAllText(Path.Combine(root, "src", "TCWeb", "AppServices",
    "ServiceCollectionExtensions.cs"));
var subjectBrowserShell = File.ReadAllText(Path.Combine(root, "src", "TCWeb", "Pages", "Subject", "Browser",
    "SubjectBrowserShell.razor"));
var subjectBrowserPage = File.ReadAllText(Path.Combine(root, "src", "TCWeb", "Pages", "Subject", "Browser",
    "Index.cshtml"));
var subjectEnquiryShell = File.ReadAllText(Path.Combine(root, "src", "TCWeb", "Pages", "Subject", "Browser",
    "Components", "SubjectEnquiryShell.razor"));
var subjectEnquiryServiceSource = File.ReadAllText(Path.Combine(root, "src", "TCWeb", "AppServices",
    "SubjectEnquiryService.cs"));
var invoiceRegisterPage = File.ReadAllText(Path.Combine(root, "src", "TCWeb", "Pages", "Invoice", "Register",
    "Index.cshtml"));
var invoiceRegisterShell = File.ReadAllText(Path.Combine(root, "src", "TCWeb", "Pages", "Invoice", "Register",
    "InvoiceRegisterShell.razor"));
Assert(accountsWorkspaceView.Contains("Year-end debtors and creditors", StringComparison.Ordinal)
    && accountsWorkspaceView.Contains("Review in Subject Browser", StringComparison.Ordinal)
    && accountsWorkspaceView.Contains("Evidence SHA-256", StringComparison.Ordinal)
    && !accountsWorkspaceView.Contains("SubjectBalanceEvidence.Subjects", StringComparison.Ordinal)
    && taxHubServiceSource.Contains("DateTime.DaysInMonth(selectedPeriod.Year, selectedPeriod.Month)", StringComparison.Ordinal)
    && !taxHubServiceSource.Contains("companiesHouse.FilingInputs.PeriodEnd", StringComparison.Ordinal)
    && subjectBrowserShell.Contains("balanceView", StringComparison.Ordinal)
    && subjectBrowserShell.Contains("InitialAsOfDate", StringComparison.Ordinal)
    && subjectBrowserShell.Contains("_mode != SubjectBrowserMode.Balances", StringComparison.Ordinal)
    && subjectBrowserPage.IndexOf("window.subjectBrowser =", StringComparison.Ordinal)
       < subjectBrowserPage.IndexOf("/_framework/blazor.server.js", StringComparison.Ordinal),
    "Tax Hub no longer presents the bounded accounting-period evidence summary or deep-links to historical Subject balances.");
Assert(accountsWorkspaceView.Contains("File Your Accounts", StringComparison.Ordinal)
    && accountsWorkspaceView.Contains("File your accounts", StringComparison.Ordinal)
    && accountsWorkspaceView.Contains("Start filing journey", StringComparison.Ordinal)
    && accountsWorkspaceView.Contains("one continuous journey", StringComparison.Ordinal)
    && !accountsWorkspaceView.Contains("MudTabPanel Text=\"@(IsMobile ? \"Review\" : \"Year-end review\")\"", StringComparison.Ordinal)
    && accountsWorkspaceView.IndexOf("Start filing journey", StringComparison.Ordinal)
       < accountsWorkspaceView.IndexOf("TaxHubCompaniesHouseEvidenceReview", StringComparison.Ordinal)
    && accountsWorkspaceView.Contains("CompletionChanged", StringComparison.Ordinal)
    && accountsWorkspaceView.Contains("if (_evidenceReviewComplete)", StringComparison.Ordinal)
    && accountsWorkspaceView.Contains("EXISTING FILING — DO NOT RESUBMIT", StringComparison.Ordinal)
    && accountsWorkspaceView.Contains("Continue the existing Companies House filing", StringComparison.Ordinal)
    && accountsWorkspaceView.Contains("continuation.FindAsync", StringComparison.Ordinal)
    && accountsWorkspaceView.Contains("Continue this prepared @(CompaniesHouseHost.Value.IsProductionDispatch", StringComparison.Ordinal)
    && accountsWorkspaceView.Contains("LIVE COMPANIES HOUSE FILING", StringComparison.Ordinal)
    && accountsWorkspaceView.Contains("Send existing submission once", StringComparison.Ordinal)
    && accountsWorkspaceView.Contains("dispatch.DispatchAsync(principal, _existingFiling.ConversationReference)", StringComparison.Ordinal)
    && !accountsWorkspaceView.Contains("StageApprovedAsync(principal, _existingFiling", StringComparison.Ordinal)
    && filingInputsView.Contains("Create live filing intent — does not send", StringComparison.Ordinal)
    && filingInputsView.Contains("StageProductionIntent", StringComparison.Ordinal)
    && filingInputsView.Contains("staging.StageApprovedAsync(principal, _approval.Reference)", StringComparison.Ordinal)
    && filingInputsView.Contains("makes <strong>no request</strong> to Companies House", StringComparison.Ordinal)
    && accountsWorkspaceView.Contains("Check Companies House status", StringComparison.Ordinal)
    && accountsWorkspaceView.Contains("status.CheckAsync", StringComparison.Ordinal)
    && yearEndReviewView.Contains("subject-balances/v1", StringComparison.Ordinal)
    && yearEndReviewView.Contains("These are year-end balances, not an aged-debt reconstruction", StringComparison.Ordinal)
    && yearEndReviewView.Contains("Review historical balances", StringComparison.Ordinal)
    && yearEndReviewView.Contains("bank-cash/v1", StringComparison.Ordinal)
    && yearEndReviewView.Contains("Current accounts", StringComparison.Ordinal)
    && yearEndReviewView.Contains("Reserve accounts", StringComparison.Ordinal)
    && yearEndReviewView.Contains("Balance-sheet CASH + BANK", StringComparison.Ordinal)
    && yearEndReviewView.Contains("Continue to fixed assets", StringComparison.Ordinal)
    && taxHubServiceSource.Contains("ROW_NUMBER() OVER", StringComparison.Ordinal)
    && taxHubServiceSource.Contains("account.CashCode IS NULL THEN N'Reserve'", StringComparison.Ordinal)
    && taxHubServiceSource.Contains("SnapshotToken = Convert.ToHexString(SHA256.HashData", StringComparison.Ordinal)
    && yearEndReviewView.Contains("fixed-assets/v2", StringComparison.Ordinal)
    && yearEndReviewView.Contains("Reductions / write-downs", StringComparison.Ordinal)
    && yearEndReviewView.Contains("Post due write-off", StringComparison.Ordinal)
    && yearEndReviewView.Contains("PostScheduledWriteOffAsync", StringComparison.Ordinal)
    && yearEndReviewView.Contains("Future — remains Unposted", StringComparison.Ordinal)
    && taxHubServiceSource.Contains("PaymentStatusCode = 0", StringComparison.Ordinal)
    && taxHubServiceSource.Contains("payment.PaidInValue = 0", StringComparison.Ordinal)
    && taxHubServiceSource.Contains("payment.PaidOutValue > 0", StringComparison.Ordinal)
    && taxHubServiceSource.Contains("DueWriteOffCount = dueWriteOffs.Count", StringComparison.Ordinal)
    && taxHubServiceSource.Contains("mapping.MappingRoot IN (N'CA-ASSET', N'CA-DEPREC')", StringComparison.Ordinal)
    && yearEndReviewView.Contains("year-end-evidence-review/v1", StringComparison.Ordinal)
    && yearEndReviewView.Contains("Complete evidence review", StringComparison.Ordinal)
    && yearEndReviewView.Contains("CompletionChanged.InvokeAsync(_reviewCompleted)", StringComparison.Ordinal)
    && !yearEndReviewView.Contains("Evidence.Subjects", StringComparison.Ordinal)
    && filingInputsView.Contains("EvidenceReviewSatisfied", StringComparison.Ordinal)
    && filingInputsView.Contains("Complete the guided year-end evidence review", StringComparison.Ordinal),
    "The Companies House journey is not continuous, duplicates Subject detail, or does not fail closed before filing preparation.");
Assert(accountsWorkspaceView.Contains("FilingStatusChanged=\"HandleFilingStatusChanged\"",
        StringComparison.Ordinal)
    && accountsWorkspaceView.Contains("_filingJourneyKey = null;", StringComparison.Ordinal)
    && filingInputsView.Contains("FilingStatusChanged.InvokeAsync(_filingStatus)",
        StringComparison.Ordinal),
    "An acknowledged filing can remain trapped inside the completed preparation journey instead of resuming status polling.");
Assert(cashAssetsServiceSource.Contains("PostScheduledWriteOffAsync", StringComparison.Ordinal)
    && cashAssetsServiceSource.Contains("PaymentStatus.Unposted", StringComparison.Ordinal)
    && cashAssetsServiceSource.Contains("PaidInValue != 0m", StringComparison.Ordinal)
    && cashAssetsServiceSource.Contains("PaidOutValue <= 0m", StringComparison.Ordinal)
    && cashAssetsServiceSource.Contains("Future scheduled write-offs cannot be posted", StringComparison.Ordinal)
    && cashAssetsServiceSource.Contains("CashAccountType.Asset", StringComparison.Ordinal)
    && cashAssetsServiceSource.Contains("outside the mapped statutory fixed-asset population", StringComparison.Ordinal)
    && cashAssetsServiceSource.Contains("You can only post your own scheduled asset write-offs", StringComparison.Ordinal)
    && cashAssetsServiceSource.Contains("IsClosedPeriodAsync", StringComparison.Ordinal)
    && cashAssetsServiceSource.Contains("cashAccounts.RebuildSystem()", StringComparison.Ordinal)
    && yearEndReviewView.Contains("Confirm and post", StringComparison.Ordinal)
    && yearEndReviewView.Contains("EvidenceChanged.InvokeAsync", StringComparison.Ordinal),
    "The year-end wizard scheduled-write-off action is missing a required accounting, timing, authority or refresh guard.");
Assert(assetEntryWorkspaceSource.Contains(
        "_workspace.Draft.GenerateReversalSeries = forceReversalSeries;",
        StringComparison.Ordinal)
    && assetEntryWorkspaceSource.Contains(
        "_workspaceLoadVersion++;",
        StringComparison.Ordinal)
    && !assetEntryWorkspaceSource.Contains(
        "_isLoadingWorkspace || string.Equals(_loadedAccountCode",
        StringComparison.Ordinal)
    && assetEntryWorkspaceSource.Contains(
        "_workspace.Draft.NamespaceFilter = payment.SubjectCode ?? string.Empty;",
        StringComparison.Ordinal)
    && !assetEntryWorkspaceSource.Contains(
        "forceReversalSeries || payment.DeltaValue < 0m",
        StringComparison.Ordinal)
    && !assetEntryWorkspaceSource.Contains(
        "var requiredPolarityCode = payment.DeltaValue",
        StringComparison.Ordinal)
    && cashAssetsServiceSource.Contains(
        "nodeContext.Subject_CashAccountAssets",
        StringComparison.Ordinal)
    && cashAssetsServiceSource.Contains(
        "CashCode = assetAccount?.CashCode ?? string.Empty",
        StringComparison.Ordinal)
    && cashAssetsServiceSource.Contains(
        "nodeContext.Cash_Codes",
        StringComparison.Ordinal)
    && cashAssetsServiceSource.Contains(
        "EnsureCompatibleAssetCashCodeAsync",
        StringComparison.Ordinal)
    && cashAssetsServiceSource.Contains(
        "GetCapitalValueAsync",
        StringComparison.Ordinal)
    && cashAssetsServiceSource.Contains(
        "sourcePayment.TaxCode",
        StringComparison.Ordinal)
    && assetEntryWorkspaceSource.Contains(
        "Capitalised net of tax",
        StringComparison.Ordinal)
    && assetEntryWorkspaceSource.Contains(
        "payment.CapitalValue",
        StringComparison.Ordinal)
    && cashAssetsServiceSource.Contains(
        "Asset transactions for this account must use Cash Code",
        StringComparison.Ordinal)
    && cashAssetsServiceSource.Contains(
        "item.CashCode == configuredCashCode",
        StringComparison.Ordinal)
    && cashStatementPaymentMaintenanceSource.Contains(
        "GetAssetCashCodesAsync",
        StringComparison.Ordinal)
    && cashStatementPaymentMaintenanceSource.Contains(
        "NormalizePaymentCashCodeAsync",
        StringComparison.Ordinal)
    && cashStatementPaymentMaintenanceSource.Contains(
        "Asset transactions for this account must use Cash Code",
        StringComparison.Ordinal)
    && !cashAssetsServiceSource.Contains(
        "Cash_BankCashCodes",
        StringComparison.Ordinal),
    "Asset entries do not preserve the selected source Subject or enforce the asset account's configured Cash Code.");
Assert(taxHubServiceSource.Contains("&YearNumber=", StringComparison.Ordinal)
    && cashManagerPageModel.Contains("public short? YearNumber", StringComparison.Ordinal)
    && cashManagerPageModel.Contains("public string? Section", StringComparison.Ordinal)
    && cashManagerPage.Contains("param-InitialYearNumber=\"Model.YearNumber\"", StringComparison.Ordinal)
    && cashManagerPage.Contains("param-InitialSection=\"Model.Section\"", StringComparison.Ordinal)
    && cashManagerShell.Contains("[Parameter] public short? InitialYearNumber", StringComparison.Ordinal)
    && cashManagerShell.Contains("Enum.TryParse<CashManagerSection>(InitialSection", StringComparison.Ordinal)
    && cashManagerShell.Contains("_selectedPeriodStartOn = null;", StringComparison.Ordinal)
    && cashManagerShell.Contains("if (hasRequestedYear && paymentTarget is null)", StringComparison.Ordinal)
    && yearEndReviewView.Contains("Review statement", StringComparison.Ordinal)
    && yearEndReviewView.Contains("Manage schedule", StringComparison.Ordinal)
    && taxHubServiceSource.Contains("&Section=Assets", StringComparison.Ordinal),
    "Tax Hub accounting-evidence drill-throughs do not preserve the reviewed accounting year and all-month statement scope.");
Assert(subjectEnquiryServiceSource.Contains("/Invoice/Register?invoiceNumber=", StringComparison.Ordinal)
    && !subjectEnquiryServiceSource.Contains("/Invoice/Enquiry/Index", StringComparison.Ordinal)
    && invoiceRegisterPage.Contains("param-InitialInvoiceNumber=\"Model.InvoiceNumber\"", StringComparison.Ordinal)
    && invoiceRegisterShell.Contains("GetInvoicePeriodAsync(invoiceNumber)", StringComparison.Ordinal)
    && invoiceRegisterShell.Contains("Workspace.Mode = WorkspaceMode.DetailPanel", StringComparison.Ordinal)
    && subjectEnquiryShell.Split("target=\"_blank\"", StringSplitOptions.None).Length - 1 == 4
    && subjectEnquiryShell.Split("rel=\"noopener\"", StringSplitOptions.None).Length - 1 == 4,
    "Subject Browser invoice/payment drill-throughs no longer open safely in a new tab or the invoice link misses Invoice Register.");
Assert(subjectEnquiryServiceSource.Contains("subject.SubjectName", StringComparison.Ordinal)
    && subjectEnquiryServiceSource.Contains("type.CashPolarityCode", StringComparison.Ordinal)
    && subjectEnquiryShell.Contains("_summary?.IsStructural == true", StringComparison.Ordinal)
    && subjectEnquiryShell.Contains("@item.SubjectName", StringComparison.Ordinal)
    && subjectEnquiryShell.Contains("return item.CashPolarity switch", StringComparison.Ordinal)
    && subjectEnquiryShell.Contains("NodeEnum.CashPolarity.Expense => \"table-danger\"", StringComparison.Ordinal)
    && subjectEnquiryShell.Contains("NodeEnum.CashPolarity.Income => \"table-success\"", StringComparison.Ordinal)
    && !subjectEnquiryShell.Contains("invoiceType.Contains", StringComparison.Ordinal),
    "Subject enquiry rows no longer identify their Subject or colour invoices by authoritative document cash polarity.");
Assert(cashManagerServiceSource.Contains("GetPaymentNavigationTargetAsync", StringComparison.Ordinal)
    && cashManagerServiceSource.Contains("item.PaidOn", StringComparison.Ordinal)
    && cashManagerServiceSource.Contains("period.StartOn <= payment.PaidOn", StringComparison.Ordinal)
    && cashManagerShell.Contains("paymentTarget?.PeriodStartOn", StringComparison.Ordinal)
    && serviceCollectionSource.Contains("AddScoped<ICashStatementQueryService>(provider =>", StringComparison.Ordinal)
    && serviceCollectionSource.Contains("AddScoped<ICashStatementPaymentMaintenanceService>(provider =>", StringComparison.Ordinal)
    && serviceCollectionSource.Contains("IDbContextFactory<Data.NodeContext>", StringComparison.Ordinal),
    "Subject Browser payment drill-through no longer selects the payment period or isolates concurrent statement/editor contexts.");
var navigationView = File.ReadAllText(Path.Combine(root, "src", "TCWeb", "Pages", "Shared", "_Navigation.cshtml"));
var legacyCompanyPages = Path.Combine(root, "src", "TCWeb", "Pages", "Tax", "Company");
Assert((!Directory.Exists(legacyCompanyPages) || !Directory.EnumerateFiles(legacyCompanyPages).Any())
    && !File.Exists(Path.Combine(root, "src", "TCWeb", "Pages", "Subject", "Reports", "DebtorsAndCreditors.cshtml"))
    && !File.Exists(Path.Combine(root, "src", "TCWeb", "Pages", "Subject", "Reports", "DebtorsAndCreditors.cshtml.cs"))
    && !navigationView.Contains("/Tax/Company", StringComparison.OrdinalIgnoreCase)
    && !navigationView.Contains("/Subject/Reports/DebtorsAndCreditors", StringComparison.OrdinalIgnoreCase),
    "A retired Business Tax or Debtors and Creditors Razor Page remains reachable from the application.");
var startupSource = File.ReadAllText(Path.Combine(root, "src", "TCWeb", "Startup.cs"));
var livenessMiddlewareIndex = startupSource.IndexOf("app.UseHealthChecks(\"/health/live\"", StringComparison.Ordinal);
var tenantMiddlewareIndex = startupSource.IndexOf("app.UseMiddleware<TenantResolutionMiddleware>()", StringComparison.Ordinal);
var authenticationMiddlewareIndex = startupSource.IndexOf("app.UseAuthentication()", StringComparison.Ordinal);
Assert(livenessMiddlewareIndex >= 0
    && tenantMiddlewareIndex > livenessMiddlewareIndex
    && authenticationMiddlewareIndex > livenessMiddlewareIndex,
    "The App Service liveness probe is missing or can construct tenant-scoped authentication services.");
Assert(startupSource.Contains("endpoints.MapHealthChecks(\"/health/ready\"", StringComparison.Ordinal)
    && startupSource.Contains("}).AllowAnonymous();", StringComparison.Ordinal),
    "The tenant-bound App Service readiness probe is missing or protected by interactive authentication.");
var webProgramSource = File.ReadAllText(Path.Combine(root, "src", "TCWeb", "Program.cs"));
var identityStartupSource = File.ReadAllText(Path.Combine(root, "src", "TCWeb", "Areas", "Identity",
    "IdentityHostingStartup.cs"));
var embeddedLayout = File.ReadAllText(Path.Combine(root, "src", "TCWeb", "Pages", "Shared",
    "_EmbeddedLayout.cshtml"));
var oauthProgramSource = File.ReadAllText(Path.Combine(root, "src", "TCWeb.OAuthBroker", "Program.cs"));
var oauthEndpointsSource = File.ReadAllText(Path.Combine(root, "src", "TCWeb.OAuthBroker",
    "OAuthBrokerEndpoints.cs"));
var staticFilesIndex = startupSource.IndexOf("app.UseStaticFiles()", StringComparison.Ordinal);
Assert(webProgramSource.Contains("options.AddServerHeader = false", StringComparison.Ordinal)
    && oauthProgramSource.Contains("options.AddServerHeader = false", StringComparison.Ordinal),
    "A public Kestrel endpoint can disclose its server implementation header.");
Assert(oauthProgramSource.Contains("ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto", StringComparison.Ordinal)
    && oauthProgramSource.Contains("app.UseForwardedHeaders();", StringComparison.Ordinal)
    && !oauthProgramSource.Contains("ForwardedHeaders.XForwardedHost", StringComparison.Ordinal),
    "The OAuth broker must restore App Service client/protocol forwarding without trusting a forwarded host.");
Assert(startupSource.Contains("options.Cookie.SecurePolicy = CookieSecurePolicy.Always", StringComparison.Ordinal)
    && startupSource.Contains("services.Configure<CookieTempDataProviderOptions>", StringComparison.Ordinal)
    && startupSource.Contains("default-src 'self'", StringComparison.Ordinal)
    && startupSource.Contains("script-src 'self' 'unsafe-inline'", StringComparison.Ordinal)
    && startupSource.Contains("style-src 'self' 'unsafe-inline'", StringComparison.Ordinal)
    && staticFilesIndex > tenantMiddlewareIndex,
    "The tenant host, secure framework-cookie or explicit CSP boundary is no longer configured.");
Assert(sharedLayout.Contains("bootstrap-icons@1.11.3", StringComparison.Ordinal)
    && sharedLayout.Contains("integrity=\"sha384-", StringComparison.Ordinal)
    && embeddedLayout.Contains("bootstrap-icons@1.11.3", StringComparison.Ordinal)
    && embeddedLayout.Contains("integrity=\"sha384-", StringComparison.Ordinal),
    "An external shared-layout stylesheet is no longer versioned and integrity-pinned.");
Assert(identityStartupSource.Contains("options.Password.RequiredLength = 12", StringComparison.Ordinal),
    "The minimum password length has fallen below the reviewed Pass 2 policy.");
Assert(oauthProgramSource.Contains("AddRateLimiter", StringComparison.Ordinal)
    && oauthProgramSource.Contains("PermitLimit = 30", StringComparison.Ordinal)
    && oauthProgramSource.Contains("options.PublicOrigin!.IdnHost", StringComparison.Ordinal)
    && oauthEndpointsSource.Contains("RequireRateLimiting(RateLimitPolicy)", StringComparison.Ordinal),
    "The OAuth broker exact-host or bounded anonymous-entry control is missing.");

var fakeCredentials = new CorporationTaxGatewayCredentials("development-user", "do-not-retain");
Assert(fakeCredentials.ToString() == nameof(CorporationTaxGatewayCredentials)
    && !fakeCredentials.ToString().Contains("do-not-retain", StringComparison.Ordinal),
    "Request-scoped Corporation Tax credentials can disclose their password when formatted.");
var presentationBase = new CorporationTaxTransactionStatus(
    "0123456789abcdef", "ABCDEF0123456789ABCDEF0123456789", new string('A', 64),
    new string('B', 64), "Prepared", new DateTimeOffset(2026, 11, 25, 18, 0, 0, TimeSpan.Zero),
    null, null, false, false, null, "CT-0123456789AB", "DevelopmentFake", false);
var uncertainPresentation = CorporationTaxSubmissionPresentation.For(
    presentationBase with { Stage = "SubmissionUncertain" }, true);
var rejectedPresentation = CorporationTaxSubmissionPresentation.For(
    presentationBase with
    {
        Stage = "Complete", Outcome = "BusinessError", OutcomeAvailable = true,
        OutcomeSha256 = new string('C', 64)
    }, false);
var supportPresentation = CorporationTaxSubmissionPresentation.For(
    presentationBase with { Stage = "RecoveryRequired" }, false);
var acceptedPresentation = CorporationTaxSubmissionPresentation.For(
    presentationBase with
    {
        Stage = "Complete", Outcome = "BusinessResponse", OutcomeAvailable = true,
        ReceiptAvailable = true, OutcomeSha256 = new string('D', 64)
    }, true);
var acceptedSummary = CorporationTaxSubmissionPresentation.Summarize(
    [presentationBase with
    {
        Stage = "Complete", Outcome = "BusinessResponse", OutcomeAvailable = true,
        ReceiptAvailable = true, OutcomeSha256 = new string('D', 64)
    }], 1, true);
var uncertainSummary = CorporationTaxSubmissionPresentation.Summarize(
    [presentationBase with { Stage = "SubmissionUncertain" }], 1, false);
var rejectedSummary = CorporationTaxSubmissionPresentation.Summarize(
    [presentationBase with { Stage = "Complete", Outcome = "BusinessError" }], 1, false);
Assert(uncertainPresentation.AlertRole == "alert"
    && uncertainPresentation.Message.Contains("Do not submit it again", StringComparison.Ordinal)
    && rejectedPresentation.StatusLabel == "Rejected"
    && rejectedPresentation.DownloadLabel == "Download authority response"
    && rejectedPresentation.AlertClass == "alert-danger"
    && supportPresentation.Message.Contains("CT-0123456789AB", StringComparison.Ordinal)
    && acceptedPresentation.StatusLabel == "Accepted"
    && acceptedPresentation.DownloadLabel == "Download receipt"
    && acceptedPresentation.Message.Contains("fake authority", StringComparison.Ordinal)
    && acceptedSummary.StatusLabel == "Accepted"
    && acceptedSummary.Heading == "Return accepted"
    && uncertainSummary.Message.Contains("Do not submit it again", StringComparison.Ordinal)
    && rejectedSummary.StatusLabel == "Rejected",
    "The CT-D8 negative, recovery or accepted submission presentation became ambiguous or unsafe.");
var fakeAuthorityState = new CorporationTaxFakeAuthorityState();
using var fakeAuthorityClient = new HttpClient(new CorporationTaxFakeAuthorityHandler(fakeAuthorityState));
const string fakeEndpoint = "https://transaction-engine.tax.service.gov.uk/submission";
var fakeSubmit = """
    <?xml version="1.0" encoding="utf-8"?><GovTalkMessage xmlns="http://www.govtalk.gov.uk/CM/envelope"><EnvelopeVersion>2.0</EnvelopeVersion><Header><MessageDetails><Class>HMRC-CT-CT600</Class><Qualifier>request</Qualifier><Function>submit</Function><TransactionID>FAKE0000000000000000000000000001</TransactionID></MessageDetails><SenderDetails><IDAuthentication><SenderID>accept:development-user</SenderID></IDAuthentication></SenderDetails></Header><GovTalkDetails/><Body/></GovTalkMessage>
    """;
using var fakeSubmitResponse = await fakeAuthorityClient.PostAsync(fakeEndpoint,
    new StringContent(fakeSubmit, Encoding.UTF8, "application/xml"));
var fakeSubmitXml = XDocument.Parse(await fakeSubmitResponse.Content.ReadAsStringAsync());
XNamespace fakeGov = "http://www.govtalk.gov.uk/CM/envelope";
var fakeCorrelation = fakeSubmitXml.Descendants(fakeGov + "CorrelationID").Single().Value;
Assert(fakeSubmitResponse.IsSuccessStatusCode && fakeCorrelation.Length == 32
    && fakeSubmitResponse.Headers.Contains("X-TradeControl-Fake-Authority"),
    "The development authority did not return an unmistakable bounded acknowledgement.");
var fakePoll = $"""
    <?xml version="1.0" encoding="utf-8"?><GovTalkMessage xmlns="http://www.govtalk.gov.uk/CM/envelope"><EnvelopeVersion>2.0</EnvelopeVersion><Header><MessageDetails><Class>HMRC-CT-CT600</Class><Qualifier>poll</Qualifier><Function>submit</Function><CorrelationID>{fakeCorrelation}</CorrelationID></MessageDetails></Header><GovTalkDetails/><Body/></GovTalkMessage>
    """;
using var fakePollResponse = await fakeAuthorityClient.PostAsync(fakeEndpoint,
    new StringContent(fakePoll, Encoding.UTF8, "application/xml"));
var fakePollText = await fakePollResponse.Content.ReadAsStringAsync();
Assert(fakePollResponse.IsSuccessStatusCode
    && fakePollText.Contains("IRmarkReceipt", StringComparison.Ordinal)
    && fakePollText.Contains("urn:tradecontrol:ct:fake-authority", StringComparison.Ordinal),
    "The development authority terminal result is not receipt-shaped or clearly labelled fake.");
var fakeDelete = $"""
    <?xml version="1.0" encoding="utf-8"?><GovTalkMessage xmlns="http://www.govtalk.gov.uk/CM/envelope"><EnvelopeVersion>2.0</EnvelopeVersion><Header><MessageDetails><Class>HMRC-CT-CT600</Class><Qualifier>request</Qualifier><Function>delete</Function><CorrelationID>{fakeCorrelation}</CorrelationID></MessageDetails></Header><GovTalkDetails/><Body/></GovTalkMessage>
    """;
using var fakeDeleteResponse = await fakeAuthorityClient.PostAsync(fakeEndpoint,
    new StringContent(fakeDelete, Encoding.UTF8, "application/xml"));
Assert(fakeDeleteResponse.IsSuccessStatusCode
    && (await fakeDeleteResponse.Content.ReadAsStringAsync()).Contains(
        "FakeAuthorityResponse", StringComparison.Ordinal),
    "The development authority did not complete the simulated delete conversation.");

static string FakeSubmit(string transactionId, string scenario) => $"""
    <?xml version="1.0" encoding="utf-8"?><GovTalkMessage xmlns="http://www.govtalk.gov.uk/CM/envelope"><EnvelopeVersion>2.0</EnvelopeVersion><Header><MessageDetails><Class>HMRC-CT-CT600</Class><Qualifier>request</Qualifier><Function>submit</Function><TransactionID>{transactionId}</TransactionID></MessageDetails><SenderDetails><IDAuthentication><SenderID>{scenario}:development-user</SenderID></IDAuthentication></SenderDetails></Header><GovTalkDetails/><Body/></GovTalkMessage>
    """;
static string FakeControl(string qualifier, string function, string correlation) => $"""
    <?xml version="1.0" encoding="utf-8"?><GovTalkMessage xmlns="http://www.govtalk.gov.uk/CM/envelope"><EnvelopeVersion>2.0</EnvelopeVersion><Header><MessageDetails><Class>HMRC-CT-CT600</Class><Qualifier>{qualifier}</Qualifier><Function>{function}</Function><CorrelationID>{correlation}</CorrelationID></MessageDetails></Header><GovTalkDetails/><Body/></GovTalkMessage>
    """;
static string FakeCorrelation(string response)
{
    XNamespace gov = "http://www.govtalk.gov.uk/CM/envelope";
    return XDocument.Parse(response).Descendants(gov + "CorrelationID").Single().Value;
}

var credentialReject = await fakeAuthorityClient.PostAsync(fakeEndpoint,
    new StringContent(FakeSubmit("FAKE0000000000000000000000000002",
        CorporationTaxFakeAuthorityScenarios.CredentialReject), Encoding.UTF8, "application/xml"));
Assert((await credentialReject.Content.ReadAsStringAsync()).Contains("1046", StringComparison.Ordinal),
    "The development authority did not expose a production-shaped credential rejection.");

var businessAck = await fakeAuthorityClient.PostAsync(fakeEndpoint,
    new StringContent(FakeSubmit("FAKE0000000000000000000000000003",
        CorporationTaxFakeAuthorityScenarios.BusinessReject), Encoding.UTF8, "application/xml"));
var businessCorrelation = FakeCorrelation(await businessAck.Content.ReadAsStringAsync());
var businessReject = await fakeAuthorityClient.PostAsync(fakeEndpoint,
    new StringContent(FakeControl("poll", "submit", businessCorrelation), Encoding.UTF8,
        "application/xml"));
Assert((await businessReject.Content.ReadAsStringAsync()).Contains(
        "Development business rejection", StringComparison.Ordinal),
    "The development authority did not expose a bounded business rejection.");

var pendingAck = await fakeAuthorityClient.PostAsync(fakeEndpoint,
    new StringContent(FakeSubmit("FAKE0000000000000000000000000004",
        CorporationTaxFakeAuthorityScenarios.PendingThenAccept), Encoding.UTF8, "application/xml"));
var pendingCorrelation = FakeCorrelation(await pendingAck.Content.ReadAsStringAsync());
var pendingPoll = await fakeAuthorityClient.PostAsync(fakeEndpoint,
    new StringContent(FakeControl("poll", "submit", pendingCorrelation), Encoding.UTF8,
        "application/xml"));
var acceptedPoll = await fakeAuthorityClient.PostAsync(fakeEndpoint,
    new StringContent(FakeControl("poll", "submit", pendingCorrelation), Encoding.UTF8,
        "application/xml"));
Assert((await pendingPoll.Content.ReadAsStringAsync()).Contains("acknowledgement", StringComparison.Ordinal)
       && (await acceptedPoll.Content.ReadAsStringAsync()).Contains("IRmarkReceipt", StringComparison.Ordinal),
    "The development authority did not retain an explicit pending-to-terminal progression.");

var lostAcknowledgement = false;
try
{
    _ = await fakeAuthorityClient.PostAsync(fakeEndpoint,
        new StringContent(FakeSubmit("FAKE0000000000000000000000000005",
            CorporationTaxFakeAuthorityScenarios.LostAcknowledgement), Encoding.UTF8,
            "application/xml"));
}
catch (HttpRequestException)
{
    lostAcknowledgement = true;
}
var recovery = await fakeAuthorityClient.PostAsync(fakeEndpoint,
    new StringContent("""
        <?xml version="1.0" encoding="utf-8"?><GovTalkMessage xmlns="http://www.govtalk.gov.uk/CM/envelope"><EnvelopeVersion>2.0</EnvelopeVersion><Header><MessageDetails><Class>HMRC-CT-CT600</Class><Qualifier>request</Qualifier><Function>list</Function></MessageDetails><SenderDetails /></Header><GovTalkDetails/><Body/></GovTalkMessage>
        """, Encoding.UTF8, "application/xml"));
Assert(lostAcknowledgement && (await recovery.Content.ReadAsStringAsync()).Contains(
        "FAKE0000000000000000000000000005", StringComparison.Ordinal),
    "The development authority did not retain a lost acknowledgement for DATA_REQUEST recovery.");

var restartedFakeAuthorityState = new CorporationTaxFakeAuthorityState();
restartedFakeAuthorityState.RestoreLostAcknowledgement(
    "FAKE0000000000000000000000000005");
using var restartedFakeAuthorityClient = new HttpClient(
    new CorporationTaxFakeAuthorityHandler(restartedFakeAuthorityState));
var restartRecovery = await restartedFakeAuthorityClient.PostAsync(fakeEndpoint,
    new StringContent("""
        <?xml version="1.0" encoding="utf-8"?><GovTalkMessage xmlns="http://www.govtalk.gov.uk/CM/envelope"><EnvelopeVersion>2.0</EnvelopeVersion><Header><MessageDetails><Class>HMRC-CT-CT600</Class><Qualifier>request</Qualifier><Function>list</Function></MessageDetails><SenderDetails /></Header><GovTalkDetails/><Body/></GovTalkMessage>
        """, Encoding.UTF8, "application/xml"));
Assert((await restartRecovery.Content.ReadAsStringAsync()).Contains(
        "FAKE0000000000000000000000000005", StringComparison.Ordinal),
    "The development authority could not restore a retained lost acknowledgement after restart without resubmission.");

var deleteAck = await fakeAuthorityClient.PostAsync(fakeEndpoint,
    new StringContent(FakeSubmit("FAKE0000000000000000000000000006",
        CorporationTaxFakeAuthorityScenarios.DeleteFailsOnce), Encoding.UTF8, "application/xml"));
var deleteCorrelation = FakeCorrelation(await deleteAck.Content.ReadAsStringAsync());
var deleteFailed = false;
try
{
    _ = await fakeAuthorityClient.PostAsync(fakeEndpoint,
        new StringContent(FakeControl("request", "delete", deleteCorrelation), Encoding.UTF8,
            "application/xml"));
}
catch (HttpRequestException)
{
    deleteFailed = true;
}
var deleteRecovered = await fakeAuthorityClient.PostAsync(fakeEndpoint,
    new StringContent(FakeControl("request", "delete", deleteCorrelation), Encoding.UTF8,
        "application/xml"));
Assert(deleteFailed && deleteRecovered.IsSuccessStatusCode,
    "The development authority did not recover after an interrupted delete request.");
var transactionBackingStore = new StubCompaniesHouseProtectedContentStore(
    new Dictionary<string, byte[]>());
var transactionContentStore = new CorporationTaxTransactionEngineContentStore(
    transactionBackingStore, new EphemeralDataProtectionProvider());
var sensitiveWire = Encoding.UTF8.GetBytes("<Value>development-password</Value>");
var sensitiveReference = await transactionContentStore.StoreAsync(
    "tenant-a", "principal-a", TradeControl.Tax.UK.Adapters.Submission.Audit.SubmissionContentKind.Payload,
    sensitiveWire);
var restoredSensitiveWire = await transactionContentStore.ReadAsync(
    "tenant-a", "principal-a", sensitiveReference);
Assert(transactionBackingStore.LastWrittenBytes is not null
    && !transactionBackingStore.LastWrittenBytes.AsSpan().SequenceEqual(sensitiveWire)
    && restoredSensitiveWire is not null
    && restoredSensitiveWire.AsSpan().SequenceEqual(sensitiveWire),
    "Corporation Tax exact wire evidence was not encrypted and owner-bound at the application boundary.");
await AssertThrowsAsync<InvalidDataException>(() => transactionContentStore.ReadAsync(
        "tenant-a", "principal-b", sensitiveReference),
    "A different filing owner could decrypt Corporation Tax exact wire evidence.");
await AssertThrowsAsync<InvalidDataException>(() => transactionContentStore.ReadAsync(
        "tenant-b", "principal-a", sensitiveReference),
    "A different tenant could decrypt Corporation Tax exact wire evidence.");
Assert(await transactionContentStore.ReadAsync("tenant-a", "principal-a",
        "foreign-reference-without-digest") is null,
    "An unbound foreign Corporation Tax content reference was accepted.");

Console.WriteLine($"TCWeb Tax Hub boundary tests passed ({assertions} assertions).");

static VatProductHostOptions ValidDevelopmentOptions() => new()
{
    Enabled = true,
    ReviewEnabled = true,
    AuthorityEnvironment = VatAuthorityEnvironment.Sandbox,
    PersistenceMode = VatPersistenceMode.DevelopmentFiles,
    TenantReference = Guid.NewGuid().ToString(),
    PublicOrigin = new Uri("https://localhost:44381/"),
    DevelopmentStoreRoot = Path.Combine(Path.GetTempPath(), "tax-hub-tests"),
    DevelopmentClientSettingsPath = Path.Combine(Path.GetTempPath(), "tax-hub-clientsettings.json"),
    FraudPublicTlsAddresses = ["8.8.8.8"]
};

static CompaniesHouseProductHostOptions ValidCompaniesHouseDevelopmentOptions() => new()
{
    Enabled = true,
    AuthorityEnvironment = CompaniesHouseAuthorityEnvironment.OfficialTest,
    PersistenceMode = CompaniesHousePersistenceMode.DevelopmentFiles,
    DispatchMode = CompaniesHouseDispatchMode.SendDisabled,
    TenantReference = Guid.NewGuid().ToString(),
    DevelopmentStoreRoot = Path.Combine(Path.GetTempPath(), "tax-hub-companies-house-tests")
};

static ClaimsPrincipal Principal(string role) => new(new ClaimsIdentity(new[]
{
    new Claim(ClaimTypes.NameIdentifier, "subject"),
    new Claim(ClaimTypes.Role, role)
}, "test"));

static string FindRoot(string start)
{
    for (var directory = new DirectoryInfo(start); directory is not null; directory = directory.Parent)
        if (File.Exists(Path.Combine(directory.FullName, "src", "tradecontrol.web.sln")))
            return directory.FullName;
    throw new DirectoryNotFoundException("Could not locate the tradecontrol.web repository root.");
}

static IReadOnlyList<string> ProjectReferences(string project)
{
    var document = XDocument.Load(project);
    return document.Descendants().Where(element => element.Name.LocalName == "ProjectReference")
        .Select(element => (string?)element.Attribute("Include") ?? string.Empty).ToArray();
}

file sealed class TestHostEnvironment(string environmentName) : IHostEnvironment
{
    public string EnvironmentName { get; set; } = environmentName;
    public string ApplicationName { get; set; } = "TradeControl.Web.TaxHub.Tests";
    public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
    public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
}

file sealed class StubCompaniesHousePreparationReviewService(byte[] bytes)
    : ICompaniesHousePreparationReviewService
{
    public Task<CompaniesHouseResumablePreparation?> ResumeAsync(DateOnly periodEnd,
        CancellationToken cancellationToken = default) =>
        Task.FromResult<CompaniesHouseResumablePreparation?>(null);
    public Task<CompaniesHouseResumablePreparation?> ResumeAsync(ClaimsPrincipal principal,
        DateOnly periodEnd, CancellationToken cancellationToken = default) =>
        ResumeAsync(periodEnd, cancellationToken);

    public Task DiscardAsync(string preparationReference,
        CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task DiscardAsync(ClaimsPrincipal principal, string preparationReference,
        CancellationToken cancellationToken = default) =>
        DiscardAsync(preparationReference, cancellationToken);

    public Task<CompaniesHousePreparedReview> PrepareAsync(short yearNumber, DateTime selectedPeriodStart,
        CompaniesHousePreparationInput input, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();
    public Task<CompaniesHousePreparedReview> PrepareAsync(ClaimsPrincipal principal,
        short yearNumber, DateTime selectedPeriodStart, CompaniesHousePreparationInput input,
        CancellationToken cancellationToken = default) =>
        PrepareAsync(yearNumber, selectedPeriodStart, input, cancellationToken);

    public Task<CompaniesHousePreparedReview> PrepareAmendedAsync(short yearNumber,
        DateTime selectedPeriodStart, CompaniesHousePreparationInput input,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();
    public Task<CompaniesHousePreparedReview> PrepareAmendedAsync(ClaimsPrincipal principal,
        short yearNumber, DateTime selectedPeriodStart, CompaniesHousePreparationInput input,
        CancellationToken cancellationToken = default) =>
        PrepareAmendedAsync(yearNumber, selectedPeriodStart, input, cancellationToken);

    public Task<CompaniesHouseReviewDocument> ReadDocumentAsync(string preparationReference,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(new CompaniesHouseReviewDocument("text/html; charset=utf-8", bytes, "TEST-DIGEST"));

    public Task<CompaniesHouseOfficialTestSubmittedDocument> ReadOfficialTestSubmittedDocumentAsync(
        string preparationReference, CancellationToken cancellationToken = default) =>
        Task.FromResult(new CompaniesHouseOfficialTestSubmittedDocument(bytes, "TEST-DIGEST", "S00017",
            new DateTimeOffset(2026, 10, 12, 12, 0, 0, TimeSpan.Zero)));

    public Task<CompaniesHouseApprovalReview> ApproveAsync(string preparationReference,
        string declarationVersion, bool declarationsConfirmed,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();
    public Task<CompaniesHouseApprovalReview> ApproveAsync(ClaimsPrincipal principal,
        string preparationReference, string declarationVersion, bool declarationsConfirmed,
        CancellationToken cancellationToken = default) =>
        ApproveAsync(preparationReference, declarationVersion, declarationsConfirmed,
            cancellationToken);
}

file sealed class StubCompaniesHouseDraftPdfRenderer(byte[] bytes) : ICompaniesHouseDraftPdfRenderer
{
    public byte[] Render(byte[] retainedIxbrl, string sourceSha256) => bytes;
    public byte[] RenderOfficialTestSubmission(byte[] retainedIxbrl, string sourceSha256,
        string submissionNumber, DateTimeOffset submittedAtUtc) => bytes;
    public byte[] RenderLiveSubmission(byte[] retainedIxbrl, string sourceSha256,
        string submissionNumber, DateTimeOffset submittedAtUtc) => bytes;
}

file sealed class StubCategoryTreeStatutoryEvidenceSource(CategoryTreeSealEvidence evidence)
    : ICategoryTreeStatutoryEvidenceSource
{
    public Task<CategoryTreeSealEvidence> ReadActiveAsync(
        CancellationToken cancellationToken = default) => Task.FromResult(evidence);
}

file sealed class StubCategoryTreeSubmissionLockService : ICategoryTreeSubmissionLockService
{
    public int AcquireCount { get; private set; }
    public int ReleaseCount { get; private set; }
    public int CompleteCount { get; private set; }

    public Task AcquireAsync(CategoryTreeSubmissionLock submissionLock,
        CancellationToken cancellationToken = default)
    {
        AcquireCount++;
        return Task.CompletedTask;
    }

    public Task ReleaseAsync(CategoryTreeSubmissionLock submissionLock,
        CancellationToken cancellationToken = default)
    {
        ReleaseCount++;
        return Task.CompletedTask;
    }

    public Task CompleteAsync(CategoryTreeSubmissionLock submissionLock, string outcomeNote,
        CancellationToken cancellationToken = default)
    {
        CompleteCount++;
        return Task.CompletedTask;
    }
}

file sealed class StubCompaniesHouseWorkflowIdentityAccessor(CompaniesHouseWorkflowIdentity identity)
    : ICompaniesHouseWorkflowIdentityAccessor
{
    public Task<CompaniesHouseWorkflowIdentity> GetRequiredAsync(
        CancellationToken cancellationToken = default) => Task.FromResult(identity);
    public Task<CompaniesHouseWorkflowIdentity> GetRequiredAsync(ClaimsPrincipal principal,
        CancellationToken cancellationToken = default) => Task.FromResult(identity);
}

file sealed class StubCompaniesHouseWorkflowStore(
    CompaniesHousePreparationRecord preparation,
    CompaniesHouseApprovalRecord approval) : ICompaniesHouseWorkflowStore
{
    public Task<bool> HasOpenAmendmentAsync(string tenantReference,
        string acceptedConversationReference, CancellationToken cancellationToken = default) =>
        Task.FromResult(false);
    public CompaniesHouseConversationRecord? ActiveConversation { get; private set; }
    public int UpsertCount { get; private set; }
    public int TryBeginDispatchCount { get; private set; }
    public int TryBeginStatusCheckCount { get; private set; }

    public void SetState(CompaniesHouseConversationState state)
    {
        if (ActiveConversation is null) throw new InvalidOperationException();
        ActiveConversation = ActiveConversation with { State = state, UpdatedAtUtc = DateTimeOffset.UtcNow };
    }

    public Task AddPreparationAsync(CompaniesHousePreparationRecord value,
        CancellationToken cancellationToken = default) => throw new NotSupportedException();

    public Task<bool> TryInvalidatePreparationAsync(CompaniesHousePreparationRecord value,
        CancellationToken cancellationToken = default) => Task.FromResult(true);

    public Task<CompaniesHousePreparationRecord?> GetPreparationAsync(string tenantReference,
        string reference, CancellationToken cancellationToken = default) =>
        Task.FromResult<CompaniesHousePreparationRecord?>(
            tenantReference == preparation.TenantReference && reference == preparation.Reference
                ? preparation : null);

    public Task<CompaniesHousePreparationRecord?> GetLatestResumablePreparationAsync(
        string tenantReference, string principalReference, DateOnly periodEnd,
        CancellationToken cancellationToken = default) =>
        Task.FromResult<CompaniesHousePreparationRecord?>(
            tenantReference == preparation.TenantReference
            && principalReference == preparation.PrincipalReference
            && periodEnd == preparation.PeriodEnd
                ? preparation : null);

    public Task AddApprovalAsync(CompaniesHouseApprovalRecord value,
        CancellationToken cancellationToken = default) => throw new NotSupportedException();

    public Task<CompaniesHouseApprovalRecord?> GetApprovalAsync(string tenantReference,
        string reference, CancellationToken cancellationToken = default) =>
        Task.FromResult<CompaniesHouseApprovalRecord?>(
            tenantReference == approval.TenantReference && reference == approval.Reference
                ? approval : null);

    public Task<CompaniesHouseApprovalRecord?> GetApprovalForPreparationAsync(string tenantReference,
        string preparationReference, CancellationToken cancellationToken = default) =>
        Task.FromResult<CompaniesHouseApprovalRecord?>(approval);

    public Task<CompaniesHouseConversationRecord?> GetActiveConversationAsync(string tenantReference,
        string logicalFilingIdentity, CancellationToken cancellationToken = default) =>
        Task.FromResult(ActiveConversation is not null
                        && ActiveConversation.TenantReference == tenantReference
                        && ActiveConversation.LogicalFilingIdentity == logicalFilingIdentity
                        && ActiveConversation.State is not (CompaniesHouseConversationState.Accepted
                            or CompaniesHouseConversationState.Rejected
                            or CompaniesHouseConversationState.GatewayRejected
                            or CompaniesHouseConversationState.InternalFailure)
            ? ActiveConversation : null);

    public Task UpsertConversationAsync(CompaniesHouseConversationRecord conversation,
        CancellationToken cancellationToken = default)
    {
        UpsertCount++;
        ActiveConversation = conversation;
        return Task.CompletedTask;
    }

    public Task<CompaniesHouseConversationRecord?> GetConversationAsync(string tenantReference,
        string reference, CancellationToken cancellationToken = default) =>
        Task.FromResult(ActiveConversation is not null
                        && ActiveConversation.TenantReference == tenantReference
                        && ActiveConversation.Reference == reference
            ? ActiveConversation : null);

    public Task<bool> TryBeginDispatchAsync(CompaniesHouseConversationRecord conversation,
        CancellationToken cancellationToken = default)
    {
        TryBeginDispatchCount++;
        if (ActiveConversation is null
            || ActiveConversation.State != CompaniesHouseConversationState.Prepared)
            return Task.FromResult(false);
        ActiveConversation = conversation;
        return Task.FromResult(true);
    }

    public Task<bool> TryBeginStatusCheckAsync(CompaniesHouseConversationRecord conversation,
        DateTimeOffset expectedUpdatedAtUtc, CancellationToken cancellationToken = default)
    {
        TryBeginStatusCheckCount++;
        if (ActiveConversation is null
            || ActiveConversation.UpdatedAtUtc != expectedUpdatedAtUtc
            || ActiveConversation.State is not (CompaniesHouseConversationState.Acknowledged
                or CompaniesHouseConversationState.Pending or CompaniesHouseConversationState.Parked)
            || conversation.StatusChecks?.LastOrDefault()?.CheckState
                != CompaniesHouseStatusCheckState.Dispatching)
            return Task.FromResult(false);
        ActiveConversation = conversation;
        return Task.FromResult(true);
    }

    public Task<IReadOnlyList<CompaniesHouseConversationRecord>> ListConversationsAsync(
        string tenantReference, string companyIdentitySha256,
        CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<CompaniesHouseConversationRecord>>(
            ActiveConversation is null ? [] : [ActiveConversation]);
}

file sealed class StubCompaniesHouseProtectedContentStore(IReadOnlyDictionary<string, byte[]> content)
    : ICompaniesHouseProtectedContentStore
{
    private readonly Dictionary<string, byte[]> _content = new(content);
    public int ReadCount { get; private set; }
    public int WriteCount { get; private set; }
    public byte[]? LastWrittenBytes { get; private set; }

    public Task<CompaniesHouseProtectedContent> WriteAsync(string tenantReference, string contentKind,
        ReadOnlyMemory<byte> bytes, CancellationToken cancellationToken = default)
    {
        WriteCount++;
        var reference = $"written-{WriteCount}";
        var value = bytes.ToArray();
        LastWrittenBytes = value;
        _content[reference] = value;
        return Task.FromResult(new CompaniesHouseProtectedContent(reference,
            Convert.ToHexString(SHA256.HashData(value)), value.LongLength, value));
    }

    public Task<CompaniesHouseProtectedContent> ReadAsync(string tenantReference, string reference,
        string expectedSha256, CancellationToken cancellationToken = default)
    {
        ReadCount++;
        var bytes = _content[reference];
        return Task.FromResult(new CompaniesHouseProtectedContent(reference, expectedSha256,
            bytes.LongLength, bytes));
    }
}

file sealed class StubTenantFilingLockService(bool allowClaim = true) : ITenantFilingLockService
{
    public int ClaimCount { get; private set; }

    public Task<TenantFilingLockStatus> GetStatusAsync(
        CancellationToken cancellationToken = default) =>
        Task.FromResult(new TenantFilingLockStatus(!allowClaim, null, null));

    public Task ClaimAsync(string filingIntentReference,
        CancellationToken cancellationToken = default)
    {
        ClaimCount++;
        return allowClaim
            ? Task.CompletedTask
            : Task.FromException(new InvalidOperationException("Tenant filing is locked."));
    }
}

file sealed class StubCompaniesHouseAuthorityIdentifierSource(CompaniesHouseAuthorityIdentifiers identifiers)
    : ICompaniesHouseAuthorityIdentifierSource
{
    public Task<CompaniesHouseAuthorityIdentifiers> AllocateAsync(
        CancellationToken cancellationToken = default) => Task.FromResult(identifiers);
}

file sealed class StubCompaniesHouseSubmissionMaterializer : ICompaniesHouseSubmissionMaterializer
{
    public Task<CompaniesHouseMaterializedSubmission> MaterializeAsync(
        CompaniesHouseAuthorityIdentifiers identifiers, CompaniesHouseProtectedContent packagePreview,
        CompaniesHouseProtectedContent accountsDocument, CancellationToken cancellationToken = default)
    {
        var bytes = Encoding.UTF8.GetBytes($"<recording submission='{identifiers.SubmissionNumber}' transaction='{identifiers.TransactionId}' />");
        return Task.FromResult(new CompaniesHouseMaterializedSubmission(ImmutableArray.CreateRange(bytes),
            Convert.ToHexString(SHA256.HashData(bytes))));
    }
}

file sealed class StubCompaniesHouseSubmissionExchange(string transactionId, bool fail = false)
    : ICompaniesHouseSubmissionExchange
{
    public int ExchangeCount { get; private set; }

    public Task<CompaniesHouseGatewayResponse> ExchangeAsync(CompaniesHouseMaterializedSubmission request,
        CancellationToken cancellationToken = default)
    {
        ExchangeCount++;
        if (fail) throw new IOException("Injected ambiguous recording failure.");
        var bytes = Encoding.UTF8.GetBytes($$"""
            <?xml version="1.0" encoding="utf-8"?>
            <GovTalkMessage xmlns="http://www.govtalk.gov.uk/CM/envelope">
              <EnvelopeVersion>1.0</EnvelopeVersion>
              <Header><MessageDetails><Class>Accounts</Class><Qualifier>acknowledgement</Qualifier><Function>submit</Function><TransactionID>{{transactionId}}</TransactionID><GatewayTimestamp>2026-10-12T12:00:00+00:00</GatewayTimestamp></MessageDetails></Header>
              <GovTalkDetails/><Body/>
            </GovTalkMessage>
            """);
        return Task.FromResult(new CompaniesHouseGatewayResponse(
            CompaniesHouseGatewayResponseKind.Acknowledgement, ImmutableArray.CreateRange(bytes),
            request.Sha256, Convert.ToHexString(SHA256.HashData(bytes)), "RECORDED — NOT SENT"));
    }
}

file sealed class StubCompaniesHouseStatusTransactionIdSource(params string[] transactionIds)
    : ICompaniesHouseStatusTransactionIdSource
{
    private readonly Queue<string> _transactionIds = new(transactionIds);

    public string Allocate() => _transactionIds.Dequeue();
}

file sealed class StubDatabaseInformationReader(DatabaseInformation value) : IDatabaseInformationReader
{
    public DatabaseInformation Value { get; set; } = value;
    public Task<DatabaseInformation> ReadAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(Value);
}

file sealed class FailingDatabaseInformationReader : IDatabaseInformationReader
{
    public Task<DatabaseInformation> ReadAsync(CancellationToken cancellationToken = default) =>
        Task.FromException<DatabaseInformation>(new InvalidOperationException("Injected capacity read failure."));
}

file sealed class StubDatabaseCapacityProtection : IDatabaseCapacityProtection
{
    public string? BlockReason { get; set; }
    public Task<string?> GetBlockReasonAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(BlockReason);
}

file sealed class StubDatabaseCapacityDashboardCache : IDatabaseCapacityDashboardCache
{
    private readonly Dictionary<Guid, DatabaseCapacityDashboard> _dashboards = [];
    public bool TryGet(Guid tenantReference, out DatabaseCapacityDashboard dashboard) =>
        _dashboards.TryGetValue(tenantReference, out dashboard!);
    public void Set(Guid tenantReference, DatabaseCapacityDashboard dashboard) =>
        _dashboards[tenantReference] = dashboard;
}

file sealed class StubDatabaseCapacityProvider(DatabaseCapacityProfile profile) : IDatabaseCapacityProvider
{
    public DatabaseCapacityProfile CurrentProfile { get; set; } = profile;
    public long MaximumBytes { get; set; } = DatabaseCapacityLimits.BasicMaximumBytes;
    public ProviderOperationState OperationState { get; set; } = ProviderOperationState.Ready;
    public decimal BasicDailyGbp { get; set; } = 0.1533m;
    public decimal S0DailyGbp { get; set; } = 0.4613m;
    public decimal S1DailyGbp { get; set; } = 0.9226m;
    public decimal S2DailyGbp { get; set; } = 2.3066m;
    public Queue<Exception> BeginScaleFailures { get; } = [];
    public int BeginScaleCalls { get; private set; }
    private DatabaseCapacityTarget? _pendingTarget;
    public bool SupportsScaling => true;
    public Task<ProviderCapacityStatus> GetStatusAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(new ProviderCapacityStatus(true, true, CurrentProfile, MaximumBytes,
            OperationState, DateTimeOffset.UtcNow,
            [new(DatabaseCapacityProfile.Basic, BasicDailyGbp, new DateOnly(2026, 12, 10)),
             new(DatabaseCapacityProfile.S0, S0DailyGbp, new DateOnly(2026, 12, 10)),
             new(DatabaseCapacityProfile.S1, S1DailyGbp, new DateOnly(2026, 12, 10)),
             new(DatabaseCapacityProfile.S2, S2DailyGbp, new DateOnly(2026, 12, 10))], "test"));
    public Task<string> BeginScaleAsync(DatabaseCapacityTarget target,
        CancellationToken cancellationToken = default)
    {
        BeginScaleCalls++;
        if (BeginScaleFailures.Count > 0) throw BeginScaleFailures.Dequeue();
        _pendingTarget = target;
        return Task.FromResult("operation");
    }
    public Task<ProviderOperationState> PollAsync(string operationReference,
        DatabaseCapacityTarget target, CancellationToken cancellationToken = default)
    {
        var applied = _pendingTarget ?? target;
        CurrentProfile = applied.Profile;
        MaximumBytes = applied.MaximumBytes;
        _pendingTarget = null;
        return Task.FromResult(ProviderOperationState.Succeeded);
    }
}

file sealed class StubDatabaseCapacityRequestStore : IDatabaseCapacityRequestStore
{
    private CapacityRequest? _active;
    private readonly List<CapacityRequest> _history = [];
    private readonly List<CapacityEffectivePeriod> _periods = [];
    private string? _operation;
    public DatabaseCapacityRequestState? LastState { get; private set; }
    public int EnsureEffectivePeriodCalls { get; private set; }
    public Task<CapacityRequest> EnqueueAsync(DatabaseCapacityTarget previous,
        DatabaseCapacityTarget target, CapacityRate previousRate, CapacityRate targetRate, string requestedBy,
        CancellationToken cancellationToken = default)
    {
        EnsurePeriod(previous, previousRate, DateTimeOffset.UtcNow);
        _active = new CapacityRequest(Guid.NewGuid(), previous.Profile, target.Profile,
            previous.MaximumBytes, target.MaximumBytes,
            DatabaseCapacityRequestState.Queued, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow,
            targetRate.HourlyGbp, targetRate.EffectiveDate, targetRate.Source,
            targetRate.Region, targetRate.Currency);
        _history.Add(_active);
        LastState = _active.State;
        return Task.FromResult(_active);
    }
    public Task EnsureEffectivePeriodAsync(DatabaseCapacityTarget current, CapacityRate rate,
        DateTimeOffset observedAtUtc, CancellationToken cancellationToken = default)
    {
        EnsureEffectivePeriodCalls++;
        EnsurePeriod(current, rate, observedAtUtc);
        return Task.CompletedTask;
    }
    public Task<IReadOnlyList<CapacityEffectivePeriod>> ListEffectivePeriodsAsync(
        CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<CapacityEffectivePeriod>>(_periods
            .OrderByDescending(period => period.EffectiveFromUtc).ToArray());
    public Task<CapacityRequest?> GetActiveAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(_active?.State is DatabaseCapacityRequestState.Queued
            or DatabaseCapacityRequestState.Scaling or DatabaseCapacityRequestState.Verifying ? _active : null);
    public Task<IReadOnlyList<CapacityRequest>> ListAsync(int count, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<CapacityRequest>>(_history);
    public Task<CapacityRequest?> TryClaimAsync(CancellationToken cancellationToken = default)
    {
        if (_active?.State == DatabaseCapacityRequestState.Queued)
        {
            _active = _active with { State = DatabaseCapacityRequestState.Scaling, UpdatedAtUtc = DateTimeOffset.UtcNow };
            ReplaceHistory(_active);
            LastState = _active.State;
        }
        return Task.FromResult(_active?.State is DatabaseCapacityRequestState.Scaling
            or DatabaseCapacityRequestState.Verifying ? _active : null);
    }
    public Task MarkSubmittingAsync(Guid requestId, CancellationToken cancellationToken = default)
    {
        if (_active?.RequestId != requestId) throw new InvalidOperationException("Unexpected test request.");
        _active = _active with
        {
            ProviderStartedAtUtc = DateTimeOffset.UtcNow,
            UpdatedAtUtc = DateTimeOffset.UtcNow
        };
        ReplaceHistory(_active);
        return Task.CompletedTask;
    }
    public Task ResetSubmittingAsync(Guid requestId, CancellationToken cancellationToken = default)
    {
        if (_active?.RequestId != requestId) throw new InvalidOperationException("Unexpected test request.");
        _active = _active with { ProviderStartedAtUtc = null, UpdatedAtUtc = DateTimeOffset.UtcNow };
        ReplaceHistory(_active);
        _operation = null;
        return Task.CompletedTask;
    }
    public Task SetOperationAsync(Guid requestId, string operationReference, CancellationToken cancellationToken = default)
    { _operation = operationReference; return Task.CompletedTask; }
    public Task<string?> GetOperationAsync(Guid requestId, CancellationToken cancellationToken = default) => Task.FromResult(_operation);
    public Task TransitionAsync(Guid requestId, DatabaseCapacityRequestState expected,
        DatabaseCapacityRequestState next, string? failureCode = null,
        CancellationToken cancellationToken = default)
    {
        if (_active?.State != expected) throw new InvalidOperationException("Unexpected test transition.");
        _active = _active with { State = next, UpdatedAtUtc = DateTimeOffset.UtcNow, FailureCode = failureCode };
        ReplaceHistory(_active);
        LastState = next;
        if (next == DatabaseCapacityRequestState.Completed)
        {
            var effectiveAt = _active.UpdatedAtUtc;
            var open = _periods.FindIndex(period => period.EffectiveToUtc is null);
            if (open >= 0) _periods[open] = _periods[open] with { EffectiveToUtc = effectiveAt };
            _periods.Add(new CapacityEffectivePeriod(Guid.NewGuid(), _active.RequestId,
                _active.TargetProfile, _active.TargetMaximumBytes!.Value, effectiveAt, null,
                _active.SealedHourlyGbp, _active.RateEffectiveDate, _active.RateSource,
                _active.RateRegion, _active.RateCurrency));
        }
        if (next is DatabaseCapacityRequestState.Completed or DatabaseCapacityRequestState.Failed
            or DatabaseCapacityRequestState.ReconciliationRequired) _operation = null;
        return Task.CompletedTask;
    }

    private void EnsurePeriod(DatabaseCapacityTarget current, CapacityRate rate, DateTimeOffset observedAtUtc)
    {
        var open = _periods.FindIndex(period => period.EffectiveToUtc is null);
        if (open >= 0 && _periods[open].Profile == current.Profile
                      && _periods[open].MaximumBytes == current.MaximumBytes) return;
        if (open >= 0) _periods[open] = _periods[open] with { EffectiveToUtc = observedAtUtc };
        _periods.Add(new CapacityEffectivePeriod(Guid.NewGuid(), null, current.Profile,
            current.MaximumBytes, observedAtUtc, null, rate.HourlyGbp, rate.EffectiveDate,
            rate.Source, rate.Region, rate.Currency));
    }

    private void ReplaceHistory(CapacityRequest request)
    {
        var index = _history.FindIndex(item => item.RequestId == request.RequestId);
        if (index >= 0) _history[index] = request;
    }
}

file sealed class StubCompaniesHouseStatusRequestMaterializer : ICompaniesHouseStatusRequestMaterializer
{
    public Task<CompaniesHouseMaterializedSubmission> MaterializeAsync(string submissionNumber,
        string transactionId, CancellationToken cancellationToken = default)
    {
        var bytes = Encoding.UTF8.GetBytes(
            $"<status submission='{submissionNumber}' transaction='{transactionId}' />");
        return Task.FromResult(new CompaniesHouseMaterializedSubmission(ImmutableArray.CreateRange(bytes),
            Convert.ToHexString(SHA256.HashData(bytes))));
    }
}

file sealed class StubCompaniesHouseStatusExchange(
    string submissionNumber, params CompaniesHouseSubmissionStatusCode[] statuses)
    : ICompaniesHouseStatusExchange
{
    private readonly Queue<CompaniesHouseSubmissionStatusCode> _statuses = new(statuses);
    public int ExchangeCount { get; private set; }

    public Task<CompaniesHouseGatewayResponse> ExchangeAsync(CompaniesHouseMaterializedSubmission request,
        CancellationToken cancellationToken = default)
    {
        ExchangeCount++;
        var status = _statuses.Dequeue();
        var bytes = Encoding.UTF8.GetBytes($$"""
            <?xml version="1.0" encoding="utf-8"?>
            <GovTalkMessage xmlns="http://www.govtalk.gov.uk/CM/envelope">
              <EnvelopeVersion>1.0</EnvelopeVersion>
              <Header><MessageDetails><Class>GetSubmissionStatus</Class><Qualifier>response</Qualifier><TransactionID>STATUS000{{ExchangeCount}}</TransactionID><GatewayTimestamp>2026-10-12T13:00:00+00:00</GatewayTimestamp></MessageDetails></Header>
              <GovTalkDetails/>
              <Body><GetSubmissionStatus xmlns="http://xmlgw.companieshouse.gov.uk"><Status><SubmissionNumber>{{submissionNumber}}</SubmissionNumber><StatusCode>{{StatusCode(status)}}</StatusCode></Status></GetSubmissionStatus></Body>
            </GovTalkMessage>
            """);
        return Task.FromResult(new CompaniesHouseGatewayResponse(
            CompaniesHouseGatewayResponseKind.SubmissionStatus, ImmutableArray.CreateRange(bytes),
            request.Sha256, Convert.ToHexString(SHA256.HashData(bytes)), "RECORDED — NOT SENT"));
    }

    private static string StatusCode(CompaniesHouseSubmissionStatusCode status) => status switch
    {
        CompaniesHouseSubmissionStatusCode.Accept => "ACCEPT",
        CompaniesHouseSubmissionStatusCode.Reject => "REJECT",
        CompaniesHouseSubmissionStatusCode.Pending => "PENDING",
        CompaniesHouseSubmissionStatusCode.Parked => "PARKED",
        CompaniesHouseSubmissionStatusCode.InternalFailure => "INTERNAL_FAILURE",
        _ => throw new InvalidOperationException()
    };
}
