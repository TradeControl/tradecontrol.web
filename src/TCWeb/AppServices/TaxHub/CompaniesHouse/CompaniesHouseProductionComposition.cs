using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using TradeControl.Tax.UK.Adapters.Submission.CompaniesHouse;
using TradeControl.Tax.UK.Adapters.Submission.Configuration;
using TradeControl.Tax.UK.Application.Preparation;

namespace TradeControl.Web.AppServices.TaxHub.CompaniesHouse;

internal sealed class CompaniesHouseProductionSubmissionMaterializer : ICompaniesHouseSubmissionMaterializer
{
    private readonly CompaniesHouseEnvelopeMaterializer _materializer = new(
        new EnvironmentSecretProvider(LiveEnvironmentVariables()));

    public async Task<CompaniesHouseMaterializedSubmission> MaterializeAsync(
        CompaniesHouseAuthorityIdentifiers identifiers,
        CompaniesHouseProtectedContent packagePreview,
        CompaniesHouseProtectedContent accountsDocument,
        CancellationToken cancellationToken = default)
    {
        var result = await _materializer.MaterializeRetainedLiveAsync(
            packagePreview.Bytes, packagePreview.Sha256,
            accountsDocument.Bytes, accountsDocument.Sha256,
            identifiers.SubmissionNumber, identifiers.TransactionId, cancellationToken);
        return new(result.Content, result.WireSha256);
    }

    private static IReadOnlyDictionary<SecretReference, string> LiveEnvironmentVariables() =>
        new Dictionary<SecretReference, string>
        {
            [CompaniesHouseSecretReferences.LivePresenterId] =
                CompaniesHouseSecretReferences.AppServiceEnvironmentVariables[CompaniesHouseSecretReferences.LivePresenterId],
            [CompaniesHouseSecretReferences.LivePresenterAuthentication] =
                CompaniesHouseSecretReferences.AppServiceEnvironmentVariables[CompaniesHouseSecretReferences.LivePresenterAuthentication],
            [CompaniesHouseSecretReferences.LivePackageReference] =
                CompaniesHouseSecretReferences.AppServiceEnvironmentVariables[CompaniesHouseSecretReferences.LivePackageReference],
            [CompaniesHouseSecretReferences.CompanyAuthentication] =
                CompaniesHouseSecretReferences.AppServiceEnvironmentVariables[CompaniesHouseSecretReferences.CompanyAuthentication]
        };
}

internal sealed class CompaniesHouseProductionSubmissionExchange : ICompaniesHouseSubmissionExchange
{
    private readonly ICompaniesHouseXmlGatewaySession _gateway =
        CompaniesHouseProductionGatewayFactory.Create();

    public Task<CompaniesHouseGatewayResponse> ExchangeAsync(CompaniesHouseMaterializedSubmission request,
        CancellationToken cancellationToken = default) =>
        _gateway.ExchangeAsync(new(CompaniesHouseGatewayOperation.FormSubmission, request.Content),
            cancellationToken);
}

internal sealed class CompaniesHouseProductionStatusRequestMaterializer
    : ICompaniesHouseStatusRequestMaterializer
{
    private readonly CompaniesHouseEnvelopeMaterializer _materializer = new(
        new EnvironmentSecretProvider(LiveEnvironmentVariables()));

    public async Task<CompaniesHouseMaterializedSubmission> MaterializeAsync(string submissionNumber,
        string transactionId, CancellationToken cancellationToken = default)
    {
        var result = await _materializer.MaterializeStatusRequestLiveAsync(
            TradeControl.Tax.UK.CompaniesHouse.Accounts.Tis6_0.CompaniesHouseStatusQueryScope.Submission,
            transactionId, submissionNumber, cancellationToken: cancellationToken);
        return new(result.Content, result.WireSha256);
    }

    private static IReadOnlyDictionary<SecretReference, string> LiveEnvironmentVariables() =>
        new Dictionary<SecretReference, string>
        {
            [CompaniesHouseSecretReferences.LivePresenterId] =
                CompaniesHouseSecretReferences.AppServiceEnvironmentVariables[CompaniesHouseSecretReferences.LivePresenterId],
            [CompaniesHouseSecretReferences.LivePresenterAuthentication] =
                CompaniesHouseSecretReferences.AppServiceEnvironmentVariables[CompaniesHouseSecretReferences.LivePresenterAuthentication]
        };
}

internal sealed class CompaniesHouseProductionStatusExchange : ICompaniesHouseStatusExchange
{
    private readonly ICompaniesHouseXmlGatewaySession _gateway =
        CompaniesHouseProductionGatewayFactory.Create();

    public Task<CompaniesHouseGatewayResponse> ExchangeAsync(CompaniesHouseMaterializedSubmission request,
        CancellationToken cancellationToken = default) =>
        _gateway.ExchangeAsync(new(CompaniesHouseGatewayOperation.GetSubmissionStatus, request.Content),
            cancellationToken);
}
