using System.Globalization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Orapmshms.Models;
using Orapmshms.Services;

namespace Orapmshms.Controllers;

/// <summary>
/// User Management — ASP.NET Core port of hmssignup.aspx (page name stays "hmssignup").
/// Since workspace build 20261228s1 the page is the User Management workspace: the users on the left,
/// the selected user's Details and Pages &amp; Permissions on the right (it joins this page, Pages
/// Allocate To Users and Assign User Action Permissions). The existing actions below are unchanged;
/// new here are GET /hmssignup/Users (the list as JSON) and POST /hmssignup/SetStatus (active / inactive).
/// Build 20261228s3: POST /hmssignup/UpdateDetails (Edit user: full name and e-mail / phone).
/// Session, account and subscription are checked by the global PmsMasterActionFilter.
/// Hotel and acting user come from the signed-in session (IPmsMasterService), never from the URL.
/// Every change is a POST with the anti-forgery token (RequestVerificationToken header) and returns JSON;
/// the grid is then refreshed from GET /hmssignup/Rows without a full page reload.
/// </summary>
[Authorize]
public sealed class HmssignupController : Controller
{
    private readonly IPmsMasterService _masterService;
    private readonly IHmssignupService _service;
    private readonly ILogger<HmssignupController> _logger;
    private readonly IConfiguration _configuration;
    private readonly ILoggerFactory _loggerFactory;
    private readonly IServiceProvider _services;
    private IStaffWorkspaceService? _workspace;

    public HmssignupController(
        IPmsMasterService masterService,
        IConfiguration configuration,
        ILoggerFactory loggerFactory,
        IServiceProvider services)
    {
        _masterService = masterService;
        _logger = loggerFactory.CreateLogger<HmssignupController>();
        _configuration = configuration;
        _loggerFactory = loggerFactory;
        _services = services;

        // Uses the DI registration when one exists; otherwise the default, so Program.cs does not have to change.
        _service = services.GetService<IHmssignupService>()
            ?? new HmssignupService(configuration, loggerFactory.CreateLogger<HmssignupService>());
    }

    /// <summary>Old menu links (hmssignup.aspx?UD=...&hd=...) land here. The query values are ignored.</summary>
    [HttpGet("/hmssignup.aspx")]
    public IActionResult LegacyIndex() => RedirectToAction(nameof(Index));

    /// <summary>
    /// The workspace. tab = "access" opens Pages &amp; Permissions (the old Pages / Permissions links land
    /// there); user = a username to open first. Both only choose what is shown - the hotel is the session's.
    /// </summary>
    [HttpGet("/hmssignup")]
    public async Task<IActionResult> Index(string? tab = null, string? user = null, CancellationToken cancellationToken = default)
    {
        var master = await _masterService.GetOrBuildAsync(HttpContext, cancellationToken);
        if (!master.IsValidSession || string.IsNullOrWhiteSpace(master.HotelId))
            return RedirectToLogin();

        var focus = (user ?? string.Empty).Trim();
        var model = new StaffWorkspacePageViewModel
        {
            CanEdit = CanEdit(master),
            HotelName = master.HotelName,
            PasswordMaxLength = _service.PasswordMaxLength,
            CurrentUserId = (master.UserId ?? string.Empty).Trim(),
            Tab = string.Equals(tab, "access", StringComparison.OrdinalIgnoreCase) ? "access" : "details",
            FocusUser = focus.Length > 100 ? string.Empty : focus
        };
        try
        {
            model.Users = await _service.GetUsersAsync(master.HotelId, cancellationToken);
            model.Roles = await _service.GetRolesAsync(master.HotelId, cancellationToken);
            model.HomePages = await _service.GetHomePagesAsync(master.HotelId, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "User Management page failed to load for hotel {HotelId}.", master.HotelId);
            model.LoadFailed = true;
        }

        // "Opens on ..." under the role is a nice-to-have: if it cannot be read the page still opens.
        try
        {
            model.RoleHomes = await Workspace().GetRoleHomePagesAsync(master.HotelId, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "User Management: role home pages could not be read for hotel {HotelId}.", master.HotelId);
        }

        Response.Headers["Cache-Control"] = "no-store, no-cache, must-revalidate";
        ViewData["Title"] = "User Management";
        return View(model);
    }

    /// <summary>The user list as JSON (after add / edit / delete / status). Same rows as the page itself.</summary>
    [HttpGet("/hmssignup/Users")]
    [EnableRateLimiting("api")]
    public async Task<IActionResult> Users(CancellationToken cancellationToken = default)
    {
        var master = await _masterService.GetOrBuildAsync(HttpContext, cancellationToken);
        if (!master.IsValidSession || string.IsNullOrWhiteSpace(master.HotelId))
            return Unauthorized();

        Response.Headers["Cache-Control"] = "no-store";
        try
        {
            var users = await _service.GetUsersAsync(master.HotelId, cancellationToken);
            return Json(new { ok = true, message = string.Empty, users = users.Select(StaffRow).ToList() });
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "User Management list failed for hotel {HotelId}.", master.HotelId);
            return Json(new { ok = false, message = "Something went wrong. Please try again later.", users = Array.Empty<object>() });
        }
    }

    /// <summary>One user as the workspace reads it. Written key by key, so the reply does not depend on the host's JSON naming policy.</summary>
    internal static object StaffRow(HmssignupUserRow u) => new
    {
        id = u.Id,
        userId = u.UserId,
        fullName = u.FullName,
        userName = u.UserName,
        email = u.Email,
        role = u.Role,
        active = u.IsActive,
        created = u.CreatedDateTimeText,
        createdBy = u.CreatedBy,
        dup = u.IsDuplicateName
    };

    /// <summary>Active / inactive by primary key (hid). JSON body: { "id": "123", "active": false }.</summary>
    [HttpPost("/hmssignup/SetStatus")]
    [ValidateAntiForgeryToken]
    [EnableRateLimiting("api")]
    public async Task<IActionResult> SetStatus([FromBody] StaffWorkspaceStatusRequest? request, CancellationToken cancellationToken = default)
    {
        var master = await _masterService.GetOrBuildAsync(HttpContext, cancellationToken);
        if (!master.IsValidSession || string.IsNullOrWhiteSpace(master.HotelId))
            return Unauthorized();

        if (!CanEdit(master))
            return JsonResult(new HmssignupResult(false, "You don't have permission to change this user."));
        if (request is null) return JsonResult(new HmssignupResult(false, "Invalid record id."));

        return JsonResult(await Workspace().SetStatusAsync(BuildActor(master), request.Id ?? string.Empty, request.Active, cancellationToken));
    }

    /// <summary>
    /// Edit user (build 20261228s3): full name and e-mail / phone, by primary key (hid).
    /// JSON body: { "id": "123", "fullName": "...", "email": "..." }. The username is never changed.
    /// Role and password still go through UpdatePassword below, unchanged.
    /// </summary>
    [HttpPost("/hmssignup/UpdateDetails")]
    [ValidateAntiForgeryToken]
    [EnableRateLimiting("api")]
    public async Task<IActionResult> UpdateDetails([FromBody] StaffWorkspaceDetailsRequest? request, CancellationToken cancellationToken = default)
    {
        var master = await _masterService.GetOrBuildAsync(HttpContext, cancellationToken);
        if (!master.IsValidSession || string.IsNullOrWhiteSpace(master.HotelId))
            return Unauthorized();

        if (!CanEdit(master))
            return JsonResult(new HmssignupResult(false, "You don't have permission to change this user."));
        if (request is null) return JsonResult(new HmssignupResult(false, "Invalid record id."));

        return JsonResult(await Workspace().UpdateDetailsAsync(BuildActor(master), request.Id ?? string.Empty, request.FullName ?? string.Empty, request.Email ?? string.Empty, cancellationToken));
    }

    /// <summary>From DI when it is registered, otherwise built here - Program.cs does not have to change.</summary>
    private IStaffWorkspaceService Workspace() =>
        _workspace ??= _services.GetService<IStaffWorkspaceService>()
            ?? new StaffWorkspaceService(_configuration, _loggerFactory.CreateLogger<StaffWorkspaceService>());

    /// <summary>Grid rows only (after add / edit / delete). Total in X-Total-Count.</summary>
    [HttpGet("/hmssignup/Rows")]
    public async Task<IActionResult> Rows(CancellationToken cancellationToken = default)
    {
        var master = await _masterService.GetOrBuildAsync(HttpContext, cancellationToken);
        if (!master.IsValidSession || string.IsNullOrWhiteSpace(master.HotelId))
            return Unauthorized();

        try
        {
            var model = new HmssignupPageViewModel
            {
                CanChangePassword = CanEdit(master),
                HotelName = master.HotelName,
                Users = await _service.GetUsersAsync(master.HotelId, cancellationToken)
            };
            Response.Headers["X-Total-Count"] = model.Users.Count.ToString(CultureInfo.InvariantCulture);
            return PartialView("_Rows", model);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "User Management rows failed for hotel {HotelId}.", master.HotelId);
            return StatusCode(StatusCodes.Status500InternalServerError);
        }
    }

    [HttpPost("/hmssignup/Create")]
    [ValidateAntiForgeryToken]
    [EnableRateLimiting("api")]
    public async Task<IActionResult> Create([FromBody] HmssignupUserForm? form, CancellationToken cancellationToken = default)
    {
        var master = await _masterService.GetOrBuildAsync(HttpContext, cancellationToken);
        if (!master.IsValidSession || string.IsNullOrWhiteSpace(master.HotelId))
            return Unauthorized();

        if (form is null) return JsonResult(new HmssignupResult(false, "Please fill all fields."));
        var invalid = FirstModelError();
        if (invalid is not null) return JsonResult(invalid);

        return JsonResult(await _service.CreateUserAsync(BuildActor(master), form, cancellationToken));
    }

    [HttpPost("/hmssignup/UpdatePassword")]
    [ValidateAntiForgeryToken]
    [EnableRateLimiting("api")]
    public async Task<IActionResult> UpdatePassword([FromBody] HmssignupPasswordForm? form, CancellationToken cancellationToken = default)
    {
        var master = await _masterService.GetOrBuildAsync(HttpContext, cancellationToken);
        if (!master.IsValidSession || string.IsNullOrWhiteSpace(master.HotelId))
            return Unauthorized();

        if (!CanEdit(master))
            return JsonResult(new HmssignupResult(false, "You don't have permission to change the password."));
        if (form is null) return JsonResult(new HmssignupResult(false, "Fill required fields."));
        var invalid = FirstModelError();
        if (invalid is not null) return JsonResult(invalid);

        return JsonResult(await _service.UpdatePasswordAsync(BuildActor(master), form, cancellationToken));
    }

    /// <summary>Delete by primary key (hid) only. JSON body: { "id": "123" }.</summary>
    [HttpPost("/hmssignup/Delete")]
    [ValidateAntiForgeryToken]
    [EnableRateLimiting("api")]
    public async Task<IActionResult> Delete([FromBody] HmssignupDeleteRequest? request, CancellationToken cancellationToken = default)
    {
        var master = await _masterService.GetOrBuildAsync(HttpContext, cancellationToken);
        if (!master.IsValidSession || string.IsNullOrWhiteSpace(master.HotelId))
            return Unauthorized();

        return JsonResult(await _service.DeleteUserAsync(BuildActor(master), request?.Id ?? string.Empty, cancellationToken));
    }

    [HttpPost("/hmssignup/AddRole")]
    [ValidateAntiForgeryToken]
    [EnableRateLimiting("api")]
    public async Task<IActionResult> AddRole([FromBody] HmssignupRoleRequest? request, CancellationToken cancellationToken = default)
    {
        var master = await _masterService.GetOrBuildAsync(HttpContext, cancellationToken);
        if (!master.IsValidSession || string.IsNullOrWhiteSpace(master.HotelId))
            return Unauthorized();

        var result = await _service.AddRoleAsync(BuildActor(master), request?.Role ?? string.Empty, request?.HomePage ?? string.Empty, cancellationToken);
        var roles = result.Ok ? await _service.GetRolesAsync(master.HotelId, cancellationToken) : null;
        return Json(new { ok = result.Ok, message = result.Message, roles });
    }

    [HttpPost("/hmssignup/EditRole")]
    [ValidateAntiForgeryToken]
    [EnableRateLimiting("api")]
    public async Task<IActionResult> EditRole([FromBody] HmssignupRoleRequest? request, CancellationToken cancellationToken = default)
    {
        var master = await _masterService.GetOrBuildAsync(HttpContext, cancellationToken);
        if (!master.IsValidSession || string.IsNullOrWhiteSpace(master.HotelId))
            return Unauthorized();

        var result = await _service.UpdateRoleHomePageAsync(BuildActor(master), request?.Role ?? string.Empty, request?.HomePage ?? string.Empty, cancellationToken);
        return Json(new { ok = result.Ok, message = result.Message });
    }

    // ------------------------------------------------------------------
    private IActionResult JsonResult(HmssignupResult r) => Json(new { ok = r.Ok, message = r.Message, field = r.Field });

    private HmssignupResult? FirstModelError()
    {
        if (ModelState.IsValid) return null;
        foreach (var kv in ModelState)
        {
            var msg = kv.Value.Errors.Select(e => e.ErrorMessage).FirstOrDefault(m => !string.IsNullOrWhiteSpace(m));
            if (msg is not null) return new HmssignupResult(false, msg, kv.Key);
        }
        return new HmssignupResult(false, "Please fill all fields.");
    }

    /// <summary>
    /// Who may edit a staff account (new password + role). Any signed-in user of the hotel can already
    /// create and delete staff users on this page, so the old "hotel account only" rule just hid the Edit
    /// button from everyone else. The hotel's own 'hotel' account is never editable or deletable here
    /// (the service checks that again).
    /// </summary>
    private static bool CanEdit(PmsMasterViewModel master) =>
        master.IsValidSession && !string.IsNullOrWhiteSpace(master.HotelId);

    private BulkCheckinUserContext BuildActor(PmsMasterViewModel master) => new(
        HotelId: master.HotelId,
        UserId: master.UserId,
        UserName: master.UserName,
        IdentityName: User?.Identity?.Name ?? master.UserName,
        IpAddress: ClientIp(),
        SystemName: Environment.MachineName);

    private string ClientIp()
    {
        var forwarded = Request.Headers["X-Forwarded-For"].ToString();
        var first = forwarded.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault();
        var ip = !string.IsNullOrWhiteSpace(first) && System.Net.IPAddress.TryParse(first, out var parsed)
            ? parsed.ToString()
            : HttpContext.Connection.RemoteIpAddress?.ToString() ?? string.Empty;
        return ip.Length > 45 ? ip[..45] : ip;
    }

    private IActionResult RedirectToLogin()
    {
        var returnUrl = Uri.EscapeDataString(Request.Path + Request.QueryString);
        return Redirect("/LoginHMS?returnUrl=" + returnUrl);
    }
}
