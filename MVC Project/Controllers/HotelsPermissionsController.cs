#nullable enable

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;          // required for Session.GetString
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Orapmshms.Models;
using Orapmshms.Services;

namespace Orapmshms.Controllers;

/// <summary>
/// Hotels Permissions - Assign Module (pages to hotels) and Hotel Permissions
/// (actions per page) as one tab of the Property Settings page. Every page
/// row shows that page's actions right under it.
///
///     GET /HotelsPermissions               -> /PropertySettings?tab=permissions
///     GET /HotelsPermissions?hotelId=X     -> same, with property X in Preview
///
/// Nothing is written from here. Pages are allocated / removed by
/// PagesToHotelController (/PagesToHotel/Allocate, /Remove, /Allocated) and
/// actions are read / saved by AssignHotelActionPermissionsController
/// (/AssignHotelActionPermissions/Cards, /Save) - the same endpoints, checks
/// and queries the two separate pages used. /PagesToHotel and
/// /AssignHotelActionPermissions redirect to the same tab.
/// </summary>
[Authorize]
[Route("HotelsPermissions")]
public sealed class HotelsPermissionsController : Controller
{
    private readonly IConfiguration _configuration;
    private readonly IHotelsPermissionsService? _injected;
    private readonly ILogger<HotelsPermissionsController>? _logger;
    private readonly ILogger<HotelsPermissionsService>? _serviceLogger;

    /// <summary>
    /// The service is optional, like PagesToHotel's: when the master registers
    /// it the container supplies it, when it does not the controller builds its
    /// own - so no line is needed in Program.cs.
    /// </summary>
    public HotelsPermissionsController(
        IConfiguration configuration,
        IHotelsPermissionsService? service = null,
        ILogger<HotelsPermissionsController>? logger = null,
        ILogger<HotelsPermissionsService>? serviceLogger = null)
    {
        _configuration = configuration ?? throw new ArgumentNullException(nameof(configuration));
        _injected = service;
        _logger = logger;
        _serviceLogger = serviceLogger;
    }

    private IHotelsPermissionsService? _own;

    private IHotelsPermissionsService Service =>
        _injected ?? (_own ??= new HotelsPermissionsService(_configuration, _serviceLogger));

    /// <summary>
    /// Hotels Permissions now lives on the Property Settings page
    /// (/PropertySettings, tab "Hotel Permissions"). The old address still
    /// works; its query (?hotelId= from Property Control) is carried over.
    /// Redirect, never RedirectPermanent - a 301 is cached for ever.
    /// </summary>
    [HttpGet("")]
    [HttpGet("Index")]
    public IActionResult Index()
    {
        Response.Headers["Cache-Control"] = "no-store, no-cache, must-revalidate";

        var query = new List<KeyValuePair<string, string?>> { new("tab", "permissions") };
        foreach (var pair in Request.Query)
        {
            if (string.Equals(pair.Key, "tab", StringComparison.OrdinalIgnoreCase)) continue;
            foreach (var value in pair.Value) query.Add(new(pair.Key, value));
        }

        return Redirect(Url.Content("~/PropertySettings") + QueryString.Create(query).ToUriComponent());
    }

    /// <summary>
    /// The tab's model, for PropertySettingsController. Assign Module's own
    /// model is built by its own controller exactly as its page built it; the
    /// actions are extra - if they cannot be read the tab still works as
    /// Assign Module did, and says so. The caller mints the anti-forgery
    /// token (PagesToHotelController.StashAntiforgeryToken).
    /// </summary>
    [NonAction]
    public async Task<HotelsPermissionsViewModel> BuildPageModelAsync(CancellationToken ct)
    {
        var pagesController = ActivatorUtilities.CreateInstance<PagesToHotelController>(HttpContext.RequestServices);
        pagesController.ControllerContext = ControllerContext;
        PagesToHotelIndexModel pages = await pagesController.BuildPageModelAsync(ct).ConfigureAwait(false);

        var model = new HotelsPermissionsViewModel { Pages = pages };

        try
        {
            model.Actions = await Service.GetPageActionsAsync(ct).ConfigureAwait(false);
            model.HotelKeys = await Service.GetHotelKeysAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "Hotels Permissions could not read the page actions.");
            model.ActionsMessage = "The actions on each page could not be loaded. Pages can still be allocated.";
        }

        return model;
    }
}
