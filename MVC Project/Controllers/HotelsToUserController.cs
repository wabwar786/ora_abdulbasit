#nullable enable

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Claims;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;              // required for Session.GetString
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Orapmshms.Models;
using Orapmshms.Services;

namespace Orapmshms.Controllers;

/// <summary>
/// HotelsToUser - replaces HotelsToUser.aspx.
///
/// This page is the control plane for every other module: UserHotelAccess is the table
/// their HasHotelAccessAsync reads to decide which hotel a user may open. The old page let
/// anyone who could reach the URL rewrite it - there was no authorisation check on
/// btn_AllocateClick at all, and the one check the file did contain read the role out of
/// ?rl= as base64, so rl=U3VwZXJVc2Vy passed it. Both are fixed here:
///
///   * the identity comes from the session, with the old query string only as a fallback
///   * the role is read from Hms_accounts on the server, on the page AND on the post
///   * the post carries an anti-forgery token
///   * the target user and every hotel id are checked against the database before the write
///
/// The SQL itself is untouched - same tables, same statements, same transaction.
/// </summary>
[Authorize]
[Route("hotelstouser")]
public sealed class HotelsToUserController : Controller
{
    private readonly IHotelsToUserService _service;
    private readonly ILogger<HotelsToUserController> _logger;
    private readonly string? _tokenHeaderName;
    private readonly string _tokenFieldName;

    public HotelsToUserController(
        IConfiguration configuration,
        ILoggerFactory loggerFactory,
        IServiceProvider services)
    {
        // uses the master's registration when there is one, and builds the service itself
        // when there is not - so Program.cs needs no edit either way
        _service = services.GetService<IHotelsToUserService>()
            ?? new HotelsToUserService(configuration, loggerFactory.CreateLogger<HotelsToUserService>());

        _logger = loggerFactory.CreateLogger<HotelsToUserController>();

        // The defaults are "RequestVerificationToken" and "__RequestVerificationToken",
        // but an app that has ever pasted the usual
        //     AddAntiforgery(o => o.HeaderName = "X-CSRF-TOKEN")
        // snippet would make every post here a silent 400. The page is told the real names
        // instead of guessing them.
        //
        // HeaderName = null is different again: it is the documented way of refusing header
        // tokens altogether. Substituting a default there would hide the problem, so it is
        // kept as null and Index turns Allocate off with a message that names the cause.
        var options = services.GetService<IOptions<AntiforgeryOptions>>()?.Value;

        var header = options?.HeaderName;
        _tokenHeaderName = string.IsNullOrWhiteSpace(header)
            ? (options is null ? "RequestVerificationToken" : null)
            : header;

        var field = options?.FormFieldName;
        _tokenFieldName = string.IsNullOrWhiteSpace(field) ? "__RequestVerificationToken" : field;
    }

    // ======================================================================= the page

    /// <summary>
    /// The page now lives in Create User &amp; Access: the user's hotels are ticked in the
    /// Add / Edit User form. The old address keeps working (with its query string).
    /// Allocate below is unchanged.
    /// </summary>
    [HttpGet("")]
    [HttpGet("Index")]
    public IActionResult Index()
    {
        NoStore();
        return Redirect(Url.Content("~/createuser") + Request.QueryString.Value);
    }

    // =================================================================== the allocate

    [HttpPost("allocate")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Allocate(
        [FromBody] HotelsToUserAllocateRequest? request,
        CancellationToken cancellationToken)
    {
        NoStore();

        var callerId = UserId();

        if (callerId.Length == 0)
        {
            return Json(Bad("Invalid session. Please login again."));
        }

        // the page already decided this once; it is decided again here, because the page
        // is only markup and markup can be edited before it posts
        var check = await PermissionAsync(callerId, cancellationToken).ConfigureAwait(false);

        if (check.Permission == HotelsToUserAllocatePermission.Unknown)
        {
            return Json(Bad("Something went wrong. Please try again later."));
        }

        if (check.Permission == HotelsToUserAllocatePermission.Denied)
        {
            _logger.LogWarning(
                "HotelsToUser: user {UserId} with role {Role} tried to allocate hotels.",
                callerId, check.Role);

            return Json(Bad("Your account is not allowed to allocate hotels."));
        }

        var targetId = Clean(request?.UserId, HotelsToUserRules.MaxIdLength);

        if (targetId.Length == 0 || targetId == HotelsToUserRules.UsersSelectValue)
        {
            return Json(Bad("Please select a user first."));
        }

        var ids = request?.HotelIds ?? new List<string>();

        if (ids.Count == 0)
        {
            return Json(Bad("Please select at least one hotel."));
        }

        if (ids.Count > HotelsToUserRules.MaxHotelsPerAllocate)
        {
            return Json(Bad("That is more hotels than this page can allocate at once."));
        }

        try
        {
            if (!await _service.IsAllocatableUserAsync(targetId, cancellationToken).ConfigureAwait(false))
            {
                return Json(Bad("That user no longer exists. Please reload the page."));
            }

            var written = await _service
                .AllocateAsync(targetId, ids, cancellationToken)
                .ConfigureAwait(false);

            if (written == 0)
            {
                return Json(Bad("None of those hotels could be found. Please reload the page."));
            }

            // audit row. Its own try/catch inside the service, so it can never undo the
            // allocate that already committed.
            await _service.WriteLogAsync(
                HotelId(),
                UserName(),
                // the legacy page put HttpContext.Current.User.Identity.Name in this column
                User?.Identity?.Name ?? UserName(),
                "(Allocate Hotels To User)," + targetId + "," +
                    written.ToString(CultureInfo.InvariantCulture),
                CancellationToken.None).ConfigureAwait(false);

            return Json(new HotelsToUserAllocateResult
            {
                Ok = true,
                Count = written,
                Message = "Hotels allocated to user successfully."
            });
        }
        catch (Exception) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "HotelsToUser: the allocate failed for user {UserId}.", targetId);

            await _service
                .WriteErrorLogAsync(HotelId(), UserName(), ex.Message, CancellationToken.None)
                .ConfigureAwait(false);

            // the old page printed ex.Message straight into an alert(); this does not
            return Json(Bad("Something went wrong. Please try again later."));
        }
    }

    // ============================================================== the legacy address

    /// <summary>
    /// Any bookmark or menu entry still pointing at HotelsToUser.aspx lands here with its
    /// query string intact. Redirect, never RedirectPermanent - a 301 is cached for ever.
    /// </summary>
    [HttpGet("/HotelsToUser.aspx")]
    [AllowAnonymous]
    public IActionResult Legacy()
    {
        NoStore();
        return Redirect("/hotelstouser" + Request.QueryString.Value);
    }

    // ==================================================================== permission

    private readonly struct RoleCheck
    {
        public RoleCheck(HotelsToUserAllocatePermission permission, string role)
        {
            Permission = permission;
            Role = role;
        }

        public HotelsToUserAllocatePermission Permission { get; }

        public string Role { get; }
    }

    private async Task<RoleCheck> PermissionAsync(string userId, CancellationToken cancellationToken)
    {
        if (!HotelsToUserRules.EnforceAllocateRole)
        {
            return new RoleCheck(HotelsToUserAllocatePermission.Allowed, string.Empty);
        }

        if (string.IsNullOrWhiteSpace(userId))
        {
            return new RoleCheck(HotelsToUserAllocatePermission.Unknown, string.Empty);
        }

        var role = await _service.GetRoleAsync(userId, cancellationToken).ConfigureAwait(false);

        // null means the lookup itself did not answer - that is not the same as "no"
        if (role is null)
        {
            _logger.LogWarning(
                "HotelsToUser: no role could be read for caller id {UserId} (taken from the "
                + "session or the signed-in principal). Allocate stays switched off. If the "
                + "login stores the account id under another session key, add it to UserId().",
                userId);

            return new RoleCheck(HotelsToUserAllocatePermission.Unknown, string.Empty);
        }

        var allowed = HotelsToUserRules.AllocateRoles.Any(
            r => string.Equals(r.Trim(), role.Trim(), StringComparison.OrdinalIgnoreCase));

        return new RoleCheck(
            allowed ? HotelsToUserAllocatePermission.Allowed : HotelsToUserAllocatePermission.Denied,
            role);
    }

    // ======================================================================= session

    /// <summary>
    /// WHO IS CALLING. The query string is NOT in this chain, and must never be put back.
    /// This value decides the role check, so a ?UD= fallback would mean any signed-in
    /// account could send ?UD=&lt;base64 of a SuperUser id&gt; and rewrite UserHotelAccess.
    /// Session first, then the authenticated principal - both set by the server.
    /// </summary>
    private string UserId()
    {
        // ASP.NET Core session keys are case SENSITIVE, unlike classic HttpSessionState,
        // so every spelling this app has used has to be listed
        var fromSession = First(
            Session("UserId"), Session("user_id"), Session("userid"), Session("UserID"));

        if (fromSession.Length > 0) { return fromSession; }

        return First(
            User?.FindFirst(ClaimTypes.NameIdentifier)?.Value,
            User?.FindFirst("sub")?.Value,
            User?.Identity?.Name);
    }

    /// <summary>
    /// WHO IS CALLING, by name - written into the audit row, so it is taken from the
    /// server too. The old ?UN= let a caller choose the name recorded against their act.
    /// </summary>
    private string UserName() =>
        First(Session("username"), Session("user_name"), Session("UserName"), User?.Identity?.Name);

    /// <summary>
    /// WHICH HOTEL the caller is working in. This is a label on the audit row, never a
    /// permission, so the old base64 address is still honoured as a last resort - an
    /// existing menu link that carries ?hd= keeps filling the column it always filled.
    /// </summary>
    private string HotelId() =>
        First(Session("hotel"), Session("hotel_id"), Session("HotelId"), FromQuery("hd"));

    private string? Session(string key)
    {
        try
        {
            return HttpContext?.Session?.GetString(key);
        }
        catch (Exception)
        {
            // session middleware not configured on this route - fall through to the query
            return null;
        }
    }

    /// <summary>
    /// The old page's base64 query string. Used for the hotel label only - never for the
    /// caller's identity, and never for the role check.
    /// </summary>
    private string FromQuery(string key)
    {
        var raw = Request?.Query[key].ToString();

        if (string.IsNullOrWhiteSpace(raw)) { return string.Empty; }
        if (raw.Length > 400) { return string.Empty; }

        var buffer = new byte[((raw.Length * 3) + 3) / 4];

        if (!Convert.TryFromBase64String(raw, buffer, out var written)) { return string.Empty; }

        try
        {
            return Encoding.UTF8.GetString(buffer, 0, written).Trim();
        }
        catch (Exception)
        {
            return string.Empty;
        }
    }

    // ======================================================================= helpers

    private static HotelsToUserAllocateResult Bad(string message) =>
        new HotelsToUserAllocateResult { Ok = false, Message = message, Count = 0 };

    private static string First(params string?[] values)
    {
        foreach (var value in values)
        {
            if (!string.IsNullOrWhiteSpace(value)) { return value.Trim(); }
        }

        return string.Empty;
    }

    private static string Clean(string? value, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value)) { return string.Empty; }

        var trimmed = value.Trim();
        return trimmed.Length <= maxLength ? trimmed : trimmed.Substring(0, maxLength);
    }

    private void NoStore()
    {
        Response.Headers["Cache-Control"] = "no-store, no-cache, must-revalidate";
        Response.Headers["Pragma"] = "no-cache";
    }
}
