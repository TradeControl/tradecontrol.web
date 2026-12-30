using System;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace TradeControl.Web.Tenancy;

internal static class PlatformSignupHost
{
    public static void UsePlatformSignupHost(this IApplicationBuilder app)
    {
        var options = app.ApplicationServices.GetRequiredService<IOptions<TenantHostingOptions>>().Value;
        if (options.PlatformSignupHost is not { } configuredHost)
            return;

        var host = CanonicalName(configuredHost, options.SharedHostEnabled);

        // Resolve against the startup snapshot, including any registration-window hosts.
        var directory = app.ApplicationServices.GetRequiredService<ITenantDirectory>();
        if (directory.ResolveHost(host) is not null)
            throw new InvalidOperationException("Tenancy:PlatformSignupHost conflicts with a tenant host.");

        app.MapWhen(context => MatchesHost(context.Request.Host, host),
            branch => branch.Run(context => HandleSignupRequestAsync(context, host)));
    }

    public static void UseSignupRoutes(this IApplicationBuilder app, string host) => app.Run(async context =>
    {
        if (!MatchesHost(context.Request.Host, host))
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }
        await HandleSignupRequestAsync(context, host);
    });

    private static async Task HandleSignupRequestAsync(HttpContext context, string host)
    {
        if (context.Request.Path == PlatformApplicantSession.Path
            && await PlatformApplicantSession.TryHandleAsync(context, host))
            return;
        if (context.Request.Path == ApplicantOnboarding.Path && await ApplicantOnboarding.TryReadAsync(context))
            return;
        if (context.Request.Path == ApplicantEmailVerification.Path && await ApplicantEmailVerification.TryServeAsync(context))
            return;

        if (!await SignupLandingPage.TryServeAsync(context, host))
            context.Response.StatusCode = StatusCodes.Status404NotFound;
    }

    public static string CanonicalName(string configuredHost, bool sharedHost)
    {
        var host = RemoveTerminalDot(configuredHost).ToString();
        if (!sharedHost || !IsDnsName(host)
            || host.EndsWith(".azurewebsites.net", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                "Tenancy:PlatformSignupHost requires shared-host mode and a dedicated DNS hostname.");
        }
        return host.ToLowerInvariant();
    }

    public static bool MatchesHost(HostString requestHost, string platformHost)
    {
        // Read the authority supplied by the server. Forwarded host headers are not selectors.
        var authority = requestHost.Value.AsSpan();
        var separator = authority.IndexOf(':');
        if (separator >= 0)
        {
            if (!ushort.TryParse(authority[(separator + 1)..], NumberStyles.None,
                    CultureInfo.InvariantCulture, out var port) || port == 0)
                return false;
            authority = authority[..separator];
        }

        return Ascii.EqualsIgnoreCase(RemoveTerminalDot(authority), platformHost);
    }

    private static bool IsDnsName(string host)
    {
        if (host.Length > 253 || !host.Contains('.') || Uri.CheckHostName(host) != UriHostNameType.Dns)
            return false;

        return host.Split('.').All(label =>
            label.Length is > 0 and <= 63 && char.IsAsciiLetterOrDigit(label[0])
            && char.IsAsciiLetterOrDigit(label[^1])
            && label.All(character => char.IsAsciiLetterOrDigit(character) || character == '-'));
    }

    private static ReadOnlySpan<char> RemoveTerminalDot(ReadOnlySpan<char> host) =>
        host.EndsWith(".", StringComparison.Ordinal) ? host[..^1] : host;
}
