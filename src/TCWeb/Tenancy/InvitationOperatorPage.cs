using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Routing;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace TradeControl.Web.Tenancy;

public sealed record InvitationPageModel(string Path, string CommissioningPath, AntiforgeryTokenSet FormToken,
    Guid InvitationId, Guid ApplicantId, Guid ContactEvidenceReference, Guid DeliveryEvidenceReference,
    string? Code, DateTimeOffset? ExpiresAtUtc, string? Message, bool HasError);

internal static class InvitationOperatorPage
{
    public const string Path = "/hosting/invitations";
    public const string ConfirmDeliveryPath = Path + "/confirm-delivery";
    private const string InvalidForm = "The form could not be submitted. Check the details and try again.";
    private const string InvitationConflict = "This invitation could not be updated. Check its current status and evidence reference.";

    public static bool CanOpen(HttpContext context) =>
        context.RequestServices.GetService<InvitationOperatorAccess>()?.CanManage(context) == true
        && context.RequestServices.GetService<IInvitationOperatorStore>() is not null;

    public static void Map(IEndpointRouteBuilder endpoints, InvitationOperatorAccess access)
    {
        endpoints.MapGet(Path, async context =>
        {
            if (await access.AuthoriseAsync(context, LocalPath(context, Path)) is not null)
                await RenderAsync(context);
        }).AllowAnonymous();
        endpoints.MapPost(Path, context => SubmitAsync(context, access, confirmDelivery: false)).AllowAnonymous();
        endpoints.MapPost(ConfirmDeliveryPath, context => SubmitAsync(context, access, confirmDelivery: true)).AllowAnonymous();
    }

    private static async Task SubmitAsync(HttpContext context, InvitationOperatorAccess access, bool confirmDelivery)
    {
        if (await access.AuthoriseAsync(context) is not { } operatorId)
            return;

        var request = context.Request;
        if (!request.HasFormContentType)
        {
            context.Response.StatusCode = StatusCodes.Status415UnsupportedMediaType;
            return;
        }
        if (request.ContentLength > InvitationOperatorCommands.MaximumCommandBytes)
        {
            context.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
            return;
        }
        if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
            limit.MaxRequestBodySize = InvitationOperatorCommands.MaximumCommandBytes;

        try
        {
            await context.RequestServices.GetRequiredService<IAntiforgery>().ValidateRequestAsync(context);
            var form = await request.ReadFormAsync(context.RequestAborted);
            var store = context.RequestServices.GetRequiredService<IInvitationOperatorStore>();
            if (confirmDelivery)
            {
                var delivery = new InvitationDeliveryRequest(ReadReference(form, "invitationId"),
                    ReadReference(form, "deliveryEvidenceReference"));
                if (delivery.InvitationId != Guid.Empty && delivery.DeliveryEvidenceReference != Guid.Empty)
                {
                    await store.RecordDeliveryAsync(delivery, operatorId, context.RequestAborted);
                    await RenderAsync(context, message: "Delivery recorded. The applicant can now use the code on the signup page.");
                    return;
                }
            }
            else
            {
                var draft = new InvitationIssueRequest(ReadReference(form, "invitationId"),
                    ReadReference(form, "applicantId"), ReadReference(form, "contactEvidenceReference"),
                    int.TryParse(form["lifetimeMinutes"].ToString(), out var lifetime) ? lifetime : 0, null, null);
                if (draft.IsValid)
                {
                    var invitation = await InvitationOperatorCommands.IssueAsync(context, draft, operatorId, store);
                    if (invitation is null)
                        await RenderAsync(context, status: StatusCodes.Status409Conflict, message: InvitationConflict);
                    else
                        await RenderAsync(context, invitation, deliveryEvidenceReference: ReadReference(form, "deliveryEvidenceReference"));
                    return;
                }
            }
        }
        catch (Exception error) when (error is AntiforgeryValidationException or InvalidDataException)
        {
            await RenderAsync(context, status: StatusCodes.Status400BadRequest, message: InvalidForm);
            return;
        }
        catch (SqlException error) when (InvitationOperatorCommands.IsConflict(error))
        {
            await RenderAsync(context, status: StatusCodes.Status409Conflict, message: InvitationConflict);
            return;
        }

        await RenderAsync(context, status: StatusCodes.Status400BadRequest, message: InvalidForm);
    }

    private static Guid ReadReference(IFormCollection form, string name) =>
        Guid.TryParseExact(form[name].ToString(), "D", out var reference) ? reference : Guid.Empty;

    private static string LocalPath(HttpContext context, string path) =>
        context.Request.PathBase.Add(new PathString(path)).ToUriComponent();

    private static async Task RenderAsync(HttpContext context, InvitationTokenResponse? invitation = null,
        int status = StatusCodes.Status200OK, string? message = null, Guid deliveryEvidenceReference = default)
    {
        context.Response.StatusCode = status;
        context.Response.ContentType = "text/html; charset=utf-8";
        context.Response.Headers["Referrer-Policy"] = "no-referrer";
        context.Response.Headers["Content-Security-Policy"] =
            "default-src 'none'; style-src 'self'; base-uri 'none'; frame-ancestors 'none'; form-action 'self'";

        var services = context.RequestServices;
        var formToken = services.GetRequiredService<IAntiforgery>().GetAndStoreTokens(context);
        var model = new InvitationPageModel(LocalPath(context, Path), LocalPath(context, CommissioningProjectPage.Path),
            formToken, invitation?.InvitationId ?? Guid.NewGuid(), invitation?.ApplicantId ?? Guid.NewGuid(), Guid.NewGuid(),
            deliveryEvidenceReference == Guid.Empty ? Guid.NewGuid() : deliveryEvidenceReference, invitation?.Token,
            invitation?.ExpiresAtUtc, message, status >= StatusCodes.Status400BadRequest);

        await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        var markup = await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var parameters = ParameterView.FromDictionary(new Dictionary<string, object?>
            {
                [nameof(InvitationOperatorView.Model)] = model
            });
            return (await renderer.RenderComponentAsync<InvitationOperatorView>(parameters)).ToHtmlString();
        });
        await context.Response.WriteAsync(markup, context.RequestAborted);
    }
}
