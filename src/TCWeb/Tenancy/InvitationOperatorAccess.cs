using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using TradeControl.Web.Authorization;

namespace TradeControl.Web.Tenancy;

internal sealed class InvitationOperatorAccess(string providerHost, Guid providerTenant, IReadOnlySet<Guid> operators)
{
    public const string Path = "/hosting/invitations/access";
    private const string SectionName = "InvitationOperatorAccess";

    public static void Add(IServiceCollection services, IConfiguration configuration)
    {
        var section = configuration.GetSection(SectionName);
        if (!section.Exists())
            return;

        var operators = section.GetSection("OperatorReferences").Get<Guid[]>() ?? [];
        if (!configuration.GetValue<bool>("Tenancy:SharedHostEnabled")
            || string.IsNullOrWhiteSpace(configuration["Tenancy:PlatformSignupHost"])
            || string.IsNullOrWhiteSpace(section["ProviderHost"])
            || !Guid.TryParse(section["ProviderTenantReference"], out var providerTenant)
            || providerTenant == Guid.Empty || operators.Length == 0 || operators.Contains(Guid.Empty))
        {
            throw new InvalidOperationException(
                "InvitationOperatorAccess requires shared hosting, distinct platform and provider hostnames, a provider tenant and named operators.");
        }

        var providerHost = PlatformSignupHost.CanonicalName(section["ProviderHost"]!, sharedHost: true);
        var signupHost = PlatformSignupHost.CanonicalName(configuration["Tenancy:PlatformSignupHost"]!, sharedHost: true);
        if (providerHost == signupHost)
            throw new InvalidOperationException("InvitationOperatorAccess provider and signup hosts must be distinct.");

        services.AddSingleton(new InvitationOperatorAccess(providerHost, providerTenant, operators.ToHashSet()));
    }

    public static void Map(IEndpointRouteBuilder endpoints)
    {
        if (endpoints.ServiceProvider.GetService<InvitationOperatorAccess>() is { } access)
        {
            access.ValidateProvider(endpoints.ServiceProvider.GetRequiredService<ITenantDirectory>());
            endpoints.MapGet(Path, access.CheckAsync).AllowAnonymous();
            if (endpoints.ServiceProvider.GetService<HostingTermsPublication>() is { } terms)
                endpoints.MapGet(HostingTermsPublication.Path + terms.FileName, context => terms.ServeAsync(context, access))
                    .AllowAnonymous();
            if (endpoints.ServiceProvider.GetService<IInvitationOperatorStore>() is not null)
                InvitationOperatorCommands.Map(endpoints, access);
        }
    }

    private void ValidateProvider(ITenantDirectory directory)
    {
        if (directory.ResolveHost(providerHost) is not { RegistrationWindow: null } tenant
            || tenant.TenantId != providerTenant)
            throw new InvalidOperationException("InvitationOperatorAccess provider hostname must resolve to the configured active tenant.");
    }

    private async Task CheckAsync(HttpContext context)
    {
        if (await AuthoriseAsync(context) is not null)
            context.Response.StatusCode = StatusCodes.Status204NoContent;
    }

    public async Task<Guid?> AuthoriseAsync(HttpContext context, string? signInReturnPath = null)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (!context.Request.IsHttps)
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return null;
        }

        var authenticated = await context.AuthenticateAsync(IdentityConstants.ApplicationScheme);
        if (!authenticated.Succeeded)
        {
            if (signInReturnPath is not null && IsProviderRequest(context))
            {
                var login = context.Request.PathBase.Add(new PathString("/Identity/Account/Login")).ToUriComponent();
                context.Response.Redirect(login + QueryString.Create("returnUrl", signInReturnPath).ToUriComponent());
            }
            else
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            }
            return null;
        }

        var reference = ResolveRequestOperator(context, authenticated.Principal);
        if (reference is null)
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
        else
            context.User = authenticated.Principal;
        return reference;
    }

    public bool CanManage(HttpContext context) =>
        context.Request.IsHttps && ResolveRequestOperator(context, context.User) is not null;

    public bool IsProviderRequest(HttpContext context) =>
        context.Request.IsHttps && PlatformSignupHost.MatchesHost(context.Request.Host, providerHost)
        && context.RequestServices.GetRequiredService<ITenantContext>() is { IsResolved: true } tenant
        && tenant.RequiredTenant.TenantId == providerTenant;

    private Guid? ResolveRequestOperator(HttpContext context, ClaimsPrincipal principal) =>
        PlatformSignupHost.MatchesHost(context.Request.Host, providerHost)
            ? ResolveOperator(principal, context.RequestServices.GetRequiredService<ITenantContext>())
            : null;

    private Guid? ResolveOperator(ClaimsPrincipal principal, ITenantContext tenant)
    {
        if (!tenant.IsResolved || tenant.RequiredTenant.TenantId != providerTenant)
            return null;

        var identities = principal.Identities.Where(identity => identity.IsAuthenticated).Take(2).ToArray();
        return identities.Length == 1
            && identities[0].HasClaim(identities[0].RoleClaimType, Constants.AdministratorsRole)
            && ReadReference(identities[0], TenantIdentity.TenantClaimType) == providerTenant
            && ReadReference(identities[0], ClaimTypes.NameIdentifier) is { } operatorId
            && operators.Contains(operatorId) ? operatorId : null;
    }

    private static Guid? ReadReference(ClaimsIdentity identity, string claimType)
    {
        var claims = identity.FindAll(claimType).Take(2).ToArray();
        return claims.Length == 1 && Guid.TryParse(claims[0].Value, out var reference) ? reference : null;
    }
}
