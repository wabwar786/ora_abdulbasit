#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Orapmshms.Filters;
using Orapmshms.Models;
using Orapmshms.Services;

namespace Orapmshms.Controllers;

/// <summary>
/// Assign User Action Permissions.
///
/// WHAT THE SECURITY WAS
///
///   * hotel_id, user_id and username all came from the query string, Base64-encoded
///     (?hd=, ?UD=, ?UN=). Base64 is not encryption. Changing ?hd= read and wrote
///     ANOTHER property's user permissions.
///   * Worse than that: LoadSessionData wrote those three values back into Session, so a
///     single crafted link re-pointed the whole signed-in session at another hotel for
///     every page that followed.
///   * The hidden fields hdHotelId and hdLoggedInUserId fed the SQL directly, and a
///     hidden field is whatever the browser posts.
///   * No [Authorize], no antiforgery token, no role gate.
///   * SetStatus("Save failed: " + ex.Message) put the raw database error on the screen,
///     table names and all, in every environment.
///   * GetClientIp() took HTTP_X_FORWARDED_FOR - a header the caller writes - and stored
///     it in the ipAddress audit column.
///   * The save was one round trip per user x page x action with no transaction, so a
///     failure half way left half the permissions written and no way to tell which half.
///
/// All of it is closed here. The hotel id, the user id and the name come from the
/// SESSION; every statement is scoped to that hotel; everything is parameterised; both
/// posts carry an antiforgery token; the audit column gets the socket's own remote
/// address; the save is one transaction; and the real error text only ever appears when
/// running locally.
///
/// WHAT THE PAGE SHOWS AND DOES has not changed: the same multi-select of the property's
/// users with its green + (select all) and red x (clear), the same category cards with
/// their Select All, the same "Category | Menu" page blocks, the same checkbox per
/// action, the same Save, and the same status line - now a badge and a toast.
///
/// Since workspace build 20261228s1 the page itself is the Pages &amp; Permissions tab of User Management
/// (/hmssignup?tab=access); /AssignUserActionPermissions?classic=1 still opens this page as it was.
/// New for the workspace: POST Access - one user's permissions over all of the hotel's pages, as JSON,
/// behind the same session scope and the same AdminRoles gate as everything else here. The workspace
/// saves through the Save action below, unchanged.
/// </summary>
[Authorize]
[AssignUserActionPermissionsSession]
[Route("AssignUserActionPermissions")]
public sealed class AssignUserActionPermissionsController : Controller
{
    /// <summary>A save payload well above anything the page itself can produce.</summary>
    private const int MaxPayloadCharacters = 1_500_000;

    private static readonly JsonSerializerOptions PayloadJson = new JsonSerializerOptions
    {
        PropertyNameCaseInsensitive = true,
        AllowTrailingCommas = false
    };

    private readonly IAssignUserActionPermissionsService _service;
    private readonly string[] _adminRoles;
    private readonly bool _showDetail;
    private readonly IServiceProvider _services;
    private readonly IConfiguration _configuration;
    private IStaffWorkspaceService? _workspace;

    /// <summary>
    /// SELF-CONTAINED ON PURPOSE.
    ///
    /// The three things this constructor asks for - IServiceProvider, IConfiguration,
    /// IWebHostEnvironment - are registered by the host itself, always, in every
    /// ASP.NET Core app. So this controller can ALWAYS be activated and the page can
    /// never fail with "Unable to resolve service for type
    /// 'IAssignUserActionPermissionsService'".
    ///
    /// The service is taken from DI when Program.cs registers it, and built here when it
    /// does not. That means the module needs NO line in Program.cs at all - nothing
    /// shared is touched, so nothing shared can conflict on merge.
    /// </summary>
    public AssignUserActionPermissionsController(
        IServiceProvider services,
        IConfiguration configuration,
        IWebHostEnvironment environment)
    {
        _service = services.GetService<IAssignUserActionPermissionsService>()
                   ?? new AssignUserActionPermissionsService(configuration);
        _services = services;
        _configuration = configuration;

        // Running locally (Development), the real database message is shown so a problem
        // can be read off the screen. On the merged server it is never shown.
        _showDetail = environment != null && environment.IsDevelopment();

        // Optional. "AssignUserActionPermissions:AdminRoles": [ "admin", "superadmin" ]
        // in appsettings.json restricts this page to those roles. Left out, the page
        // behaves exactly as the legacy one did - any signed-in user of the property.
        // Read with GetChildren() rather than Get<string[]>() so this module needs
        // nothing beyond IConfiguration itself - no configuration-binder package.
        var section = configuration.GetSection("AssignUserActionPermissions:AdminRoles");

        var raw = section.GetChildren()
            .Select(c => c.Value ?? string.Empty)
            .ToList();

        // Written as a scalar - "AdminRoles": "admin,superadmin" - GetChildren()
        // returns nothing and the gate would be empty, which means "allow everyone".
        // An administrator who thought they had locked the page down would have
        // opened it instead, with no error anywhere, so the scalar form is accepted.
        if (raw.Count == 0 && !string.IsNullOrWhiteSpace(section.Value))
            raw = section.Value.Split(',').ToList();

        _adminRoles = raw
            .Select(v => v.Trim())
            .Where(v => v.Length > 0)
            .ToArray();
    }

    /// <summary>
    /// The page is now the Pages &amp; Permissions tab of User Management, so menu links and bookmarks go
    /// there. Redirect, never RedirectPermanent - a 301 is cached for ever. ?classic=1 opens this page as before.
    /// </summary>
    [HttpGet("")]
    [HttpGet("Index")]
    public async Task<IActionResult> Index(string? classic, CancellationToken ct)
    {
        Response.Headers["Cache-Control"] = "no-store, no-cache, must-revalidate";
        Response.Headers["Pragma"] = "no-cache";

        var scope = CurrentScope();
        if (scope.HotelId.Length == 0)
            return RedirectToAction("Index", "LoginHMS");

        if (classic != "1")
            return Redirect(Url.Content("~/hmssignup") + "?tab=access");

        var model = new AssignUserActionPermissionsViewModel();

        if (!scope.IsAllowed)
        {
            model.ErrorMessage = "You do not have permission to change user permissions.";
            return View(model);
        }

        try
        {
            model.Users = await _service.LoadUsersAsync(scope, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            // The legacy wrote "Load users failed: " + ex.Message straight onto the page.
            model.ErrorMessage = Detail("The user list could not be loaded. Please try again.", ex);
        }

        return View(model);
    }

    /// <summary>
    /// The category cards for the current user selection. A POST so a long user list
    /// never ends up in the address bar or a server log, and so the antiforgery token is
    /// checked on it like every other write-shaped request.
    /// </summary>
    [HttpPost("Cards")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Cards([FromForm] List<string>? users, CancellationToken ct)
    {
        Response.Headers["Cache-Control"] = "no-store";

        var scope = CurrentScope();
        if (scope.HotelId.Length == 0)
            return StatusCode(StatusCodes.Status401Unauthorized);

        if (!scope.IsAllowed)
            return StatusCode(StatusCodes.Status403Forbidden);

        if (users != null && users.Count > AssignUserActionPermissionsSaveRequest.MaxUsers)
            return StatusCode(StatusCodes.Status400BadRequest);

        AssignUserActionPermissionsCardsModel model;
        try
        {
            model = await _service
                .LoadCardsAsync(users ?? new List<string>(), scope, ct)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return StatusCode(StatusCodes.Status500InternalServerError,
                Detail("The permissions could not be loaded. Please try again.", ex));
        }

        return PartialView("_AssignUserActionPermissionsCards", model);
    }

    /// <summary>
    /// For the User Management workspace: ONE user's permissions over all of the hotel's pages, as JSON.
    /// user is the account's user_id; it is only used after the service has matched it to this hotel.
    /// Same scope, same AdminRoles gate and same antiforgery check as Cards and Save.
    /// </summary>
    [HttpPost("Access")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Access([FromForm] string? user, CancellationToken ct)
    {
        Response.Headers["Cache-Control"] = "no-store";

        var scope = CurrentScope();
        if (scope.HotelId.Length == 0)
            return StatusCode(StatusCodes.Status401Unauthorized);

        if (!scope.IsAllowed)
            return Json(new { ok = false, denied = true, message = "You do not have permission to change user permissions.", pages = Array.Empty<object>() });

        var userId = (user ?? string.Empty).Trim();
        if (userId.Length == 0 || userId.Length > 50)
            return Json(new { ok = false, denied = false, message = "Please select at least one user", pages = Array.Empty<object>() });

        try
        {
            var access = await Workspace().LoadAccessAsync(scope.HotelId, userId, ct).ConfigureAwait(false);
            if (!access.UserFound)
                return Json(new { ok = false, denied = false, message = "This user no longer exists. The list has been refreshed.", pages = Array.Empty<object>() });

            return Json(new
            {
                ok = true,
                denied = false,
                message = string.Empty,
                pages = access.Pages.Select(p => new
                {
                    menuId = p.MenuId,
                    category = p.Category,
                    menu = p.Menu,
                    actions = p.Actions.Select(a => new { id = a.ActionId, text = a.ActionText, on = a.Allowed }).ToList()
                }).ToList()
            });
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return Json(new { ok = false, denied = false, message = Detail("The permissions could not be loaded. Please try again.", ex), pages = Array.Empty<object>() });
        }
    }

    /// <summary>From DI when it is registered, otherwise built here - Program.cs does not have to change.</summary>
    private IStaffWorkspaceService Workspace() =>
        _workspace ??= _services.GetService<IStaffWorkspaceService>()
            ?? new StaffWorkspaceService(
                _configuration,
                (_services.GetService<ILoggerFactory>() ?? NullLoggerFactory.Instance).CreateLogger<StaffWorkspaceService>());

    [HttpPost("Save")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Save([FromForm] string? payload, CancellationToken ct)
    {
        Response.Headers["Cache-Control"] = "no-store";

        var scope = CurrentScope();
        if (scope.HotelId.Length == 0)
            return Reply(AssignUserActionPermissionsSaveResult.Fail("Your session has ended. Sign in again."));

        if (!scope.IsAllowed)
            return Reply(AssignUserActionPermissionsSaveResult.Fail(
                "You do not have permission to change user permissions."));

        if (string.IsNullOrWhiteSpace(payload) || payload.Length > MaxPayloadCharacters)
            return Reply(AssignUserActionPermissionsSaveResult.Fail("Nothing was sent to save."));

        AssignUserActionPermissionsSaveRequest? request;
        try
        {
            request = JsonSerializer.Deserialize<AssignUserActionPermissionsSaveRequest>(payload, PayloadJson);
        }
        catch (JsonException)
        {
            return Reply(AssignUserActionPermissionsSaveResult.Fail("Nothing was sent to save."));
        }

        if (request == null)
            return Reply(AssignUserActionPermissionsSaveResult.Fail("Nothing was sent to save."));

        // Refused here rather than trimmed, so a save can never cover fewer users than it
        // reports. The service checks the same bounds again.
        if (request.Users.Count > AssignUserActionPermissionsSaveRequest.MaxUsers ||
            request.Permissions.Count > AssignUserActionPermissionsSaveRequest.MaxPermissions)
            return Reply(AssignUserActionPermissionsSaveResult.Fail(
                "That is more than one save can carry. Select fewer users and save again."));

        try
        {
            var result = await _service.SaveAsync(request, scope, ct).ConfigureAwait(false);
            return Reply(result);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            // The legacy put ex.Message on the screen. This does not.
            return Reply(AssignUserActionPermissionsSaveResult.Fail(
                Detail("The permissions could not be saved. Please try again.", ex)));
        }
    }

    /// <summary>
    /// The JSON reply, written as lowercase keys by hand.
    ///
    /// The host may set PropertyNamingPolicy = null, or swap System.Text.Json for
    /// Newtonsoft, either of which would change the casing of a serialised model and
    /// break the page's own script. An anonymous object written out like this always
    /// arrives as { ok, message, users, permissions }, whatever the host is configured
    /// to do.
    /// </summary>
    private IActionResult Reply(AssignUserActionPermissionsSaveResult result) =>
        Json(new
        {
            ok = result.Ok,
            message = result.Message,
            users = result.Users,
            permissions = result.Permissions
        });

    /// <summary>
    /// The message the user sees. Locally it carries the real database error so the cause
    /// is on screen; on the merged server it is only the fixed sentence, so nothing about
    /// the schema ever leaves the machine.
    /// </summary>
    private string Detail(string message, Exception ex)
    {
        if (!_showDetail || ex == null) return message;

        var inner = ex;
        while (inner.InnerException != null) inner = inner.InnerException;
        return message + "  [local only] " + inner.GetType().Name + ": " + inner.Message;
    }

    /// <summary>
    /// Identity comes from the session only. The legacy page took hotel_id, user_id and
    /// username from the query string (hd / UD / UN, Base64) and WROTE THEM INTO the
    /// session, which let anyone act as any user of any property. Nothing here reads
    /// them. Session keys are the master's own, spelt exactly as it writes them.
    /// </summary>
    private AssignUserActionPermissionsScope CurrentScope() => new AssignUserActionPermissionsScope
    {
        HotelId = (HttpContext.Session.GetString("hotel") ?? string.Empty).Trim(),
        UserId = (HttpContext.Session.GetString("UserId") ?? string.Empty).Trim(),
        UserName = (HttpContext.Session.GetString("UserName") ?? string.Empty).Trim(),
        Role = (HttpContext.Session.GetString("Role") ?? string.Empty).Trim(),
        AdminRoles = _adminRoles,

        // The remote address of the socket, not an X-Forwarded-For header the caller can
        // write themselves - that was how the legacy page filled its audit column.
        IpAddress = HttpContext.Connection.RemoteIpAddress?.ToString() ?? string.Empty,
        MachineName = Environment.MachineName
    };
}
