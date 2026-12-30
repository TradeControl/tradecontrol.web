using System;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Routing;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace TradeControl.Web.Tenancy;

internal sealed record InvitationIssueRequest(Guid InvitationId, Guid ApplicantId, Guid ContactEvidenceReference,
    int LifetimeMinutes, Guid? SupersedesInvitationId, string? ReissueReason, string? RecipientEmail = null)
{
    public bool IsValid => InvitationId != Guid.Empty && ApplicantId != Guid.Empty
        && ContactEvidenceReference != Guid.Empty && LifetimeMinutes is >= 1 and <= 1440
        && (RecipientEmail is null || RecipientEmail.Length <= 255
            && System.Net.Mail.MailAddress.TryCreate(RecipientEmail, out var address) && address.Address == RecipientEmail)
        && (SupersedesInvitationId is null && ReissueReason is null
            || SupersedesInvitationId is { } previous && previous != Guid.Empty && previous != InvitationId
            && !string.IsNullOrWhiteSpace(ReissueReason) && ReissueReason.Length <= 160);
}

internal sealed record InvitationDeliveryRequest(Guid InvitationId, Guid DeliveryEvidenceReference);
internal sealed record ApplicantRevokeRequest(Guid ApplicantId);
internal sealed record CreateCommissioningProjectRequest(Guid ApplicantId, string? SubjectCode,
    string CommissioningReference, DateOnly ActionOn)
{
    public bool IsValid => ApplicantId != Guid.Empty && ActionOn != default
        && (SubjectCode is null || SubjectCode.Trim().Length <= 50)
        && !string.IsNullOrWhiteSpace(CommissioningReference) && CommissioningReference.Trim().Length <= 20;
}

internal sealed record CommissioningProgressRequest(Guid ApplicantId, string SubjectCode, string ProjectCode)
{
    public bool IsValid => ApplicantId != Guid.Empty
        && !string.IsNullOrWhiteSpace(SubjectCode) && SubjectCode.Length <= 50
        && !string.IsNullOrWhiteSpace(ProjectCode) && ProjectCode.Length <= 20;
}
internal sealed record ProviderBindingRequest(Guid OperationId, Guid ApplicantId, string SubjectCode,
    string ProjectCode, Guid EvidenceReference)
{
    public bool IsValid => OperationId != Guid.Empty && ApplicantId != Guid.Empty && EvidenceReference != Guid.Empty
        && !string.IsNullOrWhiteSpace(SubjectCode) && SubjectCode.Length <= 50
        && !string.IsNullOrWhiteSpace(ProjectCode) && ProjectCode.Length <= 20;
}

internal sealed record ApplicantAdvanceRequest(Guid OperationId, Guid ApplicantId, string Stage,
    Guid EvidenceReference, Guid? TermsVersionReference)
{
    public bool TryGetStage(out ApplicantOnboardingStage stage) =>
        Enum.TryParse(Stage, out stage) && Enum.IsDefined(stage) && stage != ApplicantOnboardingStage.Applied
        && string.Equals(Stage, stage.ToString(), StringComparison.Ordinal)
        && OperationId != Guid.Empty && ApplicantId != Guid.Empty && EvidenceReference != Guid.Empty
        && (stage is ApplicantOnboardingStage.BusinessReviewed or ApplicantOnboardingStage.TermsAccepted
            ? TermsVersionReference is { } terms && terms != Guid.Empty
            : TermsVersionReference is null);
}
internal sealed record InvitationTokenResponse(Guid InvitationId, Guid ApplicantId, DateTimeOffset ExpiresAtUtc, string Token,
    bool Delivered = false);
internal sealed record InvitationFormToken(string? HeaderName, string? RequestToken);

internal static class InvitationOperatorCommands
{
    private const string BasePath = "/hosting/invitations";
    internal const int MaximumCommandBytes = 4096;

    public static void AddStore(IServiceCollection services, IConfiguration configuration)
    {
        if (configuration.GetConnectionString("CommercialInvitationOperator") is not { } operatorConnection)
            return;

        if (!configuration.GetSection("InvitationOperatorAccess").Exists()
            || !configuration.GetSection(SignupInvitationKeyRing.SectionName).Exists())
        {
            throw new InvalidOperationException(
                "CommercialInvitationOperator requires invitation operator access and a shared invitation key ring.");
        }

        var database = new CommercialInvitationDatabase(operatorConnection,
            configuration["CommercialControlPlane:EnvironmentName"],
            configuration["CommercialControlPlane:DatabaseInstanceId"]);
        services.AddSingleton<IInvitationOperatorStore>(new SqlInvitationOperatorStore(database));
        services.AddSingleton<IApplicantEmailVerificationIssuer>(new SqlApplicantEmailVerificationStore(database));
        services.AddScoped<ApplicantEmailVerificationSender>();
        services.AddScoped<IInvitationEmailSender, InvitationEmailSender>();
        services.AddScoped<IProviderAgreementReader, ProviderAgreementReader>();
        services.AddScoped<ProviderCommissioningProjectCreator>();
        HostingTermsPublication.Add(services, configuration);
        services.AddSingleton(new PlatformInvitationAudience(PlatformSignupHost.CanonicalName(
            configuration["Tenancy:PlatformSignupHost"]!, configuration.GetValue<bool>("Tenancy:SharedHostEnabled"))));
    }

    public static void Map(IEndpointRouteBuilder endpoints, InvitationOperatorAccess access)
    {
        endpoints.MapGet(CommissioningProjectPage.Path, context => CommissioningProjectPage.ShowAsync(context, access))
            .AllowAnonymous();

        InvitationOperatorPage.Map(endpoints, access);

        endpoints.MapGet(BasePath + "/request-token", async context =>
        {
            if (await access.AuthoriseAsync(context) is null)
                return;
            var antiforgery = context.RequestServices.GetRequiredService<IAntiforgery>();
            var tokens = antiforgery.GetAndStoreTokens(context);
            await context.Response.WriteAsJsonAsync(new InvitationFormToken(tokens.HeaderName, tokens.RequestToken),
                context.RequestAborted);
        }).AllowAnonymous();

        endpoints.MapPost(BasePath + "/issue", context => ExecuteAsync<InvitationIssueRequest>(context, access,
            async (request, operatorId, store) =>
            {
                if (!request.IsValid)
                    return StatusCodes.Status400BadRequest;

                var invitation = await IssueAsync(context, request, operatorId, store);
                if (invitation is null)
                    return StatusCodes.Status409Conflict;
                await context.Response.WriteAsJsonAsync(invitation, context.RequestAborted);
                return StatusCodes.Status200OK;
            })).AllowAnonymous();

        endpoints.MapPost(BasePath + "/delivery", context => ExecuteAsync<InvitationDeliveryRequest>(context, access,
            async (request, operatorId, store) =>
            {
                if (request.InvitationId == Guid.Empty || request.DeliveryEvidenceReference == Guid.Empty)
                    return StatusCodes.Status400BadRequest;
                await store.RecordDeliveryAsync(request, operatorId, context.RequestAborted);
                return StatusCodes.Status204NoContent;
            })).AllowAnonymous();

        endpoints.MapPost(BasePath + "/revoke", context => ExecuteAsync<ApplicantRevokeRequest>(context, access,
            async (request, operatorId, store) =>
            {
                if (request.ApplicantId == Guid.Empty)
                    return StatusCodes.Status400BadRequest;
                await store.RevokeAsync(request.ApplicantId, operatorId, context.RequestAborted);
                return StatusCodes.Status204NoContent;
            })).AllowAnonymous();

        endpoints.MapPost("/hosting/applicants/advance", context => ExecuteAsync<ApplicantAdvanceRequest>(context, access,
            async (request, operatorId, store) =>
            {
                if (!request.TryGetStage(out var stage))
                    return StatusCodes.Status400BadRequest;
                await store.AdvanceOnboardingAsync(request, stage, operatorId, context.RequestAborted);
                return StatusCodes.Status204NoContent;
            })).AllowAnonymous();

        endpoints.MapPost("/hosting/commissioning/create", context => ExecuteAsync<CreateCommissioningProjectRequest>(
            context, access, async (request, _, store) =>
            {
                if (!request.IsValid)
                    return StatusCodes.Status400BadRequest;
                var selection = await store.ReadApprovedSignupSelectionAsync(request.ApplicantId, context.RequestAborted);
                if (selection is null || (selection.BusinessDetails is null && string.IsNullOrWhiteSpace(request.SubjectCode)))
                    return StatusCodes.Status409Conflict;
                var creator = context.RequestServices.GetRequiredService<ProviderCommissioningProjectCreator>();
                var created = await creator.CreateAsync(request, selection, context.RequestAborted);
                await context.Response.WriteAsJsonAsync(created, context.RequestAborted);
                return StatusCodes.Status200OK;
            })).AllowAnonymous();

        endpoints.MapPost("/hosting/applicants/bind-provider", context => ExecuteAsync<ProviderBindingRequest>(context, access,
            async (request, operatorId, store) =>
            {
                if (!request.IsValid)
                    return StatusCodes.Status400BadRequest;

                var provider = context.RequestServices.GetRequiredService<ITenantContext>().RequiredTenant;
                var reader = context.RequestServices.GetRequiredService<IProviderAgreementReader>();
                var keys = await reader.FindAsync(request.SubjectCode, request.ProjectCode, context.RequestAborted);
                if (keys is null)
                    return StatusCodes.Status409Conflict;

                var binding = await store.BindProviderAsync(request, provider.TenantId, keys, operatorId, context.RequestAborted);
                await context.Response.WriteAsJsonAsync(binding, context.RequestAborted);
                return StatusCodes.Status200OK;
            })).AllowAnonymous();

        endpoints.MapPost("/hosting/applicants/refresh-commissioning-progress",
            context => ExecuteAsync<CommissioningProgressRequest>(context, access, async (request, operatorId, store) =>
            {
                if (!request.IsValid)
                    return StatusCodes.Status400BadRequest;

                var provider = context.RequestServices.GetRequiredService<ITenantContext>().RequiredTenant;
                var reader = context.RequestServices.GetRequiredService<IProviderAgreementReader>();
                var progress = await reader.ReadCommissioningAsync(request.SubjectCode, request.ProjectCode,
                    context.RequestAborted);
                if (progress is null)
                    return StatusCodes.Status409Conflict;

                await store.RecordCommissioningProgressAsync(request, provider.TenantId, progress, operatorId,
                    context.RequestAborted);
                return StatusCodes.Status204NoContent;
            })).AllowAnonymous();
    }

    private static async Task ExecuteAsync<T>(HttpContext context, InvitationOperatorAccess access,
        Func<T, Guid, IInvitationOperatorStore, Task<int>> command) where T : class
    {
        if (await access.AuthoriseAsync(context) is not { } operatorId)
            return;
        if (!context.Request.HasJsonContentType())
        {
            context.Response.StatusCode = StatusCodes.Status415UnsupportedMediaType;
            return;
        }
        if (context.Request.ContentLength > MaximumCommandBytes)
        {
            context.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
            return;
        }
        if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
            limit.MaxRequestBodySize = MaximumCommandBytes;

        try
        {
            await context.RequestServices.GetRequiredService<IAntiforgery>().ValidateRequestAsync(context);
            var request = await context.Request.ReadFromJsonAsync<T>(context.RequestAborted);
            if (request is null)
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                return;
            }
            var status = await command(request, operatorId, context.RequestServices.GetRequiredService<IInvitationOperatorStore>());
            if (!context.Response.HasStarted)
                context.Response.StatusCode = status;
        }
        catch (Exception error) when (error is AntiforgeryValidationException or JsonException)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
        }
        catch (SqlException error) when (IsConflict(error))
        {
            context.Response.StatusCode = StatusCodes.Status409Conflict;
        }
    }

    internal static async Task<InvitationTokenResponse?> IssueAsync(HttpContext context, InvitationIssueRequest request,
        Guid operatorId, IInvitationOperatorStore store)
    {
        var receipt = await store.IssueAsync(request, operatorId, context.RequestAborted);
        if (receipt.Redeemed || receipt.Superseded || receipt.ExpiresAtUtc <= DateTimeOffset.UtcNow)
            return null;

        var audience = context.RequestServices.GetRequiredService<PlatformInvitationAudience>();
        var protector = PlatformApplicantSession.InvitationProtector(context.RequestServices, audience.Host);
        var token = protector.Protect(receipt.InvitationId.ToString("D"), receipt.ExpiresAtUtc);
        return new InvitationTokenResponse(receipt.InvitationId, receipt.ApplicantId, receipt.ExpiresAtUtc, token, receipt.Delivered);
    }

    internal static bool IsConflict(SqlException error) => error.Number is 51406 or 51407 or 51409 or 51412 or 51413
        or 51414 or 51416 or 51417 or 51420 or 51504 or 51508 or 51590 or >= 51592 and <= 51599
        or >= 51620 and <= 51625 or >= 51650 and <= 51659
        or 2601 or 2627;
}

internal sealed record PlatformInvitationAudience(string Host);
