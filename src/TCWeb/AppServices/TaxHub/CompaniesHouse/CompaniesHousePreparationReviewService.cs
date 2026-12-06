using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using TradeControl.Tax.UK.Adapters.TradeControl.Data;
using TradeControl.Tax.UK.Adapters.TradeControl.Readers;
using TradeControl.Tax.UK.Application.DataProvision;
using TradeControl.Tax.UK.Application.Preparation;
using TradeControl.Tax.UK.Application.StatutoryEvidence;
using TradeControl.Tax.UK.Company.Statutory;
using TradeControl.Tax.UK.CompaniesHouse.Accounts.Tis6_0;
using TradeControl.Web.Data;
using TradeControl.Web.Models;
using TradeControl.Web.Pages.Tax.Hub.Models;
using TradeControl.Web.Tenancy;

namespace TradeControl.Web.AppServices.TaxHub.CompaniesHouse;

public sealed record CompaniesHouseDirectorAdvanceReview(
    string DirectorName,
    decimal OpeningBalance,
    decimal Advances,
    decimal Repayments,
    decimal ClosingBalance,
    string Terms);

public sealed record CompaniesHouseAccountsRevisionReview(
    string AcceptedConversationReference,
    string NonComplianceStatement,
    string SignificantAmendmentsStatement);

public sealed record CompaniesHousePreparationInput(
    DateOnly PeriodEnd,
    DateOnly ApprovedOn,
    string SigningDirectorName,
    string PrincipalActivity,
    string AccountingPolicies,
    int AverageEmployees,
    bool ConfirmsNoMaterialCommitmentsOrContingencies,
    IReadOnlyList<CompaniesHouseDirectorAdvanceReview> DirectorAdvances,
    CompaniesHouseAccountsRevisionReview? Revision = null);

public sealed record CompaniesHousePreparedReview(
    string Reference,
    string DocumentSha256,
    string PackageSha256,
    CategoryTreeSealEvidence CategoryTree,
    DateTimeOffset ExpiresAtUtc,
    string DocumentPath,
    string DownloadPath,
    string PdfPath,
    CompaniesHouseRevisionComparison? RevisionComparison = null);

public sealed record CompaniesHouseRevisionValueDifference(
    string Label, decimal Original, decimal Revised);

public sealed record CompaniesHouseRevisionComparison(
    string OriginalConversationReference,
    string OriginalFullAccountsSha256,
    string RevisedFullAccountsSha256,
    IReadOnlyList<CompaniesHouseRevisionValueDifference> Differences);

public sealed record CompaniesHouseResumablePreparation(
    CompaniesHousePreparedReview Preparation,
    CompaniesHousePreparationInput Input,
    CompaniesHouseApprovalReview? Approval);

public sealed record CompaniesHouseReviewDocument(string MediaType, byte[] Bytes, string Sha256);
public sealed record CompaniesHouseOfficialTestSubmittedDocument(byte[] Bytes, string Sha256,
    string SubmissionNumber, DateTimeOffset SubmittedAtUtc);

internal sealed class CompaniesHousePreparationInvalidatedException(string message)
    : InvalidOperationException(message);

internal sealed class CompaniesHousePreparationStaleException(string message)
    : InvalidOperationException(message);

public sealed record CompaniesHouseApprovalReview(
    string Reference,
    string PreparationReference,
    string DeclarationVersion,
    string DeclarationSha256,
    string DocumentSha256,
    string PackageSha256,
    string ApprovedBy,
    DateTimeOffset ApprovedAtUtc);

public static class CompaniesHouseApprovalDeclaration
{
    public const string Version = "CH-ACCOUNTS-APPROVAL-1";
    public const string Text = "I confirm that I have reviewed the exact accounts identified by the document " +
        "and package SHA-256 values. I am authorised by the company to approve these accounts for filing. " +
        "I understand that this approval records an internal decision only: it does not submit the accounts " +
        "or indicate acceptance by Companies House.";

    public static string Sha256 => Convert.ToHexString(
        SHA256.HashData(Encoding.UTF8.GetBytes(Text)));
}

public interface ICompaniesHousePreparationReviewService
{
    Task<CompaniesHousePreparedReview> PrepareAsync(short yearNumber, DateTime selectedPeriodStart,
        CompaniesHousePreparationInput input, CancellationToken cancellationToken = default);
    Task<CompaniesHousePreparedReview> PrepareAsync(ClaimsPrincipal principal, short yearNumber,
        DateTime selectedPeriodStart, CompaniesHousePreparationInput input,
        CancellationToken cancellationToken = default);
    Task<CompaniesHousePreparedReview> PrepareAmendedAsync(short yearNumber,
        DateTime selectedPeriodStart, CompaniesHousePreparationInput input,
        CancellationToken cancellationToken = default);
    Task<CompaniesHousePreparedReview> PrepareAmendedAsync(ClaimsPrincipal principal,
        short yearNumber, DateTime selectedPeriodStart, CompaniesHousePreparationInput input,
        CancellationToken cancellationToken = default);
    Task<CompaniesHouseResumablePreparation?> ResumeAsync(DateOnly periodEnd,
        CancellationToken cancellationToken = default);
    Task<CompaniesHouseResumablePreparation?> ResumeAsync(ClaimsPrincipal principal,
        DateOnly periodEnd, CancellationToken cancellationToken = default);
    Task DiscardAsync(string preparationReference,
        CancellationToken cancellationToken = default);
    Task DiscardAsync(ClaimsPrincipal principal, string preparationReference,
        CancellationToken cancellationToken = default);
    Task<CompaniesHouseReviewDocument> ReadDocumentAsync(string preparationReference,
        CancellationToken cancellationToken = default);
    Task<CompaniesHouseOfficialTestSubmittedDocument> ReadOfficialTestSubmittedDocumentAsync(
        string preparationReference, CancellationToken cancellationToken = default);
    Task<CompaniesHouseApprovalReview> ApproveAsync(string preparationReference,
        string declarationVersion, bool declarationsConfirmed,
        CancellationToken cancellationToken = default);
    Task<CompaniesHouseApprovalReview> ApproveAsync(ClaimsPrincipal principal,
        string preparationReference, string declarationVersion, bool declarationsConfirmed,
        CancellationToken cancellationToken = default);
}

internal sealed class CompaniesHousePreparationReviewService(
    NodeContext nodeContext,
    ICompaniesHouseReadinessService readinessService,
    ICompaniesHouseWorkflowIdentityAccessor identityAccessor,
    ICompaniesHouseWorkflowStore workflowStore,
    ICompaniesHouseProtectedContentStore contentStore,
    ICompaniesHouseFilingAuthorisationPolicy filingAuthorisationPolicy,
    ICategoryTreeStatutoryEvidenceSource categoryTreeEvidence,
    ICategoryTreeSubmissionLockService submissionLocks,
    IHttpContextAccessor httpContextAccessor,
    IOptions<CompaniesHouseProductHostOptions> hostOptions,
    IBusinessClock businessClock,
    TimeProvider timeProvider) : ICompaniesHousePreparationReviewService
{
    private const string DatasetKey = "UK-CO-ACCTS-2026";
    private const string ReviewSubmissionNumber = "000000";
    private static readonly JsonSerializerOptions ReviewJson = new(JsonSerializerDefaults.Web);

    public Task<CompaniesHousePreparedReview> PrepareAsync(short yearNumber,
        DateTime selectedPeriodStart, CompaniesHousePreparationInput input,
        CancellationToken cancellationToken = default) =>
        PrepareAsync(RequiredPrincipal(), yearNumber, selectedPeriodStart, input, cancellationToken);

    public Task<CompaniesHousePreparedReview> PrepareAsync(ClaimsPrincipal principal,
        short yearNumber, DateTime selectedPeriodStart, CompaniesHousePreparationInput input,
        CancellationToken cancellationToken = default)
    {
        if (input?.Revision is not null)
            throw new InvalidOperationException(
                "Revised accounts must be prepared through the explicit amendment journey.");
        return PrepareCoreAsync(principal, yearNumber, selectedPeriodStart, input!, false,
            cancellationToken);
    }

    public Task<CompaniesHousePreparedReview> PrepareAmendedAsync(short yearNumber,
        DateTime selectedPeriodStart, CompaniesHousePreparationInput input,
        CancellationToken cancellationToken = default) =>
        PrepareAmendedAsync(RequiredPrincipal(), yearNumber, selectedPeriodStart, input,
            cancellationToken);

    public Task<CompaniesHousePreparedReview> PrepareAmendedAsync(ClaimsPrincipal principal,
        short yearNumber, DateTime selectedPeriodStart, CompaniesHousePreparationInput input,
        CancellationToken cancellationToken = default)
    {
        if (input?.Revision is null)
            throw new InvalidOperationException(
                "The amendment journey requires an accepted predecessor and correction statements.");
        ArgumentNullException.ThrowIfNull(principal);
        if (!filingAuthorisationPolicy.CanApproveAccounts(principal))
            throw new UnauthorizedAccessException(
                "Preparing revised Companies House accounts requires Administrator or Manager permission.");
        return PrepareCoreAsync(principal, yearNumber, selectedPeriodStart, input, true,
            cancellationToken);
    }

    private async Task<CompaniesHousePreparedReview> PrepareCoreAsync(ClaimsPrincipal principal,
        short yearNumber, DateTime selectedPeriodStart, CompaniesHousePreparationInput input,
        bool amendmentExpected, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (!hostOptions.Value.Enabled)
            throw new InvalidOperationException("Companies House exact-document preparation is unavailable.");

        var identity = await identityAccessor.GetRequiredAsync(principal, cancellationToken);
        var readiness = await readinessService.AssessAsync(yearNumber, selectedPeriodStart, cancellationToken);
        if (!readiness.IsEligible)
            throw new InvalidOperationException("The selected accounting year no longer passes Companies House readiness.");

        var draft = ToDraft(input);
        var errors = CompaniesHouseFilingInputReview.Validate(draft,
            businessClock.Today);
        if (errors.Count != 0)
            throw new InvalidOperationException(string.Join(" ", errors));
        if (amendmentExpected)
            ValidateRevision(input.Revision!);

        var period = await ResolvePeriodAsync(yearNumber, cancellationToken);
        if (period.Current.End != input.PeriodEnd
            || selectedPeriodStart.Date != period.LastPeriodStart.ToDateTime(TimeOnly.MinValue))
            throw new InvalidOperationException("The reviewed accounting period no longer matches the selected closed year end.");

        var categoryTreeBefore = await categoryTreeEvidence.ReadActiveAsync(cancellationToken);

        var connectionString = nodeContext.Database.GetConnectionString();
        if (string.IsNullOrWhiteSpace(connectionString))
            throw new InvalidOperationException("The statutory accounting source is unavailable.");

        var asOfDate = period.Current.End;
        var context = await new TcStatutoryContextReader(new ConnectionFactory(), connectionString)
            .ReadAsync(asOfDate, cancellationToken);
        var companyNumber = CompaniesHouseReadinessService.NormalizeCompanyNumber(
            context.Identity.CompanyNumber);
        if (companyNumber.Length != 8 || !companyNumber.All(char.IsAsciiLetterOrDigit))
            throw new InvalidOperationException("The server-derived Companies House registration cannot be normalised to the required eight-character form.");

        var companyIdentitySha256 = CompaniesHouseFilingIdentity.Company(
            identity.TenantReference, companyNumber);
        var originalLogicalFilingIdentity = CompaniesHouseFilingIdentity.Logical(identity.TenantReference,
            companyIdentitySha256, period.Current.Start, period.Current.End,
            CompaniesHouseProductPolicy.SupportedFilingProfile);
        var logicalFilingIdentity = originalLogicalFilingIdentity;
        CompaniesHouseConversationRecord? amendedConversation = null;
        if (input.Revision is { } revision)
        {
            amendedConversation = await workflowStore.GetConversationAsync(identity.TenantReference,
                revision.AcceptedConversationReference, cancellationToken)
                ?? throw new InvalidOperationException(
                    "The accepted Companies House filing selected for correction was not found.");
            if (amendedConversation.State != CompaniesHouseConversationState.Accepted
                || amendedConversation.RecoveryRequired
                || !string.Equals(amendedConversation.CompanyIdentitySha256,
                    companyIdentitySha256, StringComparison.Ordinal))
                throw new InvalidOperationException(
                    "Only an accepted filing for this company can be corrected.");
            var amendedApproval = await workflowStore.GetApprovalAsync(identity.TenantReference,
                amendedConversation.ApprovalReference, cancellationToken)
                ?? throw new InvalidOperationException(
                    "The accepted filing selected for correction has no retained approval.");
            if (amendedApproval.PeriodStart != period.Current.Start
                || amendedApproval.PeriodEnd != period.Current.End
                || !string.Equals(amendedApproval.FilingProfile,
                    CompaniesHouseProductPolicy.SupportedFilingProfile, StringComparison.Ordinal))
                throw new InvalidOperationException(
                    "The accepted filing selected for correction does not match this accounting period and profile.");
            logicalFilingIdentity = CompaniesHouseFilingIdentity.Amendment(
                originalLogicalFilingIdentity, amendedConversation.Reference);
        }
        var existingConversation = await workflowStore.GetActiveConversationAsync(
            identity.TenantReference, logicalFilingIdentity, cancellationToken);
        var priorConversation = existingConversation ??
            (await workflowStore.ListConversationsAsync(identity.TenantReference,
                companyIdentitySha256, cancellationToken))
            .FirstOrDefault(item => string.Equals(item.LogicalFilingIdentity,
                logicalFilingIdentity, StringComparison.Ordinal));
        if (priorConversation is not null)
            throw new InvalidOperationException(
                "A Companies House filing conversation already exists for this company and accounting period. Continue that filing instead of preparing another submission.");

        var taxReader = new TcBusinessTaxReader(new ConnectionFactory());
        var taxOnProfit = await ReadTaxOnProfitAsync(taxReader, connectionString,
            period.Current, period.IsFirstAccountsPeriod, period.IncorporationDate,
            categoryTreeBefore.VersionId, cancellationToken);
        decimal? comparativeTaxOnProfit = period.Comparative is null
            ? null
            : await ReadTaxOnProfitAsync(taxReader, connectionString, period.Comparative,
                false, period.IncorporationDate, categoryTreeBefore.VersionId, cancellationToken);
        var request = new CompanyProjectionRequest(
            asOfDate,
            period.Current,
            period.Comparative,
            period.Comparative is null,
            new(companyNumber, true, true, taxOnProfit, comparativeTaxOnProfit,
                input.PrincipalActivity, input.AccountingPolicies, input.AverageEmployees,
                input.DirectorAdvances.Select(item => new DirectorAdvanceDraft(
                    item.DirectorName, item.OpeningBalance, item.Advances, item.Repayments,
                    item.ClosingBalance, item.Terms)).ToArray(),
                [], input.ApprovedOn, identity.ActorReference, input.SigningDirectorName));

        var source = await new TcCompanyStatutorySourceReader(new ConnectionFactory(), connectionString)
            .ReadAsync(request, cancellationToken);
        var accounts = new CompanyAccountsPopulator().Populate(source, new(true, true));
        accounts = ApplyRevision(accounts, input, period.Current);
        var accountsPreparer = new CompanyAccountsPreparer();
        var preparedAccounts = accountsPreparer.Prepare(accounts, true,
            $"{source.Identity.SubjectName} statutory accounts",
            $"{source.Identity.SubjectCode}-filleted-accounts.xhtml", source.Versions);
        if (preparedAccounts.Artifact.HasErrors)
            throw new InvalidOperationException(BlockingFindings(
                "The exact statutory accounts document contains blocking findings",
                preparedAccounts.Artifact.Findings));
        var fullAccounts = accountsPreparer.Prepare(accounts, false,
            $"{source.Identity.SubjectName} statutory accounts",
            $"{source.Identity.SubjectCode}-full-accounts.xhtml", source.Versions);
        if (fullAccounts.Artifact.HasErrors)
            throw new InvalidOperationException(BlockingFindings(
                "The exact full statutory accounts document contains blocking findings",
                fullAccounts.Artifact.Findings));

        var package = new CompaniesHouseAccountsPreparer().Prepare(accounts, preparedAccounts,
            ReviewSubmissionNumber, new(true, true, true), "TIS-6.0",
            businessClock.Today, false, source.Versions);
        if (package.Transmission.HasErrors)
            throw new InvalidOperationException(BlockingFindings(
                "The credential-free Companies House review package contains blocking findings",
                package.Transmission.Findings));

        var categoryTreeAfter = await categoryTreeEvidence.ReadActiveAsync(cancellationToken);
        if (categoryTreeBefore != categoryTreeAfter)
            throw new InvalidOperationException(
                "The active Category Tree changed while the accounts were being prepared. Prepare them again.");

        var document = package.Documents.Single().Artifact;
        var reviewedInputBytes = JsonSerializer.SerializeToUtf8Bytes(input, ReviewJson);
        var retainedDocument = await contentStore.WriteAsync(identity.TenantReference,
            "accounts-document", document.Content.ToArray(), cancellationToken);
        var retainedPackage = await contentStore.WriteAsync(identity.TenantReference,
            "accounts-package-preview", package.Transmission.Content.ToArray(), cancellationToken);
        var retainedFullAccounts = await contentStore.WriteAsync(identity.TenantReference,
            "full-accounts-document", fullAccounts.Artifact.Content.ToArray(), cancellationToken);
        var retainedInput = await contentStore.WriteAsync(identity.TenantReference,
            "reviewed-input", reviewedInputBytes, cancellationToken);
        if (!string.Equals(retainedDocument.Sha256, document.Sha256, StringComparison.Ordinal)
            || !string.Equals(retainedPackage.Sha256, package.Transmission.Sha256, StringComparison.Ordinal)
            || !string.Equals(retainedFullAccounts.Sha256, fullAccounts.Artifact.Sha256,
                StringComparison.Ordinal)
            || !string.Equals(retainedInput.Sha256,
                Convert.ToHexString(SHA256.HashData(reviewedInputBytes)), StringComparison.Ordinal))
            throw new InvalidOperationException("Protected Companies House evidence changed during retention.");

        CompaniesHouseRevisionComparison? revisionComparison = null;
        if (amendedConversation is not null)
        {
            var originalApproval = await workflowStore.GetApprovalAsync(identity.TenantReference,
                amendedConversation.ApprovalReference, cancellationToken)
                ?? throw new InvalidOperationException(
                    "The accepted filing selected for correction has no retained approval.");
            var originalPreparation = await workflowStore.GetPreparationAsync(identity.TenantReference,
                originalApproval.PreparationReference, cancellationToken)
                ?? throw new InvalidOperationException(
                    "The accepted filing selected for correction has no retained preparation.");
            if (string.IsNullOrWhiteSpace(originalPreparation.FullAccountsSha256)
                || string.IsNullOrWhiteSpace(originalPreparation.ProtectedFullAccountsReference))
                throw new InvalidOperationException(
                    "The accepted filing selected for correction has no retained full-accounts evidence.");
            var originalFullAccounts = await contentStore.ReadAsync(identity.TenantReference,
                originalPreparation.ProtectedFullAccountsReference,
                originalPreparation.FullAccountsSha256, cancellationToken);
            revisionComparison = CompareRevision(amendedConversation.Reference,
                originalFullAccounts, retainedFullAccounts, period.Current.End);
        }

        var now = timeProvider.GetUtcNow();
        var reference = $"chp1-{Guid.NewGuid():N}";
        var snapshot = Snapshot(source.Versions);
        var accountsSnapshotSha256 = CompaniesHouseAccountsSnapshot.Create(
            companyIdentitySha256, period.Current.Start, period.Current.End,
            CompaniesHouseProductPolicy.SupportedFilingProfile, snapshot,
            retainedInput.Sha256, document.Sha256, fullAccounts.Artifact.Sha256,
            categoryTreeAfter);
        var preparation = new CompaniesHousePreparationRecord(
            reference,
            identity.TenantReference,
            identity.ReportingSubjectReference,
            identity.ActorReference,
            companyIdentitySha256,
            CompaniesHouseReadinessService.MaskCompanyNumber(companyNumber),
            period.Current.Start,
            period.Current.End,
            CompaniesHouseProductPolicy.SupportedFilingProfile,
            "TradeControl",
            DatasetKey,
            snapshot,
            document.Sha256,
            package.Transmission.Sha256,
            retainedDocument.Reference,
            retainedPackage.Reference,
            now,
            now.Add(CompaniesHouseProductPolicy.PreparationLifetime),
            yearNumber,
            DateOnly.FromDateTime(selectedPeriodStart),
            retainedInput.Sha256,
            retainedInput.Reference,
            fullAccounts.Artifact.Sha256,
            retainedFullAccounts.Reference,
            accountsSnapshotSha256,
            categoryTreeAfter,
            AmendsConversationReference: amendedConversation?.Reference,
            RevisionComparison: revisionComparison);
        await workflowStore.AddPreparationAsync(preparation, cancellationToken);
        var submissionLock = CompaniesHouseCategoryTreeLock.From(preparation);
        try
        {
            await submissionLocks.AcquireAsync(submissionLock, cancellationToken);
        }
        catch (SqlException exception) when (exception.Number == 51178)
        {
            await InvalidatePreparationAsync(preparation,
                "Another statutory workflow already owns the active Category Tree submission lock.",
                cancellationToken);
            throw new InvalidOperationException(
                "The active Category Tree is reserved by another statutory filing. Resume or resolve that filing before preparing new accounts.",
                exception);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            await InvalidatePreparationAsync(preparation,
                "The Category Tree submission lock could not be established conclusively.",
                cancellationToken);
            try
            {
                await submissionLocks.ReleaseAsync(submissionLock, cancellationToken);
            }
            catch (Exception releaseException) when (releaseException is not OperationCanceledException)
            {
                throw new InvalidOperationException(
                    "Accounts preparation could not establish or safely release the Category Tree submission lock. Recovery review is required before another filing is prepared.",
                    new AggregateException(exception, releaseException));
            }

            throw new InvalidOperationException(
                "Accounts preparation could not reserve the Category Tree. No accounts were exposed for approval; prepare them again.",
                exception);
        }

        return new(reference, document.Sha256, package.Transmission.Sha256, categoryTreeAfter,
            now.Add(CompaniesHouseProductPolicy.PreparationLifetime),
            $"/TaxHub/CompaniesHouse/Preparation/{reference}/Document",
            $"/TaxHub/CompaniesHouse/Preparation/{reference}/Download",
            $"/TaxHub/CompaniesHouse/Preparation/{reference}/Draft.pdf",
            revisionComparison);
    }

    public async Task<CompaniesHouseResumablePreparation?> ResumeAsync(DateOnly periodEnd,
        CancellationToken cancellationToken = default) =>
        await ResumeAsync(RequiredPrincipal(), periodEnd, cancellationToken);

    public async Task<CompaniesHouseResumablePreparation?> ResumeAsync(
        ClaimsPrincipal principal, DateOnly periodEnd,
        CancellationToken cancellationToken = default)
    {
        var identity = await identityAccessor.GetRequiredAsync(principal, cancellationToken);
        var preparation = await workflowStore.GetLatestResumablePreparationAsync(
            identity.TenantReference, identity.ReportingSubjectReference, periodEnd,
            cancellationToken);
        if (preparation is null)
            return null;
        if (!string.Equals(preparation.PrincipalReference, identity.ReportingSubjectReference,
                StringComparison.Ordinal))
            throw new UnauthorizedAccessException(
                "The Companies House preparation belongs to another reporting subject.");
        if (preparation.InvalidatedAtUtc.HasValue)
            return null;
        if (string.IsNullOrWhiteSpace(preparation.ReviewedInputSha256)
            || string.IsNullOrWhiteSpace(preparation.ProtectedInputReference)
            || preparation.CategoryTree is null)
            throw new InvalidOperationException(
                "The retained Companies House draft predates resumable preparation and must be discarded by support.");

        var retainedInput = await contentStore.ReadAsync(identity.TenantReference,
            preparation.ProtectedInputReference, preparation.ReviewedInputSha256,
            cancellationToken);
        var input = JsonSerializer.Deserialize<CompaniesHousePreparationInput>(retainedInput.Bytes,
                ReviewJson)
            ?? throw new InvalidOperationException(
                "The retained Companies House filing inputs are invalid.");
        if (input.PeriodEnd != preparation.PeriodEnd)
            throw new InvalidOperationException(
                "The retained Companies House draft does not match its accounting period.");

        var approval = await workflowStore.GetApprovalForPreparationAsync(
            identity.TenantReference, preparation.Reference, cancellationToken);
        return new(ToPreparedReview(preparation), input,
            approval is null ? null : ToApprovalReview(approval));
    }

    public async Task DiscardAsync(string preparationReference,
        CancellationToken cancellationToken = default) =>
        await DiscardAsync(RequiredPrincipal(), preparationReference, cancellationToken);

    public async Task DiscardAsync(ClaimsPrincipal principal, string preparationReference,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(preparationReference) || preparationReference.Length > 64)
            throw new ArgumentException("A valid preparation reference is required.",
                nameof(preparationReference));

        ArgumentNullException.ThrowIfNull(principal);
        if (!filingAuthorisationPolicy.CanApproveAccounts(principal))
            throw new UnauthorizedAccessException(
                "Discarding a Companies House draft requires Administrator or Manager permission.");

        var identity = await identityAccessor.GetRequiredAsync(principal, cancellationToken);
        var preparation = await workflowStore.GetPreparationAsync(identity.TenantReference,
            preparationReference, cancellationToken)
            ?? throw new KeyNotFoundException("The Companies House preparation was not found.");
        if (!string.Equals(preparation.PrincipalReference, identity.ReportingSubjectReference,
                StringComparison.Ordinal))
            throw new UnauthorizedAccessException(
                "The Companies House preparation belongs to another reporting subject.");
        if (preparation.InvalidatedAtUtc.HasValue)
            return;
        if (await workflowStore.GetApprovalForPreparationAsync(identity.TenantReference,
                preparation.Reference, cancellationToken) is not null)
            throw new InvalidOperationException(
                "Approved Companies House accounts cannot be discarded.");

        await InvalidatePreparationAsync(preparation,
            $"Unapproved draft discarded by {identity.ActorReference}.", cancellationToken);
        try
        {
            await submissionLocks.ReleaseAsync(CompaniesHouseCategoryTreeLock.From(preparation),
                cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            throw new InvalidOperationException(
                "The draft was invalidated, but its Category Tree reservation could not be released. Recovery review is required.",
                exception);
        }
    }

    public async Task<CompaniesHouseReviewDocument> ReadDocumentAsync(string preparationReference,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(preparationReference))
            throw new ArgumentException("A preparation reference is required.", nameof(preparationReference));
        var identity = await identityAccessor.GetRequiredAsync(cancellationToken);
        var preparation = await workflowStore.GetPreparationAsync(identity.TenantReference,
            preparationReference, cancellationToken)
            ?? throw new KeyNotFoundException("The Companies House preparation was not found.");
        if (!string.Equals(preparation.PrincipalReference, identity.ReportingSubjectReference,
                StringComparison.Ordinal))
            throw new UnauthorizedAccessException("The Companies House preparation belongs to another reporting subject.");
        if (preparation.ExpiresAtUtc <= timeProvider.GetUtcNow())
            throw new InvalidOperationException("The Companies House preparation has expired and must be regenerated.");

        var document = await contentStore.ReadAsync(identity.TenantReference,
            preparation.ProtectedDocumentReference, preparation.DocumentSha256, cancellationToken);
        // Preserve the exact retained iXBRL bytes and digest, while presenting them through the
        // sandboxed browser review surface as HTML. Chromium treats application/xhtml+xml as a
        // downloadable/blocked resource in this authenticated iframe configuration.
        return new("text/html; charset=utf-8", document.Bytes, document.Sha256);
    }

    public async Task<CompaniesHouseOfficialTestSubmittedDocument> ReadOfficialTestSubmittedDocumentAsync(
        string preparationReference, CancellationToken cancellationToken = default)
    {
        if (hostOptions.Value.DispatchMode != CompaniesHouseDispatchMode.OfficialTestSingleSend)
            throw new InvalidOperationException("An official-test submitted copy is unavailable in this environment.");
        if (string.IsNullOrWhiteSpace(preparationReference) || preparationReference.Length > 64)
            throw new ArgumentException("A valid preparation reference is required.", nameof(preparationReference));

        var identity = await identityAccessor.GetRequiredAsync(cancellationToken);
        var preparation = await workflowStore.GetPreparationAsync(identity.TenantReference,
            preparationReference, cancellationToken)
            ?? throw new KeyNotFoundException("The Companies House preparation was not found.");
        if (!string.Equals(preparation.PrincipalReference, identity.ReportingSubjectReference,
                StringComparison.Ordinal))
            throw new UnauthorizedAccessException("The Companies House preparation belongs to another reporting subject.");
        var approval = await workflowStore.GetApprovalForPreparationAsync(identity.TenantReference,
            preparation.Reference, cancellationToken)
            ?? throw new InvalidOperationException("The exact accounts have not been approved.");
        var conversation = (await workflowStore.ListConversationsAsync(identity.TenantReference,
                preparation.CompanyIdentitySha256, cancellationToken))
            .FirstOrDefault(value => string.Equals(value.ApprovalReference, approval.Reference,
                StringComparison.Ordinal))
            ?? throw new InvalidOperationException("No Companies House submission exists for these accounts.");
        if (!string.Equals(conversation.ApprovalReference, approval.Reference, StringComparison.Ordinal)
            || conversation.State is not (CompaniesHouseConversationState.Acknowledged
                or CompaniesHouseConversationState.Pending or CompaniesHouseConversationState.Parked
                or CompaniesHouseConversationState.Accepted)
            || string.IsNullOrWhiteSpace(conversation.SubmissionNumber)
            || string.IsNullOrWhiteSpace(conversation.LastRequestSha256)
            || string.IsNullOrWhiteSpace(conversation.LastResponseSha256))
            throw new InvalidOperationException(
                "The official-test submission has not received a safely classified acknowledgement.");
        if (!string.Equals(conversation.DocumentSha256, preparation.DocumentSha256, StringComparison.Ordinal)
            || !string.Equals(conversation.PackageSha256, preparation.PackageSha256, StringComparison.Ordinal))
            throw new InvalidOperationException("The acknowledged submission no longer matches the retained accounts.");

        var document = await contentStore.ReadAsync(identity.TenantReference,
            preparation.ProtectedDocumentReference, preparation.DocumentSha256, cancellationToken);
        return new(document.Bytes, document.Sha256, conversation.SubmissionNumber,
            conversation.AcknowledgedAtUtc ?? conversation.UpdatedAtUtc);
    }

    public async Task<CompaniesHouseApprovalReview> ApproveAsync(string preparationReference,
        string declarationVersion, bool declarationsConfirmed,
        CancellationToken cancellationToken = default) =>
        await ApproveAsync(RequiredPrincipal(), preparationReference, declarationVersion,
            declarationsConfirmed, cancellationToken);

    public async Task<CompaniesHouseApprovalReview> ApproveAsync(ClaimsPrincipal principal,
        string preparationReference, string declarationVersion, bool declarationsConfirmed,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(preparationReference) || preparationReference.Length > 64)
            throw new ArgumentException("A valid preparation reference is required.", nameof(preparationReference));
        if (!string.Equals(declarationVersion, CompaniesHouseApprovalDeclaration.Version,
                StringComparison.Ordinal))
            throw new InvalidOperationException("The approval declaration changed. Review it again.");
        if (!declarationsConfirmed)
            throw new InvalidOperationException("Confirm the approval declaration before continuing.");

        ArgumentNullException.ThrowIfNull(principal);
        if (!filingAuthorisationPolicy.CanApproveAccounts(principal))
            throw new UnauthorizedAccessException(
                "Companies House accounts approval requires Administrator or Manager permission.");

        var identity = await identityAccessor.GetRequiredAsync(principal, cancellationToken);
        var preparation = await workflowStore.GetPreparationAsync(identity.TenantReference,
            preparationReference, cancellationToken)
            ?? throw new KeyNotFoundException("The Companies House preparation was not found.");
        EnsurePreparationOwnerAndLifetime(preparation, identity);

        var existing = await workflowStore.GetApprovalForPreparationAsync(identity.TenantReference,
            preparationReference, cancellationToken);
        if (existing is not null)
        {
            if (!string.Equals(existing.DeclarationVersion, CompaniesHouseApprovalDeclaration.Version,
                    StringComparison.Ordinal)
                || !string.Equals(existing.DeclarationSha256, CompaniesHouseApprovalDeclaration.Sha256,
                    StringComparison.Ordinal)
                || !string.Equals(existing.DocumentSha256, preparation.DocumentSha256,
                    StringComparison.Ordinal)
                || !string.Equals(existing.PackageSha256, preparation.PackageSha256,
                    StringComparison.Ordinal)
                || !string.Equals(existing.FullAccountsSha256, preparation.FullAccountsSha256,
                    StringComparison.Ordinal)
                || !string.Equals(existing.AccountsSnapshotSha256, preparation.AccountsSnapshotSha256,
                    StringComparison.Ordinal)
                || !string.Equals(existing.AmendsConversationReference,
                    preparation.AmendsConversationReference, StringComparison.Ordinal)
                || existing.CategoryTree != preparation.CategoryTree)
                throw new InvalidOperationException(
                    "The existing approval does not match the current declaration or retained evidence.");
            return ToApprovalReview(existing);
        }

        if (!preparation.YearNumber.HasValue || !preparation.SelectedPeriodStart.HasValue
            || string.IsNullOrWhiteSpace(preparation.ReviewedInputSha256)
            || string.IsNullOrWhiteSpace(preparation.ProtectedInputReference)
            || string.IsNullOrWhiteSpace(preparation.FullAccountsSha256)
            || string.IsNullOrWhiteSpace(preparation.ProtectedFullAccountsReference)
            || string.IsNullOrWhiteSpace(preparation.AccountsSnapshotSha256)
            || preparation.CategoryTree is null)
            throw new InvalidOperationException(
                "This preparation predates the immutable CH/CT accounts snapshot. Prepare and review the accounts again.");

        var retainedInput = await contentStore.ReadAsync(identity.TenantReference,
            preparation.ProtectedInputReference, preparation.ReviewedInputSha256, cancellationToken);
        _ = await contentStore.ReadAsync(identity.TenantReference,
            preparation.ProtectedDocumentReference, preparation.DocumentSha256, cancellationToken);
        _ = await contentStore.ReadAsync(identity.TenantReference,
            preparation.ProtectedPackageReference, preparation.PackageSha256, cancellationToken);
        _ = await contentStore.ReadAsync(identity.TenantReference,
            preparation.ProtectedFullAccountsReference, preparation.FullAccountsSha256, cancellationToken);
        var expectedAccountsSnapshot = CompaniesHouseAccountsSnapshot.Create(
            preparation.CompanyIdentitySha256, preparation.PeriodStart, preparation.PeriodEnd,
            preparation.FilingProfile, preparation.SnapshotToken, preparation.ReviewedInputSha256,
            preparation.DocumentSha256, preparation.FullAccountsSha256,
            preparation.CategoryTree);
        if (!string.Equals(expectedAccountsSnapshot, preparation.AccountsSnapshotSha256,
                StringComparison.Ordinal))
            throw new InvalidOperationException("The retained CH/CT accounts snapshot proof is invalid.");
        var input = JsonSerializer.Deserialize<CompaniesHousePreparationInput>(retainedInput.Bytes, ReviewJson)
            ?? throw new InvalidOperationException("The retained reviewed filing inputs are invalid.");
        try
        {
            await VerifyCurrentCandidateAsync(preparation, input, identity, cancellationToken);
        }
        catch (CompaniesHousePreparationStaleException exception)
        {
            await InvalidatePreparationAsync(preparation, exception.Message, cancellationToken);
            await submissionLocks.ReleaseAsync(CompaniesHouseCategoryTreeLock.From(preparation),
                cancellationToken);
            throw new CompaniesHousePreparationInvalidatedException(exception.Message);
        }

        var now = timeProvider.GetUtcNow();
        var approval = new CompaniesHouseApprovalRecord(
            $"cha1-{Guid.NewGuid():N}",
            preparation.Reference,
            identity.TenantReference,
            identity.AspNetSubjectReference,
            identity.ActorReference,
            preparation.AmendsConversationReference is null
                ? CompaniesHouseFilingIdentity.Logical(identity.TenantReference,
                    preparation.CompanyIdentitySha256, preparation.PeriodStart,
                    preparation.PeriodEnd, preparation.FilingProfile)
                : CompaniesHouseFilingIdentity.Amendment(
                    CompaniesHouseFilingIdentity.Logical(identity.TenantReference,
                        preparation.CompanyIdentitySha256, preparation.PeriodStart,
                        preparation.PeriodEnd, preparation.FilingProfile),
                    preparation.AmendsConversationReference),
            preparation.CompanyIdentitySha256,
            preparation.PeriodStart,
            preparation.PeriodEnd,
            preparation.FilingProfile,
            CompaniesHouseApprovalDeclaration.Version,
            CompaniesHouseApprovalDeclaration.Sha256,
            preparation.SourceSystem,
            preparation.DatasetKey,
            preparation.SnapshotToken,
            preparation.DocumentSha256,
            preparation.PackageSha256,
            true,
            now,
            preparation.FullAccountsSha256,
            preparation.AccountsSnapshotSha256,
            preparation.CategoryTree,
            preparation.AmendsConversationReference);
        await workflowStore.AddApprovalAsync(approval, cancellationToken);
        return ToApprovalReview(approval);
    }

    private async Task VerifyCurrentCandidateAsync(CompaniesHousePreparationRecord preparation,
        CompaniesHousePreparationInput input, CompaniesHouseWorkflowIdentity identity,
        CancellationToken cancellationToken)
    {
        var errors = CompaniesHouseFilingInputReview.Validate(ToDraft(input),
            businessClock.Today);
        if (errors.Count != 0)
            throw new CompaniesHousePreparationStaleException(
                "The reviewed filing inputs are no longer valid. Prepare the accounts again.");
        if (input.Revision is not null)
            ValidateRevision(input.Revision);
        if (!string.Equals(input.Revision?.AcceptedConversationReference,
                preparation.AmendsConversationReference, StringComparison.Ordinal))
            throw new CompaniesHousePreparationStaleException(
                "The accepted filing selected for correction changed after preparation.");
        if (preparation.AmendsConversationReference is not null)
        {
            var predecessor = await workflowStore.GetConversationAsync(identity.TenantReference,
                preparation.AmendsConversationReference, cancellationToken);
            if (predecessor is null || predecessor.State != CompaniesHouseConversationState.Accepted
                || predecessor.RecoveryRequired
                || !string.Equals(predecessor.CompanyIdentitySha256,
                    preparation.CompanyIdentitySha256, StringComparison.Ordinal))
                throw new CompaniesHousePreparationStaleException(
                    "The accepted filing selected for correction is no longer a valid predecessor.");
        }

        var period = await ResolvePeriodAsync(preparation.YearNumber!.Value, cancellationToken);
        if (period.Current.Start != preparation.PeriodStart
            || period.Current.End != preparation.PeriodEnd
            || period.LastPeriodStart != preparation.SelectedPeriodStart!.Value
            || input.PeriodEnd != preparation.PeriodEnd)
            throw new CompaniesHousePreparationStaleException(
                "The selected accounting period changed after preparation.");

        var connectionString = nodeContext.Database.GetConnectionString();
        if (string.IsNullOrWhiteSpace(connectionString))
            throw new InvalidOperationException("The statutory accounting source is unavailable.");
        var asOfDate = period.Current.End;
        var context = await new TcStatutoryContextReader(new ConnectionFactory(), connectionString)
            .ReadAsync(asOfDate, cancellationToken);
        var companyNumber = CompaniesHouseReadinessService.NormalizeCompanyNumber(context.Identity.CompanyNumber);
        var currentCompanyIdentity = CompaniesHouseFilingIdentity.Company(
            identity.TenantReference, companyNumber);
        if (!string.Equals(currentCompanyIdentity, preparation.CompanyIdentitySha256, StringComparison.Ordinal))
            throw new CompaniesHousePreparationStaleException(
                "The Companies House identity changed after preparation.");

        var currentCategoryTree = await categoryTreeEvidence.ReadActiveAsync(cancellationToken);
        var taxReader = new TcBusinessTaxReader(new ConnectionFactory());
        var taxOnProfit = await ReadTaxOnProfitAsync(taxReader, connectionString,
            period.Current, period.IsFirstAccountsPeriod, period.IncorporationDate,
            currentCategoryTree.VersionId, cancellationToken);
        decimal? comparativeTaxOnProfit = period.Comparative is null
            ? null
            : await ReadTaxOnProfitAsync(taxReader, connectionString, period.Comparative,
                false, period.IncorporationDate, currentCategoryTree.VersionId, cancellationToken);
        var request = new CompanyProjectionRequest(
            asOfDate,
            period.Current,
            period.Comparative,
            period.Comparative is null,
            new(companyNumber, true, true, taxOnProfit, comparativeTaxOnProfit,
                input.PrincipalActivity, input.AccountingPolicies, input.AverageEmployees,
                input.DirectorAdvances.Select(item => new DirectorAdvanceDraft(
                    item.DirectorName, item.OpeningBalance, item.Advances, item.Repayments,
                    item.ClosingBalance, item.Terms)).ToArray(),
                [], input.ApprovedOn, identity.ActorReference, input.SigningDirectorName));
        var source = await new TcCompanyStatutorySourceReader(new ConnectionFactory(), connectionString)
            .ReadAsync(request, cancellationToken);
        var accounts = new CompanyAccountsPopulator().Populate(source, new(true, true));
        accounts = ApplyRevision(accounts, input, period.Current);
        var accountsPreparer = new CompanyAccountsPreparer();
        var currentDocument = accountsPreparer.Prepare(accounts, true,
            $"{source.Identity.SubjectName} statutory accounts",
            $"{source.Identity.SubjectCode}-filleted-accounts.xhtml", source.Versions);
        var currentFullAccounts = accountsPreparer.Prepare(accounts, false,
            $"{source.Identity.SubjectName} statutory accounts",
            $"{source.Identity.SubjectCode}-full-accounts.xhtml", source.Versions);
        var currentAccountsSnapshot = CompaniesHouseAccountsSnapshot.Create(
            preparation.CompanyIdentitySha256, preparation.PeriodStart, preparation.PeriodEnd,
            preparation.FilingProfile, Snapshot(source.Versions), preparation.ReviewedInputSha256!,
            currentDocument.Artifact.Sha256, currentFullAccounts.Artifact.Sha256,
            currentCategoryTree);
        if (currentDocument.Artifact.HasErrors
            || currentFullAccounts.Artifact.HasErrors
            || !string.Equals(Snapshot(source.Versions), preparation.SnapshotToken, StringComparison.Ordinal)
            || !string.Equals(currentDocument.Artifact.Sha256, preparation.DocumentSha256,
                StringComparison.Ordinal)
            || !string.Equals(currentFullAccounts.Artifact.Sha256, preparation.FullAccountsSha256,
                StringComparison.Ordinal)
            || currentCategoryTree != preparation.CategoryTree
            || !string.Equals(currentAccountsSnapshot, preparation.AccountsSnapshotSha256,
                StringComparison.Ordinal))
            throw new CompaniesHousePreparationStaleException(
                "The accounting source or reviewed inputs changed after preparation. Prepare and review new accounts.");
    }

    private async Task InvalidatePreparationAsync(CompaniesHousePreparationRecord preparation,
        string reason, CancellationToken cancellationToken)
    {
        var invalidated = preparation with
        {
            InvalidatedAtUtc = timeProvider.GetUtcNow(),
            InvalidationReason = reason
        };
        if (!await workflowStore.TryInvalidatePreparationAsync(invalidated, cancellationToken))
            throw new InvalidOperationException(
                "The Companies House preparation advanced while invalidation was being recorded. Recovery review is required.");
    }

    private void EnsurePreparationOwnerAndLifetime(CompaniesHousePreparationRecord preparation,
        CompaniesHouseWorkflowIdentity identity)
    {
        if (!string.Equals(preparation.PrincipalReference, identity.ReportingSubjectReference,
                StringComparison.Ordinal))
            throw new UnauthorizedAccessException(
                "The Companies House preparation belongs to another reporting subject.");
        if (preparation.InvalidatedAtUtc.HasValue)
            throw new InvalidOperationException(
                "The Companies House preparation was invalidated and cannot be approved. Prepare the accounts again.");
        if (preparation.ExpiresAtUtc <= timeProvider.GetUtcNow())
            throw new InvalidOperationException("The Companies House preparation has expired and must be regenerated.");
    }

    private static CompaniesHouseApprovalReview ToApprovalReview(CompaniesHouseApprovalRecord approval) => new(
        approval.Reference,
        approval.PreparationReference,
        approval.DeclarationVersion,
        approval.DeclarationSha256,
        approval.DocumentSha256,
        approval.PackageSha256,
        approval.ActorReference,
        approval.ApprovedAtUtc);

    private static CompaniesHousePreparedReview ToPreparedReview(
        CompaniesHousePreparationRecord preparation) => new(
        preparation.Reference,
        preparation.DocumentSha256,
        preparation.PackageSha256,
        preparation.CategoryTree
            ?? throw new InvalidOperationException(
                "The Companies House preparation has no Category Tree statutory evidence."),
        preparation.ExpiresAtUtc,
        $"/TaxHub/CompaniesHouse/Preparation/{preparation.Reference}/Document",
        $"/TaxHub/CompaniesHouse/Preparation/{preparation.Reference}/Download",
        $"/TaxHub/CompaniesHouse/Preparation/{preparation.Reference}/Draft.pdf",
        preparation.RevisionComparison);

    private async Task<(ReportingWindow Current, ReportingWindow? Comparative, DateOnly LastPeriodStart,
        bool IsFirstAccountsPeriod, DateOnly IncorporationDate)>
        ResolvePeriodAsync(short yearNumber, CancellationToken cancellationToken)
    {
        var currentStarts = await nodeContext.App_tbYearPeriods.AsNoTracking()
            .Where(item => item.YearNumber == yearNumber)
            .OrderBy(item => item.StartOn)
            .Select(item => item.StartOn)
            .ToArrayAsync(cancellationToken);
        if (currentStarts.Length == 0)
            throw new InvalidOperationException("The selected accounting year was not found.");
        var currentBounds = CompaniesHouseReadinessService.ResolvePeriodBounds(currentStarts);
        var financialYearStart = DateOnly.FromDateTime(currentBounds.PeriodStart);
        var periodEnd = DateOnly.FromDateTime(currentBounds.PeriodEnd);

        var connectionString = nodeContext.Database.GetConnectionString();
        if (string.IsNullOrWhiteSpace(connectionString))
            throw new InvalidOperationException("The statutory accounting source is unavailable.");
        var context = await new TcStatutoryContextReader(new ConnectionFactory(), connectionString)
            .ReadAsync(periodEnd, cancellationToken);
        var profile = context.Profiles.FirstOrDefault(item =>
            item.ReportingTypeCode == "STATUTORY-ACCOUNTS"
            && item.AuthorityCode == "COMPANIES-HOUSE")
            ?? throw new InvalidOperationException(
                "The Companies House statutory-accounts reporting profile is missing.");
        var incorporationSetting = context.Settings.FirstOrDefault(item =>
            item.ProfileCode == profile.ProfileCode
            && item.SettingCode == CompaniesHouseReadinessService.CompanyIncorporationDateSettingCode)
            ?? throw new InvalidOperationException(
                "Enter the company incorporation date in the Companies House reporting profile.");
        if (!CompaniesHouseReadinessService.TryParseCompanyIncorporationDate(
                incorporationSetting.DisplayValue, out var incorporationDate))
            throw new InvalidOperationException(
                "The company incorporation date in the Companies House reporting profile is invalid.");
        var resolvedCurrent = CompaniesHouseReadinessService.ResolveAccountsPeriod(
            financialYearStart, periodEnd, incorporationDate);

        var priorYear = await nodeContext.App_tbYears.AsNoTracking()
            .Where(item => item.YearNumber < yearNumber && item.CashStatusCode == 2)
            .OrderByDescending(item => item.YearNumber)
            .Select(item => (short?)item.YearNumber)
            .FirstOrDefaultAsync(cancellationToken);
        ReportingWindow? comparative = null;
        if (!resolvedCurrent.IsFirstAccountsPeriod && priorYear.HasValue)
        {
            var priorStarts = await nodeContext.App_tbYearPeriods.AsNoTracking()
                .Where(item => item.YearNumber == priorYear.Value)
                .OrderBy(item => item.StartOn)
                .Select(item => item.StartOn)
                .ToArrayAsync(cancellationToken);
            if (priorStarts.Length == 0)
                throw new InvalidOperationException("The comparative accounting year was not found.");
            var priorBounds = CompaniesHouseReadinessService.ResolvePeriodBounds(priorStarts);
            comparative = new(DateOnly.FromDateTime(priorBounds.PeriodStart),
                DateOnly.FromDateTime(priorBounds.PeriodEnd));
        }

        return (new(resolvedCurrent.PeriodStart, periodEnd),
            comparative, DateOnly.FromDateTime(currentBounds.LastPeriodStart),
            resolvedCurrent.IsFirstAccountsPeriod, incorporationDate);
    }

    private static async Task<decimal> ReadTaxOnProfitAsync(TcBusinessTaxReader taxReader,
        string connectionString, ReportingWindow accountsPeriod,
        bool isFirstAccountsPeriod, DateOnly incorporationDate, string categoryVersionId,
        CancellationToken cancellationToken)
    {
        var useIncorporationCalculation = isFirstAccountsPeriod
            && accountsPeriod.Start == incorporationDate;
        if (isFirstAccountsPeriod && !useIncorporationCalculation)
            throw new InvalidOperationException(
                "The first-accounts Corporation Tax period does not begin on the reviewed incorporation date.");

        var allocation = CorporationTaxPeriodAllocation.Split(
            new ReportingPeriod(accountsPeriod.Start, accountsPeriod.End));
        decimal taxOnProfit = 0m;
        decimal openingLoss = 0m;
        foreach (var period in allocation.CorporationTaxPeriods)
        {
            var liability = useIncorporationCalculation
                ? await taxReader.ReadFirstAccountsCorporationTaxLiabilityAsync(connectionString,
                    period.Start.ToDateTime(TimeOnly.MinValue),
                    period.End.ToDateTime(TimeOnly.MinValue), categoryVersionId, openingLoss,
                    cancellationToken)
                : await taxReader.ReadCorporationTaxLiabilityAsync(connectionString,
                    period.Start.ToDateTime(TimeOnly.MinValue),
                    period.End.ToDateTime(TimeOnly.MinValue), cancellationToken);
            var finding = liability.RateFindingCode
                ?? liability.ProfileFindingCode
                ?? liability.KernelFindingCode;
            if (finding is not null || !liability.IsFilingReady)
                throw new InvalidOperationException(
                    $"The Corporation Tax charge for {period.Start:d MMM yyyy} to {period.End:d MMM yyyy} is not filing-ready"
                    + (finding is null ? "." : $" ({finding})."));
            taxOnProfit += liability.TaxDue;
            openingLoss = liability.ClosingLoss;
        }

        return taxOnProfit;
    }

    private static TaxHubCompaniesHouseFilingInputDraft ToDraft(CompaniesHousePreparationInput input) => new()
    {
        PeriodEnd = input.PeriodEnd,
        ApprovedOn = input.ApprovedOn.ToDateTime(TimeOnly.MinValue),
        SigningDirectorName = input.SigningDirectorName,
        PrincipalActivity = input.PrincipalActivity,
        AccountingPolicies = input.AccountingPolicies,
        AverageEmployees = input.AverageEmployees,
        ConfirmsNoMaterialCommitmentsOrContingencies = input.ConfirmsNoMaterialCommitmentsOrContingencies,
        DirectorAdvances = input.DirectorAdvances.Select(item => new TaxHubCompaniesHouseDirectorAdvanceInput
        {
            DirectorName = item.DirectorName,
            OpeningBalance = item.OpeningBalance,
            Advances = item.Advances,
            Repayments = item.Repayments,
            ClosingBalance = item.ClosingBalance,
            Terms = item.Terms
        }).ToList()
    };

    private static StatutoryAccounts ApplyRevision(StatutoryAccounts accounts,
        CompaniesHousePreparationInput input, ReportingWindow period)
    {
        if (input.Revision is not { } revision)
            return accounts;
        return accounts with
        {
            Revision = new(
                $"These revised accounts replace the accounts previously filed for the period ending {period.End:dd MMMM yyyy}.",
                $"These revised accounts are now the statutory accounts for the period ending {period.End:dd MMMM yyyy}.",
                $"These revised accounts have been prepared as at the date of the accounts previously filed for the period ending {period.End:dd MMMM yyyy}.",
                revision.NonComplianceStatement.Trim(),
                revision.SignificantAmendmentsStatement.Trim(),
                input.ApprovedOn)
        };
    }

    private static void ValidateRevision(CompaniesHouseAccountsRevisionReview revision)
    {
        if (string.IsNullOrWhiteSpace(revision.AcceptedConversationReference)
            || revision.AcceptedConversationReference.Length > 64)
            throw new InvalidOperationException(
                "Select the accepted Companies House filing that these revised accounts replace.");
        if (string.IsNullOrWhiteSpace(revision.NonComplianceStatement)
            || revision.NonComplianceStatement.Trim().Length > 1000)
            throw new InvalidOperationException(
                "Explain, in no more than 1,000 characters, how the previously filed accounts did not comply.");
        if (string.IsNullOrWhiteSpace(revision.SignificantAmendmentsStatement)
            || revision.SignificantAmendmentsStatement.Trim().Length > 1000)
            throw new InvalidOperationException(
                "Describe the significant amendments in no more than 1,000 characters.");
    }

    private static CompaniesHouseRevisionComparison CompareRevision(
        string originalConversationReference, CompaniesHouseProtectedContent original,
        CompaniesHouseProtectedContent revised, DateOnly periodEnd)
    {
        var originalValues = ReadRevisionValues(original.Bytes, periodEnd);
        var revisedValues = ReadRevisionValues(revised.Bytes, periodEnd);
        return new(originalConversationReference, original.Sha256, revised.Sha256,
        [
            new("Tax on profit", originalValues.TaxOnProfit, revisedValues.TaxOnProfit),
            new("Profit after tax", originalValues.ProfitLoss, revisedValues.ProfitLoss),
            new("Capital and reserves", originalValues.CapitalAndReserves,
                revisedValues.CapitalAndReserves)
        ]);
    }

    private static (decimal TaxOnProfit, decimal ProfitLoss, decimal CapitalAndReserves)
        ReadRevisionValues(byte[] ixbrl, DateOnly periodEnd)
    {
        var document = XDocument.Parse(Encoding.UTF8.GetString(ixbrl), LoadOptions.None);
        XNamespace ix = "http://www.xbrl.org/2013/inlineXBRL";
        XNamespace xbrli = "http://www.xbrl.org/2003/instance";
        var date = periodEnd.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var contexts = document.Descendants(xbrli + "context")
            .Where(context => context.Descendants(xbrli + "instant").Any(value => value.Value == date)
                || context.Descendants(xbrli + "endDate").Any(value => value.Value == date))
            .Select(context => context.Attribute("id")?.Value)
            .Where(value => value is not null)
            .ToHashSet(StringComparer.Ordinal);

        decimal Value(string localName)
        {
            var fact = document.Descendants(ix + "nonFraction").SingleOrDefault(element =>
                contexts.Contains(element.Attribute("contextRef")?.Value)
                && element.Attribute("name")?.Value.Split(':').Last() == localName)
                ?? throw new InvalidOperationException(
                    $"The retained full accounts do not contain the current-period {localName} fact.");
            if (!decimal.TryParse(fact.Value, NumberStyles.Number | NumberStyles.AllowLeadingSign,
                    CultureInfo.InvariantCulture, out var value))
                throw new InvalidOperationException(
                    $"The retained full-accounts {localName} value is invalid.");
            return value;
        }

        return (Value("TaxTaxCreditOnProfitOrLossOnOrdinaryActivities"),
            Value("ProfitLoss"), Value("Equity"));
    }

    private ClaimsPrincipal RequiredPrincipal() => httpContextAccessor.HttpContext?.User
        ?? throw new UnauthorizedAccessException(
            "An authenticated Trade Control session is required.");

    private static string Snapshot(IEnumerable<SourceVersion> versions) => Sha256(string.Join("\n",
        versions.OrderBy(item => item.SourceCode, StringComparer.Ordinal)
            .ThenBy(item => item.RowVersion, StringComparer.Ordinal)
            .ThenBy(item => item.UpdatedOn)
            .Select(item => $"{item.SourceCode}|{item.RowVersion}|{item.UpdatedOn:O}")));

    private static string BlockingFindings(string prefix, IEnumerable<PreparedArtifactFinding> findings)
    {
        var blocking = findings.Where(item => item.Severity == PreparedFindingSeverity.Error)
            .Select(item => $"{item.Code}: {item.Message}").ToArray();
        return blocking.Length == 0 ? $"{prefix}." : $"{prefix}: {string.Join("; ", blocking)}";
    }

    private static string Sha256(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
}

internal sealed class DisabledCompaniesHousePreparationReviewService
    : ICompaniesHousePreparationReviewService
{
    public Task<CompaniesHousePreparedReview> PrepareAsync(short yearNumber, DateTime selectedPeriodStart,
        CompaniesHousePreparationInput input, CancellationToken cancellationToken = default) =>
        throw new InvalidOperationException("Companies House exact-document preparation is unavailable in this host.");

    public Task<CompaniesHousePreparedReview> PrepareAsync(ClaimsPrincipal principal,
        short yearNumber, DateTime selectedPeriodStart, CompaniesHousePreparationInput input,
        CancellationToken cancellationToken = default) =>
        throw new InvalidOperationException("Companies House exact-document preparation is unavailable in this host.");

    public Task<CompaniesHousePreparedReview> PrepareAmendedAsync(short yearNumber,
        DateTime selectedPeriodStart, CompaniesHousePreparationInput input,
        CancellationToken cancellationToken = default) =>
        throw new InvalidOperationException("Companies House amended-accounts preparation is unavailable in this host.");

    public Task<CompaniesHousePreparedReview> PrepareAmendedAsync(ClaimsPrincipal principal,
        short yearNumber, DateTime selectedPeriodStart, CompaniesHousePreparationInput input,
        CancellationToken cancellationToken = default) =>
        throw new InvalidOperationException("Companies House amended-accounts preparation is unavailable in this host.");

    public Task<CompaniesHouseResumablePreparation?> ResumeAsync(DateOnly periodEnd,
        CancellationToken cancellationToken = default) =>
        throw new InvalidOperationException("Companies House draft resumption is unavailable in this host.");

    public Task<CompaniesHouseResumablePreparation?> ResumeAsync(ClaimsPrincipal principal,
        DateOnly periodEnd, CancellationToken cancellationToken = default) =>
        throw new InvalidOperationException("Companies House draft resumption is unavailable in this host.");

    public Task DiscardAsync(string preparationReference,
        CancellationToken cancellationToken = default) =>
        throw new InvalidOperationException("Companies House draft discard is unavailable in this host.");

    public Task DiscardAsync(ClaimsPrincipal principal, string preparationReference,
        CancellationToken cancellationToken = default) =>
        throw new InvalidOperationException("Companies House draft discard is unavailable in this host.");

    public Task<CompaniesHouseReviewDocument> ReadDocumentAsync(string preparationReference,
        CancellationToken cancellationToken = default) =>
        throw new InvalidOperationException("Companies House exact-document review is unavailable in this host.");

    public Task<CompaniesHouseOfficialTestSubmittedDocument> ReadOfficialTestSubmittedDocumentAsync(
        string preparationReference, CancellationToken cancellationToken = default) =>
        throw new InvalidOperationException("Companies House official-test evidence is unavailable in this host.");

    public Task<CompaniesHouseApprovalReview> ApproveAsync(string preparationReference,
        string declarationVersion, bool declarationsConfirmed,
        CancellationToken cancellationToken = default) =>
        throw new InvalidOperationException("Companies House accounts approval is unavailable in this host.");

    public Task<CompaniesHouseApprovalReview> ApproveAsync(ClaimsPrincipal principal,
        string preparationReference, string declarationVersion, bool declarationsConfirmed,
        CancellationToken cancellationToken = default) =>
        throw new InvalidOperationException("Companies House accounts approval is unavailable in this host.");
}
