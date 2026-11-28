using System;

namespace TradeControl.Web.AppServices.TaxHub.CorporationTax;

internal static class CorporationTaxSupportedScopeDeclaration
{
    internal const string Version = "TC-CT-SCOPE-1";

    internal const string Text =
        "I confirm that this return is filed by a UK private company for itself, uses ordinary unaudited FRS 105 micro-entity accounts, and is within Trade Control's supported Corporation Tax filing scope. It does not require charity, insurance, tonnage-tax, ring-fence, group-relief, unsupported R&D or any specialist supplementary-page treatment other than the supported CT600A participator-loan case.";

    internal static string Sha256 => CorporationTaxEvidenceDigests.Hash(Text);

    internal static void RequireConfirmed(bool confirmed)
    {
        if (!confirmed)
            throw new InvalidOperationException(
                "Confirm that the return is within the supported Corporation Tax filing scope before preparing documents.");
    }

    internal static bool Matches(CorporationTaxPreparationRecord preparation) =>
        string.Equals(preparation.ScopeDeclarationVersion, Version, StringComparison.Ordinal)
        && string.Equals(preparation.ScopeDeclarationText, Text, StringComparison.Ordinal)
        && string.Equals(preparation.ScopeDeclarationSha256, Sha256, StringComparison.Ordinal);
}
