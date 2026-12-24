#nullable enable

using Microsoft.Extensions.DependencyInjection;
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
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Orapmshms.Models;
using Orapmshms.Services;

namespace Orapmshms.Controllers;

[Authorize]
[Route("SuperActionPermissions")]
public sealed class SuperActionPermissionsController : Controller
{
    /// <summary>A save payload well above anything the page itself can produce.</summary>
    private const int MaxPayloadCharacters = 1_500_000;

    /// <summary>
    /// The Cards post sends one form entry per hotel and one per user. ASP.NET Core
    /// rejects a form with more than 1024 entries by default, BEFORE the action runs, so
    /// the limit is raised here - inside the module, because Program.cs is not shipped.
    /// </summary>
    private const int FormValueLimit =
        SuperActionPermissionsSaveRequest.MaxHotels + SuperActionPermissionsSaveRequest.MaxUsers + 32;

    private static readonly JsonSerializerOptions PayloadJson = new JsonSerializerOptions
    {
        PropertyNameCaseInsensitive = true,
        AllowTrailingCommas = false
    };

    private readonly ISuperActionPermissionsService _service;
    private readonly string[] _adminRoles;
    private readonly bool _showDetail;

    public SuperActionPermissionsController(
        IConfiguration configuration,
        IWebHostEnvironment environment,
        IServiceProvider services)
    {
        // the host's registration when there is one; built here when there is not, so
        // Program.cs needs no line for this page
        _service = services.GetService<ISuperActionPermissionsService>()
                   ?? new SuperActionPermissionsService(configuration);

        // Optional. "SuperActionPermissions:AdminRoles": [ "admin", "superadmin" ] in
        // appsettings.json restricts this page to those roles; see HANDOVER.txt step 3.
        // Read with GetChildren() rather than Get<string[]>() so this module needs nothing
        // beyond IConfiguration itself - no configuration-binder package reference.
        _adminRoles = configuration
            .GetSection("SuperActionPermissions:AdminRoles")
            .GetChildren()
            .Select(c => (c.Value ?? string.Empty).Trim())
            .Where(v => v.Length > 0)
            .ToArray();

        // Running locally (Development), the real database message is shown so a problem
        // can be read off the screen. On the merged server it is never shown.
        _showDetail = environment != null && environment.IsDevelopment();
    }

    [HttpGet("")]
    [HttpGet("Index")]
    public async Task<IActionResult> Index(CancellationToken ct)
    {
        Response.Headers["Cache-Control"] = "no-store, no-cache, must-revalidate";
        Response.Headers["Pragma"] = "no-cache";

        var scope = CurrentScope();
        if (scope.SessionHotelId.Length == 0)
            return RedirectToAction("Index", "LoginHMS");
        if (!MayOpen(scope)) return Forbid();

        var model = new SuperActionPermissionsViewModel
        {
            CanChooseAnyHotel = scope.CanChooseAnyHotel
        };

        try
        {
            model.Hotels = await _service.LoadHotelsAsync(scope, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            model.ErrorMessage = Detail("The hotel list could not be loaded. Please try again.", ex);
        }

        return View(model);
    }

    /// <summary>
    /// The users of the hotels now selected, as JSON for the second multi-select.
    /// A POST so a long hotel list never ends up in the address bar or a server log, and
    /// so the antiforgery token is checked on it like every other write-shaped request.
    /// </summary>
    [HttpPost("Users")]
    [ValidateAntiForgeryToken]
    [RequestFormLimits(ValueCountLimit = FormValueLimit)]
    public async Task<IActionResult> Users([FromForm] List<string>? hotels, CancellationToken ct)
    {
        Response.Headers["Cache-Control"] = "no-store";

        var scope = CurrentScope();
        if (scope.SessionHotelId.Length == 0)
            return StatusCode(StatusCodes.Status401Unauthorized);
        if (!MayOpen(scope)) return StatusCode(StatusCodes.Status403Forbidden);

        if (hotels != null && hotels.Count > SuperActionPermissionsSaveRequest.MaxHotels)
            return StatusCode(StatusCodes.Status400BadRequest);

        try
        {
            var users = await _service
                .LoadUsersAsync(hotels ?? new List<string>(), scope, ct)
                .ConfigureAwait(false);

            return Json(users.Select(u => new { value = u.Value, text = u.Text }));
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return StatusCode(StatusCodes.Status500InternalServerError,
                Detail("The user list could not be loaded. Please try again.", ex));
        }
    }

    /// <summary>The category cards for the current hotel and user selection.</summary>
    [HttpPost("Cards")]
    [ValidateAntiForgeryToken]
    [RequestFormLimits(ValueCountLimit = FormValueLimit)]
    public async Task<IActionResult> Cards(
        [FromForm] List<string>? hotels, [FromForm] List<string>? users, CancellationToken ct)
    {
        Response.Headers["Cache-Control"] = "no-store";

        var scope = CurrentScope();
        if (scope.SessionHotelId.Length == 0)
            return StatusCode(StatusCodes.Status401Unauthorized);
        if (!MayOpen(scope)) return StatusCode(StatusCodes.Status403Forbidden);

        if ((hotels != null && hotels.Count > SuperActionPermissionsSaveRequest.MaxHotels) ||
            (users != null && users.Count > SuperActionPermissionsSaveRequest.MaxUsers))
            return StatusCode(StatusCodes.Status400BadRequest);

        SuperActionPermissionsCardsModel model;
        try
        {
            model = await _service
                .LoadCardsAsync(hotels ?? new List<string>(), users ?? new List<string>(), scope, ct)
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

        return PartialView("_SuperActionPermissionsCards", model);
    }

    [HttpPost("Save")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Save([FromForm] string? payload, CancellationToken ct)
    {
        Response.Headers["Cache-Control"] = "no-store";

        var scope = CurrentScope();
        if (scope.SessionHotelId.Length == 0)
            return Json(SuperActionPermissionsSaveResult.Fail("Your session has ended. Sign in again."));
        if (!MayOpen(scope))
            return Json(SuperActionPermissionsSaveResult.Fail(
                "This account is not allowed to assign permissions."));

        if (string.IsNullOrWhiteSpace(payload) || payload.Length > MaxPayloadCharacters)
            return Json(SuperActionPermissionsSaveResult.Fail("Nothing was sent to save."));

        SuperActionPermissionsSaveRequest? request;
        try
        {
            request = JsonSerializer.Deserialize<SuperActionPermissionsSaveRequest>(payload, PayloadJson);
        }
        catch (JsonException)
        {
            return Json(SuperActionPermissionsSaveResult.Fail("Nothing was sent to save."));
        }

        if (request == null)
            return Json(SuperActionPermissionsSaveResult.Fail("Nothing was sent to save."));

        // "hotels": null in the json replaces the initialiser with null, so these are
        // restored before anything reads .Count.
        request.Hotels ??= new List<string>();
        request.Users ??= new List<string>();
        request.Permissions ??= new List<SuperActionPermissionsSaveItem>();

        // Refused here rather than trimmed, so a save can never cover fewer users than it
        // reports. The service checks the same bounds again.
        if (request.Hotels.Count > SuperActionPermissionsSaveRequest.MaxHotels ||
            request.Users.Count > SuperActionPermissionsSaveRequest.MaxUsers ||
            request.Permissions.Count > SuperActionPermissionsSaveRequest.MaxPermissions)
            return Json(SuperActionPermissionsSaveResult.Fail(
                "That is more than one save can carry. Select fewer users and save again."));

        try
        {
            var result = await _service.SaveAsync(request, scope, ct).ConfigureAwait(false);
            return Json(result);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return Json(SuperActionPermissionsSaveResult.Fail(
                Detail("The permissions could not be saved. Please try again.", ex)));
        }
    }

    /// <summary>
    /// Who may use this page at all.
    ///
    /// With SuperActionPermissions:AdminRoles set in appsettings.json, only those roles
    /// may - every other account is refused outright, on all four actions.
    ///
    /// Without the setting the page behaves as the legacy one did, which had no check of
    /// any kind, except that a property-level account is already confined to its own
    /// hotel. Setting the roles is HANDOVER.txt step 3, and it is what closes this.
    /// </summary>
    private bool MayOpen(SuperActionPermissionsScope scope) =>
        _adminRoles.Length == 0 || scope.CanChooseAnyHotel;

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
    /// Identity comes from the session only. The legacy page took user_id, username and
    /// hotel_id from the query string (UD / UN / hd, Base64) and wrote them into the
    /// session, which let anyone act as any user of any hotel. Nothing here reads them.
    /// Session keys are the master's own, spelt exactly as it writes them.
    /// </summary>
    private SuperActionPermissionsScope CurrentScope() => new SuperActionPermissionsScope
    {
        SessionHotelId = (HttpContext.Session.GetString("hotel") ?? string.Empty).Trim(),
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
