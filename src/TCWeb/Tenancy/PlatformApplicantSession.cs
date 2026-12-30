using System;
using System.Collections.Generic;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace TradeControl.Web.Tenancy;

public sealed record SignupJurisdiction(string Code, string Name);

internal sealed record ApplicantSignupSelection(string JurisdictionCode, string BusinessType, string Postcode,
    string? BusinessDetails = null)
{
    public const string SoleTrader = "SoleTrader";
    public const string Company = "Company";
}

internal interface IApplicantInvitationStore
{
    // An atomic claim returns the associated active applicant for one successful redemption.
    Task<Guid?> RedeemAsync(Guid invitationId, CancellationToken cancellationToken, ApplicantSignupSelection? selection = null,
        bool requireBusinessDetails = false);
    Task<bool> IsSessionActiveAsync(Guid applicantId, Guid invitationId, CancellationToken cancellationToken);
    Task<IReadOnlyList<SignupJurisdiction>> ReadSignupJurisdictionsAsync(CancellationToken cancellationToken);
    Task<bool> SubmitBusinessDetailsAsync(Guid applicantId, Guid invitationId, ApplicantSignupSelection selection,
        SignupBusinessDetails details, Guid termsVersionReference, CancellationToken cancellationToken);
}

internal static class PlatformApplicantSession
{
    public const string Path = "/applicant/session";
    public const string Scheme = "TradeControl.Platform.Applicant";
    public const string CookieName = "__Host-TCApplicant";
    public const string InvitationPurpose = "TradeControl.Platform.ApplicantInvitation.v1";
    private const string InvitationClaim = "applicant_invitation";
    private static readonly TimeSpan SessionLifetime = TimeSpan.FromMinutes(15);

    public static void AddAuthentication(IServiceCollection services) =>
        services.AddAuthentication().AddCookie(Scheme, options =>
        {
            // ASP.NET Core isolates the ticket protector by authentication scheme.
            options.Cookie.Name = CookieName;
            options.Cookie.Path = "/";
            options.Cookie.Domain = null;
            options.Cookie.HttpOnly = true;
            options.Cookie.SecurePolicy = CookieSecurePolicy.Always;
            options.Cookie.SameSite = SameSiteMode.Strict;
            options.ExpireTimeSpan = SessionLifetime;
            options.SlidingExpiration = false;
        });

    public static async Task<bool> TryHandleAsync(HttpContext context, string platformHost)
    {
        if (!context.Request.IsHttps
            || context.RequestServices.GetService<IApplicantInvitationStore>() is not { } store)
            return false;

        context.Response.Headers.CacheControl = "no-store";
        if (HttpMethods.IsGet(context.Request.Method))
        {
            var grant = await ReadGrantAsync(context);
            var authorized = grant is { } active
                && await store.IsSessionActiveAsync(active.ApplicantId, active.InvitationId, context.RequestAborted);
            context.Response.StatusCode = authorized ? StatusCodes.Status204NoContent : StatusCodes.Status401Unauthorized;
            return true;
        }

        if (!HttpMethods.IsPost(context.Request.Method))
            return false;

        context.Response.StatusCode = await RedeemAsync(context, platformHost, store, ReadBearerToken(context))
            ? StatusCodes.Status204NoContent
            : StatusCodes.Status401Unauthorized;
        return true;
    }

    public static async Task<bool> RedeemAsync(HttpContext context, string platformHost,
        IApplicantInvitationStore store, string? token, bool requireBusinessDetails = false)
    {
        if (!context.Request.IsHttps || ReadInvitation(context, platformHost, token) is not { } invitationId
            || await store.RedeemAsync(invitationId, context.RequestAborted,
                requireBusinessDetails: requireBusinessDetails) is not { } applicantId
            || applicantId == Guid.Empty)
            return false;

        await SignInAsync(context, applicantId, invitationId);
        return true;
    }

    internal static Task SignInAsync(HttpContext context, Guid applicantId, Guid invitationId)
    {
        var identity = new ClaimsIdentity(
        [
            new Claim(ClaimTypes.NameIdentifier, applicantId.ToString("D")),
            new Claim(InvitationClaim, invitationId.ToString("D"))
        ], Scheme);
        return context.SignInAsync(Scheme, new ClaimsPrincipal(identity));
    }

    public static async Task<(Guid ApplicantId, Guid InvitationId)?> ReadGrantAsync(HttpContext context)
    {
        var authenticated = await context.AuthenticateAsync(Scheme);
        if (authenticated.Succeeded
            && Guid.TryParse(authenticated.Principal.FindFirstValue(ClaimTypes.NameIdentifier), out var applicant)
            && Guid.TryParse(authenticated.Principal.FindFirstValue(InvitationClaim), out var invitation))
        {
            context.User = authenticated.Principal;
            return (applicant, invitation);
        }
        return null;
    }

    private static string? ReadBearerToken(HttpContext context)
    {
        var header = context.Request.Headers.Authorization;
        if (header.Count != 1 || header[0] is not { Length: <= 2048 } value
            || !AuthenticationHeaderValue.TryParse(value, out var parsed)
            || !string.Equals(parsed.Scheme, "Bearer", StringComparison.OrdinalIgnoreCase))
            return null;

        return parsed.Parameter;
    }

    private static Guid? ReadInvitation(HttpContext context, string platformHost, string? token)
    {
        if (token is not { Length: > 0 and <= 2041 })
            return null;

        var protector = InvitationProtector(context.RequestServices, platformHost);
        try
        {
            return Guid.TryParseExact(protector.Unprotect(token), "D", out var id) && id != Guid.Empty
                ? id
                : null;
        }
        catch (Exception exception) when (exception is CryptographicException or FormatException)
        {
            return null;
        }
    }

    public static ITimeLimitedDataProtector InvitationProtector(IServiceProvider services, string platformHost) =>
        (services.GetService<SignupInvitationKeyRing>()?.Provider ?? services.GetRequiredService<IDataProtectionProvider>())
            .CreateProtector(InvitationPurpose, platformHost).ToTimeLimitedDataProtector();
}
