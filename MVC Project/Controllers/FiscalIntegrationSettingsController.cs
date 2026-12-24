#nullable enable

using System;
using System.Linq;
using System.Security.Claims;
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
/// Fiscal Integration Settings.
///
/// WHAT THE SECURITY WAS. The Web Forms page had no [Authorize], no session
/// check and no antiforgery token, on a screen that decides which address this
/// system posts every checkout invoice to. All three are closed here, and so is
/// the one that matters most on a page like this: the Test button used to be
/// handed a URL by the browser, which makes the SERVER fetch whatever address
/// the caller names. Test now takes a hotel id and a row id, reads the address
/// back out of the database, and refuses loopback, link-local and the cloud
/// metadata address. See FiscalIntegrationSettingsService.
///
/// WHAT THE PAGE SHOWS AND DOES has not changed: the same Property picker, the
/// same hotel network card, the same integrations grid with the same columns,
/// the same Add / Edit / Delete / Test, and the same one-FBR-and-one-PRA rule.
/// </summary>
[Authorize]
[FiscalIntegrationSettingsSession]
[Route("FiscalIntegrationSettings")]
public sealed class FiscalIntegrationSettingsController : Controller
{
    private readonly IFiscalIntegrationSettingsService _service;
    private readonly string[] _adminRoles;
    private readonly bool _showDetail;
    private readonly bool _ownHotelOnly;

    /// <summary>
    /// SELF-CONTAINED ON PURPOSE.
    ///
    /// The three things this constructor asks for - IServiceProvider,
    /// IConfiguration, IWebHostEnvironment - are registered by the host itself,
    /// always, in every ASP.NET Core app. So this controller can ALWAYS be
    /// activated and the page can never fail with
    /// "Unable to resolve service for type IFiscalIntegrationSettingsService".
    ///
    /// The service is taken from DI when Program.cs registers it, and built
    /// here when it does not. That means the module needs NO line in Program.cs
    /// at all - nothing shared is touched, so nothing shared can conflict on
    /// merge.
    /// </summary>
    public FiscalIntegrationSettingsController(
        IServiceProvider services,
        IConfiguration configuration,
        IWebHostEnvironment environment)
    {
        _service = services.GetService<IFiscalIntegrationSettingsService>()
                   ?? new FiscalIntegrationSettingsService(
                          configuration,
                          services.GetService<ILogger<FiscalIntegrationSettingsService>>()
                          ?? NullLogger<FiscalIntegrationSettingsService>.Instance);

        // Optional. "FiscalIntegrationSettings": { "AdminRoles": [ "admin" ] }
        // in appsettings.json restricts the page to those roles. Read with
        // GetChildren() so the module needs nothing beyond IConfiguration - no
        // configuration-binder package to add on merge.
        _adminRoles = configuration
            .GetSection("FiscalIntegrationSettings:AdminRoles")
            .GetChildren()
            .Select(c => (c.Value ?? string.Empty).Trim())
            .Where(v => v.Length > 0)
            .ToArray();

        // THE ONE DECISION LEFT FOR THE SENIOR, and the README says so too.
        //
        // The Web Form listed EVERY hotel and let whoever opened it configure
        // any of them - it had no [Authorize], no session check and no role
        // test at all. That behaviour is kept, because narrowing it silently
        // would leave whoever uses this page today looking at one hotel and
        // calling it broken.
        //
        // But it does mean that, with no role gate set, any signed-in account
        // can repoint another hotel's invoices. Two one-line settings close
        // that, neither needing a code change:
        //
        //   "FiscalIntegrationSettings": {
        //       "AdminRoles":   [ "admin" ],   // who may open the page
        //       "OwnHotelOnly": true           // and only their own hotel
        //   }
        //
        // With OwnHotelOnly on, the picker shows this account's hotel only and
        // every write is refused for any other - checked on the server, not in
        // the page.
        _ownHotelOnly = string.Equals(
            (configuration["FiscalIntegrationSettings:OwnHotelOnly"] ?? string.Empty).Trim(),
            "true", StringComparison.OrdinalIgnoreCase);

        _showDetail = environment != null && environment.IsDevelopment();
    }

    /// <summary>
    /// May this caller work on this hotel? With OwnHotelOnly off (the legacy
    /// behaviour) the answer is always yes. With it on, only the account's own
    /// hotel - unless the account's role is in AdminRoles, which is what makes
    /// a genuine administrator still able to do their job.
    /// </summary>
    private bool MayTouch(string hotelId)
    {
        if (!_ownHotelOnly) return true;
        if (IsAdmin()) return true;

        var id = (hotelId ?? string.Empty).Trim();
        return id.Length > 0 && id == SessionHotelId();
    }

    private bool IsAdmin()
    {
        if (_adminRoles.Length == 0) return false;

        var role = CurrentRole();
        return _adminRoles.Any(r => r.Equals(role, StringComparison.OrdinalIgnoreCase));
    }

    private IActionResult NotThisHotel() =>
        Json(FiscalIntegrationSettingsResult.Bad(
            "This account may only change its own property's fiscal settings.", "hotel"));

    // ------------------------------------------------------------------ page

    [HttpGet("")]
    [HttpGet("Index")]
    public async Task<IActionResult> Index(string? hotelId, CancellationToken ct, bool embed = false)
    {
        NoStore();

        if (SessionHotelId().Length == 0) return RedirectToAction("Index", "LoginHMS");
        if (!MayOpen()) return RefusedView(embed);

        var model = new FiscalIntegrationSettingsViewModel();

        try
        {
            var hotels = await _service.GetHotelsAsync(ct).ConfigureAwait(false);

            // With OwnHotelOnly on, the picker is not even offered the others.
            // The server still checks every write - this only keeps the page
            // from showing a choice it would then refuse.
            model.Hotels.AddRange(hotels.Where(h => MayTouch(h.HotelId)));

            // The hotel the page opens on: the one asked for when it is a real
            // hotel, otherwise this operator's own, otherwise the first in the
            // list. A hotelId that is not in the list is ignored rather than
            // trusted.
            var wanted = (hotelId ?? string.Empty).Trim();

            // embed = the Fiscal Integration tab of the Hotel Workspace, which
            // asks for ONE named property. There the page must never fall back
            // to another property: its screen would then sit under the wrong
            // property's name.
            var chosen = embed
                ? model.Hotels.FirstOrDefault(h => h.HotelId == wanted)
                : model.Hotels.FirstOrDefault(h => h.HotelId == wanted)
                  ?? model.Hotels.FirstOrDefault(h => h.HotelId == SessionHotelId())
                  ?? model.Hotels.FirstOrDefault();

            if (embed && chosen == null)
                model.ErrorMessage = "Fiscal integration settings are not available for this property on this account.";

            if (chosen != null)
            {
                model.Data = await _service.GetAsync(chosen.HotelId, ct).ConfigureAwait(false);
                if (model.Data.HotelName.Length == 0) model.Data.HotelName = chosen.Name;
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            await SafeLogAsync(ex, SessionHotelId()).ConfigureAwait(false);
            model.ErrorMessage = Detail("The page could not be loaded. Please try again.", ex);
        }

        // The workspace puts this markup inside its own page, so it gets the
        // view without the layout. Everything else is the same view.
        return embed ? PartialView("Index", model) : View(model);
    }

    /// <summary>
    /// Everything for one hotel - called when the Property picker changes, and
    /// again after every save, so the screen always shows what is in the
    /// database rather than what the browser believes.
    /// </summary>
    [HttpPost("Data")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Data([FromForm] string? hotelId, CancellationToken ct)
    {
        NoStore();

        if (SessionHotelId().Length == 0) return SessionEnded();
        if (!MayOpen()) return StatusCode(StatusCodes.Status403Forbidden);

        var id = (hotelId ?? string.Empty).Trim();

        if (id.Length == 0 || id.Length > 100)
            return PartialView("_Screen", new FiscalIntegrationSettingsData
            {
                ErrorMessage = "Choose a property first."
            });

        if (!MayTouch(id))
            return PartialView("_Screen", new FiscalIntegrationSettingsData
            {
                ErrorMessage = "This account may only see its own property's fiscal settings."
            });

        try
        {
            var data = await _service.GetAsync(id, ct).ConfigureAwait(false);
            return PartialView("_Screen", data);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            await SafeLogAsync(ex, id).ConfigureAwait(false);

            return PartialView("_Screen", new FiscalIntegrationSettingsData
            {
                HotelId = id,
                ErrorMessage = Detail("This property could not be loaded. Please try again.", ex)
            });
        }
    }

    // ------------------------------------------------------------- the saves

    [HttpPost("SaveNetwork")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> SaveNetwork(
        [FromForm] string? hotelId,
        [FromForm] string? protocol,
        [FromForm] string? staticIp,
        [FromForm] bool enabled,
        [FromForm] string? notes,
        CancellationToken ct)
    {
        NoStore();

        if (SessionHotelId().Length == 0) return SessionEnded();
        if (!MayOpen()) return StatusCode(StatusCodes.Status403Forbidden);

        if (!MayTouch(hotelId ?? string.Empty)) return NotThisHotel();

        try
        {
            var result = await _service.SaveNetworkAsync(new FiscalIntegrationSettingsNetwork
            {
                HotelId = (hotelId ?? string.Empty).Trim(),
                Protocol = protocol ?? string.Empty,
                StaticIp = staticIp ?? string.Empty,
                Enabled = enabled,
                Notes = notes ?? string.Empty
            }, ct).ConfigureAwait(false);

            return Json(result);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            await SafeLogAsync(ex, (hotelId ?? string.Empty).Trim()).ConfigureAwait(false);
            return Json(FiscalIntegrationSettingsResult.Bad(
                Detail("The network could not be saved. Please try again.", ex)));
        }
    }

    [HttpPost("SaveIntegration")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> SaveIntegration(
        [FromForm] string? hotelId,
        [FromForm] int integrationId,
        [FromForm] string? authority,
        [FromForm] int externalPort,
        [FromForm] string? posId,
        [FromForm] string? invoicePath,
        [FromForm] string? healthPath,
        [FromForm] bool enabled,
        [FromForm] string? defaultItemCode,
        [FromForm] string? defaultPctCode,
        [FromForm] string? notes,
        CancellationToken ct)
    {
        NoStore();

        if (SessionHotelId().Length == 0) return SessionEnded();
        if (!MayOpen()) return StatusCode(StatusCodes.Status403Forbidden);

        if (!MayTouch(hotelId ?? string.Empty)) return NotThisHotel();

        try
        {
            var result = await _service.SaveIntegrationAsync(new FiscalIntegrationSettingsRow
            {
                IntegrationId = integrationId,
                HotelId = (hotelId ?? string.Empty).Trim(),
                Authority = authority ?? string.Empty,
                ExternalPort = externalPort,
                PosId = posId ?? string.Empty,
                InvoicePath = invoicePath ?? string.Empty,
                HealthPath = healthPath ?? string.Empty,
                Enabled = enabled,
                DefaultItemCode = defaultItemCode ?? string.Empty,
                DefaultPctCode = defaultPctCode ?? string.Empty,
                Notes = notes ?? string.Empty
            }, ct).ConfigureAwait(false);

            return Json(result);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            await SafeLogAsync(ex, (hotelId ?? string.Empty).Trim()).ConfigureAwait(false);
            return Json(FiscalIntegrationSettingsResult.Bad(
                Detail("The integration could not be saved. Please try again.", ex)));
        }
    }

    [HttpPost("Delete")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Delete(
        [FromForm] string? hotelId, [FromForm] int integrationId, CancellationToken ct)
    {
        NoStore();

        if (SessionHotelId().Length == 0) return SessionEnded();
        if (!MayOpen()) return StatusCode(StatusCodes.Status403Forbidden);

        if (!MayTouch(hotelId ?? string.Empty)) return NotThisHotel();

        try
        {
            var result = await _service
                .DeleteIntegrationAsync((hotelId ?? string.Empty).Trim(), integrationId, ct)
                .ConfigureAwait(false);

            return Json(result);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            await SafeLogAsync(ex, (hotelId ?? string.Empty).Trim()).ConfigureAwait(false);
            return Json(FiscalIntegrationSettingsResult.Bad(
                Detail("The integration could not be deleted. Please try again.", ex)));
        }
    }

    /// <summary>
    /// Test - a hotel id and a row id, NEVER a URL.
    ///
    /// This is the method a page like this gets wrong. If the browser sends the
    /// address, the server will fetch whatever it is sent: the cloud metadata
    /// service, an admin port bound to localhost, anything inside the network
    /// that is not reachable from outside. Here the only two things the caller
    /// controls are which hotel and which row; the address is read back out of
    /// the database and checked before the request is made.
    /// </summary>
    [HttpPost("Test")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Test(
        [FromForm] string? hotelId, [FromForm] int integrationId, CancellationToken ct)
    {
        NoStore();

        if (SessionHotelId().Length == 0) return SessionEnded();
        if (!MayOpen()) return StatusCode(StatusCodes.Status403Forbidden);

        if (!MayTouch(hotelId ?? string.Empty)) return NotThisHotel();

        try
        {
            var result = await _service
                .TestAsync((hotelId ?? string.Empty).Trim(), integrationId, ct)
                .ConfigureAwait(false);

            return Json(result);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            await SafeLogAsync(ex, (hotelId ?? string.Empty).Trim()).ConfigureAwait(false);
            return Json(FiscalIntegrationSettingsResult.Bad(
                Detail("The test could not be run. Please try again.", ex)));
        }
    }

    // --------------------------------------------------------------- helpers

    /// <summary>
    /// Nothing from this page belongs in a browser cache: the screen is re-read
    /// after every save, so a cached copy is always the wrong one. It also
    /// keeps the hotel's internal IP out of the browser's disk cache.
    /// </summary>
    private void NoStore()
    {
        Response.Headers["Cache-Control"] = "no-store, no-cache, must-revalidate";
        Response.Headers["Pragma"] = "no-cache";
    }

    /// <summary>
    /// The session hotel id - rebuilding the session from the sign-in cookie
    /// first if it has been lost. See RestoreSessionFromCookie().
    /// </summary>
    private string SessionHotelId()
    {
        var hotel = (HttpContext.Session.GetString("hotel") ?? string.Empty).Trim();
        if (hotel.Length > 0) return hotel;

        RestoreSessionFromCookie();
        return (HttpContext.Session.GetString("hotel") ?? string.Empty).Trim();
    }

    /// <summary>
    /// Rebuilds a lost session from the sign-in cookie.
    ///
    /// The session lives in memory (Program.cs uses AddDistributedMemoryCache),
    /// so every app restart throws every session away - during development that
    /// is every rebuild. The sign-in cookie does NOT die with it: it is
    /// encrypted with Data Protection keys written to disk, so it survives and
    /// keeps working.
    ///
    /// LoginHMSController writes these six claims at sign-in, so the session is
    /// simply rebuilt from them. Nothing is read from the request: a claim can
    /// only come from a cookie this server signed.
    /// </summary>
    private void RestoreSessionFromCookie()
    {
        if (User?.Identity?.IsAuthenticated != true) return;

        var hotelId = User.FindFirst("hotel_id")?.Value;
        if (string.IsNullOrWhiteSpace(hotelId)) return;

        var session = HttpContext.Session;

        session.SetString("hotel", hotelId);
        session.SetString("UserId", User.FindFirst(ClaimTypes.NameIdentifier)?.Value ?? string.Empty);
        session.SetString("UserName", User.FindFirst(ClaimTypes.Name)?.Value ?? string.Empty);
        session.SetString("Role", User.FindFirst(ClaimTypes.Role)?.Value ?? string.Empty);
        session.SetString("HotelRole", User.FindFirst("hotel_role")?.Value ?? string.Empty);
        session.SetString("HotelName", User.FindFirst("hotel_name")?.Value ?? string.Empty);
    }

    /// <summary>
    /// The answer when the caller really is signed out - the cookie is gone
    /// too, so there is nothing to rebuild from. Still a 401, but with a header
    /// and a body the page understands, so it can say so and go to the sign-in
    /// screen instead of leaving a dead request behind a misleading message.
    /// </summary>
    private IActionResult SessionEnded()
    {
        Response.Headers["X-Session-Expired"] = "1";

        var back = Url.Action("Index", "FiscalIntegrationSettings") ?? "/FiscalIntegrationSettings";
        var login = Url.Action("Index", "LoginHMS") ?? "/LoginHMS";

        return StatusCode(StatusCodes.Status401Unauthorized, new
        {
            sessionExpired = true,
            message = "Your session has ended. Please sign in again.",
            redirect = login + "?returnUrl=" + Uri.EscapeDataString(back)
        });
    }

    /// <summary>
    /// Who may open this page.
    ///
    /// The gate is OPT-IN. With no FiscalIntegrationSettings:AdminRoles in
    /// appsettings.json every signed-in account may open it, which is what the
    /// legacy page allowed - it had no check at all. Turning the gate on is a
    /// one-line appsettings change and needs no code.
    /// </summary>
    private bool MayOpen() => _adminRoles.Length == 0 || IsAdmin();

    private IActionResult RefusedView(bool embed = false)
    {
        var role = CurrentRole();

        Response.StatusCode = StatusCodes.Status403Forbidden;

        // Not Forbid(): the master's cookie scheme has AccessDeniedPath =
        // "/LoginHMS", so Forbid() would bounce the user to the login screen
        // with no explanation. The caller's OWN role is named so whoever is
        // refused can see what to add; the list itself is server configuration
        // and is not printed.
        var refused = new FiscalIntegrationSettingsViewModel
        {
            ErrorMessage =
                "This account is not allowed to open Fiscal Integration Settings. Its role is \"" +
                (role.Length == 0 ? "(none)" : role) + "\", which is not in " +
                "FiscalIntegrationSettings:AdminRoles in appsettings.json."
        };

        return embed ? PartialView("Index", refused) : View(refused);
    }

    /// <summary>
    /// The caller's role. Session first, then the sign-in claim - because
    /// Session["Role"] is written by this module's own filter and by
    /// LoginHMSController, and if the master ever stores it under another key
    /// a role gate reading only the session would lock EVERYONE out while the
    /// setting looked correct.
    /// </summary>
    private string CurrentRole()
    {
        var role = (HttpContext.Session.GetString("Role") ?? string.Empty).Trim();
        if (role.Length > 0) return role;

        return (User?.FindFirst(ClaimTypes.Role)?.Value ?? string.Empty).Trim();
    }

    private string CurrentUserName() =>
        (HttpContext.Session.GetString("UserName") ?? string.Empty).Trim();

    private string CurrentIp() =>
        HttpContext.Connection.RemoteIpAddress?.ToString() ?? string.Empty;

    /// <summary>
    /// Writes the error row. CancellationToken.None ON PURPOSE: this is called
    /// from inside a catch block, and if the caller has disconnected the
    /// request's token is already cancelled - so passing it would abandon the
    /// write and throw a second exception out of the handler, losing both the
    /// log row and the reply. Logging an error is the one thing that must not
    /// be cancelled by the error's own cause.
    /// </summary>
    private async Task SafeLogAsync(Exception error, string hotelId)
    {
        try
        {
            await _service
                .LogErrorAsync(error, CurrentUserName(), CurrentIp(), hotelId, CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch
        {
            // the error logger failing must not replace the error being reported
        }
    }

    /// <summary>
    /// Locally the real error is appended so the cause is on screen; on the
    /// merged server only the plain sentence is shown, so nothing about the
    /// schema leaves the machine. The legacy page did the opposite - it put
    /// ex.Message in a browser alert in every environment.
    /// </summary>
    private string Detail(string message, Exception ex)
    {
        if (!_showDetail || ex == null) return message;

        var inner = ex;
        while (inner.InnerException != null) inner = inner.InnerException;
        return message + "  [local only] " + inner.GetType().Name + ": " + inner.Message;
    }
}
