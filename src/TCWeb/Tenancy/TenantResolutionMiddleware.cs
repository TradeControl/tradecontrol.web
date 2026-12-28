using System;
using System.Collections.Generic;
using System.Net;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace TradeControl.Web.Tenancy;

public sealed class TenantResolutionMiddleware(RequestDelegate next, ILogger<TenantResolutionMiddleware> logger)
{
    private static readonly HashSet<string> RegistrationAssets = new(StringComparer.Ordinal)
    {
        "/lib/bootstrap/dist/css/bootstrap.min.css",
        "/css/base.css",
        "/css/themes/theme-blue.css",
        "/favicon.svg",
        "/favicon.ico",
        "/favicon.png",
        "/content/images/icon.svg",
        "/lib/jquery/dist/jquery.min.js",
        "/lib/jquery-validation/dist/jquery.validate.min.js",
        "/lib/jquery-validation-unobtrusive/jquery.validate.unobtrusive.min.js",
        "/lib/bootstrap/dist/js/bootstrap.bundle.min.js",
        "/js/site.js"
    };

    public async Task InvokeAsync(HttpContext httpContext, ITenantDirectory directory, ITenantContext tenantContext)
    {
        var tenant = directory.ResolveHost(httpContext.Request.Host.Host);
        if (tenant is null)
        {
            logger.LogWarning("Request rejected because its host did not resolve to an enabled tenant.");
            httpContext.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }
        if (tenant.RegistrationWindow is { } window)
        {
            // Azure App Service Linux overwrites Client-IP at its front end.
            var client = httpContext.Request.Headers["Client-IP"];
            if (window.ExpiresAtUtc <= DateTimeOffset.UtcNow || client.Count != 1
                || !IPEndPoint.TryParse(client[0], out var endpoint)
                || !IPAddress.TryParse(window.ClientIp, out var allowed)
                || !endpoint.Address.MapToIPv6().Equals(allowed.MapToIPv6()))
            {
                httpContext.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }

            var request = httpContext.Request;
            if (HttpMethods.IsGet(request.Method) && request.Path == "/")
            {
                httpContext.Response.Redirect("/Identity/Account/Register");
                return;
            }
            var registration = request.Path.Equals("/Identity/Account/Register", StringComparison.OrdinalIgnoreCase)
                && (HttpMethods.IsGet(request.Method) || HttpMethods.IsPost(request.Method));
            var registrationAsset = (HttpMethods.IsGet(request.Method) || HttpMethods.IsHead(request.Method))
                && RegistrationAssets.Contains(request.Path.Value ?? "");
            if (!registration && !registrationAsset)
            {
                httpContext.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }
        }
        tenantContext.Bind(tenant);
        await next(httpContext);
    }
}
