using System.Collections.Concurrent;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Session;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;
using TradeControl.Web;
using TradeControl.Web.Authorization;
using TradeControl.Web.Data;
using TradeControl.Web.Tenancy;

internal static class PlatformHostPipelineTests
{
    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);
    private const string PlatformHost = "join.example.test";
    private const string ProviderHost = "provider.example.test";
    private const string CustomerHost = "customer.example.test";
    private const string StandaloneHost = "localhost";
    private static readonly Guid ProviderId = Guid.NewGuid();
    private static readonly Guid CustomerId = Guid.NewGuid();

    public static async Task<int> RunAsync()
    {
        var assertions = 0;
        void Assert(bool condition, string message)
        {
            assertions++;
            if (!condition)
                throw new InvalidOperationException(message);
        }

        using var shared = new Pipeline(PlatformHost);
        foreach (var (host, method, path, expected) in new[]
        {
            (PlatformHost, "GET", "/", 200),
            ("JOIN.EXAMPLE.TEST.:443", "GET", "/", 200),
            (PlatformHost, "HEAD", "/", 200),
            (PlatformHost, "GET", "/join.css", 200),
            (PlatformHost, "GET", "/join.js", 404),
            (PlatformHost, "GET", "/join-icon.svg", 200),
            (PlatformHost, "POST", "/join.js", 404),
            (PlatformHost, "GET", "/Identity/Account/Login", 404),
            (PlatformHost, "GET", PlatformApplicantSession.Path, 404),
            (PlatformHost, "POST", PlatformApplicantSession.Path, 404),
            (PlatformHost, "GET", "/health/ready", 404),
            (PlatformHost, "POST", "/", 404)
        })
        {
            var response = await shared.SendAsync(host, method, path, ProviderHost);
            Assert(response.StatusCode == expected && !response.Headers.ContainsKey("Set-Cookie"),
                $"Unexpected platform response for {method} {path} on {host}.");
        }
        Assert(shared.Directory.Lookups == 0 && shared.Probes.TenantScopes == 0
            && shared.Probes.AuthenticationCalls == 0 && shared.Probes.SessionCalls == 0
            && shared.Probes.DataServiceResolutions == 0,
            "A platform request entered the tenant pipeline.");

        var landing = await shared.SendAsync(PlatformHost, "GET", "/");
        landing.Body.Position = 0;
        using (var reader = new StreamReader(landing.Body))
        {
            var markup = await reader.ReadToEndAsync();
            Assert(landing.ContentType == "text/html; charset=utf-8" && landing.Headers.CacheControl == "no-store"
                && landing.Headers["Content-Security-Policy"].ToString().Contains("frame-ancestors 'none'", StringComparison.Ordinal)
                && markup.Contains("<h1>Hosting pilot</h1>", StringComparison.Ordinal)
                && markup.Contains("business system", StringComparison.Ordinal)
                && markup.Contains("Signup is not open", StringComparison.Ordinal)
                && !markup.Contains("<script", StringComparison.OrdinalIgnoreCase),
                "The exact signup host did not return the script-free pilot landing page and its response controls.");
        }
        var landingHead = await shared.SendAsync(PlatformHost, "HEAD", "/");
        Assert(landingHead.ContentType == "text/html; charset=utf-8" && landingHead.Body.Length == 0,
            "HEAD returned landing-page bytes or omitted its content type.");
        foreach (var host in new[]
        {
            "unknown.example.test", "default.azurewebsites.net", "other.join.example.test",
            "join.example.test.other.test", "join.example.test:bad", "join.example.test:65536",
            "join.example.test.."
        })
        {
            var response = await shared.SendAsync(host, "GET", "/", PlatformHost, "malformed:header");
            Assert(response.StatusCode == 404, $"Unexpected application response for {host}.");
        }
        var lookupsBeforeLiveness = shared.Directory.Lookups;
        Assert((await shared.SendAsync("default.azurewebsites.net", "GET", "/health/live")).StatusCode == 200
            && shared.Directory.Lookups == lookupsBeforeLiveness,
            "Liveness stopped working independently of tenant resolution.");

        foreach (var (host, tenantId) in new[] { (ProviderHost, ProviderId), (CustomerHost, CustomerId) })
        {
            var response = await shared.SendAsync(host, "GET", "/health/ready", PlatformHost);
            Assert(response.StatusCode == 200 && shared.Probes.ReadyTenant == tenantId,
                $"Readiness did not use the tenant bound to {host}.");
        }
        Assert(shared.Probes.SessionCalls == 2 && shared.Probes.AuthenticationCalls == 2,
            "The existing tenant authentication or session pipeline was bypassed.");
        Assert((await shared.SendAsync(CustomerHost, "GET", "/join.css", PlatformHost)).StatusCode == 404,
            "Signup assets were exposed through the customer tenant pipeline.");
        var registration = await shared.SendAsync("business11.tradecontrol.co.uk", "GET", "/");
        Assert(registration.StatusCode == 302 && registration.Headers.Location == "/Identity/Account/Register",
            "The existing bounded registration host did not reach its registration flow.");

        using var disabled = new Pipeline(null);
        Assert((await disabled.SendAsync(PlatformHost, "GET", "/")).StatusCode == 404,
            "The platform route was exposed without explicit configuration.");
        using var standalone = new Pipeline(null, sharedHost: false);
        Assert((await standalone.SendAsync(StandaloneHost, "GET", "/health/ready")).StatusCode == 200
            && standalone.Probes.ReadyTenant == ProviderId,
            "Standalone mode no longer reaches its existing tenant.");
        Assert((await standalone.SendAsync(StandaloneHost, "GET", "/hosting/tenant-management")).StatusCode == 404,
            "The hosting invitation dashboard was exposed in standalone mode.");

        foreach (var (configuredHost, sharedHost) in new[]
        {
            ("", true), ("*.example.test", true), ("join.example.test:443", true), ("join..example.test", true),
            ("default.azurewebsites.net", true), ("PROVIDER.EXAMPLE.TEST.", true),
            ("business11.tradecontrol.co.uk", true), (PlatformHost, false)
        })
        {
            var rejected = false;
            try
            {
                using var invalid = new Pipeline(configuredHost, sharedHost);
            }
            catch (InvalidOperationException ex) when (ex.Message.Contains("PlatformSignupHost", StringComparison.Ordinal))
            {
                rejected = true;
            }
            Assert(rejected, $"Startup accepted invalid or conflicting platform host {configuredHost}.");
        }

        var invitations = new FakeInvitationStore();
        using var applicantPipeline = new Pipeline(PlatformHost, invitations: invitations);
        var validInvitation = applicantPipeline.CreateInvitation();
        var missing = await applicantPipeline.SendApplicantAsync("POST");
        var tampered = await applicantPipeline.SendApplicantAsync("POST", $"x{validInvitation}");
        var expired = await applicantPipeline.SendApplicantAsync("POST",
            applicantPipeline.CreateInvitation(TimeSpan.FromSeconds(-1)));
        var unknown = await applicantPipeline.SendApplicantAsync("POST",
            applicantPipeline.CreateInvitation(save: false));
        var otherHost = await applicantPipeline.SendApplicantAsync("POST", validInvitation, host: "unknown.example.test");
        Assert(missing.StatusCode == 401 && tampered.StatusCode == 401 && expired.StatusCode == 401
            && unknown.StatusCode == 401 && otherHost.StatusCode == 404 && invitations.Claims == 0,
            "An invalid invitation or request host claimed an invitation.");
        var tenantScopes = applicantPipeline.Probes.TenantScopes;
        var tenantLookups = applicantPipeline.Directory.Lookups;

        var results = await Task.WhenAll(applicantPipeline.SendApplicantAsync("POST", validInvitation),
            applicantPipeline.SendApplicantAsync("POST", validInvitation));
        Assert(results.Count(response => response.StatusCode == 204) == 1
            && results.Count(response => response.StatusCode == 401) == 1
            && invitations.Claims == 1,
            "Concurrent requests redeemed an invitation more than once.");
        var cookie = SetCookieHeaderValue.Parse(results.Single(response => response.StatusCode == 204)
            .Headers.SetCookie.ToString());
        Assert(cookie.Name == PlatformApplicantSession.CookieName && cookie.Path == "/"
            && !cookie.Domain.HasValue && cookie.HttpOnly && cookie.Secure
            && cookie.SameSite == Microsoft.Net.Http.Headers.SameSiteMode.Strict,
            "Applicant sign-in did not set a secure host-only cookie.");

        var applicantCookie = cookie.Value.ToString();
        var active = await applicantPipeline.SendApplicantAsync("GET", cookie: applicantCookie);
        Assert(active.StatusCode == 204 && active.Headers.CacheControl == "no-store"
            && applicantPipeline.Probes.TenantScopes == tenantScopes
            && applicantPipeline.Directory.Lookups == tenantLookups
            && applicantPipeline.Probes.DataServiceResolutions == 0,
            "The active applicant session reached tenant services or failed to authenticate.");
        var tenantCookie = applicantPipeline.CreateTenantCookie();
        var crossHostApplicant = await applicantPipeline.SendApplicantAsync("GET", cookie: tenantCookie);
        Assert(crossHostApplicant.StatusCode == 401, "The applicant scheme accepted a renamed tenant cookie.");
        _ = await applicantPipeline.SendTenantCookieAsync(tenantCookie);
        Assert(applicantPipeline.Probes.AuthenticatedTenantRequest,
            "The test tenant cookie could not authenticate through its own scheme.");
        _ = await applicantPipeline.SendTenantCookieAsync(applicantCookie);
        Assert(!applicantPipeline.Probes.AuthenticatedTenantRequest,
            "The tenant scheme accepted a renamed applicant cookie.");

        invitations.ApplicantActive = false;
        Assert((await applicantPipeline.SendApplicantAsync("GET", cookie: applicantCookie)).StatusCode == 401,
            "An inactive applicant retained an authenticated session.");

        var verificationToken = new string('a', 43);
        var verificationInvitations = new FakeInvitationStore();
        var verificationInvitation = Guid.NewGuid();
        verificationInvitations.Add(verificationInvitation);
        var verificationApplicant = (await verificationInvitations.RedeemAsync(verificationInvitation, default))!.Value;
        var verification = new FakeEmailVerification(ApplicantEmailVerification.Digest(verificationToken),
            (verificationApplicant, verificationInvitation));
        using var verificationPipeline = new Pipeline(PlatformHost, invitations: verificationInvitations, verification: verification);
        var verificationPage = await verificationPipeline.SendEmailVerificationAsync(PlatformHost, verificationToken);
        var verificationMarkup = await ReadMarkupAsync(verificationPage);
        Assert(verificationPage.StatusCode == 200 && verificationPage.Headers.CacheControl == "no-store"
            && verificationPage.Headers["Referrer-Policy"] == "no-referrer"
            && verificationMarkup.Contains("Confirm email address", StringComparison.Ordinal) && verification.Calls == 0,
            "A link preview recorded applicant verification or exposed a cacheable verification page.");
        Assert((await verificationPipeline.SendEmailVerificationAsync(CustomerHost, verificationToken)).StatusCode == 404
            && (await verificationPipeline.SendEmailVerificationAsync(PlatformHost, verificationToken, form: $"token={verificationToken}")).StatusCode == 400
            && verification.Calls == 0,
            "A wrong-host request or POST without anti-forgery could confirm the email.");
        var verificationCookie = SetCookieHeaderValue.Parse(verificationPage.Headers.SetCookie.ToString());
        var verificationFormToken = Regex.Match(verificationMarkup, "name=\"__RequestVerificationToken\" value=\"([^\"]+)\"").Groups[1].Value;
        var confirmation = await verificationPipeline.SendEmailVerificationAsync(PlatformHost, verificationToken,
            $"{verificationCookie.Name}={verificationCookie.Value}",
            $"__RequestVerificationToken={Uri.EscapeDataString(verificationFormToken)}&token={verificationToken}");
        Assert(confirmation.StatusCode == 200 && (await ReadMarkupAsync(confirmation)).Contains("Email verified", StringComparison.Ordinal)
            && verification.Calls == 1 && verificationPipeline.Probes.DataServiceResolutions == 0,
            "The confirmation did not use the applicant-only store after a valid form submission.");
        var confirmedCookie = SetCookieHeaderValue.Parse(confirmation.Headers.SetCookie.ToString());
        Assert(confirmedCookie.Name == PlatformApplicantSession.CookieName && confirmedCookie.Secure && confirmedCookie.HttpOnly
            && (await verificationPipeline.SendApplicantAsync("GET", cookie: confirmedCookie.Value.ToString())).StatusCode == 204,
            "A browser that opened only the verification link could not resume the redeemed application.");

        var operatorId = Guid.NewGuid();
        using var operatorPipeline = new Pipeline(PlatformHost, invitationOperator: operatorId);
        var approved = operatorPipeline.CreateTenantCookie(operatorId: operatorId, administrator: true);
        var providerAdmin = operatorPipeline.CreateTenantCookie(operatorId: Guid.NewGuid(), administrator: true);
        var customer = operatorPipeline.CreateTenantCookie(operatorId: operatorId, tenantId: CustomerId, administrator: true);
        var namedNonAdmin = operatorPipeline.CreateTenantCookie(operatorId: operatorId);
        var ambiguous = operatorPipeline.CreateTenantCookie(operatorId: operatorId, administrator: true, duplicateOperator: true);
        var access = await operatorPipeline.SendOperatorProbeAsync(ProviderHost, approved);
        Assert(access.StatusCode == 204 && access.Headers.CacheControl == "no-store",
            "A named operator with the provider identity could not access the invitation probe.");
        Assert((await operatorPipeline.SendOperatorProbeAsync(ProviderHost, null)).StatusCode == 401
            && (await operatorPipeline.SendOperatorProbeAsync(ProviderHost, applicantCookie)).StatusCode == 401,
            "The operator probe accepted an anonymous caller or an applicant cookie.");
        Assert((await operatorPipeline.SendOperatorProbeAsync(ProviderHost, providerAdmin)).StatusCode == 403,
            "An ordinary provider tenant administrator gained invitation access.");
        Assert((await operatorPipeline.SendOperatorProbeAsync(ProviderHost, namedNonAdmin)).StatusCode == 403,
            "An allowlisted provider user without the administrator role gained invitation access.");
        Assert((await operatorPipeline.SendOperatorProbeAsync(CustomerHost, customer)).StatusCode == 403
            && (await operatorPipeline.SendOperatorProbeAsync(CustomerHost, approved)).StatusCode == 403
            && (await operatorPipeline.SendOperatorProbeAsync(ProviderHost, customer)).StatusCode == 403,
            "A customer host or foreign tenant identity gained invitation access.");
        Assert((await operatorPipeline.SendOperatorProbeAsync(ProviderHost, ambiguous)).StatusCode == 403,
            "An ambiguous operator identity gained invitation access.");
        Assert((await operatorPipeline.SendOperatorProbeAsync(PlatformHost, approved)).StatusCode == 404
            && (await shared.SendOperatorProbeAsync(ProviderHost, shared.CreateTenantCookie())).StatusCode == 404,
            "The operator probe was exposed on the platform host or without operator configuration.");
        var invalidOperatorSetup = false;
        try
        {
            using var invalid = new Pipeline(null, invitationOperator: operatorId);
        }
        catch (InvalidOperationException ex) when (ex.Message.Contains("InvitationOperatorAccess", StringComparison.Ordinal))
        {
            invalidOperatorSetup = true;
        }
        Assert(invalidOperatorSetup, "Startup accepted invitation operator access without a platform hostname.");
        var mismatchedProvider = false;
        try
        {
            using var invalid = new Pipeline(PlatformHost, invitationOperator: operatorId, operatorHost: CustomerHost);
        }
        catch (InvalidOperationException ex) when (ex.Message.Contains("InvitationOperatorAccess provider hostname", StringComparison.Ordinal))
        {
            mismatchedProvider = true;
        }
        Assert(mismatchedProvider, "Startup accepted an operator host bound to a different tenant.");
        assertions += await VerifySignupOnlyHostAsync();
        assertions += await VerifyPublishedTermsAsync();
        return assertions;
    }

    private static async Task<int> VerifyPublishedTermsAsync()
    {
        const string fileName = "hosting-terms-test-v1.html";
        const string body = "<!doctype html><title>Sandbox hosting terms fixture</title>";
        var root = Directory.CreateTempSubdirectory("terms-publication-test-");
        try
        {
            var templates = Directory.CreateDirectory(Path.Combine(root.FullName, "content", "templates"));
            var termsFile = Path.Combine(templates.FullName, fileName);
            await File.WriteAllTextAsync(termsFile, body);
            await File.WriteAllTextAsync(Path.Combine(templates.FullName, "other.html"), body);
            var hash = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(termsFile)));
            using var files = new PhysicalFileProvider(root.FullName);
            using var pipeline = new Pipeline(PlatformHost, invitationOperator: Guid.NewGuid(),
                publishedTerms: (new HostingTermsPublication(fileName, hash), files));
            var route = HostingTermsPublication.Path + fileName;
            var published = await pipeline.SendAsync(ProviderHost, "GET", route);
            Verify(published.StatusCode == 200 && published.ContentType == "text/html; charset=utf-8"
                && published.Headers["Content-Security-Policy"].ToString().StartsWith("sandbox;", StringComparison.Ordinal)
                && await ReadMarkupAsync(published) == body,
                "The provider did not serve the approved terms as sandboxed HTML.");
            Verify((await pipeline.SendAsync(CustomerHost, "GET", route)).StatusCode == 404
                && (await pipeline.SendAsync(PlatformHost, "GET", route)).StatusCode == 404
                && (await pipeline.SendAsync(ProviderHost, "GET", HostingTermsPublication.Path + "other.html")).StatusCode == 404,
                "The terms route exposed another tenant or an unapproved file.");
            await File.WriteAllTextAsync(termsFile, body + "\nReplacement text");
            Verify((await pipeline.SendAsync(ProviderHost, "GET", route)).StatusCode == 404,
                "Replacing an uploaded file changed the published terms at the same version.");
            return 3;
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    private static async Task<int> VerifySignupOnlyHostAsync()
    {
        const string decoySetting = "TCWEB_UNPREFIXED_ISOLATION_PROBE";
        var previous = Environment.GetEnvironmentVariable(decoySetting);
        using var host = BuildHost();
        var services = host.Services;
        var configuration = services.GetRequiredService<IConfiguration>();
        Verify(configuration[decoySetting] is null
            && services.GetService<IAuthenticationSchemeProvider>() is null
            && services.GetService<IDataProtectionProvider>() is null
            && services.GetService<ITenantDirectory>() is null
            && services.GetService<ITenantContext>() is null
            && services.GetService<NodeContext>() is null
            && services.GetService<IDbContextFactory<NodeContext>>() is null
            && services.GetService<IInvitationOperatorStore>() is null
            && services.GetService<IProviderAgreementReader>() is null
            && !services.GetServices<IHostedService>().Any(worker => worker.GetType().Assembly == typeof(Startup).Assembly),
            "Signup-only hosting loaded a tenant service, operator service, application worker or general configuration.");

        var app = new ApplicationBuilder(services);
        new SignupOnlyStartup(configuration).Configure(app, services.GetRequiredService<IWebHostEnvironment>());
        var pipeline = app.Build();
        foreach (var (hostname, path, expected) in new[]
        {
            (PlatformHost, "/", 200),
            (PlatformHost, PlatformApplicantSession.Path, 404),
            (PlatformHost, InvitationOperatorAccess.Path, 404),
            (ProviderHost, "/", 404),
            (CustomerHost, "/Identity/Account/Login", 404),
            ("default.azurewebsites.net", "/health/live", 200)
        })
        {
            using var scope = services.CreateScope();
            var context = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
            context.Request.Scheme = "https";
            context.Request.Host = new HostString(hostname);
            context.Request.Method = "GET";
            context.Request.Path = path;
            await pipeline(context);
            Verify(context.Response.StatusCode == expected, $"Signup-only routing failed for {hostname}{path}.");
        }

        var invitation = Guid.NewGuid();
        var fake = new FakeInvitationStore();
        fake.Add(invitation);
        using var applicantHost = TradeControl.Web.Program.CreateSignupHostBuilder(
                [$"--Tenancy:PlatformSignupHost={PlatformHost}"])
            .ConfigureServices(collection =>
            {
                PlatformApplicantSession.AddAuthentication(collection);
                collection.AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider());
                collection.AddSingleton<IApplicantInvitationStore>(fake);
            })
            .Build();
        var applicantServices = applicantHost.Services;
        var schemes = await applicantServices.GetRequiredService<IAuthenticationSchemeProvider>().GetAllSchemesAsync();
        Verify(schemes.Select(scheme => scheme.Name).SequenceEqual([PlatformApplicantSession.Scheme]),
            "The isolated applicant store enabled another authentication scheme.");
        var applicantApp = new ApplicationBuilder(applicantServices);
        new SignupOnlyStartup(applicantServices.GetRequiredService<IConfiguration>())
            .Configure(applicantApp, applicantServices.GetRequiredService<IWebHostEnvironment>());
        var applicantPipeline = applicantApp.Build();
        using (var scope = applicantServices.CreateScope())
        {
            var context = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
            var ticket = PlatformApplicantSession.InvitationProtector(scope.ServiceProvider, PlatformHost)
                .Protect(invitation.ToString("D"), TimeSpan.FromMinutes(1));
            context.Request.Scheme = "https";
            context.Request.Host = new HostString(PlatformHost);
            context.Request.Method = "POST";
            context.Request.Path = PlatformApplicantSession.Path;
            context.Request.Headers.Authorization = $"Bearer {ticket}";
            await applicantPipeline(context);
            Verify(context.Response.StatusCode == 204 && fake.Claims == 1
                && context.Response.Headers.SetCookie.ToString().StartsWith(
                    PlatformApplicantSession.CookieName + "=", StringComparison.Ordinal),
                "The isolated process could not redeem a synthetic invitation with only applicant services.");
        }

        const string cloudSql =
            "--ConnectionStrings:CommercialControlPlane=Server=sql.example.test;Database=synthetic;Authentication=Active Directory Managed Identity";
        VerifyStartupRejects("dedicated SQL managed identity",
            "--ConnectionStrings:CommercialControlPlane=Server=localhost;Database=synthetic;Integrated Security=true");
        VerifyStartupRejects("dedicated SQL managed identity", cloudSql + ";User ID=synthetic-identity");
        VerifyStartupRejects("SignupSessionKeys", cloudSql);
        VerifyStartupRejects("distinct stores and wrapping keys", cloudSql,
            "--SignupSessionKeys:BlobUri=https://storage.example.test/keys/shared.xml",
            "--SignupSessionKeys:KeyIdentifier=https://vault.example.test/keys/shared",
            "--SignupInvitationKeys:BlobUri=https://storage.example.test/keys/shared.xml",
            "--SignupInvitationKeys:KeyIdentifier=https://vault.example.test/keys/shared");

        var providerConfiguration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Tenancy:PlatformSignupHost"] = PlatformHost,
            ["Tenancy:SharedHostEnabled"] = "true",
            ["CommercialControlPlane:EnvironmentName"] = "integration",
            ["CommercialControlPlane:DatabaseInstanceId"] = Guid.NewGuid().ToString("D"),
            ["ConnectionStrings:CommercialInvitationOperator"] =
                "Server=sql.example.test;Database=synthetic;Authentication=Active Directory Managed Identity",
            ["InvitationOperatorAccess:ProviderHost"] = ProviderHost,
            ["InvitationOperatorAccess:ProviderTenantReference"] = ProviderId.ToString("D"),
            ["InvitationOperatorAccess:OperatorReferences:0"] = Guid.NewGuid().ToString("D"),
            ["SignupInvitationKeys:BlobUri"] = "https://storage.example.test/keys/invitations.xml",
            ["SignupInvitationKeys:KeyIdentifier"] = "https://vault.example.test/keys/invitations"
        }).Build();
        var providerServices = new ServiceCollection();
        InvitationOperatorAccess.Add(providerServices, providerConfiguration);
        InvitationOperatorCommands.AddStore(providerServices, providerConfiguration);
        Verify(providerServices.Any(service => service.ServiceType == typeof(IInvitationOperatorStore))
            && providerServices.All(service => service.ServiceType != typeof(IApplicantInvitationStore)),
            "Provider operator access required the applicant store on the shared web app.");
        return 14;

        IHost BuildHost()
        {
            Environment.SetEnvironmentVariable(decoySetting, "tenant-settings-must-not-load");
            try
            {
                return TradeControl.Web.Program.CreateSignupHostBuilder([$"--Tenancy:PlatformSignupHost={PlatformHost}"]).Build();
            }
            finally
            {
                Environment.SetEnvironmentVariable(decoySetting, previous);
            }
        }

        static void VerifyStartupRejects(string reason, params string[] options)
        {
            try
            {
                using var invalid = TradeControl.Web.Program.CreateSignupHostBuilder(
                    [$"--Tenancy:PlatformSignupHost={PlatformHost}", .. options]).Build();
            }
            catch (InvalidOperationException error) when (error.Message.Contains(reason, StringComparison.Ordinal))
            {
                return;
            }
            throw new InvalidOperationException($"Signup-only hosting accepted invalid configuration for {reason}.");
        }
    }

    public static async Task<ApplicantRestartTicket> RedeemForRestartAsync(
        IApplicantInvitationStore store, IDataProtectionProvider keys, Guid invitation)
    {
        using var first = new Pipeline(PlatformHost, durableStore: store, protection: keys);
        var token = first.ProtectInvitation(invitation, TimeSpan.FromMinutes(5));
        var accepted = await first.SendApplicantAsync("POST", token);
        if (accepted.StatusCode != 204)
            throw new InvalidOperationException("TCWeb could not redeem the confirmed durable invitation.");
        var cookie = SetCookieHeaderValue.Parse(accepted.Headers.SetCookie.ToString()).Value.ToString();
        return new ApplicantRestartTicket(token, cookie);
    }

    public static async Task VerifyAfterRestartAsync(IApplicantInvitationStore store,
        IDataProtectionProvider keys, ApplicantRestartTicket ticket)
    {
        using var reopened = new Pipeline(PlatformHost, durableStore: store, protection: keys);
        if ((await reopened.SendApplicantAsync("GET", cookie: ticket.Cookie)).StatusCode != 204
            || (await reopened.SendApplicantAsync("POST", ticket.Token)).StatusCode != 401)
            throw new InvalidOperationException("Restarting TCWeb lost the session grant or allowed invitation replay.");
    }

    public static async Task<(Guid Operator, Guid Applicant, Guid Invitation)> VerifyOperatorWorkflowAsync(
        IApplicantInvitationStore runtime, IInvitationOperatorStore store)
    {
        var operatorId = Guid.NewGuid();
        using var pipeline = new Pipeline(PlatformHost, durableStore: runtime, invitationOperator: operatorId,
            operatorStore: store, providerAgreementFixture: true);
        var operatorCookie = $".TradeControl.Identity={pipeline.CreateTenantCookie(operatorId: operatorId, administrator: true)}";
        await VerifyCommissioningBookmarkAsync(pipeline, operatorCookie, operatorId);
        await VerifyOperatorInvitationPageAsync(pipeline, operatorCookie, operatorId);
        var form = await pipeline.SendOperatorCommandAsync("GET", "request-token", operatorCookie);
        Verify(form.StatusCode == 200, "The operator could not request an antiforgery token.");
        var antiforgery = await ReadJsonAsync<InvitationFormToken>(form);
        var antiforgeryCookie = SetCookieHeaderValue.Parse(form.Headers.SetCookie.ToString());
        var cookies = $"{operatorCookie}; {antiforgeryCookie.Name}={antiforgeryCookie.Value}";
        var request = new InvitationIssueRequest(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), 5, null, null);

        Verify((await pipeline.SendOperatorCommandAsync("POST", "issue", operatorCookie, request)).StatusCode == 400,
            "An operator command ran without antiforgery validation.");
        Verify((await pipeline.SendOperatorCommandAsync("POST", "issue", null, request, antiforgery)).StatusCode == 401,
            "An anonymous caller reached invitation issuance.");
        var forged = new
        {
            request.InvitationId, request.ApplicantId, request.ContactEvidenceReference, request.LifetimeMinutes,
            IssuedBy = Guid.NewGuid()
        };
        var issued = await pipeline.SendOperatorCommandAsync("POST", "issue", cookies, forged, antiforgery);
        Verify(issued.StatusCode == 200, "The authorised operator could not issue a durable invitation.");
        var first = await ReadJsonAsync<InvitationTokenResponse>(issued);
        var repeated = await pipeline.SendOperatorCommandAsync("POST", "issue", cookies, request, antiforgery);
        Verify(repeated.StatusCode == 200 && (await ReadJsonAsync<InvitationTokenResponse>(repeated)).ExpiresAtUtc == first.ExpiresAtUtc,
            "An issuance retry changed the original expiry.");
        Verify((await pipeline.SendApplicantAsync("POST", first.Token)).StatusCode == 401,
            "An unconfirmed invitation redeemed through TCWeb.");
        var emailVerified = new ApplicantAdvanceRequest(Guid.NewGuid(), request.ApplicantId, "EmailVerified",
            Guid.NewGuid(), null);
        Verify((await pipeline.AdvanceApplicantAsync(cookies, emailVerified, antiforgery)).StatusCode == 409,
            "An applicant advanced before redeeming an invitation.");

        var delivery = new InvitationDeliveryRequest(first.InvitationId, Guid.NewGuid());
        Verify((await pipeline.SendOperatorCommandAsync("POST", "delivery", cookies, delivery, antiforgery)).StatusCode == 204
            && (await pipeline.SendOperatorCommandAsync("POST", "delivery", cookies,
                delivery with { DeliveryEvidenceReference = Guid.NewGuid() }, antiforgery)).StatusCode == 409,
            "Delivery confirmation was not stable.");

        var applicantCookie = await VerifyInvitationFormAsync(pipeline, first.Token,
            () => pipeline.AdvanceApplicantAsync(cookies, emailVerified, antiforgery));
        Verify(await store.ReadApprovedSignupSelectionAsync(request.ApplicantId, CancellationToken.None) is null,
            "Commissioning received the applicant's declaration before approval.");
        Verify((await pipeline.SendOperatorCommandAsync("POST", "issue", cookies, request, antiforgery)).StatusCode == 409,
            "A consumed invitation yielded a new token.");

        var binding = new ProviderBindingRequest(Guid.NewGuid(), request.ApplicantId, "CLIENT01", "SERVICE01", Guid.NewGuid());
        var progressRequest = new CommissioningProgressRequest(binding.ApplicantId, binding.SubjectCode, binding.ProjectCode);
        Verify((await pipeline.BindProviderAsync(cookies, binding, antiforgery)).StatusCode == 409,
            "A provider agreement was bound before customer approval.");
        Verify((await pipeline.RefreshCommissioningAsync(cookies, progressRequest, antiforgery)).StatusCode == 409,
            "Commissioning progress was recorded before a provider binding existed.");
        var (otherApplicant, otherCookie) = await VerifyOnboardingAsync(pipeline, cookies, antiforgery, emailVerified, applicantCookie);
        Verify(await store.ReadApprovedSignupSelectionAsync(request.ApplicantId, CancellationToken.None)
            is { JurisdictionCode: "UK", BusinessType: ApplicantSignupSelection.SoleTrader, Postcode: "BS27 3AA",
                BusinessDetails: { } approvedDetails } && approvedDetails.Contains("Sam Example", StringComparison.Ordinal),
            "Commissioning did not receive the business details selected at signup.");

        Verify((await pipeline.BindProviderAsync(cookies, binding with { SubjectCode = "OTHER01" }, antiforgery)).StatusCode == 409,
            "A project was bound to a different provider Subject.");
        var bound = await pipeline.BindProviderAsync(cookies, binding, antiforgery);
        Verify(bound.StatusCode == 200, "The approved applicant could not bind the verified provider records.");
        var providerBinding = await ReadJsonAsync<ProviderBindingReceipt>(bound);
        var retry = await pipeline.BindProviderAsync(cookies, binding, antiforgery);
        Verify(retry.StatusCode == 200 && await ReadJsonAsync<ProviderBindingReceipt>(retry) == providerBinding
            && (await pipeline.BindProviderAsync(cookies,
                binding with { EvidenceReference = Guid.NewGuid() }, antiforgery)).StatusCode == 409,
            "A retry duplicated the binding or replaced the original evidence.");
        var reused = await pipeline.BindProviderAsync(cookies, binding with
        {
            ApplicantId = otherApplicant, OperationId = Guid.NewGuid(), EvidenceReference = Guid.NewGuid()
        }, antiforgery);
        Verify(reused.StatusCode == 200 && await ReadJsonAsync<ProviderBindingReceipt>(reused) == providerBinding,
            "The same provider Subject and Project received duplicate commercial references.");

        Verify((await pipeline.RefreshCommissioningAsync(cookies, progressRequest, null)).StatusCode == 400
            && (await pipeline.RefreshCommissioningAsync(cookies, progressRequest with { ProjectCode = "OTHER01" },
                antiforgery)).StatusCode == 409
            && (await pipeline.RefreshCommissioningAsync(cookies, progressRequest, antiforgery)).StatusCode == 204,
            "Provider progress did not enforce antiforgery and matching DB4 records.");
        var progress = await ReadJsonAsync<ApplicantOnboardingStatus>(await pipeline.ReadApplicantAsync(applicantCookie));
        var progressPage = await pipeline.SendJoinPageAsync($"{PlatformApplicantSession.CookieName}={applicantCookie}");
        var progressMarkup = await ReadMarkupAsync(progressPage);
        Verify(progress.CommissioningStage == "SettingUpDns" && progressPage.StatusCode == 200
            && progressMarkup.Contains("DNS setup in progress", StringComparison.Ordinal)
            && !progressMarkup.Contains(binding.ProjectCode, StringComparison.Ordinal),
            "The join page did not report DNS progress safely.");
        var otherProgress = await ReadJsonAsync<ApplicantOnboardingStatus>(
            await pipeline.ReadApplicantAsync(otherCookie, progressRequest.ApplicantId));
        Verify(otherProgress.CommissioningStage is null,
            "An applicant-selected reference disclosed another applicant's commissioning progress.");

        await store.RecordCommissioningProgressAsync(progressRequest, ProviderId,
            new((byte)ApplicantCommissioningStage.SecuringHostname, 2), operatorId, CancellationToken.None);
        Verify((await pipeline.RefreshCommissioningAsync(cookies, progressRequest, antiforgery)).StatusCode == 204
            && (await ReadJsonAsync<ApplicantOnboardingStatus>(await pipeline.ReadApplicantAsync(applicantCookie)))
                .CommissioningStage == "SecuringHostname",
            "A stale provider snapshot replaced newer commissioning progress.");

        var reissue = request with
        {
            InvitationId = Guid.NewGuid(), SupersedesInvitationId = request.InvitationId, ReissueReason = "Synthetic lost response"
        };
        var reissued = await pipeline.SendOperatorCommandAsync("POST", "issue", cookies, reissue, antiforgery);
        Verify(reissued.StatusCode == 200 && (await ReadJsonAsync<InvitationTokenResponse>(reissued)).ApplicantId == first.ApplicantId
            && (await pipeline.SendApplicantAsync("GET", cookie: applicantCookie)).StatusCode == 401,
            "Reissue did not invalidate the superseded session.");

        var replacement = await ReadJsonAsync<InvitationTokenResponse>(reissued);
        Verify((await pipeline.SendOperatorCommandAsync("POST", "delivery", cookies,
                new InvitationDeliveryRequest(replacement.InvitationId, Guid.NewGuid()), antiforgery)).StatusCode == 204,
            "The replacement invitation could not be confirmed.");
        Verify(await runtime.RedeemAsync(replacement.InvitationId, default,
            new("UK", ApplicantSignupSelection.Company, "BS27 3AA")) is null,
            "A replacement invitation could change the declared business type.");
        var replacementAdmitted = await pipeline.SendApplicantAsync("POST", replacement.Token);
        Verify(replacementAdmitted.StatusCode == 204, "The confirmed replacement could not be redeemed.");
        var replacementCookie = SetCookieHeaderValue.Parse(replacementAdmitted.Headers.SetCookie.ToString()).Value.ToString();
        var carried = await ReadJsonAsync<ApplicantOnboardingStatus>(await pipeline.ReadApplicantAsync(replacementCookie));
        Verify(carried.Stage == "CustomerApproved" && carried.CommissioningStage == "SecuringHostname",
            "Reissue lost the applicant's durable progress.");
        Verify((await store.ListInvitationsAsync(0, archived: false, CancellationToken.None))
            .Single(row => row.InvitationId == replacement.InvitationId).CanArchive == false,
            "An application already in commissioning was marked as eligible for archiving.");
        try
        {
            await store.ArchiveInvitationAsync(replacement.InvitationId, operatorId, CancellationToken.None);
            throw new InvalidOperationException("An application already in commissioning could be archived.");
        }
        catch (Microsoft.Data.SqlClient.SqlException error) when (error.Number == 51409)
        {
            // The store must reject the action even if the dashboard is stale.
        }
        await store.RecordCommissioningProgressAsync(progressRequest, ProviderId,
            new((byte)ApplicantCommissioningStage.Activated, 3), operatorId, CancellationToken.None);
        Verify(!(await store.ListInvitationsAsync(0, archived: false, CancellationToken.None))
            .Any(row => row.ApplicantId == request.ApplicantId), "An activated tenant remained in the invitation list.");
        Verify((await pipeline.SendOperatorCommandAsync("POST", "revoke", cookies,
                new ApplicantRevokeRequest(request.ApplicantId), antiforgery)).StatusCode == 204
            && (await pipeline.SendApplicantAsync("GET", cookie: replacementCookie)).StatusCode == 401
            && (await pipeline.ReadApplicantAsync(replacementCookie)).StatusCode == 401,
            "Revocation did not invalidate the replacement session.");

        return (operatorId, request.ApplicantId, first.InvitationId);
    }

    private static async Task VerifyOperatorInvitationPageAsync(Pipeline pipeline, string operatorCookie, Guid operatorId)
    {
        var page = await pipeline.SendOperatorPageAsync(ProviderHost, operatorCookie);
        var markup = await ReadMarkupAsync(page);
        string ReadValue(string name) => System.Net.WebUtility.HtmlDecode(Regex.Match(markup,
            $"name=\"{Regex.Escape(name)}\"\\s+value=\"([^\"]+)\"").Groups[1].Value);

        Verify(page.StatusCode == 200 && page.Headers.CacheControl.ToString().Contains("no-store", StringComparison.Ordinal)
            && markup.Contains("Issue invitation", StringComparison.Ordinal)
            && markup.Contains("href=\"/\">Back to Trade Control", StringComparison.Ordinal)
            && markup.Contains("name=\"recipientEmail\"", StringComparison.Ordinal)
            && !markup.Contains("<script", StringComparison.OrdinalIgnoreCase),
            "The operator could not open the script-free invitation page.");
        var namedNonAdmin = $".TradeControl.Identity={pipeline.CreateTenantCookie(operatorId: operatorId)}";
        Verify((await pipeline.SendOperatorPageAsync(ProviderHost, null)).StatusCode == 302
            && (await pipeline.SendOperatorPageAsync(ProviderHost, namedNonAdmin)).StatusCode == 403
            && (await pipeline.SendOperatorPageAsync(CustomerHost, operatorCookie)).StatusCode == 403
            && (await pipeline.SendOperatorPageAsync(PlatformHost, operatorCookie)).StatusCode == 404,
            "The operator invitation page did not preserve the provider administrator boundary.");
        var anonymousDashboard = await pipeline.SendTenantManagementAsync(ProviderHost, null);
        var nonAdminDashboard = await pipeline.SendTenantManagementAsync(ProviderHost, namedNonAdmin);
        var customerDashboard = await pipeline.SendTenantManagementAsync(CustomerHost, operatorCookie);
        Verify(anonymousDashboard.StatusCode == 302 && nonAdminDashboard.StatusCode == 403 && customerDashboard.StatusCode == 403,
            $"The dashboard did not preserve the provider administrator boundary ({anonymousDashboard.StatusCode}, "
            + $"{nonAdminDashboard.StatusCode}, {customerDashboard.StatusCode}).");

        var cookie = SetCookieHeaderValue.Parse(page.Headers.SetCookie.ToString());
        var cookies = $"{operatorCookie}; {cookie.Name}={cookie.Value}";
        var token = Uri.EscapeDataString(ReadValue("__RequestVerificationToken"));
        var invitationId = ReadValue("invitationId");
        var deliveryReference = ReadValue("deliveryEvidenceReference");
        var fields = $"invitationId={invitationId}&applicantId={ReadValue("applicantId")}"
            + $"&contactEvidenceReference={ReadValue("contactEvidenceReference")}&lifetimeMinutes=5"
            + $"&deliveryEvidenceReference={deliveryReference}";
        Verify((await pipeline.SendOperatorPageAsync(ProviderHost, cookies, fields)).StatusCode == 400,
            "The operator could issue an invitation without submitting the form token.");
        Verify((await pipeline.SendOperatorPageAsync(ProviderHost, namedNonAdmin, fields)).StatusCode == 403,
            "A named user without the administrator role reached the invitation form handler.");

        var issued = await pipeline.SendOperatorPageAsync(ProviderHost, cookies,
            $"__RequestVerificationToken={token}&{fields}&deliveryMethod=manual");
        var issuedMarkup = await ReadMarkupAsync(issued);
        var code = System.Net.WebUtility.HtmlDecode(Regex.Match(issuedMarkup,
            "id=\"issued-code\"[^>]*>([^<]+)</textarea>").Groups[1].Value).Trim();
        Verify(issued.StatusCode == 200 && code.Length > 0
            && (await pipeline.SendApplicantAsync("POST", code)).StatusCode == 401,
            "The operator form did not return a code that waits for delivery confirmation.");
        var confirmation = $"__RequestVerificationToken={token}&invitationId={invitationId}"
            + $"&deliveryEvidenceReference={deliveryReference}";
        var delivered = await pipeline.SendOperatorPageAsync(ProviderHost, cookies, confirmation, confirmDelivery: true);
        Verify(delivered.StatusCode == 200 && (await ReadMarkupAsync(delivered)).Contains("Delivery recorded.", StringComparison.Ordinal)
            && (await pipeline.SendApplicantAsync("POST", code)).StatusCode == 204,
            "The confirmation form did not enable redemption of the invitation.");
        var recordedOnDashboard = await pipeline.SendTenantManagementAsync(ProviderHost, cookies, confirmation,
            "?handler=RecordDelivery&pageNumber=2");
        var rejectedVerification = await pipeline.SendTenantManagementAsync(ProviderHost, cookies,
            $"__RequestVerificationToken={token}", "?handler=SendVerification&pageNumber=2");
        foreach (var response in new[] { recordedOnDashboard, rejectedVerification })
        {
            Verify(response.StatusCode == 303 && response.Headers.Location == "/hosting/tenant-management?pageNumber=2",
                "A dashboard action did not redirect to a read-only queue URL, so refreshing could repeat the POST.");
        }

        var emailFields = $"__RequestVerificationToken={token}&invitationId={Guid.NewGuid()}&applicantId={Guid.NewGuid()}"
            + $"&contactEvidenceReference={Guid.NewGuid()}&lifetimeMinutes=5&deliveryEvidenceReference={Guid.NewGuid()}&deliveryMethod=email";
        Verify((await pipeline.SendOperatorPageAsync(ProviderHost, cookies, emailFields + "&recipientEmail=invalid")).StatusCode == 400
            && pipeline.InvitationEmail.Sends == 0, "The invitation form accepted an invalid recipient.");
        emailFields += "&recipientEmail=trader%40example.test";
        var emailed = await pipeline.SendOperatorPageAsync(ProviderHost, cookies, emailFields);
        var replay = await pipeline.SendOperatorPageAsync(ProviderHost, cookies, emailFields);
        Verify(emailed.StatusCode == 200 && replay.StatusCode == 200 && pipeline.InvitationEmail.Sends == 1
            && pipeline.InvitationEmail.Recipient == "trader@example.test"
            && (await pipeline.SendApplicantAsync("POST", pipeline.InvitationEmail.Token)).StatusCode == 204,
            "The emailed invitation was not activated on send, or a repeated form submission sent it twice.");
    }

    private static async Task<string> VerifyInvitationFormAsync(Pipeline pipeline, string invitation,
        Func<Task<HttpResponse>> advanceApplicant)
    {
        var page = await pipeline.SendJoinPageAsync();
        var markup = await ReadMarkupAsync(page);
        var token = Regex.Match(markup, "type=\"hidden\"\\s+name=\"([^\"]+)\"\\s+value=\"([^\"]+)\"");
        Verify(page.StatusCode == 200 && token.Success && !markup.Contains("<script", StringComparison.OrdinalIgnoreCase),
            "The Razor invitation form did not provide an antiforgery token or loaded a script.");
        var formCookie = SetCookieHeaderValue.Parse(page.Headers.SetCookie.ToString());
        var cookies = $"{formCookie.Name}={formCookie.Value}";
        var formToken = $"{Uri.EscapeDataString(System.Net.WebUtility.HtmlDecode(token.Groups[1].Value))}"
            + $"={Uri.EscapeDataString(System.Net.WebUtility.HtmlDecode(token.Groups[2].Value))}";
        Verify(!markup.Contains("name=\"postcode\"", StringComparison.Ordinal)
            && !markup.Contains("name=\"businessName\"", StringComparison.Ordinal),
            "Signup exposed business fields before verifying the invitation.");
        Verify((await pipeline.SubmitApplicationAsync(cookies, formToken)).StatusCode == 401,
            "The business form accepted a submission without a redeemed invitation.");
        var formPrefix = formToken + "&invitation=";
        var invalid = await pipeline.SendJoinPageAsync(cookies, formPrefix + "invalid-fixture");
        Verify(invalid.StatusCode == 401 && (await ReadMarkupAsync(invalid)).Contains("ask for a replacement", StringComparison.Ordinal),
            "The Razor page did not render invalid-invitation feedback.");
        var unprotected = await pipeline.SendJoinPageAsync(cookies, "invitation=" + Uri.EscapeDataString(invitation));
        Verify(unprotected.StatusCode == 400, "An invitation form could redeem without antiforgery validation.");
        var accepted = await pipeline.SendJoinPageAsync(cookies, formPrefix + Uri.EscapeDataString(invitation));
        Verify(accepted.StatusCode == 303 && accepted.Headers.Location == "/",
            "The invitation form did not redirect to the applicant view after redemption.");
        var applicant = SetCookieHeaderValue.Parse(accepted.Headers.SetCookie.ToString()).Value.ToString();
        Verify((await advanceApplicant()).StatusCode == 409,
            "A browser applicant advanced after redeeming an invitation but before submitting business details.");
        var applicantCookies = $"{cookies}; {PlatformApplicantSession.CookieName}={applicant}";
        var details = await pipeline.SendJoinPageAsync(applicantCookies);
        var detailMarkup = await ReadMarkupAsync(details);
        var detailToken = Regex.Match(detailMarkup, "type=\"hidden\"\\s+name=\"([^\"]+)\"\\s+value=\"([^\"]+)\"");
        Verify(details.StatusCode == 200 && detailToken.Success
            && detailMarkup.Contains("id=\"business-form\"", StringComparison.Ordinal)
            && detailMarkup.Contains("Registered company", StringComparison.Ordinal)
            && detailMarkup.Contains("Work email", StringComparison.Ordinal)
            && !detailMarkup.Contains("id=\"invite-form\"", StringComparison.Ordinal),
            "The redeemed invitation did not open the business and contact form.");
        Verify(detailMarkup.Contains("name=\"jurisdictionCode\" value=\"UK\"", StringComparison.Ordinal)
            && !detailMarkup.Contains("<select id=\"jurisdiction\"", StringComparison.Ordinal),
            "Signup did not default to the only enabled operating jurisdiction.");
        Verify(detailMarkup.Contains("https://example.test/hosting-terms/v1", StringComparison.Ordinal)
            && detailMarkup.Contains("id=\"accept-terms\"", StringComparison.Ordinal),
            "The business details form did not display the versioned terms and acceptance control.");
        var detailPrefix = $"{Uri.EscapeDataString(System.Net.WebUtility.HtmlDecode(detailToken.Groups[1].Value))}"
            + $"={Uri.EscapeDataString(System.Net.WebUtility.HtmlDecode(detailToken.Groups[2].Value))}";
        var fields = "&jurisdictionCode=UK&businessType=SoleTrader&postcode=bs273aa"
            + "&businessName=Pilot%20Business&businessAddress=10%20Test%20Road%0ACheddar"
            + "&contactName=Sam%20Example&phoneNumber=01234567890&emailAddress=sam%40example.test"
            + "&jobTitle=Director&companyNumber=12345678&webSite=https%3A%2F%2Fexample.test";
        Verify((await pipeline.SubmitApplicationAsync(applicantCookies, detailPrefix + "&jurisdictionCode=UK")).StatusCode == 400,
            "The business form accepted incomplete details.");
        Verify((await pipeline.SubmitApplicationAsync(applicantCookies, fields)).StatusCode == 400,
            "The business form accepted a submission without antiforgery protection.");
        Verify((await pipeline.SubmitApplicationAsync(applicantCookies, detailPrefix + fields
                + $"&termsVersionReference={TestTerms.VersionReference:D}")).StatusCode == 400
            && (await pipeline.SubmitApplicationAsync(applicantCookies, detailPrefix + fields
                + $"&termsVersionReference={Guid.NewGuid():D}&acceptTerms=yes")).StatusCode == 400,
            "The business form accepted missing consent or a stale terms version.");
        var submitted = await pipeline.SubmitApplicationAsync(applicantCookies, detailPrefix + fields
            + $"&termsVersionReference={TestTerms.VersionReference:D}&acceptTerms=yes");
        Verify(submitted.StatusCode == 303 && submitted.Headers.Location == "/",
            "The verified applicant could not submit the business details.");
        var progress = await pipeline.SendJoinPageAsync(applicantCookies);
        var progressMarkup = await ReadMarkupAsync(progress);
        Verify(progress.StatusCode == 200 && progressMarkup.Contains("Application received", StringComparison.Ordinal)
            && !progressMarkup.Contains("id=\"invite-form\"", StringComparison.Ordinal)
            && !progressMarkup.Contains("<script", StringComparison.OrdinalIgnoreCase),
            "The redirected Razor page did not render the applicant's progress without JavaScript.");
        return applicant;
    }

    private static async Task VerifyCommissioningBookmarkAsync(Pipeline pipeline, string operatorCookie, Guid operatorId)
    {
        const string query = "?projectCode=SERVICE01";
        var signedOut = await pipeline.OpenCommissioningAsync(ProviderHost, query);
        Verify(signedOut.StatusCode == 302 && Uri.UnescapeDataString(signedOut.Headers.Location.ToString())
                == "/Identity/Account/Login?returnUrl=/hosting/commissioning?projectCode=SERVICE01",
            "The provider bookmark did not survive the operator sign-in redirect.");

        var otherOperator = $".TradeControl.Identity={pipeline.CreateTenantCookie(operatorId: Guid.NewGuid(), administrator: true)}";
        var customerCookie = $".TradeControl.Identity={pipeline.CreateTenantCookie(operatorId: operatorId, tenantId: CustomerId, administrator: true)}";
        Verify((await pipeline.OpenCommissioningAsync(ProviderHost, query, otherOperator)).StatusCode == 403
            && (await pipeline.OpenCommissioningAsync(CustomerHost, query, customerCookie)).StatusCode == 403
            && (await pipeline.OpenCommissioningAsync(PlatformHost, query, operatorCookie)).StatusCode == 404,
            "A tenant or an unapproved operator could open the provider Project.");

        var opened = await pipeline.OpenCommissioningAsync(ProviderHost, query, operatorCookie);
        var markup = await ReadMarkupAsync(opened);
        Verify(opened.StatusCode == 200 && opened.Headers.CacheControl == "no-store"
            && markup.Contains("Project SERVICE01", StringComparison.Ordinal)
            && markup.Contains("Record customer Subject and Project", StringComparison.Ordinal)
            && markup.Contains("Complete", StringComparison.Ordinal)
            && markup.Contains("Confirm &lt;payment&gt; arrangements", StringComparison.Ordinal)
            && markup.Contains("Pending", StringComparison.Ordinal),
            "The bookmarked Project did not show its saved, HTML-escaped operation states.");
        Verify((await pipeline.OpenCommissioningAsync(ProviderHost, query + "&projectCode=OTHER", operatorCookie))
                .StatusCode == 400
            && (await pipeline.OpenCommissioningAsync(ProviderHost, "?projectCode=OTHER", operatorCookie))
                .StatusCode == 404,
            "An ambiguous or unavailable Project bookmark did not fail closed.");
    }

    private static async Task<string> ReadMarkupAsync(HttpResponse response)
    {
        response.Body.Position = 0;
        using var reader = new StreamReader(response.Body);
        return await reader.ReadToEndAsync();
    }

    private static async Task<(Guid Applicant, string Cookie)> VerifyOnboardingAsync(Pipeline pipeline, string cookies, InvitationFormToken antiforgery,
        ApplicantAdvanceRequest emailVerified, string applicantCookie)
    {
        var applied = await ReadJsonAsync<ApplicantOnboardingStatus>(await pipeline.ReadApplicantAsync(applicantCookie));
        Verify(applied.Stage == "Applied" && applied.TermsVersionReference is null
            && (await pipeline.ReadApplicantAsync(null)).StatusCode == 401,
            "Applicant progress was exposed anonymously or started in the wrong state.");

        var termsVersion = TestTerms.VersionReference;
        ApplicantAdvanceRequest Decision(string stage, Guid? terms = null) =>
            new(Guid.NewGuid(), emailVerified.ApplicantId, stage, Guid.NewGuid(), terms);
        var reviewed = Decision("BusinessReviewed", termsVersion);
        var termsAccepted = Decision("TermsAccepted", termsVersion);
        var approved = Decision("CustomerApproved");
        Verify((await pipeline.AdvanceApplicantAsync(cookies, reviewed, antiforgery)).StatusCode == 409
            && (await pipeline.AdvanceApplicantAsync(cookies, emailVerified, null)).StatusCode == 400,
            "The review skipped email verification or accepted an unprotected write.");
        var emailRetries = await Task.WhenAll(pipeline.AdvanceApplicantAsync(cookies, emailVerified, antiforgery),
            pipeline.AdvanceApplicantAsync(cookies, emailVerified, antiforgery));
        Verify(emailRetries.All(result => result.StatusCode == 204)
            && (await pipeline.AdvanceApplicantAsync(cookies,
                emailVerified with { EvidenceReference = Guid.NewGuid() }, antiforgery)).StatusCode == 409
            && (await pipeline.AdvanceApplicantAsync(cookies,
                reviewed with { TermsVersionReference = Guid.NewGuid() }, antiforgery)).StatusCode == 409
            && (await pipeline.AdvanceApplicantAsync(cookies, reviewed, antiforgery)).StatusCode == 204,
            "A repeated or conflicting decision did not preserve the original evidence.");
        var reviewedStatus = await ReadJsonAsync<ApplicantOnboardingStatus>(await pipeline.ReadApplicantAsync(applicantCookie));
        Verify(reviewedStatus.Stage == "TermsAccepted" && reviewedStatus.TermsVersionReference == termsVersion
            && (await pipeline.AdvanceApplicantAsync(cookies, reviewed, antiforgery)).StatusCode == 204
            && (await pipeline.AdvanceApplicantAsync(cookies, termsAccepted, antiforgery)).StatusCode == 409
            && (await pipeline.AdvanceApplicantAsync(cookies, approved, antiforgery)).StatusCode == 204,
            "Review did not carry forward the recorded acceptance or allowed the operator to replace it.");

        var status = await ReadJsonAsync<ApplicantOnboardingStatus>(await pipeline.ReadApplicantAsync(applicantCookie));
        Verify(status.Stage == "CustomerApproved" && status.TermsVersionReference == termsVersion,
            "The applicant did not receive the approved stage and terms version.");

        var other = new InvitationIssueRequest(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), 5, null, null);
        var issued = await pipeline.SendOperatorCommandAsync("POST", "issue", cookies, other, antiforgery);
        Verify(issued.StatusCode == 200, "The second synthetic applicant could not be invited.");
        var otherToken = await ReadJsonAsync<InvitationTokenResponse>(issued);
        Verify((await pipeline.SendOperatorCommandAsync("POST", "delivery", cookies,
                new InvitationDeliveryRequest(other.InvitationId, Guid.NewGuid()), antiforgery)).StatusCode == 204,
            "The other synthetic invitation could not be confirmed.");
        var otherAdmitted = await pipeline.SendApplicantAsync("POST", otherToken.Token);
        Verify(otherAdmitted.StatusCode == 204, "The second applicant could not redeem their invitation.");
        var otherCookie = SetCookieHeaderValue.Parse(otherAdmitted.Headers.SetCookie.ToString()).Value.ToString();
        var otherStatus = await ReadJsonAsync<ApplicantOnboardingStatus>(
            await pipeline.ReadApplicantAsync(otherCookie, emailVerified.ApplicantId));
        Verify(otherStatus.Stage == "Applied" && otherStatus.TermsVersionReference is null,
            "An applicant-selected reference disclosed the other applicant's progress.");
        foreach (var decision in new[] { emailVerified, reviewed, termsAccepted, approved })
        {
            var otherDecision = decision with
            {
                ApplicantId = other.ApplicantId, OperationId = Guid.NewGuid(), EvidenceReference = Guid.NewGuid()
            };
            Verify((await pipeline.AdvanceApplicantAsync(cookies, otherDecision, antiforgery)).StatusCode == 204,
                "The second applicant could not complete independent review.");
        }
        return (other.ApplicantId, otherCookie);
    }

    private static async Task<T> ReadJsonAsync<T>(HttpResponse response) where T : class
    {
        response.Body.Position = 0;
        return await JsonSerializer.DeserializeAsync<T>(response.Body, WebJson)
            ?? throw new InvalidOperationException("The invitation workflow returned no response data.");
    }

    private static void Verify(bool passed, string message)
    {
        if (!passed)
            throw new InvalidOperationException(message);
    }

    internal static readonly SignupTerms TestTerms = new(Guid.NewGuid(), new Uri("https://example.test/hosting-terms/v1"));

    private sealed class Pipeline : IDisposable
    {
        private readonly ServiceProvider services;
        private readonly RequestDelegate request;
        public ProbeState Probes { get; } = new();
        public CountingDirectory Directory { get; }
        public FakeInvitationStore? Invitations { get; }

        public Pipeline(string? platformHost, bool sharedHost = true, FakeInvitationStore? invitations = null,
            IApplicantInvitationStore? durableStore = null, IDataProtectionProvider? protection = null,
            Guid? invitationOperator = null, IInvitationOperatorStore? operatorStore = null,
            string operatorHost = ProviderHost, bool providerAgreementFixture = false,
            IApplicantEmailVerificationConfirmer? verification = null,
            (HostingTermsPublication Publication, IFileProvider Files)? publishedTerms = null)
        {
            Invitations = invitations;
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions
            {
                Args = [],
                EnvironmentName = "Development"
            });
            builder.Configuration.Sources.Clear();
            builder.Logging.ClearProviders();
            var options = new TenantHostingOptions
            {
                SharedHostEnabled = sharedHost,
                CatalogueEnvironmentName = "integration",
                SupportedTenantSchemaVersions = ["4.1.23"],
                DefaultTenantReference = ProviderId.ToString(),
                SandboxRegistrationWindows =
                [
                    new()
                    {
                        DatabaseName = "tc-business11", TenantReference = Guid.NewGuid(),
                        ClientIp = "192.0.2.10", Email = "synthetic@example.test",
                        ExpiresAtUtc = DateTimeOffset.UtcNow.AddHours(1)
                    }
                ]
            };
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Tenancy:SharedHostEnabled"] = sharedHost ? "true" : "false",
                ["ConnectionStrings:TenantDatabaseTemplate"] = "Authentication=Active Directory Managed Identity",
                ["ConnectionStrings:TCNodeContext"] = "Server=standalone.example.test;Database=synthetic",
                ["WEBSITE_SITE_NAME"] = "tc-int-ewgodpsc3r6m4-web"
            });
            if (platformHost is not null)
            {
                builder.Configuration["Tenancy:PlatformSignupHost"] = platformHost;
                builder.Services.AddSingleton(TestTerms);
            }
            if (invitationOperator is { } operatorId)
            {
                builder.Configuration["InvitationOperatorAccess:ProviderHost"] = operatorHost;
                builder.Configuration["InvitationOperatorAccess:ProviderTenantReference"] = ProviderId.ToString("D");
                builder.Configuration["InvitationOperatorAccess:OperatorReferences:0"] = operatorId.ToString("D");
            }
            var startup = new Startup(builder.Configuration, builder.Environment);
            startup.ConfigureServices(builder.Services);
            builder.Services.AddRazorPages().AddApplicationPart(typeof(TradeControl.Web.Pages.Admin.TenantManagementModel).Assembly);
            var tenantOptions = Options.Create(options);
            Directory = new CountingDirectory(sharedHost
                ? new CatalogueTenantDirectory(new FakeCatalogue(), tenantOptions, builder.Configuration)
                : new ConfiguredTenantDirectory(tenantOptions, builder.Configuration));
            builder.Services.AddSingleton<ITenantDirectory>(Directory);
            builder.Services.AddScoped<ITenantContext>(provider =>
            {
                Probes.TenantScopes++;
                return new TenantContext(provider.GetRequiredService<TenantAmbientContext>());
            });
            builder.Services.AddSingleton(Probes);
            builder.Services.AddHttpContextAccessor();
            builder.Services.AddDistributedMemoryCache();
            builder.Services.AddDataProtection().UseEphemeralDataProtectionProvider();
            if (protection is not null)
                builder.Services.AddSingleton(protection);
            if ((durableStore ?? invitations) is { } store)
                builder.Services.AddSingleton<IApplicantInvitationStore>(store);
            if (durableStore is IApplicantOnboardingReader onboarding)
                builder.Services.AddSingleton(onboarding);
            if (verification is not null)
                builder.Services.AddSingleton(verification);
            if (publishedTerms is { } terms)
            {
                builder.Services.AddSingleton(terms.Publication);
                builder.Services.AddSingleton(terms.Files);
            }
            if (operatorStore is not null)
            {
                builder.Services.AddSingleton(operatorStore);
                builder.Services.AddSingleton(new PlatformInvitationAudience(PlatformHost));
                builder.Services.AddSingleton<IInvitationEmailSender>(InvitationEmail);
            }
            if (providerAgreementFixture)
                builder.Services.AddScoped<IProviderAgreementReader, FakeProviderAgreementReader>();
            builder.Services.AddTransient<ISessionStore>(provider =>
                new CountingSessionStore(ActivatorUtilities.CreateInstance<DistributedSessionStore>(provider), Probes));
            builder.Services.AddScoped<NodeContext>(_ =>
            {
                Probes.DataServiceResolutions++;
                throw new InvalidOperationException("The synthetic pipeline must never open a tenant database.");
            });
            builder.Services.AddScoped<IDbContextFactory<NodeContext>>(_ =>
            {
                Probes.DataServiceResolutions++;
                throw new InvalidOperationException("The synthetic pipeline must never open a tenant database.");
            });
            builder.Services.AddAuthentication(IdentityConstants.ApplicationScheme)
                .AddCookie(IdentityConstants.ApplicationScheme, cookie =>
            {
                cookie.Cookie.Name = ".TradeControl.Identity";
            });
            builder.Services.AddOptions<Microsoft.AspNetCore.Authentication.Cookies.CookieAuthenticationOptions>(
                    IdentityConstants.ApplicationScheme)
                .Configure<IDataProtectionProvider>((cookie, provider) =>
                    cookie.TicketDataFormat = new CountingTicketFormat(Probes, TenantTicketFormat(provider)));
            builder.Services.PostConfigure<HealthCheckServiceOptions>(health =>
            {
                var readiness = health.Registrations.Single(entry => entry.Name == "trade-control-node");
                health.Registrations.Remove(readiness);
            });
            builder.Services.AddHealthChecks()
                .AddCheck<TenantHealthCheck>("synthetic-tenant", tags: ["ready"]);
            services = builder.Services.BuildServiceProvider();
            try
            {
                var app = new ApplicationBuilder(services);
                startup.Configure(app, builder.Environment);
                request = app.Build();
                Directory.ResetLookups();
            }
            catch
            {
                services.Dispose();
                throw;
            }
        }

        public Task<HttpResponse> SendAsync(string host, string method, string path, params string[] forwarded) =>
            SendRequestAsync(host, method, path, ".TradeControl.Identity=synthetic-tenant-cookie", null, forwarded);

        public Task<HttpResponse> SendApplicantAsync(string method, string? invitation = null,
            string? cookie = null, string host = PlatformHost) =>
            SendRequestAsync(host, method, PlatformApplicantSession.Path,
                cookie is null ? null : $"{PlatformApplicantSession.CookieName}={cookie}", invitation, []);

        public Task<HttpResponse> SendTenantCookieAsync(string cookie) =>
            SendRequestAsync(ProviderHost, "GET", "/health/ready", $".TradeControl.Identity={cookie}", null, []);

        public Task<HttpResponse> SendOperatorProbeAsync(string host, string? cookie) =>
            SendRequestAsync(host, "GET", InvitationOperatorAccess.Path,
                cookie is null ? null : $".TradeControl.Identity={cookie}", null, []);

        public FakeInvitationEmailSender InvitationEmail { get; } = new();

        public Task<HttpResponse> SendTenantManagementAsync(string host, string? cookie, string? form = null, string? query = null) =>
            SendRequestAsync(host, form is null ? "GET" : "POST", "/hosting/tenant-management", cookie, null, [],
                encodedForm: form, query: query);

        public Task<HttpResponse> SendOperatorCommandAsync(string method, string command, string? cookie,
            object? payload = null, InvitationFormToken? antiforgery = null) =>
            SendRequestAsync(ProviderHost, method, $"/hosting/invitations/{command}", cookie, null, [], payload, antiforgery);

        public Task<HttpResponse> AdvanceApplicantAsync(string cookie, ApplicantAdvanceRequest request,
            InvitationFormToken? antiforgery) =>
            SendRequestAsync(ProviderHost, "POST", "/hosting/applicants/advance", cookie, null, [], request, antiforgery);

        public Task<HttpResponse> BindProviderAsync(string cookie, ProviderBindingRequest request, InvitationFormToken antiforgery) =>
            SendRequestAsync(ProviderHost, "POST", "/hosting/applicants/bind-provider", cookie, null, [], request, antiforgery);

        public Task<HttpResponse> RefreshCommissioningAsync(string cookie, CommissioningProgressRequest request,
            InvitationFormToken? antiforgery) =>
            SendRequestAsync(ProviderHost, "POST", "/hosting/applicants/refresh-commissioning-progress",
                cookie, null, [], request, antiforgery);

        public Task<HttpResponse> ReadApplicantAsync(string? cookie, Guid? suppliedApplicant = null) =>
            SendRequestAsync(PlatformHost, "GET", ApplicantOnboarding.Path,
                cookie is null ? null : $"{PlatformApplicantSession.CookieName}={cookie}", null, [],
                suppliedApplicant: suppliedApplicant);

        public Task<HttpResponse> SendJoinPageAsync(string? cookie = null, string? formBody = null) =>
            SendRequestAsync(PlatformHost, formBody is null ? "GET" : "POST", "/", cookie, null, [], encodedForm: formBody);

        public Task<HttpResponse> SubmitApplicationAsync(string? cookie, string formBody) =>
            SendRequestAsync(PlatformHost, "POST", SignupLandingPage.ApplicationPath, cookie, null, [], encodedForm: formBody);

        public Task<HttpResponse> SendEmailVerificationAsync(string host, string token, string? cookie = null, string? form = null) =>
            SendRequestAsync(host, form is null ? "GET" : "POST", ApplicantEmailVerification.Path, cookie, null, [],
                encodedForm: form, query: form is null ? $"?token={token}" : null);

        public Task<HttpResponse> SendOperatorPageAsync(string host, string? cookie, string? form = null,
            bool confirmDelivery = false) =>
            SendRequestAsync(host, form is null ? "GET" : "POST",
                confirmDelivery ? InvitationOperatorPage.ConfirmDeliveryPath : InvitationOperatorPage.Path,
                cookie, null, [], encodedForm: form);

        public Task<HttpResponse> OpenCommissioningAsync(string host, string query, string? cookie = null) =>
            SendRequestAsync(host, "GET", CommissioningProjectPage.Path, cookie, null, [], query: query);

        public string CreateInvitation(TimeSpan? lifetime = null, bool save = true)
        {
            var invitation = Guid.NewGuid();
            if (save)
                Invitations!.Add(invitation);
            return ProtectInvitation(invitation, lifetime ?? TimeSpan.FromMinutes(1));
        }

        public string ProtectInvitation(Guid invitation, TimeSpan lifetime) =>
            services.GetRequiredService<IDataProtectionProvider>()
                .CreateProtector(PlatformApplicantSession.InvitationPurpose, PlatformHost)
                .ToTimeLimitedDataProtector().Protect(invitation.ToString("D"), lifetime);

        public string CreateTenantCookie(Guid? operatorId = null, Guid? tenantId = null,
            bool administrator = false, bool duplicateOperator = false)
        {
            var claims = new List<Claim>
            {
                new(ClaimTypes.NameIdentifier, (operatorId ?? ProviderId).ToString("D")),
                new(TenantIdentity.TenantClaimType, (tenantId ?? ProviderId).ToString("D"))
            };
            if (administrator)
                claims.Add(new Claim(ClaimTypes.Role, Constants.AdministratorsRole));
            if (duplicateOperator)
                claims.Add(new Claim(ClaimTypes.NameIdentifier, Guid.NewGuid().ToString("D")));
            var principal = new ClaimsPrincipal(new ClaimsIdentity(claims, IdentityConstants.ApplicationScheme));
            return TenantTicketFormat(services.GetRequiredService<IDataProtectionProvider>())
                .Protect(new AuthenticationTicket(principal, new AuthenticationProperties(), IdentityConstants.ApplicationScheme));
        }

        private static TicketDataFormat TenantTicketFormat(IDataProtectionProvider provider) =>
            new(provider.CreateProtector("Test.TenantIdentity"));

        private async Task<HttpResponse> SendRequestAsync(string host, string method, string path,
            string? cookie, string? invitation, string[] forwarded, object? payload = null,
            InvitationFormToken? antiforgery = null, Guid? suppliedApplicant = null, string? encodedForm = null,
            string? query = null)
        {
            using var scope = services.CreateScope();
            var context = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
            context.Request.Scheme = "https";
            context.Request.Host = new HostString(host);
            context.Request.Method = method;
            context.Request.Path = path;
            if (!string.IsNullOrEmpty(query))
                context.Request.QueryString = new QueryString(query);
            else if (suppliedApplicant is { } applicantId)
                context.Request.QueryString = new QueryString($"?applicantId={applicantId:D}");
            if (cookie is not null)
                context.Request.Headers.Cookie = cookie;
            if (invitation is not null)
                context.Request.Headers.Authorization = $"Bearer {invitation}";
            if (payload is not null)
            {
                var json = JsonSerializer.SerializeToUtf8Bytes(payload, WebJson);
                context.Request.ContentType = "application/json";
                context.Request.ContentLength = json.Length;
                context.Request.Body = new MemoryStream(json);
            }
            if (encodedForm is not null)
            {
                var form = System.Text.Encoding.UTF8.GetBytes(encodedForm);
                context.Request.ContentType = "application/x-www-form-urlencoded";
                context.Request.ContentLength = form.Length;
                context.Request.Body = new MemoryStream(form);
            }
            if (antiforgery is { HeaderName: { } name, RequestToken: { } token })
                context.Request.Headers[name] = token;
            context.Response.Body = new MemoryStream();
            context.Request.Headers["Client-IP"] = "192.0.2.10:51234";
            if (forwarded.Length > 0)
                context.Request.Headers["X-Forwarded-Host"] = forwarded;
            var accessor = scope.ServiceProvider.GetRequiredService<IHttpContextAccessor>();
            accessor.HttpContext = context;
            try
            {
                await request(context);
                return context.Response;
            }
            finally
            {
                accessor.HttpContext = null;
            }
        }

        public void Dispose() => services.Dispose();
    }

    private sealed class ProbeState
    {
        public int TenantScopes { get; set; }
        public int AuthenticationCalls { get; set; }
        public int SessionCalls { get; set; }
        public int DataServiceResolutions { get; set; }
        public Guid? ReadyTenant { get; set; }
        public bool AuthenticatedTenantRequest { get; set; }
    }

    private sealed class CountingSessionStore(ISessionStore inner, ProbeState probes) : ISessionStore
    {
        public ISession Create(string sessionKey, TimeSpan idleTimeout, TimeSpan ioTimeout,
            Func<bool> tryEstablishSession, bool isNewSessionKey)
        {
            probes.SessionCalls++;
            return inner.Create(sessionKey, idleTimeout, ioTimeout, tryEstablishSession, isNewSessionKey);
        }
    }

    private sealed class CountingTicketFormat(ProbeState probes, TicketDataFormat format)
        : ISecureDataFormat<AuthenticationTicket>
    {
        public string Protect(AuthenticationTicket data) => format.Protect(data);
        public string Protect(AuthenticationTicket data, string? purpose) => format.Protect(data, purpose);
        public AuthenticationTicket? Unprotect(string? text) => Unprotect(text, null);
        public AuthenticationTicket? Unprotect(string? text, string? purpose)
        {
            probes.AuthenticationCalls++;
            return format.Unprotect(text, purpose);
        }
    }

    private sealed class TenantHealthCheck(ITenantContext tenant, IHttpContextAccessor accessor, ProbeState probes)
        : IHealthCheck
    {
        public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context,
            CancellationToken cancellationToken = default)
        {
            if (accessor.HttpContext?.Features.Get<ISessionFeature>()?.Session is null || !tenant.IsResolved)
                return Task.FromResult(HealthCheckResult.Unhealthy());
            probes.ReadyTenant = tenant.RequiredTenant.TenantId;
            probes.AuthenticatedTenantRequest = accessor.HttpContext.User.Identity?.IsAuthenticated == true;
            return Task.FromResult(HealthCheckResult.Healthy());
        }
    }

    private sealed class CountingDirectory(ITenantDirectory inner) : ITenantDirectory
    {
        public int Lookups { get; private set; }
        public TenantDescriptor? ResolveHost(string host)
        {
            Lookups++;
            return inner.ResolveHost(host);
        }
        public IReadOnlyList<TenantDescriptor> ListEnabled() => inner.ListEnabled();
        public void ResetLookups() => Lookups = 0;
    }

    private sealed class FakeProviderAgreementReader(ITenantContext tenant) : IProviderAgreementReader
    {
        public Task<ProviderAgreementKeys?> FindAsync(string subjectCode, string projectCode, CancellationToken cancellationToken)
        {
            if (tenant.RequiredTenant.TenantId != ProviderId)
                throw new InvalidOperationException("Provider verification used another tenant.");
            return Task.FromResult<ProviderAgreementKeys?>(subjectCode == "CLIENT01" && projectCode == "SERVICE01"
                ? new(subjectCode, projectCode)
                : null);
        }

        public async Task<ProviderCommissioningProgress?> ReadCommissioningAsync(string subjectCode, string projectCode,
            CancellationToken cancellationToken) =>
            await FindAsync(subjectCode, projectCode, cancellationToken) is not null
                ? new((byte)ApplicantCommissioningStage.SettingUpDns, 1)
                : null;

        public Task<IReadOnlyList<ProviderCommissioningOperation>> ReadCommissioningProjectAsync(string projectCode,
            CancellationToken cancellationToken)
        {
            if (tenant.RequiredTenant.TenantId != ProviderId)
                throw new InvalidOperationException("Project bookmark used another tenant.");
            return Task.FromResult<IReadOnlyList<ProviderCommissioningOperation>>(projectCode == "SERVICE01"
                ?
                [
                    new("SERVICE01", "CLIENT01", "Open", 10, "Record customer Subject and Project", "Complete"),
                    new("SERVICE01", "CLIENT01", "Open", 15, "Confirm <payment> arrangements", "Pending")
                ]
                : []);
        }
    }

    private sealed class FakeCatalogue : ICatalogueTenantSource
    {
        public IReadOnlyList<CatalogueTenantRecord> LoadActive() =>
        [
            new(ProviderId, ProviderHost, "sql.example.test", "provider", Guid.NewGuid(),
                "Europe/London", false, "4.1.23"),
            new(CustomerId, CustomerHost, "sql.example.test", "customer", Guid.NewGuid(),
                "Europe/London", false, "4.1.23")
        ];
    }

    private sealed class FakeEmailVerification(byte[] expected, (Guid ApplicantId, Guid InvitationId) grant)
        : IApplicantEmailVerificationConfirmer
    {
        public int Calls { get; private set; }

        public Task<(Guid ApplicantId, Guid InvitationId)?> ConfirmAsync(byte[] tokenDigest, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult<(Guid, Guid)?>(tokenDigest.SequenceEqual(expected) ? grant : null);
        }
    }

    private sealed class FakeInvitationEmailSender : IInvitationEmailSender
    {
        public int Sends { get; private set; }
        public string? Recipient { get; private set; }
        public string? Token { get; private set; }

        public Task SendAsync(string recipient, InvitationTokenResponse invitation)
        {
            Sends++;
            Recipient = recipient;
            Token = invitation.Token;
            return Task.CompletedTask;
        }
    }

    private sealed class FakeInvitationStore : IApplicantInvitationStore
    {
        private readonly ConcurrentDictionary<Guid, Guid> invitations = new();
        private readonly ConcurrentDictionary<Guid, Guid> redeemed = new();
        private readonly Guid applicant = Guid.NewGuid();
        private int claims;
        public int Claims => Volatile.Read(ref claims);
        public bool ApplicantActive { get; set; } = true;

        public void Add(Guid invitation) => invitations.TryAdd(invitation, applicant);

        public Task<IReadOnlyList<SignupJurisdiction>> ReadSignupJurisdictionsAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<SignupJurisdiction>>([new("UK", "United Kingdom")]);

        public async Task<Guid?> RedeemAsync(Guid invitationId, CancellationToken cancellationToken,
            ApplicantSignupSelection? selection = null, bool requireBusinessDetails = false)
        {
            await Task.Yield();
            if (!ApplicantActive || !invitations.TryRemove(invitationId, out var id))
                return null;
            redeemed.TryAdd(invitationId, id);
            Interlocked.Increment(ref claims);
            return id;
        }

        public Task<bool> IsSessionActiveAsync(Guid applicantId, Guid invitationId, CancellationToken cancellationToken) =>
            Task.FromResult(ApplicantActive && redeemed.TryGetValue(invitationId, out var id) && applicantId == id);

        public Task<bool> SubmitBusinessDetailsAsync(Guid applicantId, Guid invitationId, ApplicantSignupSelection selection,
            SignupBusinessDetails details, Guid termsVersionReference, CancellationToken cancellationToken) =>
            IsSessionActiveAsync(applicantId, invitationId, cancellationToken);
    }
}
