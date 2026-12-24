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
using Orapmshms.Models;
using Orapmshms.Services;

namespace Orapmshms.Controllers;

[Authorize]
[Route("AssignHotelActionPermissions")]
public sealed class AssignHotelActionPermissionsController : Controller
{
    /// <summary>A save payload well above anything the page itself can produce.</summary>
    private const int MaxPayloadCharacters = 1_500_000;

    private static readonly JsonSerializerOptions PayloadJson = new JsonSerializerOptions
    {
        PropertyNameCaseInsensitive = true,
        AllowTrailingCommas = false
    };

    private readonly IAssignHotelActionPermissionsService _service;
    private readonly string[] _adminRoles;
    private readonly bool _showDetail;

    /// <summary>
    /// Build 20261223a. The service is taken from DI when Program.cs registers
    /// it and built here when it does not, so the module needs NO line in Program.cs.
    /// </summary>
    public AssignHotelActionPermissionsController(
        IServiceProvider services,
        IConfiguration configuration,
        IWebHostEnvironment environment)
    {
        _service = services.GetService<IAssignHotelActionPermissionsService>()
                   ?? new AssignHotelActionPermissionsService(configuration);

        // Running locally (Development), the real database message is shown so a problem
        // can be read off the screen. On the merged server it is never shown.
        _showDetail = environment != null && environment.IsDevelopment();

        // Optional. "AssignHotelActionPermissions:AdminRoles": [ "admin", "superadmin" ]
        // in appsettings.json restricts this page to those roles; see HANDOVER.txt step 3.
        // Read with GetChildren() rather than Get<string[]>() so this module needs nothing
        // beyond IConfiguration itself - no configuration-binder package reference.
        _adminRoles = configuration
            .GetSection("AssignHotelActionPermissions:AdminRoles")
            .GetChildren()
            .Select(c => (c.Value ?? string.Empty).Trim())
            .Where(v => v.Length > 0)
            .ToArray();
    }

    /// <summary>
    /// Hotel Action Permissions now lives on the Property Settings page
    /// (/PropertySettings, tab "Hotel Permissions"). The old address and
    /// every link to it still work. Redirect, never RedirectPermanent.
    /// </summary>
    [HttpGet("")]
    [HttpGet("Index")]
    public IActionResult Index()
    {
        Response.Headers["Cache-Control"] = "no-store, no-cache, must-revalidate";
        // Anything else in the old address (for example ?hn= from the sign-up
        // e-mail, or ?hotelId= from Property Control) is carried over.
        var query = new List<KeyValuePair<string, string?>> { new("tab", "permissions") };
        foreach (var pair in Request.Query)
        {
            if (string.Equals(pair.Key, "tab", StringComparison.OrdinalIgnoreCase)) continue;
            foreach (var value in pair.Value) query.Add(new(pair.Key, value));
        }

        return Redirect(Url.Content("~/PropertySettings") + QueryString.Create(query).ToUriComponent());
    }

    /// <summary>
    /// What Index used to build, unchanged. Called by HotelsPermissionsController / PropertySettingsController
    /// for the Hotels Permissions page. Null when the session has no hotel (the
    /// page then sends the user to sign in, as Index did).
    /// </summary>
    [NonAction]
    public async Task<AssignHotelActionPermissionsViewModel?> BuildPageModelAsync(CancellationToken ct)
    {
        var scope = CurrentScope();
        if (scope.SessionHotelId.Length == 0)
            return null;

        var model = new AssignHotelActionPermissionsViewModel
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

        return model;
    }

    /// <summary>
    /// The category cards for the current hotel selection. A POST so a long hotel list
    /// never ends up in the address bar or a server log, and so the antiforgery token
    /// is checked on it like every other write-shaped request.
    /// </summary>
    [HttpPost("Cards")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Cards([FromForm] List<string>? hotels, CancellationToken ct)
    {
        Response.Headers["Cache-Control"] = "no-store";

        var scope = CurrentScope();
        if (scope.SessionHotelId.Length == 0)
            return StatusCode(StatusCodes.Status401Unauthorized);

        if (hotels != null && hotels.Count > AssignHotelActionPermissionsSaveRequest.MaxHotels)
            return StatusCode(StatusCodes.Status400BadRequest);

        AssignHotelActionPermissionsCardsModel model;
        try
        {
            model = await _service
                .LoadCardsAsync(hotels ?? new List<string>(), scope, ct)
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

        return PartialView("_AssignHotelActionPermissionsCards", model);
    }

    [HttpPost("Save")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Save([FromForm] string? payload, CancellationToken ct)
    {
        Response.Headers["Cache-Control"] = "no-store";

        var scope = CurrentScope();
        if (scope.SessionHotelId.Length == 0)
            return Json(AssignHotelActionPermissionsSaveResult.Fail("Your session has ended. Sign in again."));

        if (string.IsNullOrWhiteSpace(payload) || payload.Length > MaxPayloadCharacters)
            return Json(AssignHotelActionPermissionsSaveResult.Fail("Nothing was sent to save."));

        AssignHotelActionPermissionsSaveRequest? request;
        try
        {
            request = JsonSerializer.Deserialize<AssignHotelActionPermissionsSaveRequest>(payload, PayloadJson);
        }
        catch (JsonException)
        {
            return Json(AssignHotelActionPermissionsSaveResult.Fail("Nothing was sent to save."));
        }

        if (request == null)
            return Json(AssignHotelActionPermissionsSaveResult.Fail("Nothing was sent to save."));

        // Refused here rather than trimmed, so a save can never cover fewer hotels than it
        // reports. The service checks the same bounds again.
        if (request.Hotels.Count > AssignHotelActionPermissionsSaveRequest.MaxHotels ||
            request.Permissions.Count > AssignHotelActionPermissionsSaveRequest.MaxPermissions)
            return Json(AssignHotelActionPermissionsSaveResult.Fail(
                "That is more than one save can carry. Select fewer hotels and save again."));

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
            return Json(AssignHotelActionPermissionsSaveResult.Fail(
                Detail("The permissions could not be saved. Please try again.", ex)));
        }
    }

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
    private AssignHotelActionPermissionsScope CurrentScope() => new AssignHotelActionPermissionsScope
    {
        SessionHotelId = (HttpContext.Session.GetString("hotel") ?? string.Empty).Trim(),
        UserId = (HttpContext.Session.GetString("UserId") ?? string.Empty).Trim(),
        UserName = (HttpContext.Session.GetString("UserName") ?? string.Empty).Trim(),
        Role = (HttpContext.Session.GetString("Role") ?? string.Empty).Trim(),
        AdminRoles = _adminRoles,

        // The remote address of the socket, not an X-Forwarded-For header the caller
        // can write themselves - that was how the legacy page filled its audit column.
        IpAddress = HttpContext.Connection.RemoteIpAddress?.ToString() ?? string.Empty,
        MachineName = Environment.MachineName
    };
}
