using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TradeControl.Web.Tenancy;

internal static class TenantIsolationTests
{
    public static async Task<int> RunAsync()
    {
        var assertions = 0;
        void Assert(bool condition, string message)
        {
            assertions++;
            if (!condition) throw new InvalidOperationException(message);
        }

        var tenantA = Guid.NewGuid();
        var tenantB = Guid.NewGuid();
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:TenantA"] = "Server=a;Database=a",
            ["ConnectionStrings:TenantB"] = "Server=b;Database=b"
        }).Build();
        var options = Options.Create(new TenantHostingOptions
        {
            SharedHostEnabled = true,
            Tenants =
            [
                new() { TenantReference = tenantA.ToString(), Host = "Alpha.Example.Test.", ConnectionStringName = "TenantA", BusinessTimeZoneId = "Europe/London" },
                new()
                {
                    TenantReference = tenantB.ToString(), Host = "beta.example.test",
                    ConnectionStringName = "TenantB", BusinessTimeZoneId = "Australia/Sydney",
                    VatSubmissionEnabled = true
                }
            ]
        });
        var directory = new ConfiguredTenantDirectory(options, configuration);

        Assert(directory.ResolveHost("ALPHA.example.test")?.TenantId == tenantA,
            "Canonical host resolution did not select tenant A.");
        Assert(directory.ResolveHost("beta.example.test")?.ConnectionStringName == "TenantB",
            "Canonical host resolution did not select tenant B.");
        Assert(directory.ResolveHost("beta.example.test")?.BusinessTimeZoneId == "Australia/Sydney",
            "Tenant resolution did not retain the business time-zone assignment.");
        Assert(!directory.ResolveHost("alpha.example.test")!.VatSubmissionEnabled
            && directory.ResolveHost("beta.example.test")!.VatSubmissionEnabled,
            "Shared-host VAT submission switches did not remain tenant-scoped and fail-closed by default.");
        Assert(!directory.ResolveHost("beta.example.test")!.ToString().Contains("Server=", StringComparison.Ordinal),
            "A tenant descriptor rendered its protected connection locator.");
        Assert(directory.ResolveHost("unknown.example.test") is null,
            "An unknown host resolved to a tenant.");
        Assert(directory.ResolveHost("beta.example.test:443") is null,
            "A host containing a caller-supplied port was accepted by the directory.");

        var scope = new TenantContext();
        scope.Bind(directory.ResolveHost("alpha.example.test")!);
        Assert(scope.RequiredTenant.TenantId == tenantA, "The scoped tenant was not bound.");
        var rebindRejected = false;
        try
        {
            scope.Bind(directory.ResolveHost("beta.example.test")!);
        }
        catch (InvalidOperationException)
        {
            rebindRejected = true;
        }
        Assert(rebindRejected && scope.RequiredTenant.TenantId == tenantA,
            "The tenant changed within an existing scope.");

        var ambient = new TenantAmbientContext();
        using var parentScope = new TenantContext(ambient);
        parentScope.Bind(directory.ResolveHost("alpha.example.test")!);
        using (var childScope = new TenantContext(ambient))
        {
            Assert(childScope.RequiredTenant.TenantId == tenantA,
                "A nested service scope did not inherit the resolved tenant.");
        }
        Assert(parentScope.RequiredTenant.TenantId == tenantA,
            "Disposing a nested service scope cleared its parent's tenant binding.");

        var matchingPrincipal = Principal(tenantA);
        Assert(TenantIdentity.Matches(matchingPrincipal, scope.RequiredTenant),
            "A correctly tenant-bound principal was rejected.");
        Assert(!TenantIdentity.Matches(Principal(tenantB), scope.RequiredTenant),
            "A copied foreign-tenant principal was accepted.");
        Assert(!TenantIdentity.Matches(new ClaimsPrincipal(new ClaimsIdentity("test")), scope.RequiredTenant),
            "A legacy principal without a tenant binding was accepted.");

        var reachedApplication = false;
        var middleware = new TenantResolutionMiddleware(_ =>
        {
            reachedApplication = true;
            return Task.CompletedTask;
        }, NullLogger<TenantResolutionMiddleware>.Instance);
        var acceptedHttp = new DefaultHttpContext();
        acceptedHttp.Request.Host = new HostString("beta.example.test");
        var acceptedScope = new TenantContext();
        await middleware.InvokeAsync(acceptedHttp, directory, acceptedScope);
        Assert(reachedApplication && acceptedScope.RequiredTenant.TenantId == tenantB,
            "Resolved tenant middleware did not bind before entering the application.");

        reachedApplication = false;
        var rejectedHttp = new DefaultHttpContext();
        rejectedHttp.Request.Host = new HostString("unknown.example.test");
        await middleware.InvokeAsync(rejectedHttp, directory, new TenantContext());
        Assert(!reachedApplication && rejectedHttp.Response.StatusCode == StatusCodes.Status404NotFound,
            "Unknown-host middleware did not fail closed.");

        reachedApplication = false;
        var livenessHttp = new DefaultHttpContext();
        livenessHttp.Request.Host = new HostString("platform-probe.example.test");
        livenessHttp.Request.Path = "/health/live";
        await middleware.InvokeAsync(livenessHttp, directory, new TenantContext());
        Assert(!reachedApplication && livenessHttp.Response.StatusCode == StatusCodes.Status404NotFound,
            "Tenant middleware allowed a platform liveness request to bypass host isolation.");

        reachedApplication = false;
        var readinessHttp = new DefaultHttpContext();
        readinessHttp.Request.Host = new HostString("platform-probe.example.test");
        readinessHttp.Request.Path = "/health/ready";
        await middleware.InvokeAsync(readinessHttp, directory, new TenantContext());
        Assert(!reachedApplication && readinessHttp.Response.StatusCode == StatusCodes.Status404NotFound,
            "The dependency-readiness probe bypassed tenant resolution.");

        var invalidTimeZoneRejected = false;
        try
        {
            _ = new ConfiguredTenantDirectory(Options.Create(new TenantHostingOptions
            {
                SharedHostEnabled = true,
                Tenants =
                [
                    new()
                    {
                        TenantReference = Guid.NewGuid().ToString(),
                        Host = "invalid-zone.example.test",
                        ConnectionStringName = "TenantA",
                        BusinessTimeZoneId = "GMT Standard Time"
                    }
                ]
            }), configuration);
        }
        catch (InvalidOperationException)
        {
            invalidTimeZoneRejected = true;
        }
        Assert(invalidTimeZoneRejected,
            "A platform-specific time-zone identifier was accepted instead of an IANA identifier.");

        var catalogueTenant = Guid.NewGuid();
        var catalogueConfiguration = new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?>
            {
                ["ConnectionStrings:TenantDatabaseTemplate"] =
                    "Authentication=Active Directory Managed Identity;Encrypt=True;TrustServerCertificate=False"
            }).Build();
        var catalogueOptions = Options.Create(new TenantHostingOptions
        {
            SharedHostEnabled = true,
            DirectorySource = TenantDirectorySource.Catalogue,
            SupportedTenantSchemaVersions = ["4.1.23"]
        });
        var catalogueDirectory = new CatalogueTenantDirectory(
            new StubCatalogueTenantSource(
            [
                new CatalogueTenantRecord(catalogueTenant, "catalogue.example.test",
                    "sql.example.test", "tenant-database", Guid.NewGuid(),
                    "Europe/London", true, "4.1.23")
            ]), catalogueOptions, catalogueConfiguration);
        var catalogueDescriptor = catalogueDirectory.ResolveHost("CATALOGUE.EXAMPLE.TEST");
        Assert(catalogueDescriptor?.TenantId == catalogueTenant
            && catalogueDescriptor.VatSubmissionEnabled
            && catalogueDescriptor.ConnectionString.Contains("tenant-database", StringComparison.Ordinal)
            && catalogueDescriptor.ConnectionStringName == "catalogue:tenant-database",
            "The catalogue directory did not derive the active tenant and protected connection correctly.");

        var unsupportedSchemaRejected = false;
        try
        {
            _ = new CatalogueTenantDirectory(new StubCatalogueTenantSource(
            [
                new CatalogueTenantRecord(Guid.NewGuid(), "old.example.test",
                    "sql.example.test", "old-database", Guid.NewGuid(),
                    "Europe/London", false, "4.1.22")
            ]), catalogueOptions, catalogueConfiguration);
        }
        catch (InvalidOperationException)
        {
            unsupportedSchemaRejected = true;
        }
        Assert(unsupportedSchemaRejected,
            "An active catalogue tenant with an unsupported database schema was accepted.");

        catalogueConfiguration["WEBSITE_SITE_NAME"] = "tc-int-ewgodpsc3r6m4-web";
        var window = new SandboxRegistrationWindow
        {
            DatabaseName = "tc-business11", TenantReference = Guid.NewGuid(),
            ClientIp = "192.0.2.10", Email = "sandbox@example.test",
            ExpiresAtUtc = DateTimeOffset.UtcNow.AddHours(1)
        };
        catalogueOptions.Value.CatalogueEnvironmentName = "integration";
        catalogueOptions.Value.SandboxRegistrationWindows = [window];
        var commissioningDirectory = new CatalogueTenantDirectory(new StubCatalogueTenantSource(
        [
            new CatalogueTenantRecord(catalogueTenant, "catalogue.example.test",
                "sql.example.test", "tenant-database", Guid.NewGuid(), "Europe/London", true, "4.1.23")
        ]), catalogueOptions, catalogueConfiguration);
        Assert(commissioningDirectory.ListEnabled().Count == 1
            && commissioningDirectory.ResolveHost("business11.tradecontrol.co.uk") is { VatSubmissionEnabled: false },
            "The registration route affected active tenant enumeration or enabled VAT.");
        foreach (var (ip, path, expected) in new[]
        {
            ("192.0.2.10", "/", 302),
            ("192.0.2.10:51234", "/Identity/Account/Register", 200),
            ("192.0.2.11", "/Identity/Account/Register", 404),
            ("192.0.2.10", "/css/base.css", 200),
            ("192.0.2.11", "/css/base.css", 404),
            ("192.0.2.10", "/css/unlisted.css", 404),
            ("192.0.2.10", "/Tax/Hub", 404)
        })
        {
            var request = new DefaultHttpContext();
            request.Request.Host = new HostString("business11.tradecontrol.co.uk");
            request.Request.Path = path;
            request.Request.Method = "GET";
            request.Request.Headers["Client-IP"] = ip;
            await middleware.InvokeAsync(request, commissioningDirectory, new TenantContext());
            Assert(request.Response.StatusCode == expected, "Sandbox registration route returned the wrong status.");
        }

        var attempts = 0;
        var delays = new List<TimeSpan>();
        var retriedResult = CatalogueRetryPolicy.Execute(() =>
            {
                attempts++;
                if (attempts < 3) throw new IOException("Synthetic connection reset.");
                return "loaded";
            }, exception => exception is IOException, delays.Add);
        Assert(retriedResult == "loaded" && attempts == 3
            && delays.SequenceEqual([TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2)]),
            "The catalogue retry boundary did not recover from a bounded transient failure.");

        attempts = 0;
        var nonTransientRejected = false;
        try
        {
            CatalogueRetryPolicy.Execute<int>(() =>
                {
                    attempts++;
                    throw new InvalidOperationException("Catalogue identity mismatch.");
                }, exception => exception is IOException, _ => { });
        }
        catch (InvalidOperationException)
        {
            nonTransientRejected = true;
        }
        Assert(nonTransientRejected && attempts == 1,
            "The catalogue retry boundary retried a non-transient integrity failure.");

        attempts = 0;
        var boundedFailureRejected = false;
        try
        {
            CatalogueRetryPolicy.Execute<int>(() =>
                {
                    attempts++;
                    throw new IOException("Persistent connection reset.");
                }, exception => exception is IOException, _ => { });
        }
        catch (IOException)
        {
            boundedFailureRejected = true;
        }
        Assert(boundedFailureRejected && attempts == 5,
            "The catalogue retry boundary did not fail closed after five attempts.");

        return assertions;
    }

    private static ClaimsPrincipal Principal(Guid tenantId) => new(new ClaimsIdentity(
        [new Claim(TenantIdentity.TenantClaimType, tenantId.ToString("D"))], "test"));

    private sealed class StubCatalogueTenantSource(IReadOnlyList<CatalogueTenantRecord> records)
        : ICatalogueTenantSource
    {
        public IReadOnlyList<CatalogueTenantRecord> LoadActive() => records;
    }
}
