using System.Globalization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Caching.Memory;
using Orapmshms.Models;
using Orapmshms.Services;
using Orapmshms.Services.AvailabilityJobs;

namespace Orapmshms.Controllers;

[Route("YieldManagement")]
public sealed class YieldManagementController : Controller
{
    private readonly IYieldManagementService _yieldService;
    private readonly IHotelClock _hotelClock;
    private readonly ILogger<YieldManagementController> _logger;

    public YieldManagementController(
        IConfiguration configuration,
        IHotelClock hotelClock,
        IAvailabilityChannelSyncQueue channelQueue,
        IMemoryCache cache,
        ILoggerFactory loggerFactory,
        ILogger<YieldManagementController> logger)
    {
        // Reuse existing DI registrations and the shared Yield service.
        // Keep the constructor signature for compatibility.
        _yieldService = new YieldManagementService(
            configuration,
            hotelClock,
            channelQueue,
            loggerFactory.CreateLogger<YieldManagementService>());

        _hotelClock = hotelClock;
        _logger = logger;
    }

    [HttpGet("")]
    [HttpGet("Index")]
    public async Task<IActionResult> Index(CancellationToken cancellationToken)
    {
        var hotelId = SessionValue("hotel");
        if (hotelId.Length == 0)
            return RedirectToAction("Index", "LoginHMS");

        var today = _hotelClock.GetHotelToday(hotelId).Date;
        try
        {
            // Both the management page and evaluation use nightly Yield occupancy.
            var evaluationTask = _yieldService.EvaluateActiveRulesAsync(hotelId, cancellationToken);
            var pageTask = _yieldService.GetPageAsync(
                hotelId,
                SessionValue("HotelName"),
                cancellationToken);
            await Task.WhenAll(evaluationTask, pageTask);
            var model = await pageTask;
            model.HotelTodayIso = today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            return View(model);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Yield Management page failed to load for hotel {HotelId}.", hotelId);
            ViewBag.LoadError = "Yield-management data could not be loaded. Please check the database connection.";
            return View(new YieldManagementPageViewModel
            {
                HotelId = hotelId,
                HotelName = SessionValue("HotelName"),
                HotelTodayIso = today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
            });
        }
    }

    // Backward-compatible route for existing WebForms menu items/bookmarks.
    [HttpGet("/YieldRules.aspx")]
    public IActionResult LegacyYieldRules() => RedirectToAction(nameof(Index));

    [HttpGet("Rule/{id:int}")]
    public async Task<IActionResult> Rule(int id, CancellationToken cancellationToken)
    {
        var hotelId = SessionValue("hotel");
        if (hotelId.Length == 0)
            return Unauthorized(new { ok = false, message = "Your login session is missing." });

        try
        {
            var rule = await _yieldService.GetRuleAsync(hotelId, id, cancellationToken);
            return rule == null
                ? NotFound(new { ok = false, message = "Yield rule was not found." })
                : Json(new { ok = true, rule });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Loading Yield Rule {RuleId} failed for hotel {HotelId}.", id, hotelId);
            return StatusCode(500, new { ok = false, message = "Unable to load the yield rule." });
        }
    }

    [HttpPost("Save")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Save([FromBody] YieldRuleEditorModel request, CancellationToken cancellationToken)
    {
        var hotelId = SessionValue("hotel");
        if (hotelId.Length == 0)
            return Unauthorized(new { ok = false, message = "Your login session is missing." });

        try
        {
            var result = await _yieldService.SaveRuleAsync(
                hotelId,
                SessionValue("UserId"),
                SessionValue("UserName"),
                ClientIp(),
                request,
                cancellationToken);

            return StatusCode(result.Success ? 200 : 400, new
            {
                ok = result.Success,
                message = result.Message,
                ruleId = result.RuleId,
                isActive = result.IsActive
            });
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new EmptyResult();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Saving Yield Rule failed for hotel {HotelId}.", hotelId);
            return StatusCode(500, new { ok = false, message = "Unable to save the yield rule." });
        }
    }

    public sealed class RuleColourRequest
    {
        public string? RuleColour { get; set; }
    }

    [HttpPost("Colour/{id:int}")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Colour(int id, [FromBody] RuleColourRequest? request, CancellationToken cancellationToken)
    {
        var hotelId = SessionValue("hotel");
        if (hotelId.Length == 0)
            return Unauthorized(new { ok = false, message = "Your login session is missing." });

        if (!YieldRulePresentation.IsValid(request?.RuleColour))
            return BadRequest(new { ok = false, message = "Select a valid rule colour." });

        try
        {
            var result = await _yieldService.UpdateRuleColourAsync(hotelId, SessionValue("UserName"),
                ClientIp(), id, request!.RuleColour, cancellationToken);
            return StatusCode(result.Success ? 200 : 400,
                new { ok = result.Success, message = result.Message, ruleId = result.RuleId });
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new EmptyResult();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Updating Yield Rule colour {RuleId} failed for hotel {HotelId}.", id, hotelId);
            return StatusCode(500, new { ok = false, message = "Unable to update the rule colour." });
        }
    }

    [HttpPost("Toggle/{id:int}")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Toggle(int id, CancellationToken cancellationToken)
    {
        var hotelId = SessionValue("hotel");
        if (hotelId.Length == 0)
            return Unauthorized(new { ok = false, message = "Your login session is missing." });

        try
        {
            // Once the status operation reaches the server, allow the set-based rate restore
            // and queueing step to finish even if the browser refreshes.
            _ = cancellationToken;
            var result = await _yieldService.ToggleRuleAsync(
                hotelId,
                SessionValue("UserId"),
                SessionValue("UserName"),
                ClientIp(),
                id,
                CancellationToken.None);

            return StatusCode(result.Success ? 200 : 400, new
            {
                ok = result.Success,
                message = result.Message,
                ruleId = result.RuleId,
                isActive = result.IsActive,
                restoredRows = result.RestoredRows,
                channelUploadQueued = result.ChannelUploadQueued
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Toggling Yield Rule {RuleId} failed for hotel {HotelId}.", id, hotelId);
            return StatusCode(500, new { ok = false, message = "Unable to change the yield-rule status." });
        }
    }

    [HttpPost("Delete/{id:int}")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Delete(int id, CancellationToken cancellationToken)
    {
        var hotelId = SessionValue("hotel");
        if (hotelId.Length == 0)
            return Unauthorized(new { ok = false, message = "Your login session is missing." });

        try
        {
            var result = await _yieldService.DeleteRuleAsync(
                hotelId,
                SessionValue("UserId"),
                SessionValue("UserName"),
                ClientIp(),
                id,
                cancellationToken);

            return StatusCode(result.Success ? 200 : 400, new { ok = result.Success, message = result.Message, ruleId = result.RuleId });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Deleting Yield Rule {RuleId} failed for hotel {HotelId}.", id, hotelId);
            return StatusCode(500, new { ok = false, message = "Unable to delete the yield rule." });
        }
    }

    private string SessionValue(string key) => HttpContext.Session.GetString(key)?.Trim() ?? string.Empty;
    private string ClientIp() => HttpContext.Connection.RemoteIpAddress?.ToString() ?? string.Empty;
}
