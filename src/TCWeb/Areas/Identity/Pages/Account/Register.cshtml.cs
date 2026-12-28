using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Linq;
using System.Text;
using System.Text.Encodings.Web;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.UI.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.EntityFrameworkCore;
using TradeControl.Web.Areas.Identity.Data;
using TradeControl.Web.Authorization;
using TradeControl.Web.Data;
using TradeControl.Web.Mail;
using TradeControl.Web.Tenancy;

namespace TradeControl.Web.Areas.Identity.Pages.Account
{
    [AllowAnonymous]
    public class RegisterModel : PageModel
    {
        private static readonly System.Threading.SemaphoreSlim SandboxRegistrationLock = new(1);
        private readonly SignInManager<TradeControlWebUser> _signInManager;
        private readonly UserManager<TradeControlWebUser> _userManager;
        private readonly RoleManager<IdentityRole> _roleManager;
        private readonly ILogger<RegisterModel> _logger;
        private readonly IEmailSender _emailSender;
        private readonly IPlatformEmailSender _platformEmailSender;
        private readonly NodeContext _nodeContext;
        private readonly IConfiguration _configuration;

        public RegisterModel(
            UserManager<TradeControlWebUser> userManager,
            SignInManager<TradeControlWebUser> signInManager,
            RoleManager<IdentityRole> roleManager,
            ILogger<RegisterModel> logger,
            IEmailSender emailSender,
            IPlatformEmailSender platformEmailSender,
            NodeContext nodeContext,
            IConfiguration configuration)
        {
            _userManager = userManager;
            _signInManager = signInManager;
            _roleManager = roleManager;
            _logger = logger;
            _emailSender = emailSender;
            _platformEmailSender = platformEmailSender;
            _nodeContext = nodeContext;
            _configuration = configuration;
        }

        [BindProperty]
        public InputModel Input { get; set; }

        public string ReturnUrl { get; set; }

        public IList<AuthenticationScheme> ExternalLogins { get; set; }

        public class InputModel
        {
            [Required]
            [EmailAddress]
            [Display(Name = "Email")]
            public string Email { get; set; }

            [Required]
            [StringLength(100, ErrorMessage = "The {0} must be at least {2} and at max {1} characters long.", MinimumLength = 12)]
            [DataType(DataType.Password)]
            [Display(Name = "Password")]
            public string Password { get; set; }

            [DataType(DataType.Password)]
            [Display(Name = "Confirm password")]
            [Compare("Password", ErrorMessage = "The password and confirmation password do not match.")]
            public string ConfirmPassword { get; set; }
        }

        public async Task OnGetAsync(string returnUrl = null)
        {
            ReturnUrl = returnUrl;
            ExternalLogins = (await _signInManager.GetExternalAuthenticationSchemesAsync()).ToList();
            if (!ViewData.ContainsKey("CompanyName"))
                ViewData.Add("CompanyName", await _nodeContext.CompanyName());
        }

        public async Task<IActionResult> OnPostAsync(string returnUrl = null)
        {
            var tenant = HttpContext.RequestServices.GetService(typeof(ITenantContext)) as ITenantContext;
            var window = tenant?.RequiredTenant.RegistrationWindow;
            if (window is null)
                return await RegisterAsync(returnUrl, null);

            await SandboxRegistrationLock.WaitAsync(HttpContext.RequestAborted);
            try { return await RegisterAsync(returnUrl, window); }
            finally { SandboxRegistrationLock.Release(); }
        }

        private async Task<IActionResult> RegisterAsync(string returnUrl, SandboxRegistrationWindow? window)
        {
            try
            {
                returnUrl ??= Url.Content("~/");
                ExternalLogins = (await _signInManager.GetExternalAuthenticationSchemesAsync()).ToList();

                if (!ModelState.IsValid)
                    return Page();

                var email = (Input.Email ?? string.Empty).Trim();

                var nodeSettings = new NodeSettings(_nodeContext);
                var isBootstrap = nodeSettings.IsFirstUse;

                if (window is not null && (!isBootstrap || window.ExpiresAtUtc <= DateTimeOffset.UtcNow
                    || !string.Equals(email, window.Email, StringComparison.OrdinalIgnoreCase)))
                    return NotFound();

                if (isBootstrap)
                {
                    var bootstrapAdministratorEmail =
                        window?.Email ?? _configuration["Hosting:BootstrapAdministratorEmail"]?.Trim();

                    if (!string.IsNullOrWhiteSpace(bootstrapAdministratorEmail)
                        && !string.Equals(email, bootstrapAdministratorEmail,
                            StringComparison.OrdinalIgnoreCase))
                    {
                        ModelState.AddModelError(string.Empty,
                            "This tenant is not available for public registration.");
                        return Page();
                    }

                    // Hosted bootstrap reaches registration before Index can seed a
                    // pristine tenant. Seed the lookup catalogue before creating the
                    // first Identity record because proc_NodeDataInit deliberately
                    // clears Identity users during a destructive reinitialisation.
                    var requiresBootstrapSeed =
                        !await _nodeContext.App_tbTemplates.AnyAsync()
                        || !await _nodeContext.App_tbJurisdictions.AnyAsync()
                        || !await _nodeContext.App_tbUocs.AnyAsync()
                        || !await _nodeContext.App_tbMonths.AnyAsync();

                    if (requiresBootstrapSeed)
                        await _nodeContext.InitializeNode();

                    foreach (var roleName in new[]
                             {
                                 Constants.AdministratorsRole,
                                 Constants.ManagersRole
                             })
                    {
                        if (await _roleManager.RoleExistsAsync(roleName))
                            continue;

                        var roleResult = await _roleManager.CreateAsync(
                            new IdentityRole(roleName));
                        if (roleResult.Succeeded)
                            continue;

                        foreach (var error in roleResult.Errors)
                            ModelState.AddModelError(string.Empty, error.Description);

                        return Page();
                    }
                }

                if (!isBootstrap)
                {
                    if (!nodeSettings.HasMailHost && !_platformEmailSender.IsConfigured)
                    {
                        ModelState.AddModelError(string.Empty, "Email service is not configured. Please contact an administrator.");
                        return Page();
                    }

                    var options = await _nodeContext.App_tbOptions.FirstOrDefaultAsync();
                    if (options?.UserRegistrationConfirmTemplateId == null || options?.UserRegistrationAdminNotifyTemplateId == null)
                    {
                        ModelState.AddModelError(string.Empty, "Registration templates are not configured. Please contact an administrator.");
                        return Page();
                    }
                }

                var user = new TradeControlWebUser { UserName = email, Email = email };
                var result = await _userManager.CreateAsync(user, Input.Password);

                if (!result.Succeeded)
                {
                    foreach (var error in result.Errors)
                        ModelState.AddModelError(string.Empty, error.Description);

                    return Page();
                }

                _logger.LogInformation("User created a new account with password.");

                if (isBootstrap)
                {
                    var code0 = await _userManager.GenerateEmailConfirmationTokenAsync(user);
                    var confirmation = await _userManager.ConfirmEmailAsync(user, code0);
                    if (window is not null && !confirmation.Succeeded)
                        return StatusCode(503);

                    // The business profile does not exist yet during pristine bootstrap.
                    // The first registered Identity user is therefore the bootstrap administrator.
                    if (!await _userManager.IsInRoleAsync(user, Constants.AdministratorsRole))
                    {
                        var admin = await _userManager.AddToRoleAsync(user, Constants.AdministratorsRole);
                        if (window is not null && !admin.Succeeded)
                            return StatusCode(503);
                    }

                    if (window is not null)
                        return Content("Registration complete. The sandbox tenant is awaiting activation.");

                    await _signInManager.SignInAsync(user, isPersistent: false);
                    return LocalRedirect(returnUrl);
                }

                var code = await _userManager.GenerateEmailConfirmationTokenAsync(user);
                code = WebEncoders.Base64UrlEncode(Encoding.UTF8.GetBytes(code));
                var callbackUrl = Url.Page(
                    "/Account/ConfirmEmail",
                    pageHandler: null,
                    values: new { area = "Identity", userId = user.Id, code = code, returnUrl = returnUrl },
                    protocol: Request.Scheme);

                if (_emailSender is IdentityEmailSender tcSender)
                {
                    await tcSender.SendRegistrationConfirmAsync(email, callbackUrl);
                }
                else
                {
                    await _emailSender.SendEmailAsync(email, "Confirm your email",
                        $"Please confirm your account by <a href='{HtmlEncoder.Default.Encode(callbackUrl)}'>clicking here</a>.");
                }

                if (_userManager.Options.SignIn.RequireConfirmedAccount)
                    return RedirectToPage("RegisterConfirmation", new { email = email, returnUrl = returnUrl });

                await _signInManager.SignInAsync(user, isPersistent: false);
                return LocalRedirect(returnUrl);
            }
            catch (Exception e)
            {
                await _nodeContext.ErrorLog(e);
                throw;
            }
        }
    }
}
