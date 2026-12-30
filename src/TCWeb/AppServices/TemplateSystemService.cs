using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using TradeControl.Web.Data;
using TradeControl.Web.Mail;

namespace TradeControl.Web.AppServices;

public interface ITemplateSystemService
{
    Task<TemplateSystemState> GetStateAsync();
    Task SaveAsync(IReadOnlyDictionary<string, int?> changes);
}

public sealed class TemplateSystemService(IDbContextFactory<NodeContext> contextFactory) : ITemplateSystemService
{
    public async Task<TemplateSystemState> GetStateAsync()
    {
        await using var context = await contextFactory.CreateDbContextAsync();
        var purposes = await SystemMailTemplates.GetPurposesAsync(context);
        var templateOptions = await context.Web_tbTemplates
            .AsNoTracking()
            .Where(template => template.TemplateFileName != null)
            .OrderBy(template => template.TemplateFileName)
            .Select(template => new TemplateSystemTemplateOption(template.TemplateId, template.TemplateFileName))
            .ToListAsync();

        var assignments = purposes.Values.OrderBy(purpose => purpose.DisplayName).ThenBy(purpose => purpose.TemplateCode)
            .Select(purpose => new TemplateSystemAssignment(purpose.TemplateCode, purpose.DisplayName, purpose.Description, purpose.TemplateId))
            .ToList();
        return new TemplateSystemState(templateOptions, assignments);
    }

    public async Task SaveAsync(IReadOnlyDictionary<string, int?> changes)
    {
        if (changes.Count == 0)
            return;

        await using var context = await contextFactory.CreateDbContextAsync();
        var purposes = await SystemMailTemplates.GetPurposesAsync(context, trackChanges: true);
        if (changes.Keys.Any(code => !purposes.ContainsKey(code)))
            throw new InvalidOperationException("A system template purpose is no longer available. Reopen the panel and try again.");

        var selectedIds = changes.Values.OfType<int>().Distinct().ToArray();
        if (selectedIds.Length > 0 && await context.Web_tbTemplates.CountAsync(template =>
            selectedIds.Contains(template.TemplateId) && template.TemplateFileName != null) != selectedIds.Length)
            throw new InvalidOperationException("A selected template is no longer available. Reopen the panel and try again.");

        foreach (var (code, templateId) in changes)
            purposes[code].TemplateId = templateId;

        await context.SaveChangesAsync();
    }
}

public sealed record TemplateSystemState(
    IReadOnlyList<TemplateSystemTemplateOption> TemplateOptions,
    IReadOnlyList<TemplateSystemAssignment> Assignments);

public sealed record TemplateSystemAssignment(string TemplateCode, string DisplayName, string Description, int? TemplateId);

public sealed record TemplateSystemTemplateOption(int TemplateId, string TemplateFileName);
