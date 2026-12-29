using System;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace TradeControl.Web.Tenancy;

internal enum ApplicantOnboardingStage : byte
{
    Applied = 0,
    EmailVerified = 10,
    BusinessReviewed = 20,
    TermsAccepted = 30,
    CustomerApproved = 40
}

internal enum ApplicantCommissioningStage : byte
{
    ConfirmingPaymentArrangements = 10,
    PreparingBusinessSystem = 20,
    SettingUpDns = 30,
    SecuringHostname = 40,
    ValidatingBusinessSystem = 50,
    Activated = 60
}

internal sealed record ApplicantOnboardingStatus(string Stage, Guid? TermsVersionReference,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? CommissioningStage = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool NeedsBusinessDetails = false);

internal interface IApplicantOnboardingReader
{
    Task<ApplicantOnboardingStatus?> ReadAsync(Guid applicantId, Guid invitationId, CancellationToken cancellationToken);
}

internal static class ApplicantOnboarding
{
    public const string Path = "/applicant/onboarding";

    public static async Task<bool> TryReadAsync(HttpContext context)
    {
        if (!context.Request.IsHttps || !HttpMethods.IsGet(context.Request.Method)
            || context.RequestServices.GetService<IApplicantOnboardingReader>() is not { } reader)
            return false;

        context.Response.Headers.CacheControl = "no-store";
        var grant = await PlatformApplicantSession.ReadGrantAsync(context);
        if (grant is not { } active
            || await reader.ReadAsync(active.ApplicantId, active.InvitationId, context.RequestAborted) is not { } status)
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return true;
        }

        await context.Response.WriteAsJsonAsync(status, context.RequestAborted);
        return true;
    }
}
