#nullable enable

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.DependencyInjection;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Hosting;
using Orapmshms.Models;
using Orapmshms.Services;

namespace Orapmshms.Controllers;

/// <summary>
/// User List.
///
/// The legacy page had NO protection of any kind - no [Authorize], no session check,
/// no role check and no antiforgery token - while being able to set the password of
/// any account on the platform and switch any account off. All four are added here.
/// Nothing about what the page does has changed.
///
/// The type names match the page name exactly - UserList*, as the Web Form was
/// called. A full-text search of master for "UserList" returned 0 hits, so no
/// type, view, route or CSS class in this module collides with anything there.
/// </summary>
[Authorize]
[Route("UserList")]
public sealed class UserListController : Controller
{
    private readonly IUserListService _service;
    private readonly string[] _adminRoles;
    private readonly bool _showDetail;

    public UserListController(
        IConfiguration configuration,
        IWebHostEnvironment environment,
        IServiceProvider services)
    {
        // the host's registration when there is one; built here when there is not, so
        // Program.cs needs no line for this page
        _service = services.GetService<IUserListService>()
                   ?? new UserListService(
                          configuration,
                          services.GetRequiredService<ILoggerFactory>().CreateLogger<UserListService>());

        // Optional. "UserList": { "AdminRoles": [ "admin", "superadmin" ] } in
        // appsettings.json restricts this page to those roles. Read with GetChildren()
        // rather than Get<string[]>() so the module needs nothing beyond
        // IConfiguration - no configuration-binder package to add on merge.
        _adminRoles = configuration
            .GetSection("UserList:AdminRoles")
            .GetChildren()
            .Select(c => (c.Value ?? string.Empty).Trim())
            .Where(v => v.Length > 0)
            .ToArray();

        _showDetail = environment != null && environment.IsDevelopment();
    }

    /// <summary>
    /// The page now lives as the "All Users" tab of /createuser (Platform Users); the
    /// old address lands on that tab. /UserList/Logs and the posts stay here.
    /// </summary>
    [HttpGet("")]
    [HttpGet("Index")]
    public IActionResult Index()
    {
        Response.Headers["Cache-Control"] = "no-store, no-cache, must-revalidate";
        Response.Headers["Pragma"] = "no-cache";
        return Redirect(Url.Content("~/createuser") + "?tab=all");
    }

    /// <summary>
    /// The All Users tab's model - the old Index, returning the model instead of the
    /// view. A refused account gets the same message the old page showed, in the tab.
    /// </summary>
    [NonAction]
    public async Task<UserListViewModel> BuildPageModelAsync(CancellationToken ct)
    {
        if (!MayOpen()) return RefusedModel();

        UserListViewModel model;
        try
        {
            model = await _service
                .LoadIndexAsync(UserListLimits.MainUsersHotelId, ct)
                .ConfigureAwait(false);
            model.ShowSessions = CanSeeSessions();
            if (model.ShowSessions) await AttachSessionsAsync(model.Users, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            await SafeLogAsync(UserListLimits.MainUsersHotelId, ex, ct).ConfigureAwait(false);

            model = new UserListViewModel
            {
                ErrorMessage = Detail("Something went wrong. Please try again later.", ex)
            };
        }

        return model;
    }

    /// <summary>The users of one hotel, as JSON, for when the dropdown changes.</summary>
    [HttpPost("Users")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Users([FromForm] string? hotelId, CancellationToken ct)
    {
        Response.Headers["Cache-Control"] = "no-store";

        if (SessionHotelId().Length == 0) return StatusCode(StatusCodes.Status401Unauthorized);
        if (!MayOpen()) return StatusCode(StatusCodes.Status403Forbidden);

        var hotel = Clean(hotelId, UserListLimits.MaxHotelIdLength);
        if (hotel.Length == 0) hotel = UserListLimits.MainUsersHotelId;

        try
        {
            var users = await _service.LoadUsersAsync(hotel, ct).ConfigureAwait(false);
            if (CanSeeSessions()) await AttachSessionsAsync(users, ct).ConfigureAwait(false);
            return Json(users);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            await SafeLogAsync(hotel, ex, ct).ConfigureAwait(false);
            return StatusCode(StatusCodes.Status500InternalServerError,
                Detail("Something went wrong. Please try again later.", ex));
        }
    }

    /// <summary>Set a new password for one account.</summary>
    [HttpPost("Password")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Password(
        [FromForm] string? hid, [FromForm] string? password, CancellationToken ct)
    {
        Response.Headers["Cache-Control"] = "no-store";

        if (SessionHotelId().Length == 0)
            return Json(UserListResult.Fail("Your session has ended. Sign in again."));
        if (!MayOpen())
            return Json(UserListResult.Fail("This account is not allowed to change passwords."));

        var id = Clean(hid, UserListLimits.MaxHidLength);
        if (id.Length == 0) return Json(UserListResult.Fail("Invalid request."));

        // NOT trimmed, and NOT cleaned: a password may legitimately contain spaces or
        // any other character. Only its length is checked.
        var secret = password ?? string.Empty;

        if (secret.Trim().Length == 0)
            return Json(UserListResult.Fail("Please enter new password."));

        if (secret.Length < UserListLimits.MinPasswordLength)
            return Json(UserListResult.Fail(
                "The password must be at least " +
                UserListLimits.MinPasswordLength + " characters."));

        if (secret.Length > UserListLimits.MaxPasswordLength)
            return Json(UserListResult.Fail(
                "The password must be " + UserListLimits.MaxPasswordLength +
                " characters or fewer."));

        try
        {
            var result = await _service
                .ChangePasswordAsync(id, secret, Audit(), ct)
                .ConfigureAwait(false);

            return Json(result);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (SqlException ex) when (IsBadId(ex))
        {
            return Json(UserListResult.Fail("Invalid request."));
        }
        catch (Exception ex)
        {
            await SafeLogAsync(string.Empty, ex, ct).ConfigureAwait(false);
            return Json(UserListResult.Fail(
                Detail("Something went wrong. Please try again later.", ex)));
        }
    }

    /// <summary>Switch one account between ACTIVE and INACTIVE.</summary>
    [HttpPost("Status")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Status([FromForm] string? hid, CancellationToken ct)
    {
        Response.Headers["Cache-Control"] = "no-store";

        if (SessionHotelId().Length == 0)
            return Json(UserListResult.Fail("Your session has ended. Sign in again."));
        if (!MayOpen())
            return Json(UserListResult.Fail("This account is not allowed to change a user's status."));

        var id = Clean(hid, UserListLimits.MaxHidLength);
        if (id.Length == 0) return Json(UserListResult.Fail("Invalid request."));

        try
        {
            var result = await _service.ToggleStatusAsync(id, Audit(), ct).ConfigureAwait(false);
            return Json(result);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (SqlException ex) when (IsBadId(ex))
        {
            return Json(UserListResult.Fail("Invalid request."));
        }
        catch (Exception ex)
        {
            await SafeLogAsync(string.Empty, ex, ct).ConfigureAwait(false);
            return Json(UserListResult.Fail(
                Detail("Something went wrong. Please try again later.", ex)));
        }
    }

    /// <summary>
    /// Delete one account. The service deletes only an INACTIVE, non-'hotel' row, so an
    /// active user can never be removed even by a hand-made post.
    /// </summary>
    [HttpPost("Delete")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Delete([FromForm] string? hid, CancellationToken ct)
    {
        Response.Headers["Cache-Control"] = "no-store";

        if (SessionHotelId().Length == 0)
            return Json(UserListResult.Fail("Your session has ended. Sign in again."));
        if (!MayOpen())
            return Json(UserListResult.Fail("This account is not allowed to delete a user."));

        var id = Clean(hid, UserListLimits.MaxHidLength);
        if (id.Length == 0) return Json(UserListResult.Fail("Invalid request."));

        try
        {
            var result = await _service.DeleteAsync(id, Audit(), ct).ConfigureAwait(false);
            return Json(result);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (SqlException ex) when (IsBadId(ex))
        {
            return Json(UserListResult.Fail("Invalid request."));
        }
        catch (Exception ex)
        {
            await SafeLogAsync(string.Empty, ex, ct).ConfigureAwait(false);
            return Json(UserListResult.Fail(
                Detail("Something went wrong. Please try again later.", ex)));
        }
    }

    /// <summary>
    /// What one user of the list may do: their pages that carry actions, and for each action
    /// whether it is allowed. READ ONLY, as JSON, for the Permissions button of the list.
    ///
    /// Nothing new is queried: the account comes from the list's own LoadUsersAsync and the
    /// permissions from Super Action Permissions' own LoadHotelsAsync / LoadCardsAsync, with
    /// the caller's own scope - so a caller sees here exactly what that page would show them.
    /// </summary>
    [HttpGet("Permissions")]
    public async Task<IActionResult> Permissions(
        [FromQuery(Name = "h")] string? hid, [FromQuery(Name = "hotel")] string? hotelId, CancellationToken ct)
    {
        Response.Headers["Cache-Control"] = "no-store";

        if (SessionHotelId().Length == 0) return StatusCode(StatusCodes.Status401Unauthorized);
        if (!MayOpen()) return StatusCode(StatusCodes.Status403Forbidden);

        var id = Clean(hid, UserListLimits.MaxHidLength);
        var hotel = Clean(hotelId, UserListLimits.MaxHotelIdLength);
        if (id.Length == 0 || hotel.Length == 0 || hotel == UserListLimits.AllHotelsId)
            return Json(new { ok = false, message = "That user was not found. Reload the list." });

        try
        {
            var users = await _service.LoadUsersAsync(hotel, ct).ConfigureAwait(false);
            var account = users.FirstOrDefault(u => string.Equals(u.Hid, id, StringComparison.Ordinal));
            if (account == null || account.UserId.Length == 0)
                return Json(new { ok = false, message = "That user was not found. Reload the list." });

            var permissions = HttpContext.RequestServices.GetService<ISuperActionPermissionsService>()
                              ?? new SuperActionPermissionsService(HttpContext.RequestServices.GetRequiredService<IConfiguration>());

            var scope = new SuperActionPermissionsScope
            {
                SessionHotelId = SessionHotelId(),
                UserId = (HttpContext.Session.GetString("UserId") ?? string.Empty).Trim(),
                UserName = (HttpContext.Session.GetString("UserName") ?? string.Empty).Trim(),
                Role = (HttpContext.Session.GetString("Role") ?? string.Empty).Trim(),
                AdminRoles = HttpContext.RequestServices.GetRequiredService<IConfiguration>()
                    .GetSection("SuperActionPermissions:AdminRoles")
                    .GetChildren()
                    .Select(c => (c.Value ?? string.Empty).Trim())
                    .Where(v => v.Length > 0)
                    .ToArray(),
                IpAddress = HttpContext.Connection.RemoteIpAddress?.ToString() ?? string.Empty,
                MachineName = Environment.MachineName
            };

            // the hotel as Super Action Permissions offers it to THIS caller, or not at all
            var hotels = await permissions.LoadHotelsAsync(scope, ct).ConfigureAwait(false);
            var option = hotels.FirstOrDefault(h => string.Equals(h.HotelId, account.HotelId, StringComparison.Ordinal));
            if (option == null)
                return Json(new { ok = false, message = "Your account cannot see the permissions of this hotel's users." });

            var cards = await permissions.LoadCardsAsync(
                new List<string> { option.Value },
                new List<string> { account.UserId + "|" + account.UserId + "|" + account.HotelId },
                scope, ct).ConfigureAwait(false);

            return Json(new
            {
                ok = true,
                message = string.Empty,
                fullName = account.FullName,
                username = account.Username,
                hotelName = account.HotelName,
                categories = cards.Categories.Select(c => new
                {
                    name = c.Name,
                    pages = c.Pages.Select(p => new
                    {
                        menu = p.Menu,
                        actions = p.Actions.Select(a => new
                        {
                            text = a.ActionText.Length > 0 ? a.ActionText : a.ActionName,
                            allowed = a.Allowed
                        })
                    })
                })
            });
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return Json(new { ok = false, message = Detail("The permissions could not be loaded. Please try again.", ex) });
        }
    }

    /// <summary>
    /// Every ActionLogTB row of one user, newest first. SuperUser only;
    /// anyone else gets a plain 404 so the page's existence is not advertised.
    /// </summary>
    [HttpGet("Logs")]
    public async Task<IActionResult> Logs([FromQuery(Name = "h")] string? hid, CancellationToken ct)
    {
        Response.Headers["Cache-Control"] = "no-store, no-cache, must-revalidate";
        Response.Headers["Pragma"] = "no-cache";

        if (SessionHotelId().Length == 0) return RedirectToAction("Index", "LoginHMS");
        if (!MayOpen() || !CanSeeSessions()) return NotFound();

        // The link carries the account's hid, not its username: two hotels can both
        // have a "frontdesk" account, and only the hid says which one was clicked.
        var id = Clean(hid, UserListLimits.MaxHidLength);
        if (id.Length == 0) return RedirectToAction(nameof(Index));

        UserListLogsViewModel model;
        try
        {
            model = await _service.LoadLogsAsync(id, ct).ConfigureAwait(false);
            if (model.NotFound) return NotFound();
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (SqlException ex) when (IsBadId(ex))
        {
            return NotFound();
        }
        catch (Exception ex)
        {
            await SafeLogAsync(string.Empty, ex, ct).ConfigureAwait(false);
            model = new UserListLogsViewModel
            {
                ErrorMessage = Detail("Something went wrong. Please try again later.", ex)
            };
        }

        return View("Logs", model);
    }

    // ------------------------------------------------------------------ helpers

    /// <summary>The Session column and the Logs page: SuperUser accounts only.</summary>
    private bool CanSeeSessions() =>
        string.Equals(CurrentRole(), UserListLimits.SessionsRole, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Last-active is extra information. If ActionLogTB cannot be read the grid still loads;
    /// the Session column then just shows no activity.
    /// </summary>
    private async Task AttachSessionsAsync(List<UserListAccount> users, CancellationToken ct)
    {
        try
        {
            await _service.AttachLastActiveAsync(users, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            await SafeLogAsync(string.Empty, ex, ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// SQL Server error 245 is "conversion failed". It is what a hid of "abc" gives
    /// when Hms_accounts.hid is an int column. That is a bad request, not a fault:
    /// it is answered plainly and NOT written into ErrorLogTB, so a caller cannot
    /// fill that table by posting junk ids in a loop.
    /// </summary>
    private static bool IsBadId(SqlException ex) => ex != null && ex.Number == 245;

    /// <summary>
    /// A posted id, trimmed and bounded. Anything longer than the cap did not come
    /// from this page; the service then refuses it anyway because no row matches.
    /// </summary>
    private static string Clean(string? value, int max)
    {
        var text = (value ?? string.Empty).Trim();
        return text.Length > max ? string.Empty : text;
    }

    /// <summary>
    /// Who may use this page.
    ///
    /// The gate is OPT-IN. With no UserList:AdminRoles in appsettings.json every
    /// signed-in account may open it, which is the legacy page's own behaviour - it
    /// had no check at all. What is already tighter, with or without the setting:
    /// [Authorize], the Session["hotel"] check, and the antiforgery token.
    ///
    /// No role is hard-coded as blocked. Session["Role"] is "hotel" for the accounts
    /// that actually run these screens, so a built-in block on it locks the real
    /// operator out of their own page.
    /// </summary>
    private bool MayOpen()
    {
        if (_adminRoles.Length == 0) return true;

        var role = CurrentRole();
        return _adminRoles.Any(r => r.Equals(role, StringComparison.OrdinalIgnoreCase));
    }

    private UserListViewModel RefusedModel()
    {
        var role = CurrentRole();

        // The caller's OWN role is named, so whoever is refused can see what to add
        // to the list. The list itself is server configuration and is not printed.
        return new UserListViewModel
        {
            ErrorMessage =
                "This account is not allowed to open User List. Its role is \"" +
                (role.Length == 0 ? "(none)" : role) + "\", which is not in " +
                "UserList:AdminRoles in appsettings.json."
        };
    }

    /// <summary>Session keys are the master's own, spelt exactly as it writes them.</summary>
    private string SessionHotelId() =>
        (HttpContext.Session.GetString("hotel") ?? string.Empty).Trim();

    private string CurrentRole() =>
        (HttpContext.Session.GetString("Role") ?? string.Empty).Trim();

    /// <summary>
    /// Who the audit row names. The legacy page took this from the "UN" query-string
    /// parameter and the IP from X-Forwarded-For, so the caller wrote their own audit
    /// trail. Nothing here reads either: the name comes from the session and the IP
    /// from the socket.
    /// </summary>
    private UserListAudit Audit() => new UserListAudit
    {
        UserName = (HttpContext.Session.GetString("UserName") ?? string.Empty).Trim(),

        // LogTB.system meant "who acted" in the legacy page (it wrote the portal
        // identity there), so it keeps meaning that.
        ActedBy = User?.Identity?.Name ?? string.Empty,

        IpAddress = HttpContext.Connection.RemoteIpAddress?.ToString() ?? string.Empty,
        MachineName = Environment.MachineName
    };

    private async Task SafeLogAsync(string hotelId, Exception error, CancellationToken ct)
    {
        try
        {
            await _service.LogErrorAsync(hotelId, error, Audit(), ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            // the error logger failing must not replace the error being reported
        }
    }

    /// <summary>
    /// Locally the real error is appended so the cause is on screen; on the merged
    /// server only the legacy sentence is shown, so nothing about the schema leaves
    /// the machine.
    /// </summary>
    private string Detail(string message, Exception ex)
    {
        if (!_showDetail || ex == null) return message;

        var inner = ex;
        while (inner.InnerException != null) inner = inner.InnerException;
        return message + "  [local only] " + inner.GetType().Name + ": " + inner.Message;
    }
}
