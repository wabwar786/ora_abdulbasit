using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Orapmshms.Models;
using Orapmshms.Services;

namespace Orapmshms.Controllers;

/// <summary>
/// Pages Allocate To Users — ASP.NET Core port of PagesToUsers.aspx (name kept: PagesToUsers).
/// Session, account and subscription are checked by the global PmsMasterActionFilter.
/// Hotel and acting user come from the signed-in session (IPmsMasterService), never from the URL.
/// Since workspace build 20261228s1 the page itself is the Pages &amp; Permissions tab of User Management
/// (/hmssignup?tab=access); /PagesToUsers?classic=1 still opens this page as it was. New for the
/// workspace: GET /PagesToUsers/Catalog and POST /PagesToUsers/AllocateJson (the same AllocateAsync, JSON reply).
/// Build 20261228s2: everything the workspace asks for is answered from the database (see Live()), never
/// from the sample data of PagesToUsersMockService - the workspace lists the hotel's real accounts.
/// </summary>
[Authorize]
public sealed class PagesToUsersController : Controller
{
    private const string MessageKey = "PagesToUsersMessage";

    private readonly IPmsMasterService _masterService;
    private readonly IPagesToUsersService _service;
    private readonly ILogger<PagesToUsersController> _logger;
    private readonly IConfiguration _configuration;
    private readonly ILoggerFactory _loggerFactory;
    private readonly IServiceProvider _services;
    private IStaffWorkspaceService? _workspace;
    private IPagesToUsersService? _live;

    public PagesToUsersController(
        IPmsMasterService masterService,
        IConfiguration configuration,
        ILoggerFactory loggerFactory,
        IServiceProvider services,
        IWebHostEnvironment environment)
    {
        _masterService = masterService;
        _logger = loggerFactory.CreateLogger<PagesToUsersController>();
        _configuration = configuration;
        _loggerFactory = loggerFactory;
        _services = services;

        // Uses the DI registration when one exists; otherwise the default, so Program.cs does not have to change.
        // Sample data only when running locally (Development) - see PagesToUsersMockService.
        var useMockData = environment.IsDevelopment() && configuration.GetValue("PagesToUsers:UseMockData", true);

        _service = services.GetService<IPagesToUsersService>()
            ?? (useMockData ? (IPagesToUsersService)new PagesToUsersMockService() : null)
            ?? new PagesToUsersService(configuration, loggerFactory.CreateLogger<PagesToUsersService>());
    }

    /// <summary>Old menu links (PagesToUsers.aspx?UD=...&hd=...) land here. The query values are ignored.</summary>
    [HttpGet("/PagesToUsers.aspx")]
    public IActionResult LegacyIndex() => RedirectToAction(nameof(Index));

    /// <summary>
    /// The page is now the Pages &amp; Permissions tab of User Management, so menu links and bookmarks go
    /// there. Redirect, never RedirectPermanent - a 301 is cached for ever. ?classic=1 opens this page as before.
    /// </summary>
    [HttpGet("/PagesToUsers")]
    public async Task<IActionResult> Index(string? user = null, string? classic = null, CancellationToken cancellationToken = default)
    {
        var master = await _masterService.GetOrBuildAsync(HttpContext, cancellationToken);
        if (!master.IsValidSession || string.IsNullOrWhiteSpace(master.HotelId))
            return RedirectToLogin();

        if (classic != "1")
        {
            var open = (user ?? string.Empty).Trim();
            var query = new Dictionary<string, string?> { ["tab"] = "access" };
            if (open.Length > 0 && open.Length <= 100) query["user"] = open;
            Response.Headers["Cache-Control"] = "no-store";
            return Redirect(Url.Content("~/hmssignup") + QueryString.Create(query).ToUriComponent());
        }

        var model = new PagesToUsersPageViewModel();
        try
        {
            model.Categories = await _service.GetHotelPagesAsync(master.HotelId, cancellationToken);
            model.Users = await _service.GetActiveUsersAsync(master.HotelId, cancellationToken);

            // After "Allocate" the same user stays selected and the saved pages are ticked (as the old postback did).
            var selected = (user ?? string.Empty).Trim();
            if (selected.Length > 0 && model.Users.Contains(selected, StringComparer.Ordinal))
            {
                model.SelectedUser = selected;
                var assigned = await _service.GetAssignedPagesAsync(master.HotelId, selected, cancellationToken);
                if (assigned is not null) model.AssignedPages = new HashSet<string>(assigned, StringComparer.Ordinal);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "PagesToUsers page failed to load for hotel {HotelId}.", master.HotelId);
            model.LoadFailed = true;
        }

        ReadMessage(model);
        ViewData["Title"] = "Pages Allocate To Users";
        return View(model);
    }

    /// <summary>Pages already allocated to a user (the old AutoPostBack on the user drop-down). JSON.</summary>
    [HttpGet("/PagesToUsers/UserPages")]
    [EnableRateLimiting("api")]
    public async Task<IActionResult> UserPages(string? user, string? ws = null, CancellationToken cancellationToken = default)
    {
        var master = await _masterService.GetOrBuildAsync(HttpContext, cancellationToken);
        if (!master.IsValidSession || string.IsNullOrWhiteSpace(master.HotelId))
            return Unauthorized();

        try
        {
            // ws = 1 is the User Management workspace: its users are real accounts, so it is answered from the database.
            var service = ws == "1" ? Live() : _service;
            var pages = await service.GetAssignedPagesAsync(master.HotelId, user ?? string.Empty, cancellationToken);
            return pages is null
                ? Json(new { ok = false, message = "User Does Not Exist!", pages = Array.Empty<string>() })
                : Json(new { ok = true, message = string.Empty, pages });
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "PagesToUsers user pages failed for hotel {HotelId}.", master.HotelId);
            return Json(new { ok = false, message = "Something went wrong. Please try again later.", pages = Array.Empty<string>() });
        }
    }

    /// <summary>Allocate Pages (btn_AllocateClick). Only the user name and the ticked page names are posted.</summary>
    [HttpPost("/PagesToUsers/Allocate")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Allocate(
        [FromForm(Name = "user")] string? user,
        [FromForm(Name = "pages")] string[]? pages,
        CancellationToken cancellationToken = default)
    {
        var master = await _masterService.GetOrBuildAsync(HttpContext, cancellationToken);
        if (!master.IsValidSession || string.IsNullOrWhiteSpace(master.HotelId))
            return RedirectToLogin();

        var result = await _service.AllocateAsync(BuildActor(master), user ?? string.Empty, pages ?? Array.Empty<string>(), cancellationToken);
        TempData[MessageKey] = JsonSerializer.Serialize(new[] { result.Ok ? "1" : "0", result.Message });

        // Post / Redirect / Get: refresh never allocates twice; the user stays selected.
        // Only the classic page posts here, so the redirect goes back to the classic page.
        var keep = (user ?? string.Empty).Trim();
        return RedirectToAction(nameof(Index), new { user = keep.Length == 0 || keep == "0" ? null : keep, classic = "1" });
    }

    /// <summary>
    /// For the User Management workspace: the hotel's pages by category (the same list this page shows)
    /// and how many pages each user has. JSON, keys written by hand.
    /// </summary>
    [HttpGet("/PagesToUsers/Catalog")]
    [EnableRateLimiting("api")]
    public async Task<IActionResult> Catalog(CancellationToken cancellationToken = default)
    {
        var master = await _masterService.GetOrBuildAsync(HttpContext, cancellationToken);
        if (!master.IsValidSession || string.IsNullOrWhiteSpace(master.HotelId))
            return Unauthorized();

        Response.Headers["Cache-Control"] = "no-store";
        try
        {
            var categories = await Live().GetHotelPagesAsync(master.HotelId, cancellationToken);

            // The counts are a nice-to-have: without them the list simply shows no number.
            var counts = new Dictionary<string, int>(StringComparer.Ordinal);
            var countsKnown = false;
            try
            {
                counts = await Workspace().GetPageCountsAsync(master.HotelId, cancellationToken);
                countsKnown = true;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "PagesToUsers page counts could not be read for hotel {HotelId}.", master.HotelId);
            }

            return Json(new
            {
                ok = true,
                message = string.Empty,
                categories = categories.Select(c => new
                {
                    name = c.Name,
                    pages = c.Pages.Select(p => new { pageName = p.PageName, menu = p.Menu, category = p.Category }).ToList()
                }).ToList(),
                counts,
                countsKnown
            });
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "PagesToUsers catalog failed for hotel {HotelId}.", master.HotelId);
            return Json(new { ok = false, message = "Something went wrong. Please try again later.", categories = Array.Empty<object>(), counts = new Dictionary<string, int>(), countsKnown = false });
        }
    }

    /// <summary>
    /// Allocate Pages for the workspace: the same AllocateAsync as the button on this page (same rules,
    /// same transaction, same log lines), answered as JSON instead of a redirect.
    /// </summary>
    [HttpPost("/PagesToUsers/AllocateJson")]
    [ValidateAntiForgeryToken]
    [EnableRateLimiting("api")]
    public async Task<IActionResult> AllocateJson(
        [FromForm(Name = "user")] string? user,
        [FromForm(Name = "pages")] string[]? pages,
        CancellationToken cancellationToken = default)
    {
        var master = await _masterService.GetOrBuildAsync(HttpContext, cancellationToken);
        if (!master.IsValidSession || string.IsNullOrWhiteSpace(master.HotelId))
            return Unauthorized();

        Response.Headers["Cache-Control"] = "no-store";
        var result = await Live().AllocateAsync(BuildActor(master), user ?? string.Empty, pages ?? Array.Empty<string>(), cancellationToken);
        return Json(new { ok = result.Ok, message = result.Message });
    }

    /// <summary>
    /// The pages service of the workspace. The workspace lists the hotel's real accounts (HmssignupService
    /// has no sample data), so its pages must come from the database too. On a local run without
    /// "PagesToUsers": { "UseMockData": false } the classic page works on PagesToUsersMockService, which
    /// knows five sample usernames only: asked about a real user it answers "User Does Not Exist!".
    /// The classic page (?classic=1) keeps whatever service it had.
    /// </summary>
    private IPagesToUsersService Live() =>
        _live ??= _service is PagesToUsersMockService
            ? new PagesToUsersService(_configuration, _loggerFactory.CreateLogger<PagesToUsersService>())
            : _service;

    /// <summary>From DI when it is registered, otherwise built here - Program.cs does not have to change.</summary>
    private IStaffWorkspaceService Workspace() =>
        _workspace ??= _services.GetService<IStaffWorkspaceService>()
            ?? new StaffWorkspaceService(_configuration, _loggerFactory.CreateLogger<StaffWorkspaceService>());

    // ------------------------------------------------------------------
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

    private void ReadMessage(PagesToUsersPageViewModel model)
    {
        if (TempData[MessageKey] is not string json) return;
        try
        {
            var parts = JsonSerializer.Deserialize<string[]>(json);
            if (parts is { Length: 2 }) { model.MessageIsError = parts[0] != "1"; model.Message = parts[1]; }
        }
        catch { /* ignore */ }
    }

    private IActionResult RedirectToLogin()
    {
        var returnUrl = Uri.EscapeDataString(Request.Path + Request.QueryString);
        return Redirect("/LoginHMS?returnUrl=" + returnUrl);
    }
}
