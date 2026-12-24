#nullable enable

using System;
using System.Linq;
using Microsoft.Data.SqlClient;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Orapmshms.Models;
using Orapmshms.Services;

namespace Orapmshms.Controllers;

[Authorize]
[Route("PropertySettings")]
public sealed class PropertySettingsController : Controller
{
    private readonly IPropertySettingsService _service;

    /// <summary>
    /// Build 20261223a. SELF-CONTAINED: IServiceProvider, IConfiguration and
    /// IWebHostEnvironment are registered by the host in every ASP.NET Core app,
    /// so this controller can always be activated. The service is taken from DI
    /// when Program.cs registers it and built here when it does not, so the
    /// module needs NO line in Program.cs.
    /// </summary>
    public PropertySettingsController(
        IServiceProvider services,
        IConfiguration configuration,
        Microsoft.AspNetCore.Hosting.IWebHostEnvironment environment)
    {
        _service = services.GetService<IPropertySettingsService>()
                   ?? new PropertySettingsService(configuration, environment);
    }

    [HttpGet("")]
    [HttpGet("Index")]
    public async Task<IActionResult> Index(string? hotelId, CancellationToken ct, string? tab = null)
    {
        Response.Headers["Cache-Control"] = "no-store, no-cache, must-revalidate";
        Response.Headers["Pragma"] = "no-cache";

        // A blank session means the user is not signed in to a property context.
        var scope = CurrentScope();
        if (scope.SessionHotelId.Length == 0)
            return RedirectToAction("Index", "LoginHMS");

        PropertySettingsViewModel model;
        try
        {
            model = await _service.LoadAsync(hotelId, scope, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            model = new PropertySettingsViewModel
            {
                ErrorMessage = "Property settings could not be loaded. Please try again."
            };
        }

        var services = HttpContext.RequestServices;
        var configuration = services.GetRequiredService<IConfiguration>();
        var combined = new PropertySettingsTabsViewModel
        {
            Settings = model,
            ActiveTab = PropertySettingsTabsViewModel.NormalizeTab(tab, hotelId)
        };
        ViewData["PropertySettingsChosen"] = !string.IsNullOrWhiteSpace(hotelId);
        var token = services.GetRequiredService<IAntiforgery>().GetAndStoreTokens(HttpContext).RequestToken;
        ViewData["PagesToHotelAntiforgeryToken"] = token;
        var userId = (HttpContext.Session.GetString("UserId") ?? string.Empty).Trim();
        try
        {
            var activate = services.GetService<IActivatePropertiesService>() ??
                new ActivatePropertiesService(configuration, services.GetService<ILogger<ActivatePropertiesService>>());
            combined.Activate = await activate.GetPageAsync(scope.SessionHotelId, userId, ct);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            services.GetService<ILogger<PropertySettingsController>>()?.LogError(ex, "Property Control load failed.");
            combined.Activate.Message = "Property Control could not be loaded.";
        }
        try
        {
            var pages = services.GetService<IPagesToHotelService>() ?? new PagesToHotelService(configuration);
            // Do not expose the consolidated property/permission catalogue to an unprivileged account.
            if (combined.Activate.IsSuperUser && await pages.IsSuperUserAsync(userId, ct))
            {
                combined.Permissions.Pages.Pages = await pages.GetPagesAsync(ct);
                combined.Permissions.Pages.Hotels = await pages.GetHotelsAsync(ct);
                var actionScope = new AssignHotelActionPermissionsScope
                {
                    SessionHotelId = scope.SessionHotelId, UserId = userId, Role = scope.Role,
                    AdminRoles = configuration.GetSection("AssignHotelActionPermissions:AdminRoles").GetChildren()
                        .Select(c => (c.Value ?? string.Empty).Trim()).Where(v => v.Length > 0).ToArray()
                };
                var actionService = services.GetService<IAssignHotelActionPermissionsService>() ??
                    new AssignHotelActionPermissionsService(configuration);
                var allowed = await actionService.LoadHotelsAsync(actionScope, ct);
                var connectionString = configuration.GetConnectionString("con") ?? configuration.GetConnectionString("DefaultConnection")
                    ?? throw new InvalidOperationException("Connection string missing.");
                await using var connection = new SqlConnection(connectionString);
                await connection.OpenAsync(ct);
                await using var command = new SqlCommand(@"
SELECT am.page_name, pa.menuid, pa.action_id, ISNULL(pa.action_name, ''), ISNULL(pa.action_text, '')
FROM dbo.PageActionsTB pa INNER JOIN dbo.AddMenuTB am ON am.menu_id = pa.menuid
WHERE ISNULL(pa.is_active, 0) = 1;
SELECT email, CONVERT(varchar(50),hotel_id), CONVERT(varchar(50),user_id)
FROM dbo.Hms_accounts WHERE role = 'hotel' AND email IS NOT NULL;", connection);
                command.CommandTimeout = 90;
                await using var reader = await command.ExecuteReaderAsync(ct);
                while (await reader.ReadAsync(ct))
                {
                    if (reader.IsDBNull(0)) continue;
                    combined.Permissions.Actions.Add(new HotelsPermissionsAction
                    {
                        PageName = Convert.ToString(reader.GetValue(0)) ?? "",
                        MenuId = Convert.ToInt32(reader.GetValue(1)), ActionId = Convert.ToInt32(reader.GetValue(2)),
                        ActionName = Convert.ToString(reader.GetValue(3)) ?? "",
                        // v1.1: the caption Super Action Permissions and User Access show. The page
                        // shows this, and falls back to the name only when it is blank.
                        ActionText = (Convert.ToString(reader.GetValue(4)) ?? "").Trim()
                    });
                }
                if (await reader.NextResultAsync(ct))
                {
                    var allowedKeys = allowed.Select(h => h.Value).ToHashSet(StringComparer.Ordinal);
                    while (await reader.ReadAsync(ct))
                    {
                        var email = Convert.ToString(reader.GetValue(0))?.Trim() ?? "";
                        var hid = Convert.ToString(reader.GetValue(1))?.Trim() ?? "";
                        var uid = Convert.ToString(reader.GetValue(2))?.Trim() ?? "";
                        if (email.Length > 0 && allowedKeys.Contains(hid + "|" + uid))
                            combined.Permissions.HotelKeys.Add(new HotelsPermissionsHotelKey { Email = email, HotelId = hid, UserId = uid });
                    }
                }
            }
            else
            {
                combined.Permissions.Pages.LoadFailed = true;
                combined.Permissions.Pages.LoadMessage = "Only authorised super users can allocate hotel permissions.";
            }
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            services.GetService<ILogger<PropertySettingsController>>()?.LogError(ex, "Hotel permissions catalogue load failed.");
            combined.Permissions = new HotelsPermissionsViewModel { ActionsMessage = "Hotel permissions could not be loaded. Please try again." };
        }
        return View(combined);
    }

    [HttpPost("Save")]
    [ValidateAntiForgeryToken]
    [RequestSizeLimit(8 * 1024 * 1024)]
    public async Task<IActionResult> Save(
        [FromForm] PropertySettingsSaveRequest model,
        IFormFile? logoFile,
        IFormFile? imageFile,
        CancellationToken ct)
    {
        Response.Headers["Cache-Control"] = "no-store";

        var scope = CurrentScope();
        if (scope.SessionHotelId.Length == 0)
            return Json(PropertySettingsSaveResult.Fail("Your session has ended. Sign in again."));

        try
        {
            var result = await _service
                .SaveAsync(model, scope, logoFile, imageFile, ct)
                .ConfigureAwait(false);

            if (result.Ok && !string.IsNullOrEmpty(result.LogoUrl))
                result.LogoUrl = Url.Content(result.LogoUrl);

            return Json(result);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            return Json(PropertySettingsSaveResult.Fail("The property could not be saved. Please try again."));
        }
    }

    /// <summary>
    /// Serves a logo that was copied into the project folder instead of wwwroot, so the
    /// page shows it without anyone having to move files first.
    /// </summary>
    /// <summary>
    /// Hotel Workspace, "New property": the country and currency lists of
    /// Property SignUp - the same two lists the sign-up page itself shows.
    /// Asked for when the form is opened, so an ordinary page load does not
    /// pay for them.
    /// </summary>
    [HttpGet("SignUpLists")]
    public async Task<IActionResult> SignUpLists(CancellationToken ct)
    {
        Response.Headers["Cache-Control"] = "no-store";

        if (CurrentScope().SessionHotelId.Length == 0)
            return Json(new { ok = false, message = "Your session has ended. Sign in again." });

        try
        {
            var services = HttpContext.RequestServices;
            var signUp = services.GetService<IHotelSignUpService>()
                ?? new HotelSignUpService(
                       services.GetRequiredService<IConfiguration>(),
                       services.GetService<ILogger<HotelSignUpService>>()
                       ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<HotelSignUpService>.Instance);

            var (countries, currencies) = await signUp.GetListsAsync(ct).ConfigureAwait(false);

            return Json(new
            {
                ok = true,
                countries = countries.Select(c => new { value = c.Value, text = c.Text }),
                currencies = currencies.Select(c => new { value = c.Value, text = c.Text })
            });
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            return Json(new { ok = false, message = "The sign-up lists could not be loaded. Please try again." });
        }
    }

    /// <summary>
    /// Hotel Workspace, Property Settings, "Copy tax and options from...":
    /// the tax rates and the property options of ANOTHER property, read with
    /// the same LoadAsync and the same scope as the page itself, so an account
    /// that may not open a property cannot read it here either. Nothing is
    /// written: the values are put into the open form as unsaved changes.
    /// </summary>
    [HttpGet("CopySource")]
    public async Task<IActionResult> CopySource(string? hotelId, CancellationToken ct)
    {
        Response.Headers["Cache-Control"] = "no-store";

        var scope = CurrentScope();
        if (scope.SessionHotelId.Length == 0)
            return Json(new { ok = false, message = "Your session has ended. Sign in again." });

        var wanted = (hotelId ?? string.Empty).Trim();
        if (wanted.Length == 0 || wanted.Length > 50)
            return Json(new { ok = false, message = "Choose a property to copy from." });

        try
        {
            var source = await _service.LoadAsync(wanted, scope, ct).ConfigureAwait(false);

            // LoadAsync opens the FIRST property this account may see when the
            // one asked for is not in its list. That must never be handed back
            // as if it were the property that was asked for.
            if (!source.HasProperty ||
                !string.Equals(source.HotelId, wanted, StringComparison.OrdinalIgnoreCase))
                return Json(new { ok = false, message = "That property's settings could not be read." });

            return Json(new
            {
                ok = true,
                hotelId = source.HotelId,
                name = source.Name,
                gst = source.Tax.Gst,
                bedTax = source.Tax.BedTax,
                vat = source.Tax.Vat,
                bankTransferTax = source.Tax.BankTransferTax,
                includeInRate = source.Tax.IncludeInRate,
                showVatOnInvoice = source.ShowVatOnInvoice,
                monthWise = source.MonthWise,
                isRestaurant = source.IsRestaurant,
                isClosing = source.IsClosing,
                isRoundTotal = source.IsRoundTotal
            });
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            return Json(new { ok = false, message = "That property's settings could not be read. Please try again." });
        }
    }

    [HttpGet("Image")]
    public IActionResult Image(string? f)
    {
        if (string.IsNullOrWhiteSpace(HttpContext.Session.GetString("hotel")))
            return NotFound();

        var file = _service.OpenProjectImage(f);
        if (file == null) return NotFound();

        Response.Headers["Cache-Control"] = "private, max-age=300";
        return File(file.Value.Content, file.Value.ContentType);
    }

    /// <summary>Session keys are the master's own, spelt exactly as it writes them.</summary>
    private PropertySettingsScope CurrentScope() => new PropertySettingsScope
    {
        SessionHotelId = (HttpContext.Session.GetString("hotel") ?? string.Empty).Trim(),
        Role = (HttpContext.Session.GetString("Role") ?? string.Empty).Trim()
    };
}
