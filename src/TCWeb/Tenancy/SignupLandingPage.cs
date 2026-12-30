using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Mail;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Net.Http.Headers;

namespace TradeControl.Web.Tenancy;

public sealed record SignupBusinessDetails(string BusinessName = "", string BusinessAddress = "", string ContactName = "",
    string PhoneNumber = "", string EmailAddress = "")
{
    public string? MainPhoneNumber { get; init; }
    public string? MainEmailAddress { get; init; }
    public string? CompanyNumber { get; init; }
    public string? RegistryJurisdictionCode { get; init; }
    public string? VatNumber { get; init; }
    public string? WebSite { get; init; }
    public string? BusinessDescription { get; init; }
    public int? NumberOfEmployees { get; init; }
    public string? NameTitle { get; init; }
    public string? NickName { get; init; }
    public string? JobTitle { get; init; }
    public string? Department { get; init; }
    public string? MobileNumber { get; init; }
}

public sealed record SignupTerms(Guid VersionReference, Uri Url);

public sealed record SignupLandingModel(string Title, string Message, bool HasError = false, string? FormTokenName = null,
    string? FormToken = null, string? Stage = null, string? StageDetail = null,
    IReadOnlyList<SignupJurisdiction>? Jurisdictions = null, string? SelectedJurisdiction = null, string? SelectedBusinessType = null,
    string? Postcode = null, SignupBusinessDetails? BusinessDetails = null, string? VerificationToken = null,
    SignupTerms? Terms = null);

internal static class SignupLandingPage
{
    private const string HtmlType = "text/html; charset=utf-8";
    internal const string ApplicationPath = "/application";
    private const int MaximumFormBytes = 8192;
    private static readonly Regex UkPostcode = new(@"\A(?:GIR0AA|[A-Z]{1,2}[0-9](?:[0-9]|[A-Z])?[0-9][A-Z]{2})\z",
        RegexOptions.NonBacktracking);

    public static async Task<bool> TryServeAsync(HttpContext context, string platformHost)
    {
        var applicationPost = context.Request.Path == ApplicationPath && HttpMethods.IsPost(context.Request.Method);
        if (context.Request.Path == "/" || applicationPost)
            return await TryServeLandingAsync(context, platformHost, applicationPost);

        if (!HttpMethods.IsGet(context.Request.Method) && !HttpMethods.IsHead(context.Request.Method))
            return false;

        var (file, type) = context.Request.Path.Value switch
        {
            "/join.css" => ("join.css", "text/css; charset=utf-8"),
            "/join-icon.svg" => ("icon.svg", "image/svg+xml"),
            _ => (null, null)
        };
        if (file is null)
            return false;

        await using var asset = typeof(SignupLandingPage).Assembly.GetManifestResourceStream("TradeControl.Web.Join." + file)
            ?? throw new InvalidOperationException("The signup landing asset is missing from the application.");
        context.Response.ContentType = type;
        context.Response.ContentLength = asset.Length;
        context.Response.Headers.CacheControl = "no-cache";
        if (!HttpMethods.IsHead(context.Request.Method))
            await asset.CopyToAsync(context.Response.Body, context.RequestAborted);
        return true;
    }

    private static async Task<bool> TryServeLandingAsync(HttpContext context, string platformHost, bool applicationPost)
    {
        var request = context.Request;
        if (HttpMethods.IsHead(request.Method))
        {
            SetPageHeaders(context);
            return true;
        }

        var post = HttpMethods.IsPost(request.Method);
        if (!post && !HttpMethods.IsGet(request.Method))
            return false;

        if (!request.IsHttps || context.RequestServices.GetService<IApplicantInvitationStore>() is not { } store)
        {
            if (post)
                return false;
            await RenderAsync(context, new("Signup availability", "Signup is not open on this site yet."));
            return true;
        }

        var grant = await PlatformApplicantSession.ReadGrantAsync(context);
        if (post)
        {
            if (applicationPost && (grant is not { } authorized
                || !await store.IsSessionActiveAsync(authorized.ApplicantId, authorized.InvitationId, context.RequestAborted)))
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                await RenderInvitationAsync(context, "Your session has ended. Ask for a replacement invitation.", error: true);
                return true;
            }

            await SubmitAsync(context, platformHost, store, applicationPost ? grant : null);
            return true;
        }

        if (grant is { } active
            && context.RequestServices.GetService<IApplicantOnboardingReader>() is { } onboarding
            && await onboarding.ReadAsync(active.ApplicantId, active.InvitationId, context.RequestAborted) is { } progress)
        {
            if (progress.NeedsBusinessDetails)
            {
                await RenderBusinessDetailsAsync(context, await store.ReadSignupJurisdictionsAsync(context.RequestAborted), new());
                return true;
            }

            var (stage, detail) = progress.Stage switch
            {
                nameof(ApplicantOnboardingStage.Applied) =>
                    ("Application received", "Your application is waiting for email verification."),
                nameof(ApplicantOnboardingStage.EmailVerified) =>
                    ("Email verified", "Your business details are next for review."),
                nameof(ApplicantOnboardingStage.BusinessReviewed) =>
                    ("Business review complete", "Trade Control will contact you about the terms for your application."),
                nameof(ApplicantOnboardingStage.TermsAccepted) =>
                    ("Terms accepted", "Your application is waiting for final approval."),
                nameof(ApplicantOnboardingStage.CustomerApproved) =>
                    ("Application approved", "Trade Control will contact you about setting up your workspace."),
                _ => ("Progress unavailable", "Check again to see whether your application has been updated.")
            };
            if (progress.Stage == nameof(ApplicantOnboardingStage.CustomerApproved))
            {
                (stage, detail) = progress.CommissioningStage switch
                {
                    nameof(ApplicantCommissioningStage.ConfirmingPaymentArrangements) =>
                        ("Confirming payment arrangements", "Trade Control is confirming your billing arrangements."),
                    nameof(ApplicantCommissioningStage.PreparingBusinessSystem) =>
                        ("Preparing your business system", "Trade Control is setting up your workspace and administrator access."),
                    nameof(ApplicantCommissioningStage.SettingUpDns) =>
                        ("DNS setup in progress", "Trade Control is configuring your workspace address."),
                    nameof(ApplicantCommissioningStage.SecuringHostname) =>
                        ("Securing your workspace address", "Trade Control is setting up HTTPS for your workspace."),
                    nameof(ApplicantCommissioningStage.ValidatingBusinessSystem) =>
                        ("Checking your business system", "Trade Control is validating your workspace before activation."),
                    nameof(ApplicantCommissioningStage.Activated) =>
                        ("Workspace activated", "Trade Control will provide your workspace address and sign-in instructions."),
                    _ => (stage, detail)
                };
            }
            await RenderAsync(context, new("Your application", "", Stage: stage, StageDetail: detail));
            return true;
        }

        await RenderInvitationAsync(context, grant is null
            ? "Enter the code shared with you by Trade Control."
            : "Your session has ended. Ask for a new invitation to check your application.");
        return true;
    }

    private static async Task SubmitAsync(HttpContext context, string platformHost, IApplicantInvitationStore store,
        (Guid ApplicantId, Guid InvitationId)? applicationGrant)
    {
        var request = context.Request;
        if (!MediaTypeHeaderValue.TryParse(request.ContentType, out var mediaType)
            || !string.Equals(mediaType.MediaType.Value, "application/x-www-form-urlencoded", StringComparison.OrdinalIgnoreCase))
        {
            context.Response.StatusCode = StatusCodes.Status415UnsupportedMediaType;
            return;
        }
        if (request.ContentLength > MaximumFormBytes)
        {
            context.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
            return;
        }
        if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
            limit.MaxRequestBodySize = MaximumFormBytes;

        try
        {
            await context.RequestServices.GetRequiredService<IAntiforgery>().ValidateRequestAsync(context);
        }
        catch (AntiforgeryValidationException)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            if (applicationGrant is null)
                await RenderInvitationAsync(context, "The form has expired. Enter your invitation code again.", error: true);
            else
                await RenderBusinessDetailsAsync(context, await store.ReadSignupJurisdictionsAsync(context.RequestAborted),
                    new(), "The form has expired. Enter your business details again.");
            return;
        }

        var form = await request.ReadFormAsync(context.RequestAborted);
        if (applicationGrant is { } active)
        {
            await SubmitBusinessDetailsAsync(context, store, active, form);
            return;
        }

        if (ReadField(form, "invitation", 2041) is { } code && await PlatformApplicantSession.RedeemAsync(
            context, platformHost, store, code, requireBusinessDetails: true))
        {
            RedirectToLanding(context);
            return;
        }

        context.Response.StatusCode = StatusCodes.Status401Unauthorized;
        await RenderInvitationAsync(context, "We couldn't use this invitation. Check the code or ask for a replacement.", error: true);
    }

    private static async Task SubmitBusinessDetailsAsync(HttpContext context, IApplicantInvitationStore store,
        (Guid ApplicantId, Guid InvitationId) grant, IFormCollection form)
    {
        if (context.RequestServices.GetService<SignupTerms>() is not { } terms)
        {
            await RenderTermsUnavailableAsync(context);
            return;
        }

        var selectedJurisdiction = ReadField(form, "jurisdictionCode", 10);
        var businessType = ReadField(form, "businessType", 24);
        var postcode = ReadField(form, "postcode", 12);
        var employees = ReadField(form, "numberOfEmployees", 10);
        var details = new SignupBusinessDetails(ReadField(form, "businessName", 255) ?? "",
            ReadField(form, "businessAddress", 500) ?? "", ReadField(form, "contactName", 100) ?? "",
            ReadField(form, "phoneNumber", 50) ?? "", ReadField(form, "emailAddress", 255) ?? "")
        {
            MainPhoneNumber = ReadField(form, "mainPhoneNumber", 50),
            MainEmailAddress = ReadField(form, "mainEmailAddress", 255),
            CompanyNumber = ReadField(form, "companyNumber", 20),
            RegistryJurisdictionCode = ReadField(form, "registryJurisdictionCode", 10),
            VatNumber = ReadField(form, "vatNumber", 50),
            WebSite = ReadField(form, "webSite", 255),
            BusinessDescription = ReadField(form, "businessDescription", 500),
            NumberOfEmployees = int.TryParse(employees, out var count) ? count : null,
            NameTitle = ReadField(form, "nameTitle", 25),
            NickName = ReadField(form, "nickName", 100),
            JobTitle = ReadField(form, "jobTitle", 100),
            Department = ReadField(form, "department", 50),
            MobileNumber = ReadField(form, "mobileNumber", 50)
        };
        var options = await store.ReadSignupJurisdictionsAsync(context.RequestAborted);
        var jurisdiction = options.FirstOrDefault(option => option.Code == selectedJurisdiction);
        var compactPostcode = postcode?.Replace(" ", "", StringComparison.Ordinal).ToUpperInvariant();
        string? error = null;
        if (jurisdiction is null || businessType is not (ApplicantSignupSelection.SoleTrader or ApplicantSignupSelection.Company))
            error = "Select the jurisdiction and how you will operate your business.";
        else if (jurisdiction.Code != "UK" || compactPostcode is null || !UkPostcode.IsMatch(compactPostcode))
            error = "Enter a complete UK business postcode.";
        else if (details.BusinessName.Length == 0 || details.BusinessAddress.Length == 0 || details.ContactName.Length == 0
            || details.PhoneNumber.Length == 0 || !details.PhoneNumber.Any(char.IsDigit)
            || !IsEmailAddress(details.EmailAddress))
            error = "Enter your business name and address, and your contact's name, phone number and email address.";
        else if (details.MainEmailAddress is { } mainEmail && !IsEmailAddress(mainEmail))
            error = "Enter a valid main business email address or leave it blank.";
        else if (details.RegistryJurisdictionCode is { } registry && !options.Any(option => option.Code == registry))
            error = "Select an available registry jurisdiction or leave it blank.";
        else if (details.WebSite is { } website && (!Uri.TryCreate(website, UriKind.Absolute, out var uri)
            || uri.Scheme is not ("https" or "http") || string.IsNullOrEmpty(uri.Host)))
            error = "Enter a complete website address, such as https://example.com, or leave it blank.";
        else if (employees is not null && details.NumberOfEmployees is not >= 0)
            error = "Enter the number of employees as a whole number or leave it blank.";
        else if (!Guid.TryParseExact(ReadField(form, "termsVersionReference", 36), "D", out var version)
            || version != terms.VersionReference)
            error = "The hosting terms have changed. Review and accept the current terms before submitting.";
        else if (ReadField(form, "acceptTerms", 4) != "yes")
            error = "Accept the hosting terms and conditions before submitting your application.";
        else if (await store.SubmitBusinessDetailsAsync(grant.ApplicantId, grant.InvitationId,
            new(jurisdiction.Code, businessType, compactPostcode.Insert(compactPostcode.Length - 3, " ")),
            details, terms.VersionReference, context.RequestAborted))
        {
            RedirectToLanding(context);
            return;
        }

        context.Response.StatusCode = error is null ? StatusCodes.Status409Conflict : StatusCodes.Status400BadRequest;
        await RenderBusinessDetailsAsync(context, options, details,
            error ?? "We couldn't save these details. Check your application or contact Trade Control for help.",
            jurisdiction?.Code, businessType, postcode);
    }

    private static string? ReadField(IFormCollection form, string name, int maximumLength)
    {
        var values = form[name];
        return values.Count == 1 && values[0]?.Trim() is { Length: > 0 } value && value.Length <= maximumLength
            ? value : null;
    }

    private static bool IsEmailAddress(string value) =>
        MailAddress.TryCreate(value, out var email) && email.Address == value;

    private static void RedirectToLanding(HttpContext context)
    {
        context.Response.Headers.CacheControl = "no-store";
        context.Response.Headers.Location = "/";
        context.Response.StatusCode = StatusCodes.Status303SeeOther;
    }

    private static Task RenderInvitationAsync(HttpContext context, string message, bool error = false)
    {
        var tokens = context.RequestServices.GetRequiredService<IAntiforgery>().GetAndStoreTokens(context);
        return RenderAsync(context, new("Use your invitation", message, error, tokens.FormFieldName, tokens.RequestToken));
    }

    private static Task RenderBusinessDetailsAsync(HttpContext context, IReadOnlyList<SignupJurisdiction> options,
        SignupBusinessDetails details, string? error = null, string? selectedJurisdiction = null, string? selectedBusinessType = null,
        string? postcode = null)
    {
        if (options.Count == 0)
            return RenderAsync(context, new("Signup availability", "Signup is not open on this site yet."));
        if (context.RequestServices.GetService<SignupTerms>() is not { } terms)
            return RenderTermsUnavailableAsync(context);

        var tokens = context.RequestServices.GetRequiredService<IAntiforgery>().GetAndStoreTokens(context);
        return RenderAsync(context, new("Business details", error ?? "Tell us about your business and who we should contact.",
            error is not null, tokens.FormFieldName, tokens.RequestToken,
            Jurisdictions: options, SelectedJurisdiction: selectedJurisdiction, SelectedBusinessType: selectedBusinessType,
            Postcode: postcode, BusinessDetails: details, Terms: terms));
    }

    private static Task RenderTermsUnavailableAsync(HttpContext context)
    {
        context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
        return RenderAsync(context, new("Signup availability", "The hosting terms are temporarily unavailable. Try again later.", HasError: true));
    }

    internal static async Task RenderAsync(HttpContext context, SignupLandingModel model)
    {
        SetPageHeaders(context);
        var services = context.RequestServices;
        await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        var markup = await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var parameters = ParameterView.FromDictionary(
                new Dictionary<string, object?> { [nameof(JoinLanding.Model)] = model });
            var result = await renderer.RenderComponentAsync<JoinLanding>(parameters);
            return result.ToHtmlString();
        });
        await context.Response.WriteAsync(markup, context.RequestAborted);
    }

    private static void SetPageHeaders(HttpContext context)
    {
        context.Response.ContentType = HtmlType;
        context.Response.Headers.CacheControl = "no-store";
        context.Response.Headers["Referrer-Policy"] = "no-referrer";
        context.Response.Headers["Content-Security-Policy"] =
            "default-src 'none'; style-src 'self'; img-src 'self'; base-uri 'none'; frame-ancestors 'none'; form-action 'self'";
    }
}
