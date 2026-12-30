using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using TradeControl.Web.Data;
using TradeControl.Web.Mail;

namespace TradeControl.Web.Tenancy;

internal static class ApplicantEmailVerification
{
    public const string Path = "/verify-email";
    private const string InvalidMessage = "This confirmation link is invalid or has expired. Ask for another email.";

    internal static byte[] Digest(string token) => SHA256.HashData(Encoding.ASCII.GetBytes(token));

    public static async Task<bool> TryServeAsync(HttpContext context)
    {
        var request = context.Request;
        if (!request.IsHttps || context.RequestServices.GetService<IApplicantEmailVerificationConfirmer>() is not { } store
            || (!HttpMethods.IsGet(request.Method) && !HttpMethods.IsPost(request.Method)))
            return false;

        var antiforgery = context.RequestServices.GetRequiredService<IAntiforgery>();
        if (HttpMethods.IsGet(request.Method))
        {
            var token = request.Query["token"].ToString();
            if (!IsToken(token))
            {
                await InvalidAsync(context);
                return true;
            }

            var form = antiforgery.GetAndStoreTokens(context);
            await SignupLandingPage.RenderAsync(context, new("Verify your email address",
                "Confirm the email address you supplied for your hosting application.",
                FormTokenName: form.FormFieldName, FormToken: form.RequestToken, VerificationToken: token));
            return true;
        }

        if (!request.HasFormContentType || request.ContentLength > InvitationOperatorCommands.MaximumCommandBytes)
        {
            await InvalidAsync(context);
            return true;
        }
        if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
            limit.MaxRequestBodySize = InvitationOperatorCommands.MaximumCommandBytes;

        string submittedToken;
        try
        {
            await antiforgery.ValidateRequestAsync(context);
            var form = await request.ReadFormAsync(context.RequestAborted);
            submittedToken = form["token"].ToString();
        }
        catch (Exception error) when (error is AntiforgeryValidationException or InvalidDataException)
        {
            await InvalidAsync(context);
            return true;
        }

        if (!IsToken(submittedToken)
            || await store.ConfirmAsync(Digest(submittedToken), context.RequestAborted) is not { } grant)
        {
            await InvalidAsync(context);
            return true;
        }

        await PlatformApplicantSession.SignInAsync(context, grant.ApplicantId, grant.InvitationId);
        await SignupLandingPage.RenderAsync(context, new("Email verified", "Your email address is confirmed.",
            Stage: "Email verified", StageDetail: "Your business details are next for review."));
        return true;
    }

    private static bool IsToken(string token) => token.Length == 43
        && token.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_');

    private static Task InvalidAsync(HttpContext context)
    {
        context.Response.StatusCode = StatusCodes.Status400BadRequest;
        return SignupLandingPage.RenderAsync(context, new("Email confirmation", InvalidMessage, HasError: true));
    }
}

internal sealed class ApplicantEmailVerificationSender(NodeContext node, IFileProvider files,
    IPlatformEmailSender platform, IApplicantEmailVerificationIssuer issuer, PlatformInvitationAudience audience)
    : MailService(platform)
{
    private const string TemplateCode = "hosting.email-verification";

    public async Task<bool> SendAsync(Guid applicantId, Guid operatorId, CancellationToken cancellationToken)
    {
        var document = await new TemplateManager(node, files).GetSystemTemplateAsync(TemplateCode);
        var providerName = await node.CompanyName();
        if (!File.Exists(document.TemplateFileName) || string.IsNullOrWhiteSpace(providerName)
            || (!PlatformEmailConfigured && document.Settings is null))
            throw new InvalidOperationException("The provider verification template or email transport is unavailable.");

        var token = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
        var delivery = await issuer.IssueAsync(applicantId, operatorId, ApplicantEmailVerification.Digest(token), cancellationToken);
        if (delivery is null)
            return false;

        if (PlatformEmailConfigured)
            document.Settings = null;
        document.Name = delivery.ContactName;
        document.EmailTo = delivery.EmailAddress;
        document.Subject = "Verify your email for Trade Control hosting";
        var verificationUrl = QueryHelpers.AddQueryString($"https://{audience.Host}{ApplicantEmailVerification.Path}", "token", token);
        document.Arguments.Add("ProviderName", WebUtility.HtmlEncode(providerName));
        document.Arguments.Add("ContactName", WebUtility.HtmlEncode(delivery.ContactName));
        document.Arguments.Add("VerificationUrl", WebUtility.HtmlEncode(verificationUrl));
        document.Arguments.Add("VerificationExpiry", delivery.ExpiresAtUtc.ToString("dd MMM yyyy HH:mm 'UTC'", CultureInfo.GetCultureInfo("en-GB")));
        await SendDocument(document);
        return true;
    }
}
