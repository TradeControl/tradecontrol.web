using System;
using Azure.Identity;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace TradeControl.Web.Tenancy;

internal sealed record SignupKeySettings(Uri Blob, Uri WrappingKey)
{
    public static SignupKeySettings Required(IConfiguration configuration, string sectionName)
    {
        var section = configuration.GetSection(sectionName);
        if (!TryHttps(section["BlobUri"], out var blob)
            || !TryHttps(section["KeyIdentifier"], out var key)
            || !key.AbsolutePath.StartsWith("/keys/", StringComparison.Ordinal)
            || key.AbsolutePath.Trim('/').Split('/').Length != 2)
            throw new InvalidOperationException($"{sectionName} requires an HTTPS key-ring blob and versionless wrapping key.");

        return new SignupKeySettings(blob, key);
    }

    public void Configure(IDataProtectionBuilder builder, string application)
    {
        var identity = new ManagedIdentityCredential(ManagedIdentityId.SystemAssigned);
        builder.SetApplicationName(application)
            .PersistKeysToAzureBlobStorage(Blob, identity)
            .ProtectKeysWithAzureKeyVault(WrappingKey, identity);
    }

    private static bool TryHttps(string? value, out Uri uri)
    {
        if (Uri.TryCreate(value, UriKind.Absolute, out var candidate)
            && candidate.Scheme == Uri.UriSchemeHttps && candidate.UserInfo.Length == 0
            && candidate.Query.Length == 0 && candidate.Fragment.Length == 0)
        {
            uri = candidate;
            return true;
        }
        uri = null!;
        return false;
    }
}

internal sealed class SignupInvitationKeyRing : IDisposable
{
    public const string SectionName = "SignupInvitationKeys";
    private readonly ServiceProvider _services;

    public SignupInvitationKeyRing(SignupKeySettings keys, bool readOnly)
    {
        var services = new ServiceCollection();
        var builder = services.AddDataProtection();
        keys.Configure(builder, "TradeControl.Platform.InvitationKeys");
        if (readOnly)
            builder.DisableAutomaticKeyGeneration();
        _services = services.BuildServiceProvider();
    }

    public IDataProtectionProvider Provider => _services.GetRequiredService<IDataProtectionProvider>();

    public void Dispose() => _services.Dispose();
}
