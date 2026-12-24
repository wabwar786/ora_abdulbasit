#nullable enable

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Claims;
using System.Text;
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
/// ActivateProperties - ActivateProperties.aspx.
///
///     GET  /ActivateProperties
///     POST /ActivateProperties/Field          stripe fee, check-in policy, card payment
///     POST /ActivateProperties/Reveal         showpassword
///     POST /ActivateProperties/Subscription   subscriptionpopup
///     POST /ActivateProperties/UpdateSubscription
///     POST /ActivateProperties/Status         updateActivestatus / updateInActivestatus
///     POST /ActivateProperties/Delete         DeleteProperty
///     POST /ActivateProperties/Link           staggingchannelmanager / Livechannelmanager
///     POST /ActivateProperties/Unlink         deletefromchannelmanager
///     POST /ActivateProperties/AcceptTrial    opensignuppage
///     POST /ActivateProperties/DeleteTrial    deleterequest
///
/// Every POST carries the anti-forgery token, confirms the caller's own
/// password the way the page did, and re-checks that the caller really is a
/// SuperUser against Hms_accounts - the page read that from ?rl=, which
/// anyone could type.
/// </summary>
[Authorize]
[Route("ActivateProperties")]
public sealed class ActivatePropertiesController : Controller
{
    private readonly IServiceProvider _services;
    private readonly IConfiguration _configuration;
    private readonly ILogger<ActivatePropertiesController>? _logger;

    public ActivatePropertiesController(
        IServiceProvider services,
        IConfiguration configuration,
        ILogger<ActivatePropertiesController>? logger = null)
    {
        _services = services;
        _configuration = configuration;
        _logger = logger;
    }

    /// <summary>
    /// From the container when the master registers it, built here when it does
    /// not - so this module needs no line in Program.cs.
    /// </summary>
    private IActivatePropertiesService Service =>
        _services.GetService<IActivatePropertiesService>()
        ?? new ActivatePropertiesService(
               _configuration,
               _services.GetService<ILogger<ActivatePropertiesService>>());

    // ----------------------------------------------------------------- page

    /// <summary>
    /// Activate Properties now lives on the Property Settings page
    /// (/PropertySettings, tab "Property Control"). The old address and every
    /// link to it still work. Redirect, never RedirectPermanent - a 301 is cached for ever.
    /// </summary>
    [HttpGet("")]
    [HttpGet("Index")]
    public IActionResult Index()
    {
        Response.Headers["Cache-Control"] = "no-store, no-cache, must-revalidate";
        // Anything else in the old address (for example ?hn= from the sign-up
        // e-mail) is carried over, so the tab sees the same query its page did.
        var query = new List<KeyValuePair<string, string?>> { new("tab", "activate") };
        foreach (var pair in Request.Query)
        {
            if (string.Equals(pair.Key, "tab", StringComparison.OrdinalIgnoreCase)) continue;
            foreach (var value in pair.Value) query.Add(new(pair.Key, value));
        }

        return Redirect(Url.Content("~/PropertySettings") + QueryString.Create(query).ToUriComponent());
    }

    /// <summary>
    /// What Index used to build, unchanged. Called by PropertySettingsController
    /// for the Property Settings page.
    /// </summary>
    [NonAction]
    public async Task<ActivatePropertiesViewModel> BuildPageModelAsync(CancellationToken ct)
    {
        // The GET uses the SAME sources as every POST. Letting it fall back to
        // ?hd=/?UD= would hand a clerk who typed a super user's two base64 ids
        // the whole of HotelsSignUpTB - names, usernames, e-mails, Channex ids
        // - and, since the view gates the anti-forgery token on IsSuperUser, a
        // valid token with it. It would also render a grid whose every button
        // then failed, because the POST guards refuse that same credential.
        string hotelId = ResolveHotelId();
        string userId = ResolveUserId();

        if (string.IsNullOrWhiteSpace(hotelId) || string.IsNullOrWhiteSpace(userId))
        {
            return new ActivatePropertiesViewModel
            {
                Message = "Your session does not identify a hotel and a user, " +
                          "so this page cannot be shown. Please sign in again."
            };
        }

        ActivatePropertiesViewModel model =
            await Service.GetPageAsync(hotelId, userId, ct).ConfigureAwait(false);

        return model;
    }

    // ---------------------------------------------------------- quick fields

    /// <summary>
    /// The stripe fee and the two toggles. The page changed these with no
    /// password, so they do too - but the caller still has to be a SuperUser.
    /// </summary>
    [HttpPost("Field")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Field(
        [FromBody] ActivatePropertiesFieldRequest request, CancellationToken ct)
    {
        request ??= new ActivatePropertiesFieldRequest();

        ActivatePropertiesActionResult? denied = await GuardAsync(ct).ConfigureAwait(false);
        if (denied != null) return Json(Wire(denied));

        ActivatePropertiesActionResult result =
            await Service.SetFieldAsync(request, ct).ConfigureAwait(false);

        return Json(Wire(result));
    }

    // --------------------------------------------------------------- reveal

    [HttpPost("Reveal")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Reveal(
        [FromBody] ActivatePropertiesHotelRequest request, CancellationToken ct)
    {
        request ??= new ActivatePropertiesHotelRequest();

        string hotelId = ResolveHotelId();
        string userId = ResolveUserId();

        if (string.IsNullOrWhiteSpace(hotelId) || string.IsNullOrWhiteSpace(userId))
        {
            return Json(Wire(ActivatePropertiesActionResult.Refused(
                "Something went wrong. Please try again later.")));
        }

        ActivatePropertiesActionResult result = await Service.RevealAsync(
            hotelId, userId, request, ResolveUserName(), ResolveSystemUser(), ResolveClientIp(), ct)
            .ConfigureAwait(false);

        return Json(Wire(result));
    }

    // --------------------------------------------------------- subscription

    [HttpPost("Subscription")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Subscription(
        [FromBody] ActivatePropertiesHotelRequest request, CancellationToken ct)
    {
        request ??= new ActivatePropertiesHotelRequest();

        ActivatePropertiesActionResult? denied =
            await GuardWithPasswordAsync(request.Password, ct).ConfigureAwait(false);

        if (denied != null)
        {
            return Json(new { ok = false, message = denied.Message });
        }

        ActivatePropertiesSubscriptionInfo info =
            await Service.GetSubscriptionAsync(request.HotelId, ct).ConfigureAwait(false);

        return Json(new
        {
            ok = info.Ok,
            message = info.Message,
            name = info.Name,
            expiryDate = info.ExpiryDate,
            newExpiryDate = info.NewExpiryDate,
            fromDate = info.FromDate
        });
    }

    [HttpPost("UpdateSubscription")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> UpdateSubscription(
        [FromBody] ActivatePropertiesSubscriptionRequest request, CancellationToken ct)
    {
        request ??= new ActivatePropertiesSubscriptionRequest();

        ActivatePropertiesActionResult? denied =
            await GuardWithPasswordAsync(request.Password, ct).ConfigureAwait(false);

        if (denied != null) return Json(Wire(denied));

        ActivatePropertiesActionResult result = await Service.UpdateSubscriptionAsync(
            ResolveHotelId(), ResolveUserName(), ResolveSystemUser(), ResolveClientIp(),
            request, ct).ConfigureAwait(false);

        return Json(Wire(result));
    }

    // --------------------------------------------------------------- status

    [HttpPost("Status")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Status(
        [FromBody] ActivatePropertiesStatusRequest request, CancellationToken ct)
    {
        request ??= new ActivatePropertiesStatusRequest();

        ActivatePropertiesActionResult? denied =
            await GuardWithPasswordAsync(request.Password, ct).ConfigureAwait(false);

        if (denied != null) return Json(Wire(denied));

        ActivatePropertiesActionResult result = await Service.SetStatusAsync(
            ResolveHotelId(), ResolveUserName(), ResolveSystemUser(), ResolveClientIp(),
            request, ct).ConfigureAwait(false);

        return Json(Wire(result));
    }

    // --------------------------------------------------------------- delete

    [HttpPost("Delete")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Delete(
        [FromBody] ActivatePropertiesHotelRequest request, CancellationToken ct)
    {
        request ??= new ActivatePropertiesHotelRequest();

        ActivatePropertiesActionResult? denied =
            await GuardWithPasswordAsync(request.Password, ct).ConfigureAwait(false);

        if (denied != null) return Json(Wire(denied));

        ActivatePropertiesActionResult result = await Service.DeletePropertyAsync(
            ResolveHotelId(), ResolveUserName(), ResolveSystemUser(), ResolveClientIp(),
            request, ct).ConfigureAwait(false);

        return Json(Wire(result));
    }

    // ------------------------------------------------------ channel manager

    [HttpPost("Link")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Link(
        [FromBody] ActivatePropertiesLinkRequest request, CancellationToken ct)
    {
        request ??= new ActivatePropertiesLinkRequest();

        ActivatePropertiesActionResult? denied =
            await GuardWithPasswordAsync(request.Password, ct).ConfigureAwait(false);

        if (denied != null) return Json(Wire(denied));

        ActivatePropertiesActionResult result = await Service.LinkToChannelManagerAsync(
            ResolveHotelId(), ResolveUserName(), ResolveSystemUser(), ResolveClientIp(),
            request, ct).ConfigureAwait(false);

        return Json(Wire(result));
    }

    [HttpPost("Unlink")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Unlink(
        [FromBody] ActivatePropertiesHotelRequest request, CancellationToken ct)
    {
        request ??= new ActivatePropertiesHotelRequest();

        ActivatePropertiesActionResult? denied =
            await GuardWithPasswordAsync(request.Password, ct).ConfigureAwait(false);

        if (denied != null) return Json(Wire(denied));

        ActivatePropertiesActionResult result = await Service.UnlinkFromChannelManagerAsync(
            ResolveHotelId(), ResolveUserName(), ResolveSystemUser(), ResolveClientIp(),
            request, ct).ConfigureAwait(false);

        return Json(Wire(result));
    }

    // ------------------------------------------------------- trial requests

    [HttpPost("AcceptTrial")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> AcceptTrial(
        [FromBody] ActivatePropertiesTrialRequest request, CancellationToken ct)
    {
        request ??= new ActivatePropertiesTrialRequest();

        ActivatePropertiesActionResult? denied =
            await GuardWithPasswordAsync(request.Password, ct).ConfigureAwait(false);

        if (denied != null) return Json(Wire(denied));

        // the page carried UN, UD, hd, rl, hr and hn straight through to the
        // signup page; five of the six are rebuilt server side here
        string hotelRole = await Service
            .GetHotelRoleAsync(ResolveHotelId(), ct).ConfigureAwait(false);

        ActivatePropertiesActionResult result = await Service.AcceptTrialAsync(
            request, SignUpQuery(request, hotelRole), ct).ConfigureAwait(false);

        return Json(Wire(result));
    }

    [HttpPost("DeleteTrial")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> DeleteTrial(
        [FromBody] ActivatePropertiesTrialRequest request, CancellationToken ct)
    {
        request ??= new ActivatePropertiesTrialRequest();

        ActivatePropertiesActionResult? denied =
            await GuardWithPasswordAsync(request.Password, ct).ConfigureAwait(false);

        if (denied != null) return Json(Wire(denied));

        ActivatePropertiesActionResult result =
            await Service.DeleteTrialAsync(request, ct).ConfigureAwait(false);

        return Json(Wire(result));
    }

    // ---------------------------------------------------------------- guard

    /// <summary>
    /// Is this caller a SuperUser? Returns null when they are, and the refusal
    /// to send back when they are not.
    /// </summary>
    private async Task<ActivatePropertiesActionResult?> GuardAsync(CancellationToken ct)
    {
        string hotelId = ResolveHotelId();
        string userId = ResolveUserId();

        if (string.IsNullOrWhiteSpace(hotelId) || string.IsNullOrWhiteSpace(userId))
        {
            return ActivatePropertiesActionResult.Refused(
                "Something went wrong. Please try again later.");
        }

        if (await Service.IsSuperUserAsync(hotelId, userId, ct).ConfigureAwait(false))
        {
            return null;
        }

        // the page refused silently; a denied action on this page is worth a
        // line in the host's own log, since nothing reaches LogTB
        _logger?.LogWarning(
            "ActivateProperties: {Path} refused - {User} on {Hotel} is not a super user.",
            Request?.Path.Value, userId, hotelId);

        return ActivatePropertiesActionResult.Refused("You can not perform this action.");
    }

    /// <summary>
    /// The guard above, plus checksuperuserpassword. Every destructive action
    /// on this page went through both.
    /// </summary>
    private async Task<ActivatePropertiesActionResult?> GuardWithPasswordAsync(
        string? password, CancellationToken ct)
    {
        ActivatePropertiesActionResult? denied = await GuardAsync(ct).ConfigureAwait(false);
        if (denied != null) return denied;

        if (string.IsNullOrEmpty(password))
        {
            // "Enter your password to delete this property!"
            return ActivatePropertiesActionResult.Refused(
                "Enter your password to perform this action.");
        }

        bool confirmed = await Service.ConfirmPasswordAsync(
            ResolveHotelId(), ResolveUserId(), password!, ct).ConfigureAwait(false);

        if (confirmed) return null;

        _logger?.LogWarning(
            "ActivateProperties: {Path} refused - the password did not match for {User}.",
            Request?.Path.Value, ResolveUserId());

        return ActivatePropertiesActionResult.Refused("The password is not correct.");
    }

    // ---------------------------------------------------------------- shape

    private static object Wire(ActivatePropertiesActionResult result) => new
    {
        ok = result.Ok,
        saved = result.Saved,
        isWarning = result.IsWarning,
        message = result.Message,
        value = result.Value,
        hotelId = result.HotelId,
        expiryDate = result.ExpiryDate,
        subscriptionType = result.SubscriptionType,
        activeStatus = result.ActiveStatus,
        propertyId = result.PropertyId,
        bucket = result.Bucket,
        revealedName = result.RevealedName,
        revealedPassword = result.RevealedPassword,
        redirectUrl = result.RedirectUrl
    };

    /// <summary>
    /// The six query values HotelSignUp.aspx expected, passed on untouched.
    /// They are re-encoded so nothing the caller typed can break out of the
    /// query string it lands in.
    /// </summary>
    private string SignUpQuery(ActivatePropertiesTrialRequest request, string hotelRole)
    {
        var parts = new List<string>();

        // UN, UD, hd, rl and hr are all read by the SIGNUP page as identity or
        // as a role, so not one of them is taken from the request body:
        //
        //   UN / UD / hd  the session's own user and hotel
        //   rl            "SuperUser", a fact the guard above just verified
        //                 against Hms_accounts
        //   hr            this hotel's own hotel_role, read from the database
        //
        // hn is an e-mail and carries nothing, so it rides along as it was.
        parts.Add("UN=" + Uri.EscapeDataString(Base64(ResolveUserName())));
        parts.Add("UD=" + Uri.EscapeDataString(Base64(ResolveUserId())));
        parts.Add("hd=" + Uri.EscapeDataString(Base64(ResolveHotelId())));
        parts.Add("rl=" + Uri.EscapeDataString(Base64("SuperUser")));
        parts.Add("hr=" + Uri.EscapeDataString(Base64(hotelRole)));
        parts.Add("hn=" + Uri.EscapeDataString(request.Hn ?? string.Empty));

        // the page also sent these four empty, and the signup page reads them
        parts.Add("cc=");
        parts.Add("RS=");
        parts.Add("RI=");
        parts.Add("vs=");

        return string.Join("&", parts);
    }

    private static string Base64(string value) =>
        Convert.ToBase64String(Encoding.UTF8.GetBytes(value ?? string.Empty));

    // -------------------------------------------------------------- identity

    /// <summary>
    /// The session, then the signed-in identity. The query string is NOT
    /// consulted, on any verb.
    ///
    /// The page took the hotel from ?hd=, which is typed by whoever sent the
    /// request: a clerk who put a super user's base64 hotel id and user id on
    /// the URL would pass every role and password check below against that
    /// borrowed account. The GET is held to the same rule as the writes, so
    /// the grid can never render on a credential the buttons would refuse.
    /// </summary>
    private string ResolveHotelId()
    {
        foreach (string key in new[]
                 {
                     "hotel", "Hotel", "hotel_id", "Hotel_Id", "HotelId", "HotelID",
                     "hotelId", "HOTEL_ID", "hotelid", "hid", "HID"
                 })
        {
            string? value = ReadSession(key);
            if (!string.IsNullOrWhiteSpace(value)) return value!.Trim();
        }

        Claim? claim = (User?.Claims ?? Enumerable.Empty<Claim>())
            .FirstOrDefault(c => LooksLikeHotelKey(c.Type));

        if (claim != null && !string.IsNullOrWhiteSpace(claim.Value))
        {
            return claim.Value.Trim();
        }

        return string.Empty;
    }

    /// <summary>The page's base64 "UD" - Hms_accounts.user_id. Same rule.</summary>
    private string ResolveUserId()
    {
        foreach (string key in new[] { "UserId", "user_id", "USER_ID", "userid", "UserID" })
        {
            string? value = ReadSession(key);
            if (!string.IsNullOrWhiteSpace(value)) return value!.Trim();
        }

        Claim? claim = (User?.Claims ?? Enumerable.Empty<Claim>())
            .FirstOrDefault(c => LooksLikeUserKey(c.Type));

        if (claim != null && !string.IsNullOrWhiteSpace(claim.Value))
        {
            return claim.Value.Trim();
        }

        return string.Empty;
    }

    /// <summary>
    /// The page's base64 "UN" - the name written into LogTB.username and
    /// SubscriptionLogTB.[user].
    ///
    /// The query string is NOT read here. This value is the only name an audit
    /// row carries, so a caller who could set it could sign someone else's name
    /// to a delete-everything row while passing every other check with their
    /// own credentials.
    /// </summary>
    private string ResolveUserName()
    {
        foreach (string key in new[] { "UserName", "username", "USERNAME", "UserId", "user_id" })
        {
            string? value = ReadSession(key);
            if (!string.IsNullOrWhiteSpace(value)) return value!.Trim();
        }

        return User?.Identity?.Name ?? string.Empty;
    }

    /// <summary>HttpContext.Current.User.Identity.Name, as the insert used.</summary>
    private string ResolveSystemUser() => User?.Identity?.Name ?? string.Empty;

    /// <summary>
    /// GetClientIPAddress returned the SERVER's own address, so every audit row
    /// recorded the same machine. The socket address is used instead;
    /// X-Forwarded-For is attacker-controlled unless the proxy is known, so it
    /// is only a fallback for a single hop.
    /// </summary>
    private string ResolveClientIp()
    {
        string? remote = HttpContext?.Connection?.RemoteIpAddress?.ToString();
        if (!string.IsNullOrWhiteSpace(remote)) return remote!;

        string forwarded = Request?.Headers["X-Forwarded-For"].ToString() ?? string.Empty;

        if (string.IsNullOrWhiteSpace(forwarded)) return string.Empty;

        string first = forwarded.Split(',')[0].Trim();

        return first.Length > 45 ? first.Substring(0, 45) : first;
    }

    private string? ReadSession(string key)
    {
        try
        {
            ISession? session = HttpContext?.Session;
            if (session == null) return null;

            // Keys are case-SENSITIVE here. GetString does NOT reject a value
            // written with SetInt32: it is Encoding.UTF8.GetString over the raw
            // bytes, so four big-endian bytes come back as four control
            // characters that pass IsNullOrWhiteSpace and would be used as the
            // hotel id. So the text is only accepted when it really is text,
            // and the integer form is read when it is not.
            string? text = session.GetString(key);
            if (!string.IsNullOrWhiteSpace(text) && IsSessionText(text!)) return text;

            int? number = session.GetInt32(key);
            return number?.ToString(CultureInfo.InvariantCulture);
        }
        catch
        {
            // session middleware is not on this request
            return null;
        }
    }

    private static bool LooksLikeHotelKey(string? key)
    {
        if (string.IsNullOrWhiteSpace(key)) return false;

        string k = key.Trim().ToLowerInvariant().Replace("-", "_");

        if (k.Contains("name")) return false;
        if (k.Contains("group")) return false;

        // NOT property_id: that is the Channex property id, a different column
        // of HotelsSignUpTB entirely, and this app does carry it in the session
        // for channel-manager work.
        return k == "hotel" || k == "hotel_id" || k == "hotelid" || k == "hid";
    }

    private static bool LooksLikeUserKey(string? key)
    {
        if (string.IsNullOrWhiteSpace(key)) return false;

        string k = key.Trim().ToLowerInvariant().Replace("-", "_");

        if (k.Contains("name")) return false;

        return k == "user_id" || k == "userid"
               || k.EndsWith("/nameidentifier", StringComparison.Ordinal);
    }

    /// <summary>
    /// Printable text, by control character rather than by ASCII range: an
    /// ASCII-only test would reject a perfectly good value carrying an accent
    /// or a currency symbol.
    /// </summary>
    private static bool IsSessionText(string value)
    {
        foreach (char c in value)
        {
            if (char.IsControl(c) && c != '\t') return false;
        }

        return true;
    }
}
