using System.Globalization;
using System.IO;
using System.Net;
using System.Threading.Tasks;
using Microsoft.Extensions.FileProviders;
using TradeControl.Web.Data;
using TradeControl.Web.Mail;

namespace TradeControl.Web.Tenancy;

internal interface IInvitationEmailSender
{
    Task SendAsync(string recipient, InvitationTokenResponse invitation);
}

internal sealed class InvitationEmailSender(NodeContext node, IFileProvider files, IPlatformEmailSender platform,
    PlatformInvitationAudience audience) : MailService(platform), IInvitationEmailSender
{
    public async Task SendAsync(string recipient, InvitationTokenResponse invitation)
    {
        var document = await new TemplateManager(node, files).GetSystemTemplateAsync("hosting.invitation");
        var providerName = await node.CompanyName();
        if (!File.Exists(document.TemplateFileName) || string.IsNullOrWhiteSpace(providerName)
            || (!PlatformEmailConfigured && document.Settings is null))
            throw new InvalidOperationException("The provider invitation template or email transport is unavailable.");

        if (PlatformEmailConfigured)
            document.Settings = null;
        document.Name = recipient;
        document.EmailTo = recipient;
        document.Subject = "Your Trade Control hosting invitation";
        document.Arguments.Add("ProviderName", WebUtility.HtmlEncode(providerName));
        document.Arguments.Add("JoinUrl", WebUtility.HtmlEncode($"https://{audience.Host}/"));
        document.Arguments.Add("InvitationCode", WebUtility.HtmlEncode(invitation.Token));
        document.Arguments.Add("InvitationExpiry", invitation.ExpiresAtUtc.ToString("dd MMM yyyy HH:mm 'UTC'", CultureInfo.GetCultureInfo("en-GB")));
        await SendDocument(document);
    }
}
