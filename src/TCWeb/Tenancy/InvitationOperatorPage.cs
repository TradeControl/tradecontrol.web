using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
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

public sealed record InvitationPageModel(string Path, string HomePath, string CommissioningPath, AntiforgeryTokenSet FormToken,
    Guid InvitationId, Guid ApplicantId, Guid ContactEvidenceReference, Guid DeliveryEvidenceReference,
    string? Code, DateTimeOffset? ExpiresAtUtc, string? Message, bool HasError, bool CanSendVerification, bool Delivered, bool CanEmailInvitation);

internal sealed record InvitationPageResult(InvitationTokenResponse? Invitation = null,
    int Status = StatusCodes.Status200OK, string? Message = null, Guid DeliveryEvidenceReference = default);

internal static class InvitationOperatorPage
{
    public const string Path = "/hosting/invitations";
    public const string ConfirmDeliveryPath = Path + "/confirm-delivery";
    public const string SendVerificationPath = Path + "/send-verification";
    private const string InvalidForm = "The form could not be submitted. Check the details and try again.";
    private const string InvitationConflict = "This invitation could not be updated. Check its current status and evidence reference.";

    internal enum OperatorAction { Issue, RecordDelivery, SendVerification, Archive }

    public static bool CanOpen(HttpContext context) =>
        context.RequestServices.GetService<InvitationOperatorAccess>()?.CanManage(context) == true
        && context.RequestServices.GetService<IInvitationOperatorStore>() is not null;

    public static void Map(IEndpointRouteBuilder endpoints, InvitationOperatorAccess access)
    {
        endpoints.MapGet(Path, async context =>
        {
            if (await access.AuthoriseAsync(context, LocalPath(context, Path)) is not null)
                await RenderAsync(context, new());
        }).AllowAnonymous();
        endpoints.MapPost(Path, context => ServePostAsync(context, access, OperatorAction.Issue)).AllowAnonymous();
        endpoints.MapPost(ConfirmDeliveryPath, context => ServePostAsync(context, access, OperatorAction.RecordDelivery)).AllowAnonymous();
        endpoints.MapPost(SendVerificationPath, context => ServePostAsync(context, access, OperatorAction.SendVerification)).AllowAnonymous();
    }

    private static async Task ServePostAsync(HttpContext context, InvitationOperatorAccess access, OperatorAction action)
    {
        if (await SubmitAsync(context, access, action) is { } result)
            await RenderAsync(context, result);
    }

    internal static async Task<InvitationPageResult?> SubmitAsync(HttpContext context, InvitationOperatorAccess access, OperatorAction action)
    {
        if (await access.AuthoriseAsync(context) is not { } operatorId)
            return null;

        var request = context.Request;
        if (!request.HasFormContentType)
        {
            context.Response.StatusCode = StatusCodes.Status415UnsupportedMediaType;
            return null;
        }
        if (request.ContentLength > InvitationOperatorCommands.MaximumCommandBytes)
        {
            context.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
            return null;
        }
        if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
            limit.MaxRequestBodySize = InvitationOperatorCommands.MaximumCommandBytes;

        try
        {
            await context.RequestServices.GetRequiredService<IAntiforgery>().ValidateRequestAsync(context);
            var form = await request.ReadFormAsync(context.RequestAborted);
            if (action == OperatorAction.SendVerification)
                return await SendVerificationAsync(context, operatorId, ReadReference(form, "applicantId"));
            var store = context.RequestServices.GetRequiredService<IInvitationOperatorStore>();
            if (action == OperatorAction.Archive)
            {
                var invitationId = ReadReference(form, "invitationId");
                if (invitationId == Guid.Empty)
                    return new(Status: StatusCodes.Status400BadRequest, Message: InvalidForm);
                await store.ArchiveInvitationAsync(invitationId, operatorId, context.RequestAborted);
                return new(Message: "Invitation archived. The applicant’s signup access is closed.");
            }
            if (action == OperatorAction.RecordDelivery)
            {
                var delivery = new InvitationDeliveryRequest(ReadReference(form, "invitationId"),
                    ReadReference(form, "deliveryEvidenceReference"));
                if (delivery.InvitationId != Guid.Empty && delivery.DeliveryEvidenceReference != Guid.Empty)
                {
                    await store.RecordDeliveryAsync(delivery, operatorId, context.RequestAborted);
                    return new(Message: "Delivery recorded. The applicant can now use the code on the signup page.");
                }
            }
            else
            {
                var emailDelivery = form["deliveryMethod"] == "email";
                var recipient = form["recipientEmail"].ToString().Trim();
                var deliveryEvidence = ReadReference(form, "deliveryEvidenceReference");
                var draft = new InvitationIssueRequest(ReadReference(form, "invitationId"),
                    ReadReference(form, "applicantId"), ReadReference(form, "contactEvidenceReference"),
                    int.TryParse(form["lifetimeMinutes"].ToString(), out var lifetime) ? lifetime : 0, null, null,
                    recipient.Length == 0 ? null : recipient);
                if ((emailDelivery && (recipient.Length == 0 || deliveryEvidence == Guid.Empty)) || !draft.IsValid)
                    return new(Status: StatusCodes.Status400BadRequest,
                        Message: "Enter a valid recipient email address and check the invitation details.");
                var invitation = await InvitationOperatorCommands.IssueAsync(context, draft, operatorId, store);
                if (invitation is null)
                    return new(Status: StatusCodes.Status409Conflict, Message: InvitationConflict);
                if (emailDelivery && !invitation.Delivered)
                    return await SendInvitationAsync(context, store, invitation, recipient, operatorId, deliveryEvidence);
                return new(invitation, Message: invitation.Delivered ? "Delivery is already recorded." : null,
                    DeliveryEvidenceReference: deliveryEvidence);
            }
        }
        catch (Exception error) when (error is AntiforgeryValidationException or InvalidDataException)
        {
            return new(Status: StatusCodes.Status400BadRequest, Message: InvalidForm);
        }
        catch (SqlException error) when (InvitationOperatorCommands.IsConflict(error))
        {
            return new(Status: StatusCodes.Status409Conflict, Message: action == OperatorAction.Archive
                ? "This invitation can no longer be archived from the signup list."
                : InvitationConflict);
        }

        return new(Status: StatusCodes.Status400BadRequest, Message: InvalidForm);
    }

    private static async Task<InvitationPageResult> SendInvitationAsync(HttpContext context, IInvitationOperatorStore store,
        InvitationTokenResponse invitation, string recipient, Guid operatorId, Guid deliveryEvidence)
    {
        var services = context.RequestServices;
        var sent = false;
        try
        {
            await services.GetRequiredService<IInvitationEmailSender>().SendAsync(recipient, invitation);
            sent = true;
            await store.RecordDeliveryAsync(new(invitation.InvitationId, deliveryEvidence), operatorId, CancellationToken.None);
        }
        catch (Exception error) when (!context.RequestAborted.IsCancellationRequested)
        {
            services.GetRequiredService<ILoggerFactory>().CreateLogger(nameof(InvitationOperatorPage))
                .LogError("Invitation email or delivery recording failed ({ErrorType}).", error.GetType().Name);
            return new(invitation, Status: StatusCodes.Status503ServiceUnavailable,
                Message: sent ? "The email was sent. Use Record delivery below to activate the code."
                    : "The invitation email could not be sent. You can deliver this code manually and record delivery below.",
                DeliveryEvidenceReference: deliveryEvidence);
        }

        return new(invitation with { Delivered = true }, Message: $"Invitation sent to {recipient}.");
    }

    private static async Task<InvitationPageResult> SendVerificationAsync(HttpContext context, Guid operatorId, Guid applicantId)
    {
        if (applicantId == Guid.Empty)
            return new(Status: StatusCodes.Status400BadRequest, Message: "Enter the applicant reference.");

        var services = context.RequestServices;
        bool sent;
        try
        {
            var sender = services.GetRequiredService<ApplicantEmailVerificationSender>();
            sent = await sender.SendAsync(applicantId, operatorId, context.RequestAborted);
        }
        catch (Exception error) when (!context.RequestAborted.IsCancellationRequested)
        {
            services.GetRequiredService<ILoggerFactory>().CreateLogger(nameof(InvitationOperatorPage))
                .LogError("Applicant verification email failed ({ErrorType}).", error.GetType().Name);
            return new(Status: StatusCodes.Status503ServiceUnavailable,
                Message: "Unable to send the verification email. Check the assigned template and email settings, then try again.");
        }

        return sent ? new(Message: "Verification email sent to the application contact.")
            : new(Status: StatusCodes.Status409Conflict,
                Message: "Email verification is unavailable for this application. Check its current stage or wait 30 seconds before sending again.");
    }

    private static Guid ReadReference(IFormCollection form, string name) =>
        Guid.TryParseExact(form[name].ToString(), "D", out var reference) ? reference : Guid.Empty;

    private static string LocalPath(HttpContext context, string path) =>
        context.Request.PathBase.Add(new PathString(path)).ToUriComponent();

    internal static InvitationPageModel BuildModel(HttpContext context, InvitationPageResult result)
    {
        var invitation = result.Invitation;
        var services = context.RequestServices;
        var formToken = services.GetRequiredService<IAntiforgery>().GetAndStoreTokens(context);
        return new InvitationPageModel(LocalPath(context, Path), LocalPath(context, "/"), LocalPath(context, CommissioningProjectPage.Path),
            formToken, invitation?.InvitationId ?? Guid.NewGuid(), invitation?.ApplicantId ?? Guid.NewGuid(), Guid.NewGuid(),
            result.DeliveryEvidenceReference == Guid.Empty ? Guid.NewGuid() : result.DeliveryEvidenceReference, invitation?.Token,
            invitation?.ExpiresAtUtc, result.Message, result.Status >= StatusCodes.Status400BadRequest,
            services.GetService<IApplicantEmailVerificationIssuer>() is not null, invitation?.Delivered == true,
            services.GetService<IServiceProviderIsService>()?.IsService(typeof(IInvitationEmailSender)) == true);
    }

    private static async Task RenderAsync(HttpContext context, InvitationPageResult result)
    {
        context.Response.StatusCode = result.Status;
        context.Response.ContentType = "text/html; charset=utf-8";
        context.Response.Headers["Referrer-Policy"] = "no-referrer";
        context.Response.Headers["Content-Security-Policy"] =
            "default-src 'none'; style-src 'self'; base-uri 'none'; frame-ancestors 'none'; form-action 'self'";
        var services = context.RequestServices;
        var model = BuildModel(context, result);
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
