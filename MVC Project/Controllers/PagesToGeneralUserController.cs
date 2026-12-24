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
/// PagesToGeneralUser - replaces PagesToGeneralUser.aspx.
///
/// This page decides which pages every general user in the system can open, and one of
/// its buttons writes to ALL of them at once. The legacy page protected that with
///
///     string role = Encoding.UTF8.GetString(Convert.FromBase64String(Request.QueryString["rl"]));
///     if (role != "SuperUser") { alert(...); return; }
///
/// so anyone could append ?rl=U3VwZXJVc2Vy and pass it, and a visit with no ?rl= at all
/// threw inside Convert.FromBase64String. The identity used for the audit columns came
/// from ?UD= the same way. None of that survives here:
///
///   * the caller's id comes from the session, then from the signed-in principal, never
///     from the query string,
///   * the role is read from Hms_accounts on the server, on the page AND again on every
///     post,
///   * [Authorize] and an anti-forgery token are on every action,
///   * the browser sends page names and user ids only; every other value written to the
///     database is looked up on the server.
///
/// The service is resolved from the container when the host registers it and constructed
/// here when it does not, so Program.cs needs no change. HANDOVER "shared files touched".
/// </summary>
[Authorize]
[Route("pagestogeneraluser")]
public sealed class PagesToGeneralUserController : Controller
{
    private readonly IPagesToGeneralUserService _service;
    private readonly IAntiforgery? _antiforgery;
    private readonly AntiforgeryOptions? _antiforgeryOptions;
    private readonly ILogger<PagesToGeneralUserController> _logger;

    public PagesToGeneralUserController(
        IConfiguration configuration,
        ILoggerFactory loggerFactory,
        IServiceProvider services)
    {
        if (configuration == null) { throw new ArgumentNullException(nameof(configuration)); }
        if (loggerFactory == null) { throw new ArgumentNullException(nameof(loggerFactory)); }
        if (services == null) { throw new ArgumentNullException(nameof(services)); }

        _logger = loggerFactory.CreateLogger<PagesToGeneralUserController>();

        _service = services.GetService<IPagesToGeneralUserService>()
                   ?? new PagesToGeneralUserService(
                          configuration,
                          loggerFactory.CreateLogger<PagesToGeneralUserService>());

        _antiforgery = services.GetService<IAntiforgery>();
        _antiforgeryOptions = services.GetService<IOptions<AntiforgeryOptions>>()?.Value;
    }

    // ------------------------------------------------------------------ identity

    private string Session(string key)
    {
        // ASP.NET Core session keys are CASE SENSITIVE, unlike classic HttpSessionState.
        try { return HttpContext?.Session?.GetString(key) ?? string.Empty; }
        catch (InvalidOperationException) { return string.Empty; }   // session not configured
    }

    private static string First(params string?[] candidates)
    {
        foreach (var candidate in candidates)
        {
            if (!string.IsNullOrWhiteSpace(candidate)) { return candidate.Trim(); }
        }
        return string.Empty;
    }

    /// <summary>Session, then the signed-in principal. NEVER the query string - see the class note.</summary>
    private string UserId()
    {
        var fromSession = First(Session("UserId"), Session("user_id"), Session("userid"), Session("UserID"));
        if (fromSession.Length > 0) { return fromSession; }

        return First(
            User?.FindFirst(ClaimTypes.NameIdentifier)?.Value,
            User?.FindFirst("sub")?.Value,
            User?.Identity?.Name);
    }

    /// <summary>Session, then the signed-in principal. NEVER ?UN=.</summary>
    private string UserName()
    {
        var fromSession = First(Session("UserName"), Session("username"), Session("Username"));
        if (fromSession.Length > 0) { return fromSession; }

        return First(User?.Identity?.Name, User?.FindFirst(ClaimTypes.Name)?.Value);
    }

    /// <summary>
    /// Session, then ?hd= as base64. This one value is still honoured from the query
    /// string because it only labels the audit row, and existing menu links carry it.
    /// </summary>
    private string HotelId()
    {
        var fromSession = First(Session("hotel"), Session("HotelId"), Session("hotel_id"));
        if (fromSession.Length > 0) { return fromSession; }

        var encoded = Request?.Query["hd"].ToString() ?? string.Empty;
        if (encoded.Length == 0) { return "0"; }

        try
        {
            // the legacy helper had no try/catch around the decode on some paths and threw
            // on every call when the parameter was absent or malformed
            var decoded = Encoding.UTF8.GetString(Convert.FromBase64String(encoded)).Trim();
            // a caller may not choose free text for the audit label; a hotel id is a number
            return long.TryParse(decoded, NumberStyles.Integer, CultureInfo.InvariantCulture, out _)
                ? decoded
                : "0";
        }
        catch (FormatException) { return "0"; }
        catch (ArgumentException) { return "0"; }
    }

    private string ClientIp()
    {
        // NOT X-Forwarded-For. The legacy page wrote that header straight into the audit
        // ipAddress column, so the caller chose what was recorded against their own change.
        // If the app really is behind a proxy, configure ForwardedHeaders in the host and
        // RemoteIpAddress becomes the real client address with no change here.
        var ip = HttpContext?.Connection?.RemoteIpAddress?.ToString() ?? string.Empty;
        if (ip.Length > PagesToGeneralUserOptions.MaxIpLength)
        {
            ip = ip.Substring(0, PagesToGeneralUserOptions.MaxIpLength);
        }
        return ip;
    }

    private PagesToGeneralUserAudit Audit()
    {
        return new PagesToGeneralUserAudit
        {
            UserId = UserId(),
            UserName = UserName(),
            HotelId = HotelId(),
            SystemName = Environment.MachineName,
            Ip = ClientIp()
        };
    }

    // ------------------------------------------------------------------ gate

    private async Task<(PagesToGeneralUserPermission Permission, string RoleRead)> GateAsync(CancellationToken ct)
    {
        if (!PagesToGeneralUserOptions.EnforceAllocateRole)
        {
            return (PagesToGeneralUserPermission.Allowed, string.Empty);
        }

        var id = UserId();
        if (id.Length == 0)
        {
            _logger.LogWarning("PagesToGeneralUser: no caller id in the session or the principal.");
            return (PagesToGeneralUserPermission.Unknown, string.Empty);
        }

        var role = await _service.GetRoleAsync(id, ct).ConfigureAwait(false);
        if (role == null)
        {
            _logger.LogWarning("PagesToGeneralUser: no Hms_accounts row for caller id {UserId}.", id);
            return (PagesToGeneralUserPermission.Unknown, string.Empty);
        }

        var allowed = PagesToGeneralUserOptions.AllocateRoles
            .Any(r => string.Equals(r, role, StringComparison.OrdinalIgnoreCase));

        return (allowed ? PagesToGeneralUserPermission.Allowed : PagesToGeneralUserPermission.Denied, role);
    }

    // ------------------------------------------------------------------ page

    /// <summary>
    /// The page now lives in Create User &amp; Access, tab User Access. The old address
    /// keeps working (with its query string). allocated / allocate / remove below are
    /// unchanged and are what that tab calls.
    /// </summary>
    [HttpGet("")]
    [HttpGet("index")]
    public IActionResult Index()
    {
        var query = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in Request.Query) { query[pair.Key] = pair.Value.ToString(); }
        query["tab"] = "access";
        return Redirect(Url.Content("~/createuser") + QueryString.Create(query).ToUriComponent());
    }

    /// <summary>The model the User Access tab is built from - the old Index body.</summary>
    [NonAction]
    public async Task<PagesToGeneralUserPageViewModel> BuildPageModelAsync(CancellationToken ct)
    {
        var model = new PagesToGeneralUserPageViewModel();

        try
        {
            var gate = await GateAsync(ct).ConfigureAwait(false);
            model.Permission = gate.Permission;
            model.RoleRead = gate.RoleRead;

            var pagesTask = _service.GetPagesAsync(ct);
            var usersTask = _service.GetGeneralUsersAsync(ct);
            await Task.WhenAll(pagesTask, usersTask).ConfigureAwait(false);

            model.Pages = pagesTask.Result;
            model.Users = usersTask.Result;

            if (model.Users.Count == 0)
            {
                model.Notice = "No general users were found. The page list is read-only until an "
                             + "Hms_accounts row has hotel_id = " + PagesToGeneralUserOptions.GeneralUserHotelId + ".";
            }

            ApplyAntiforgery(model);
        }
        catch (Exception) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "PagesToGeneralUser: the page failed to load.");
            await _service.LogExceptionAsync(ex.Message, Audit(), CancellationToken.None).ConfigureAwait(false);
            model.ConfigError = "Something went wrong. Please try again later.";
        }

        return model;
    }

    private void ApplyAntiforgery(PagesToGeneralUserPageViewModel model)
    {
        // AddAntiforgery can rename either name, and setting HeaderName to null means
        // "refuse header tokens" - which would 400 every post for ever with a generic
        // message. Say so on screen instead, and read both names rather than assuming
        // the defaults.
        var headerName = _antiforgeryOptions?.HeaderName;
        var fieldName = _antiforgeryOptions?.FormFieldName ?? "__RequestVerificationToken";

        if (string.IsNullOrEmpty(headerName))
        {
            model.ConfigError = "This page cannot save because the application is configured to "
                              + "refuse anti-forgery tokens sent in a header "
                              + "(AntiforgeryOptions.HeaderName is null).";
            return;
        }

        model.AntiforgeryHeaderName = headerName;
        model.AntiforgeryFieldName = fieldName;

        if (_antiforgery != null && HttpContext != null)
        {
            model.AntiforgeryToken = _antiforgery.GetAndStoreTokens(HttpContext).RequestToken ?? string.Empty;
        }
    }

    // ------------------------------------------------------------------ preview

    [HttpGet("allocated")]
    public async Task<IActionResult> Allocated(string? userId, CancellationToken ct)
    {
        try
        {
            // the preview read is gated too: without this, any signed-in caller could
            // enumerate the whole page allocation of any account id by guessing
            var gate = await GateAsync(ct).ConfigureAwait(false);
            if (gate.Permission != PagesToGeneralUserPermission.Allowed)
            {
                return Json(new { ok = false, message = DeniedMessage(gate) });
            }

            var id = (userId ?? string.Empty).Trim();
            if (id.Length == 0 || id == "0")
            {
                return Json(new { ok = true, pages = Array.Empty<string>() });
            }

            var map = await _service.GetAllocatedAsync(id, ct).ConfigureAwait(false);
            if (map == null)
            {
                // a failed read must not be rendered as "this user has nothing"
                return Json(new { ok = false, message = "The allocated pages could not be read. Please try again." });
            }

            return Json(new { ok = true, pages = map.Keys.ToArray() });
        }
        catch (Exception) when (ct.IsCancellationRequested)
        {
            return new EmptyResult();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "PagesToGeneralUser: reading the preview failed.");
            await _service.LogExceptionAsync(ex.Message, Audit(), CancellationToken.None).ConfigureAwait(false);
            return Json(new { ok = false, message = "Something went wrong. Please try again later." });
        }
    }

    // ------------------------------------------------------------------ writes

    [HttpPost("allocate")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Allocate([FromBody] PagesToGeneralUserAllocateRequest? request, CancellationToken ct)
    {
        try
        {
            var gate = await GateAsync(ct).ConfigureAwait(false);
            if (gate.Permission != PagesToGeneralUserPermission.Allowed)
            {
                return Json(new PagesToGeneralUserResult { Ok = false, Message = DeniedMessage(gate) });
            }

            var pages = Clean(request?.Pages);
            var users = Clean(request?.Users);
            var allUsers = request?.AllUsers == true;

            if (pages.Count == 0)
            {
                return Json(new PagesToGeneralUserResult { Ok = false, Message = "Tick at least one page." });
            }
            if (!allUsers && users.Count == 0)
            {
                return Json(new PagesToGeneralUserResult { Ok = false, Message = "Choose at least one user in Step 3." });
            }

            var audit = Audit();
            var result = await _service.AllocateAsync(pages, users, allUsers, audit, ct).ConfigureAwait(false);

            if (result.Users > 0)
            {
                await _service.WriteLogAsync(
                    "(Pages Allocated To General Users) Users: " + result.Users.ToString(CultureInfo.InvariantCulture)
                    + ", Pages: " + result.Pages.ToString(CultureInfo.InvariantCulture)
                    + (allUsers ? ", Target: ALL" : ", Target: SELECTED")
                    + (result.Failed > 0 ? ", Failed: " + result.Failed.ToString(CultureInfo.InvariantCulture) : string.Empty),
                    audit, ct).ConfigureAwait(false);
            }

            return Json(result);
        }
        catch (Exception) when (ct.IsCancellationRequested)
        {
            _logger.LogWarning("PagesToGeneralUser: allocate was cancelled by the client. The transaction in flight was rolled back; users committed before the cancellation stay committed.");
            return new EmptyResult();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "PagesToGeneralUser: allocate failed.");
            await _service.LogExceptionAsync(ex.Message, Audit(), CancellationToken.None).ConfigureAwait(false);
            return Json(new PagesToGeneralUserResult { Ok = false, Message = "Something went wrong. Please try again later." });
        }
    }

    [HttpPost("remove")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Remove([FromBody] PagesToGeneralUserRemoveRequest? request, CancellationToken ct)
    {
        try
        {
            var gate = await GateAsync(ct).ConfigureAwait(false);
            if (gate.Permission != PagesToGeneralUserPermission.Allowed)
            {
                return Json(new PagesToGeneralUserResult { Ok = false, Message = DeniedMessage(gate) });
            }

            var userId = (request?.UserId ?? string.Empty).Trim();
            var pages = Clean(request?.Pages);

            if (userId.Length == 0 || userId == "0")
            {
                return Json(new PagesToGeneralUserResult { Ok = false, Message = "Select a preview user first." });
            }
            if (pages.Count == 0)
            {
                return Json(new PagesToGeneralUserResult { Ok = false, Message = "Tick the pages to remove." });
            }

            var audit = Audit();
            var result = await _service.RemoveAsync(userId, pages, audit, ct).ConfigureAwait(false);

            if (result.Ok)
            {
                var map = await _service.GetAllocatedAsync(userId, ct).ConfigureAwait(false);
                if (map != null) { result.Allocated = map.Keys.ToList(); }

                await _service.WriteLogAsync(
                    "(Pages Removed From General User) User: " + userId
                    + ", Pages: " + result.Pages.ToString(CultureInfo.InvariantCulture),
                    audit, ct).ConfigureAwait(false);
            }

            return Json(result);
        }
        catch (Exception) when (ct.IsCancellationRequested)
        {
            _logger.LogWarning("PagesToGeneralUser: remove was cancelled by the client; its transaction was rolled back.");
            return new EmptyResult();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "PagesToGeneralUser: remove failed.");
            await _service.LogExceptionAsync(ex.Message, Audit(), CancellationToken.None).ConfigureAwait(false);
            return Json(new PagesToGeneralUserResult { Ok = false, Message = "Something went wrong. Please try again later." });
        }
    }

    // ------------------------------------------------------------------ small helpers

    /// <summary>
    /// Trims, drops blanks, de-duplicates - and BOUNDS the request. Without the bound an
    /// authenticated caller could post a hundred thousand names and hold write locks on
    /// PagesToGeneralUsersTB for every general user in the system.
    /// </summary>
    private static List<string> Clean(List<string>? values)
    {
        if (values == null) { return new List<string>(); }

        return values
            .Where(static v => !string.IsNullOrWhiteSpace(v)
                               && v.Trim().Length <= PagesToGeneralUserOptions.MaxKeyLength)
            .Select(static v => v.Trim())
            .Distinct(StringComparer.Ordinal)
            .Take(PagesToGeneralUserOptions.MaxRequestItems)
            .ToList();
    }

    private static string DeniedMessage((PagesToGeneralUserPermission Permission, string RoleRead) gate)
    {
        if (gate.Permission == PagesToGeneralUserPermission.Unknown)
        {
            return "Your account role could not be confirmed, so nothing was changed.";
        }

        return "Allocating pages is switched off for your account. Your role is "
             + (gate.RoleRead.Length > 0 ? gate.RoleRead : "(empty)")
             + ", which is not allowed to change page permissions.";
    }
}
