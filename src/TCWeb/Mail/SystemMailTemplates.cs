using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using TradeControl.Web.Data;
using TradeControl.Web.Models;

namespace TradeControl.Web.Mail;

internal static class SystemMailTemplates
{
    internal const string SupportRequest = "support.request";
    internal const string UserRegistration = "user.registration";
    internal const string RegistrationConfirmation = "user.registration-confirmation";
    internal const string RegistrationAdminNotification = "user.registration-admin-notification";

    internal static Task<Dictionary<string, Web_tbTemplateSystem>> GetPurposesAsync(NodeContext context, bool trackChanges = false)
    {
        var query = trackChanges ? context.Web_tbTemplateSystems.AsTracking() : context.Web_tbTemplateSystems.AsNoTracking();
        return query.ToDictionaryAsync(purpose => purpose.TemplateCode, StringComparer.Ordinal);
    }

    internal static async Task<(bool Confirmation, bool AdminNotification)> GetRegistrationReadinessAsync(NodeContext context)
    {
        var purposes = await GetPurposesAsync(context);
        return (purposes.GetValueOrDefault(RegistrationConfirmation)?.TemplateId is not null,
            purposes.GetValueOrDefault(RegistrationAdminNotification)?.TemplateId is not null);
    }
}
