using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using TradeControl.Web.Mail;

namespace TradeControl.Web.Tenancy;

internal sealed record HostingTermsPublication(string FileName, string Sha256)
{
    public const string Path = "/hosting/terms/";

    public static void Add(IServiceCollection services, IConfiguration configuration)
    {
        var name = configuration["HostingTermsPublication:FileName"];
        var hash = configuration["HostingTermsPublication:Sha256"];
        if (name is not null && name.StartsWith("hosting-terms-", StringComparison.Ordinal)
            && name.EndsWith(".html", StringComparison.Ordinal)
            && name[..^5].All(c => char.IsAsciiLetterOrDigit(c) || c == '-')
            && hash is { Length: 64 } && hash.All(char.IsAsciiHexDigit))
            services.AddSingleton(new HostingTermsPublication(name, hash));
    }

    public async Task ServeAsync(HttpContext context, InvitationOperatorAccess access)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (!access.IsProviderRequest(context))
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        var files = context.RequestServices.GetRequiredService<IFileProvider>();
        var file = files.GetFileInfo($"{TemplateManager.TemplatesSubFolder}/{FileName}");
        if (!file.Exists || file.IsDirectory)
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        await using var source = file.CreateReadStream();
        using var content = new MemoryStream();
        await source.CopyToAsync(content, context.RequestAborted);
        var hash = Convert.ToHexString(SHA256.HashData(content.GetBuffer().AsSpan(0, (int)content.Length)));
        if (!string.Equals(hash, Sha256, StringComparison.OrdinalIgnoreCase))
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        context.Response.ContentType = "text/html; charset=utf-8";
        context.Response.Headers["Referrer-Policy"] = "no-referrer";
        context.Response.Headers["Content-Security-Policy"] =
            "sandbox; default-src 'none'; style-src 'unsafe-inline'; base-uri 'none'; form-action 'none'; frame-ancestors 'none'";
        await context.Response.Body.WriteAsync(content.GetBuffer().AsMemory(0, (int)content.Length), context.RequestAborted);
    }
}
