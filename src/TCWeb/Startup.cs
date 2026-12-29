/**************************************************************************************
Trade Control
ASP.NET Core Web Interface

Dates: 1 July 2019
Author: IAM

Trade Control by Trade Control Ltd is licensed under GNU General Public License v3.0. 

You may obtain a copy of the License at

	https://www.gnu.org/licenses/gpl-3.0.en.html

***********************************************************************************/

using System;

using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.HttpsPolicy;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

using Wangkanai.Detection.Models;
using TradeControl.Web.Data;
using System.Globalization;
using System.IO;
using Microsoft.Extensions.FileProviders;
using TradeControl.Web.AppServices;
using TradeControl.Web.AppServices.TaxHub.CompaniesHouse;
using TradeControl.Web.AppServices.TaxHub.Vat;
using TradeControl.Web.Tenancy;

namespace TradeControl.Web
{

    public class Startup
    {
        private readonly IWebHostEnvironment _env;

        public Startup(IConfiguration configuration, IWebHostEnvironment env)
        {
            Configuration = configuration;
            _env = env;
        }

        public IConfiguration Configuration { get; }

        public void ConfigureServices(IServiceCollection services)
        {
            services.AddLogging(logging =>
                logging.AddFilter("Microsoft.EntityFrameworkCore", LogLevel.None));
            services.AddRazorPages();
            services.AddAntiforgery(options =>
            {
                options.Cookie.HttpOnly = true;
                options.Cookie.SameSite = SameSiteMode.Strict;
                options.Cookie.SecurePolicy = CookieSecurePolicy.Always;
            });
            services.Configure<CookieTempDataProviderOptions>(options =>
            {
                options.Cookie.HttpOnly = true;
                options.Cookie.SameSite = SameSiteMode.Lax;
                options.Cookie.SecurePolicy = CookieSecurePolicy.Always;
            });

            // Blazor Server (for Admin/Manager tree host)
            services.AddServerSideBlazor();

            services.AddDetection();

            services.AddSession(options =>
            {
                options.IdleTimeout = TimeSpan.FromSeconds(120);
                options.Cookie.HttpOnly = true;
                options.Cookie.IsEssential = true;
                options.Cookie.SecurePolicy = CookieSecurePolicy.Always;
                options.Cookie.SameSite = SameSiteMode.Lax;
            });

            services.AddScoped<IFileProvider>(provider =>
            {
                var tenant = provider.GetRequiredService<ITenantContext>().RequiredTenant;
                var configuredRoot = Configuration["TenantFiles:RootPath"];

                if (string.IsNullOrWhiteSpace(configuredRoot) && !_env.IsDevelopment())
                    throw new InvalidOperationException(
                        "TenantFiles:RootPath is required outside Development.");

                var storageRoot = string.IsNullOrWhiteSpace(configuredRoot)
                    ? Path.Combine(_env.ContentRootPath, ".local", "tenant-files")
                    : configuredRoot;

                if (!Path.IsPathRooted(storageRoot))
                    storageRoot = Path.Combine(_env.ContentRootPath, storageRoot);

                return new TenantFileProvider(storageRoot, _env.WebRootPath, tenant.TenantId);
            });
            services.AddOptions<VatProductHostOptions>()
                .Bind(Configuration.GetSection(VatProductHostOptions.SectionName))
                .ValidateOnStart();
            services.AddSingleton<Microsoft.Extensions.Options.IValidateOptions<VatProductHostOptions>,
                VatProductHostOptionsValidator>();
            services.AddSingleton<Microsoft.Extensions.Options.IPostConfigureOptions<VatProductHostOptions>,
                VatProductDevelopmentDefaults>();
            services.AddOptions<CompaniesHouseProductHostOptions>()
                .Bind(Configuration.GetSection(CompaniesHouseProductHostOptions.SectionName))
                .ValidateOnStart();
            services.AddSingleton<Microsoft.Extensions.Options.IValidateOptions<CompaniesHouseProductHostOptions>,
                CompaniesHouseProductHostOptionsValidator>();
            services.AddSingleton<Microsoft.Extensions.Options.IPostConfigureOptions<CompaniesHouseProductHostOptions>,
                CompaniesHouseProductDevelopmentDefaults>();
            services.AddAppServices(Configuration);
            InvitationOperatorAccess.Add(services, Configuration);
            InvitationOperatorCommands.AddStore(services, Configuration);
            if (Configuration["Tenancy:PlatformSignupHost"] is not null)
            {
                PlatformApplicantSession.AddAuthentication(services);
                if (Configuration.GetConnectionString("CommercialControlPlane") is { } commercialConnection)
                    SqlApplicantInvitationStore.Add(services, Configuration, commercialConnection);
                if (Configuration.GetSection(SignupInvitationKeyRing.SectionName).Exists())
                {
                    var invitationKeys = SignupKeySettings.Required(Configuration, SignupInvitationKeyRing.SectionName);
                    services.AddSingleton(_ => new SignupInvitationKeyRing(invitationKeys, readOnly: false));
                }
            }
            services.AddHealthChecks()
                .AddCheck("self", () => HealthCheckResult.Healthy(), tags: new[] { "live" })
                .AddCheck<TaxHubReadinessHealthCheck>("trade-control-node", tags: new[] { "ready" });
        }

        public void Configure(IApplicationBuilder app, IWebHostEnvironment env)
        {
            if (env.IsDevelopment())
            {
                app.UseDeveloperExceptionPage();
            }
            else
            {
                app.UseExceptionHandler("/Error");
                app.UseHsts();
            }

            app.UseHttpsRedirection();

            app.Use(async (context, next) =>
            {
                context.Response.OnStarting(() =>
                {
                    context.Response.Headers.TryAdd("X-Content-Type-Options", "nosniff");
                    context.Response.Headers.TryAdd("Referrer-Policy", "strict-origin-when-cross-origin");
                    context.Response.Headers.TryAdd("Permissions-Policy", "camera=(), microphone=(), geolocation=()");
                    context.Response.Headers.TryAdd("Content-Security-Policy",
                        "default-src 'self'; "
                        + "base-uri 'self'; object-src 'none'; frame-ancestors 'self'; frame-src 'self'; "
                        + "form-action 'self'; img-src 'self' data:; font-src 'self' data: https://cdn.jsdelivr.net; "
                        + "script-src 'self' 'unsafe-inline' https://cdn.jsdelivr.net "
                        + "https://code.jquery.com https://unpkg.com; "
                        + "style-src 'self' 'unsafe-inline' https://cdn.jsdelivr.net https://code.jquery.com; "
                        + "connect-src 'self' "
                        + $"wss://{context.Request.Host.Host}; manifest-src 'self'; worker-src 'self' blob:");
                    return Task.CompletedTask;
                });
                await next();
            });

            // Platform liveness must not resolve a tenant or construct tenant-scoped
            // authentication services. Dependency readiness remains tenant-bound below.
            app.UseHealthChecks("/health/live", new HealthCheckOptions
            {
                Predicate = registration => registration.Tags.Contains("live")
            });

            app.UseDetection();

            app.UsePlatformSignupHost();
            app.UseMiddleware<TenantResolutionMiddleware>();

            app.Use(async (context, next) =>
            {
                if (context.Request.Path.Equals("/favicon.ico", StringComparison.OrdinalIgnoreCase))
                {
                    context.Response.Redirect("/favicon.svg", permanent: false);
                    return;
                }
                await next();
            });

            // Static and favicon responses are tenant-host-bound. Only the platform
            // liveness endpoint is deliberately available before tenant resolution.
            app.UseStaticFiles();

            app.UseRouting();

            app.UseAuthentication();
            app.UseAuthorization();

            app.UseSession();

            app.UseEndpoints(endpoints =>
            {
                InvitationOperatorAccess.Map(endpoints);
                endpoints.MapControllerRoute(
                    name: "default",
                    pattern: "{controller=Home}/{action=Index}/{id?}");

                // Blazor Server endpoint
                endpoints.MapBlazorHub();

                endpoints.MapRazorPages();

                endpoints.MapHealthChecks("/health/ready", new HealthCheckOptions
                {
                    Predicate = registration => registration.Tags.Contains("ready")
                }).AllowAnonymous();
            });            
        }
    }
}
