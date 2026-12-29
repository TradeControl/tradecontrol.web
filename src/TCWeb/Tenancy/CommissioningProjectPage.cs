using System.Collections.Generic;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace TradeControl.Web.Tenancy;

internal static class CommissioningProjectPage
{
    public const string Path = "/hosting/commissioning";

    public static async Task ShowAsync(HttpContext context, InvitationOperatorAccess access)
    {
        var query = context.Request.Query["projectCode"];
        var projectCode = query.Count == 1 ? query[0]?.Trim() : null;
        var invalid = query.Count > 1 || query.Count == 1 && (string.IsNullOrEmpty(projectCode) || projectCode.Length > 20);
        var bookmark = context.Request.PathBase.Add(new PathString(Path)).ToUriComponent();
        if (!invalid && projectCode is not null)
            bookmark += QueryString.Create("projectCode", projectCode).ToUriComponent();
        if (await access.AuthoriseAsync(context, bookmark) is null)
            return;

        if (invalid)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            await RenderAsync(context, [], "Enter one Project code of up to 20 characters.");
            return;
        }

        if (projectCode is null)
        {
            await RenderAsync(context, [], null);
            return;
        }

        var reader = context.RequestServices.GetRequiredService<IProviderAgreementReader>();
        var operations = await reader.ReadCommissioningProjectAsync(projectCode, context.RequestAborted);
        if (operations.Count == 0)
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            await RenderAsync(context, [], "Commissioning Project unavailable.");
            return;
        }

        await RenderAsync(context, operations, null);
    }

    private static async Task RenderAsync(HttpContext context, IReadOnlyList<ProviderCommissioningOperation> operations,
        string? message)
    {
        context.Response.ContentType = "text/html; charset=utf-8";
        context.Response.Headers["Referrer-Policy"] = "no-referrer";
        context.Response.Headers["Content-Security-Policy"] =
            "default-src 'none'; style-src 'self'; base-uri 'none'; frame-ancestors 'none'; form-action 'self'";

        var services = context.RequestServices;
        await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        var markup = await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var parameters = ParameterView.FromDictionary(new Dictionary<string, object?>
            {
                [nameof(CommissioningProjectView.Operations)] = operations,
                [nameof(CommissioningProjectView.Message)] = message
            });
            var result = await renderer.RenderComponentAsync<CommissioningProjectView>(parameters);
            return result.ToHtmlString();
        });
        await context.Response.WriteAsync(markup, context.RequestAborted);
    }
}
