using System;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace TradeControl.Web.Tenancy;

internal sealed class SignupOnlyStartup(IConfiguration configuration)
{
    private const string SessionKeySection = "SignupSessionKeys";
    private readonly string _host = PlatformSignupHost.CanonicalName(configuration["Tenancy:PlatformSignupHost"] ?? "",
        sharedHost: true);

    public void ConfigureServices(IServiceCollection services)
    {
        services.AddHealthChecks();
        if (configuration.GetConnectionString("CommercialControlPlane") is not { } connection)
            return;

        var sql = new SqlConnectionStringBuilder(connection);
        if (sql.Authentication != SqlAuthenticationMethod.ActiveDirectoryManagedIdentity || sql.IntegratedSecurity
            || !string.IsNullOrEmpty(sql.UserID) || !string.IsNullOrEmpty(sql.Password))
            throw new InvalidOperationException("Signup-only applicant access requires a dedicated SQL managed identity.");
        sql.Encrypt = SqlConnectionEncryptOption.Mandatory;
        sql.TrustServerCertificate = false;

        var session = SignupKeySettings.Required(configuration, SessionKeySection);
        var invitation = SignupKeySettings.Required(configuration, SignupInvitationKeyRing.SectionName);
        if (session.Blob == invitation.Blob || session.WrappingKey == invitation.WrappingKey)
            throw new InvalidOperationException("Signup session and invitation keys must use distinct stores and wrapping keys.");

        PlatformApplicantSession.AddAuthentication(services);
        services.AddAntiforgery(options =>
        {
            options.Cookie.Name = "__Host-TCJoinAntiforgery";
            options.Cookie.Path = "/";
            options.Cookie.SecurePolicy = CookieSecurePolicy.Always;
            options.Cookie.HttpOnly = true;
            options.Cookie.SameSite = SameSiteMode.Strict;
        });
        session.Configure(services.AddDataProtection(), "TradeControl.Platform.Signup");
        services.AddSingleton(_ => new SignupInvitationKeyRing(invitation, readOnly: true));
        SqlApplicantInvitationStore.Add(services, configuration, sql.ConnectionString);
    }

    public void Configure(IApplicationBuilder app, IWebHostEnvironment environment)
    {
        if (!environment.IsDevelopment())
            app.UseHsts();
        app.UseHttpsRedirection();
        app.UseHealthChecks("/health/live");
        app.UseSignupRoutes(_host);
    }
}
