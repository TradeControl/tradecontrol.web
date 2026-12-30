using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Extensions.DependencyInjection;
using TradeControl.Web.Tenancy;

namespace TradeControl.Web.Pages.Admin;

[AllowAnonymous]
public sealed class TenantManagementModel : PageModel
{
    private const int PageSize = 25;
    private const int LastPage = 10000;

    public InvitationPageModel Invitation { get; private set; } = default!;
    public IReadOnlyList<HostingInvitationSummary> Invitations { get; private set; } = [];
    public int PageNumber { get; private set; }
    public bool HasNextPage { get; private set; }
    public bool IsArchive { get; private set; }

    [TempData]
    public string? ActionMessage { get; set; }

    [TempData]
    public int? ActionStatus { get; set; }

    public async Task<IActionResult> OnGetAsync(int pageNumber = 1, bool archived = false)
    {
        if (GetOperatorAccess() is not { } access)
            return NotFound();

        var returnPath = Request.PathBase.Add(Request.Path).ToUriComponent() + Request.QueryString.ToUriComponent();
        if (await access.AuthoriseAsync(HttpContext, returnPath) is null)
            return new EmptyResult();

        return await ShowAsync(new(Status: ActionStatus ?? StatusCodes.Status200OK, Message: ActionMessage), pageNumber, archived);
    }

    public Task<IActionResult> OnPostIssueAsync() => SubmitAsync(InvitationOperatorPage.OperatorAction.Issue, 1);

    public Task<IActionResult> OnPostRecordDeliveryAsync(int pageNumber = 1) =>
        SubmitAsync(InvitationOperatorPage.OperatorAction.RecordDelivery, pageNumber);

    public Task<IActionResult> OnPostSendVerificationAsync(int pageNumber = 1) =>
        SubmitAsync(InvitationOperatorPage.OperatorAction.SendVerification, pageNumber);

    public Task<IActionResult> OnPostArchiveAsync(int pageNumber = 1) =>
        SubmitAsync(InvitationOperatorPage.OperatorAction.Archive, pageNumber);

    private async Task<IActionResult> SubmitAsync(InvitationOperatorPage.OperatorAction action, int pageNumber)
    {
        if (GetOperatorAccess() is not { } access)
            return NotFound();

        if (await InvitationOperatorPage.SubmitAsync(HttpContext, access, action) is not { } result)
            return new EmptyResult();

        if (result.Invitation is { Delivered: false })
        {
            Response.StatusCode = result.Status;
            return await ShowAsync(result, pageNumber);
        }

        ActionMessage = result.Message;
        ActionStatus = result.Status;
        Response.Headers.Location = Url.Page("/Admin/TenantManagement", new { pageNumber });
        return StatusCode(StatusCodes.Status303SeeOther);
    }

    private InvitationOperatorAccess? GetOperatorAccess() =>
        HttpContext.RequestServices.GetService<IInvitationOperatorStore>() is not null
            ? HttpContext.RequestServices.GetService<InvitationOperatorAccess>() : null;

    private async Task<IActionResult> ShowAsync(InvitationPageResult result, int pageNumber, bool archived = false)
    {
        PageNumber = Math.Clamp(pageNumber, 1, LastPage);
        var store = HttpContext.RequestServices.GetRequiredService<IInvitationOperatorStore>();
        IsArchive = archived;
        var rows = await store.ListInvitationsAsync((PageNumber - 1) * PageSize, archived, HttpContext.RequestAborted);
        Invitations = rows.Take(PageSize).ToList();
        HasNextPage = PageNumber < LastPage && rows.Count > PageSize;
        Invitation = InvitationOperatorPage.BuildModel(HttpContext, result);
        Response.Headers["Referrer-Policy"] = "no-referrer";
        return Page();
    }
}
