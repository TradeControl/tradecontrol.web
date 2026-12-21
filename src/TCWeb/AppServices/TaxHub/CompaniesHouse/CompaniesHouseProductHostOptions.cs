using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace TradeControl.Web.AppServices.TaxHub.CompaniesHouse;

public enum CompaniesHouseAuthorityEnvironment
{
    OfficialTest,
    Production
}

public enum CompaniesHousePersistenceMode
{
    Disabled,
    DevelopmentFiles,
    AzureManaged
}

public enum CompaniesHouseDispatchMode
{
    SendDisabled,
    OfficialTestSingleSend,
    ProductionSingleSend
}

/// <summary>
/// Selects only product-host facilities. Presenter credentials, package references and company
/// authentication are deliberately absent and belong to protected Submission-adapter composition.
/// </summary>
public sealed class CompaniesHouseProductHostOptions
{
    public const string SectionName = "TaxHub:CompaniesHouseProduct";
    public const bool DevelopmentOfficialTestAcceptanceSimulationEnabled = true;

    public bool Enabled { get; set; }
    public CompaniesHouseAuthorityEnvironment AuthorityEnvironment { get; set; } =
        CompaniesHouseAuthorityEnvironment.OfficialTest;
    public CompaniesHousePersistenceMode PersistenceMode { get; set; } =
        CompaniesHousePersistenceMode.Disabled;
    public CompaniesHouseDispatchMode DispatchMode { get; set; } =
        CompaniesHouseDispatchMode.SendDisabled;
    public string? TenantReference { get; set; }
    public string? DevelopmentStoreRoot { get; set; }
    public Uri? KeyVaultUri { get; set; }
    public string? WorkflowConnectionName { get; set; }
    public string? EvidenceBlobServiceUri { get; set; }
    public string EvidenceContainerName { get; set; } = "companies-house-evidence";
    public int OfficialTestSubmissionSequenceFloor { get; set; } = 1;
    public int ProductionSubmissionSequenceFloor { get; set; } = 1;

    public bool CanDispatch => DispatchMode is CompaniesHouseDispatchMode.OfficialTestSingleSend
        or CompaniesHouseDispatchMode.ProductionSingleSend;

    public bool IsProductionDispatch =>
        AuthorityEnvironment == CompaniesHouseAuthorityEnvironment.Production
        && DispatchMode == CompaniesHouseDispatchMode.ProductionSingleSend;

    public bool CanSimulateOfficialTestAcceptance =>
        DevelopmentOfficialTestAcceptanceSimulationEnabled
        && AuthorityEnvironment == CompaniesHouseAuthorityEnvironment.OfficialTest
        && DispatchMode == CompaniesHouseDispatchMode.OfficialTestSingleSend;
}

public sealed class CompaniesHouseProductHostOptionsValidator(IHostEnvironment hostEnvironment)
    : IValidateOptions<CompaniesHouseProductHostOptions>
{
    public ValidateOptionsResult Validate(string? name, CompaniesHouseProductHostOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (!options.Enabled)
            return ValidateOptionsResult.Success;

        var failures = new List<string>();
        if (!Guid.TryParse(options.TenantReference, out _))
            failures.Add("TenantReference must be an opaque GUID assigned to this Trade Control node.");
        if (options.DispatchMode == CompaniesHouseDispatchMode.OfficialTestSingleSend)
        {
            if (options.AuthorityEnvironment != CompaniesHouseAuthorityEnvironment.OfficialTest)
                failures.Add("OfficialTestSingleSend is permitted only for the Companies House official-test environment.");
            if (options.PersistenceMode != CompaniesHousePersistenceMode.AzureManaged)
                failures.Add("OfficialTestSingleSend requires durable Azure-managed persistence.");
            if (options.OfficialTestSubmissionSequenceFloor is < 1 or > 99999)
                failures.Add("The official-test submission sequence floor must be between 1 and 99999.");
        }
        else if (options.DispatchMode == CompaniesHouseDispatchMode.ProductionSingleSend)
        {
            if (options.AuthorityEnvironment != CompaniesHouseAuthorityEnvironment.Production)
                failures.Add("ProductionSingleSend is permitted only for the Companies House production environment.");
            if (options.PersistenceMode != CompaniesHousePersistenceMode.AzureManaged)
                failures.Add("ProductionSingleSend requires durable Azure-managed persistence.");
            if (options.ProductionSubmissionSequenceFloor is < 1 or > 99999)
                failures.Add("The production submission sequence floor must be between 1 and 99999.");
        }

        switch (options.PersistenceMode)
        {
            case CompaniesHousePersistenceMode.Disabled:
                failures.Add("An enabled Companies House product host requires an approved persistence mode.");
                break;
            case CompaniesHousePersistenceMode.DevelopmentFiles:
                if (!hostEnvironment.IsDevelopment())
                    failures.Add("DevelopmentFiles is permitted only in the Development host environment.");
                if (string.IsNullOrWhiteSpace(options.DevelopmentStoreRoot)
                    || !Path.IsPathFullyQualified(options.DevelopmentStoreRoot))
                    failures.Add("DevelopmentStoreRoot must be an absolute path.");
                break;
            case CompaniesHousePersistenceMode.AzureManaged:
                if (options.KeyVaultUri is null || !IsAzureHttpsHost(options.KeyVaultUri, ".vault.azure.net"))
                    failures.Add("AzureManaged requires an HTTPS Azure Key Vault URI.");
                if (string.IsNullOrWhiteSpace(options.WorkflowConnectionName))
                    failures.Add("AzureManaged requires a named workflow database connection.");
                if (!Uri.TryCreate(options.EvidenceBlobServiceUri, UriKind.Absolute, out var blobUri)
                    || !IsAzureHttpsHost(blobUri, ".blob.core.windows.net"))
                    failures.Add("AzureManaged requires an HTTPS Azure Blob service URI.");
                if (string.IsNullOrWhiteSpace(options.EvidenceContainerName)
                    || options.EvidenceContainerName.Length is < 3 or > 63
                    || options.EvidenceContainerName.Any(character =>
                        !(char.IsLower(character) || char.IsDigit(character) || character == '-'))
                    || options.EvidenceContainerName.StartsWith('-')
                    || options.EvidenceContainerName.EndsWith('-')
                    || options.EvidenceContainerName.Contains("--", StringComparison.Ordinal))
                    failures.Add("AzureManaged requires a valid lower-case private Blob container name.");
                break;
        }

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }

    private static bool IsAzureHttpsHost(Uri uri, string suffix) => uri.IsAbsoluteUri
        && uri.Scheme == Uri.UriSchemeHttps
        && uri.IsDefaultPort
        && uri.IdnHost.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)
        && uri.IdnHost.Length > suffix.Length;
}

public sealed class CompaniesHouseProductDevelopmentDefaults(IHostEnvironment hostEnvironment)
    : IPostConfigureOptions<CompaniesHouseProductHostOptions>
{
    public void PostConfigure(string? name, CompaniesHouseProductHostOptions options)
    {
        if (!hostEnvironment.IsDevelopment() || !options.Enabled
            || options.PersistenceMode != CompaniesHousePersistenceMode.DevelopmentFiles)
            return;

        var repositoryRoot = Path.GetFullPath(Path.Combine(hostEnvironment.ContentRootPath, "..", ".."));
        options.DevelopmentStoreRoot ??= Path.Combine(repositoryRoot, ".local", "tax-hub", "tcweb",
            "companies-house");
    }
}
