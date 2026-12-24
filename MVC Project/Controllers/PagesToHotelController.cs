#nullable enable

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Orapmshms.Models;
using Orapmshms.Services;

namespace Orapmshms.Controllers;

/// <summary>
/// PagesToHotel - the Web Forms page as one view plus three small JSON
/// endpoints. The page posted the whole form back for every click, and the
/// ticked state travelled in view state; the catalogue is rendered into the
/// page here and each action sends only what it needs.
/// </summary>
[Authorize]
[Route("PagesToHotel")]
public sealed class PagesToHotelController : Controller
{
    private readonly IPagesToHotelService? _injected;
    private readonly IConfiguration _configuration;
    private readonly ILogger<PagesToHotelController>? _logger;
    private readonly ILogger<PagesToHotelService>? _serviceLogger;

    /// <summary>
    /// IPagesToHotelService is optional so that this module needs no line in
    /// Program.cs: when the master registers it the container supplies it, and
    /// when it does not the controller builds its own.
    /// </summary>
    public PagesToHotelController(
        IConfiguration configuration,
        IPagesToHotelService? service = null,
        ILogger<PagesToHotelController>? logger = null,
        ILogger<PagesToHotelService>? serviceLogger = null)
    {
        _configuration = configuration ?? throw new ArgumentNullException(nameof(configuration));
        _injected = service;
        _logger = logger;
        _serviceLogger = serviceLogger;
    }

    private IPagesToHotelService? _own;

    /// <summary>Built at most once per request.</summary>
    private IPagesToHotelService Service =>
        _injected ?? (_own ??= new PagesToHotelService(_configuration, _serviceLogger));

    // ------------------------------------------------------------------ view

    /// <summary>
    /// Pages to Hotel now lives on the Property Settings page
    /// (/PropertySettings, tab "Hotel Permissions"). The old address and every
    /// link to it still work. Redirect, never RedirectPermanent - a 301 is cached for ever.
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
    /// for the Hotels Permissions page, which also mints the anti-forgery token
    /// (see StashAntiforgeryToken) before anything is rendered.
    /// </summary>
    [NonAction]
    public async Task<PagesToHotelIndexModel> BuildPageModelAsync(CancellationToken cancellationToken)
    {
        PagesToHotelIndexModel model = new();

        try
        {
            /* The role is NOT resolved here, and the view shows no warning
               about it.

               The Web Forms page never warned either: it rendered everything
               for everybody and raised its alert at the moment of the click,
               from inside the allocate handler. Judging at page load put a red
               strip across a working page for anyone the check did not
               recognise - which is worse than useless when the check is the
               thing that is wrong.

               The gate is where it has to be, on both writes, and the refusal
               is the page's own sentence. This also saves a role lookup on
               every GET. */

            /* Both lists go to anyone signed in who can reach this route,
               exactly as the Web Forms page did - it bound the catalogue and
               both hotel dropdowns on Page_Load for everybody and refused only
               the WRITE.

               An earlier version of this module withheld them unless the role
               check passed. That is stricter than the page was, and it turns a
               role the check does not recognise into a screen with nothing on
               it, which explains nothing to the person looking at it. Reaching
               this route is already governed by the application's own menu
               permissions; the gate that matters is on the writes, and that
               one is on BOTH of them - which is more than the page had. */
            model.Pages = await Service.GetPagesAsync(cancellationToken).ConfigureAwait(false);
            model.Hotels = await Service.GetHotelsAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            // The page put ex.Message in a javascript alert. The view shows a
            // banner and the detail goes to the log.
            _logger?.LogError(ex, "PagesToHotel could not load its catalogue.");

            model.LoadFailed = true;
            model.LoadMessage = "This page could not be loaded. Please try again.";
        }

        return model;
    }

    /// <summary>
    /// THE ANTI-FORGERY TOKEN IS MINTED HERE, NOT IN THE VIEW.
    ///
    /// Html.AntiForgeryToken() mints the token WHILE THE VIEW IS RENDERING, and
    /// minting it writes the anti-forgery COOKIE - a response header. By the
    /// time a view renders, the response may already have started (the layout
    /// is large, and the server flushes), and setting a header then throws
    /// "Headers are read-only, response has already started". The exception
    /// arrives mid-stream, so there is no error page to show: the browser gets
    /// 200 OK with a truncated body - net::ERR_CONTENT_LENGTH_MISMATCH - and
    /// the page is blank.
    ///
    /// Doing it in the action writes the cookie before a single byte of the
    /// response has gone out, which cannot fail that way.
    /// </summary>
    [NonAction]
    public void StashAntiforgeryToken()
    {
        try
        {
            if (HttpContext?.RequestServices?.GetService(typeof(IAntiforgery)) is IAntiforgery antiforgery)
            {
                ViewData["PagesToHotelAntiforgeryToken"] =
                    antiforgery.GetAndStoreTokens(HttpContext).RequestToken;
            }
        }
        catch
        {
            // The view falls back to Html.AntiForgeryToken() when this is empty.
        }
    }

    // --------------------------------------------------------------- preview

    /// <summary>CheckedPages - what one property already has.</summary>
    [HttpGet("Allocated")]
    public async Task<IActionResult> Allocated(string? email, CancellationToken cancellationToken)
    {
        try
        {
            /* NO ROLE CHECK HERE either - CheckedPages had none. It ran on
               the dropdown's postback for anyone who had the page open, and
               this is the same read. An earlier cut gated it; that was MY
               addition and it also broke Preview for anyone the role check
               did not recognise. */

            List<PagesToHotelAllocated>? rows =
                await Service.GetAllocatedAsync(email ?? string.Empty, cancellationToken)
                    .ConfigureAwait(false);

            // null means no such property - the page's own words
            if (rows == null)
            {
                return Json(new { ok = false, message = "Hotel Does Not Exist!" });
            }

            return Json(new { ok = true, rows });
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "PagesToHotel could not read what a property has.");

            return Json(new { ok = false, message = "That property could not be read. Please try again." });
        }
    }

    // ---------------------------------------------------------------- writes

    /// <summary>btn_AllocateMultiClick and btn_AllocateAllClick.</summary>
    [HttpPost("Allocate")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Allocate(
        [FromBody] PagesToHotelAllocateRequest request, CancellationToken cancellationToken)
    {
        if (request == null) return Json(PagesToHotelResult.Failure("Nothing to allocate."));

        try
        {
            PagesToHotelCaller caller =
                await CallerAsync(cancellationToken).ConfigureAwait(false);

            PagesToHotelResult result =
                await Service.AllocateAsync(request, caller, cancellationToken).ConfigureAwait(false);

            return Json(result);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "PagesToHotel allocate failed.");

            return Json(PagesToHotelResult.Failure("Allocate failed. Please try again."));
        }
    }

    /// <summary>DeleteCheckedPagesData - the preview property only.</summary>
    [HttpPost("Remove")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Remove(
        [FromBody] PagesToHotelRemoveRequest request, CancellationToken cancellationToken)
    {
        if (request == null) return Json(PagesToHotelResult.Failure("Nothing to remove."));

        try
        {
            PagesToHotelCaller caller =
                await CallerAsync(cancellationToken).ConfigureAwait(false);

            PagesToHotelResult result =
                await Service.RemoveAsync(request, caller, cancellationToken).ConfigureAwait(false);

            return Json(result);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "PagesToHotel remove failed.");

            return Json(PagesToHotelResult.Failure("Delete failed. Please try again."));
        }
    }

    // -------------------------------------------------------------- identity

    /// <summary>
    /// Who is asking.
    ///
    /// The page read ?rl=, ?UD=, ?UN= and ?hd= - base64 values typed by
    /// whoever sent the request. ?rl= was the SUPER USER CHECK: editing one
    /// character of a link let anyone allocate pages to every property in the
    /// installation, and ?UD= went straight into PagesToHotelsTB.user_id, so
    /// the audit trail named whoever the link said.
    ///
    /// Nothing here reads the query string. Session first, signed-in claims
    /// second, and the role is confirmed against the database.
    /// </summary>
    private async Task<PagesToHotelCaller> CallerAsync(CancellationToken cancellationToken)
    {
        string userId = ReadSession("user_id", "UserId", "userid", "userId")
                        ?? ReadClaim(ClaimTypes.NameIdentifier, "user_id", "sub");

        string userName = ReadSession("username", "UserName", "user_name")
                          ?? ReadClaim(ClaimTypes.Name, "username", "preferred_username");

        if (userName.Length == 0) userName = User?.Identity?.Name ?? string.Empty;

        return new PagesToHotelCaller
        {
            UserId = userId,
            UserName = userName,
            Ip = ClientIp(),
            IsSuperUser = await ResolveSuperUserAsync(cancellationToken).ConfigureAwait(false),
        };
    }

    /// <summary>
    /// The session's own role first - this application stores it there under
    /// "Role" - and the database second.
    /// </summary>
    private async Task<bool> ResolveSuperUserAsync(CancellationToken cancellationToken)
    {
        /* Every place the role might be, tried in turn.
         *
         * The important thing here is that an UNRECOGNISED value does not end
         * the search. The first version returned as soon as it found any
         * session role key, so a value this app stores in some other shape -
         * base64, a numeric id, "Super User" with a space - became a flat
         * "not a super user" and the database was never asked. */
        foreach (string key in new[] { "Role", "role", "ROLE", "UserRole", "user_role", "Roles" })
        {
            if (IsSuper(ReadSession(key))) return true;
        }

        if (IsSuper(User?.FindFirst(ClaimTypes.Role)?.Value)) return true;
        if (IsSuper(ReadClaim(ClaimTypes.Role, "role", "roles"))) return true;

        // the framework's own answer, if the app issues role claims properly
        if (User?.IsInRole("SuperUser") == true) return true;

        string userId = ReadSession("user_id", "UserId", "userid", "userId")
                        ?? ReadClaim(ClaimTypes.NameIdentifier, "user_id", "sub");

        return await Service.IsSuperUserAsync(userId, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Is this value the SuperUser role?
    ///
    /// Plain text first. Then base64, because the legacy page passed the role
    /// around base64-encoded (?rl=) and some of what writes the session is the
    /// same code - a session holding "U3VwZXJVc2Vy" is the same role, written
    /// the way that page wrote it.
    ///
    /// Spaces and case are ignored, and a comma or semicolon separated list is
    /// read item by item, because a "Roles" key usually holds one.
    /// </summary>
    private static bool IsSuper(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return false;

        string text = value!.Trim();

        if (Matches(text)) return true;

        foreach (string part in text.Split(',', ';'))
        {
            if (Matches(part.Trim())) return true;
        }

        // base64, if it decodes to printable text at all
        try
        {
            if (text.Length >= 4 && text.Length % 4 == 0)
            {
                string decoded = System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(text));

                if (Matches(decoded.Trim())) return true;
            }
        }
        catch
        {
            // not base64 - that is the common case, not an error
        }

        return false;
    }

    /// <summary>"SuperUser", "Super User", "super_user", "SUPERUSER".</summary>
    private static bool Matches(string value)
    {
        string squashed = value.Replace(" ", string.Empty)
                               .Replace("_", string.Empty)
                               .Replace("-", string.Empty);

        return string.Equals(squashed, "SuperUser", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Development only. Prints what the session and the claims actually hold,
    /// so the role can be matched to this installation instead of guessed.
    /// It is NOT reachable outside Development - see the environment check.
    /// </summary>
    [HttpGet("Diagnose")]
    public async Task<IActionResult> Diagnose(
        [FromServices] IWebHostEnvironment environment, CancellationToken cancellationToken)
    {
        if (environment == null || !environment.IsDevelopment()) return NotFound();

        List<object> session = new();

        try
        {
            ISession? s = HttpContext?.Session;

            if (s != null)
            {
                foreach (string key in s.Keys)
                {
                    string? raw;

                    try { raw = ReadOne(s, key); }
                    catch { raw = "<unreadable>"; }

                    session.Add(new { key, value = raw });
                }
            }
        }
        catch (Exception ex)
        {
            session.Add(new { key = "<session unavailable>", value = ex.Message });
        }

        List<object> claims = new();

        if (User?.Claims != null)
        {
            foreach (Claim claim in User.Claims)
            {
                claims.Add(new { type = claim.Type, value = claim.Value });
            }
        }

        return Json(new
        {
            isSuperUser = await ResolveSuperUserAsync(cancellationToken).ConfigureAwait(false),
            signedIn = User?.Identity?.IsAuthenticated == true,
            name = User?.Identity?.Name,
            session,
            claims,
        });
    }

    private string? ReadSession(params string[] keys)
    {
        ISession? session = HttpContext?.Session;

        if (session == null) return null;

        foreach (string key in keys)
        {
            string? value;

            // A session that is not configured throws rather than returning
            // null, and this module must not be the reason the page 500s.
            // `continue`, not `return`: one bad key must not abandon the rest.
            try { value = ReadOne(session, key); }
            catch { continue; }

            if (!string.IsNullOrWhiteSpace(value)) return value.Trim();
        }

        return null;
    }

    /// <summary>
    /// One session value, however it was written.
    ///
    /// ISession.GetString only decodes what SetString wrote. A value this app
    /// writes with SetInt32 is four big-endian bytes - read as UTF-8 that is
    /// mojibake, not a number, and it would have gone into user_id exactly
    /// like that. So the four-byte shape is decoded as an int and everything
    /// else as text.
    /// </summary>
    private static string? ReadOne(ISession session, string key)
    {
        if (!session.TryGetValue(key, out byte[]? raw) || raw == null || raw.Length == 0)
        {
            return null;
        }

        // GetInt32 returns null for anything that is not a four-byte int, so
        // it decides this rather than a guess about the first byte - an id of
        // 16,777,216 or more has a non-zero first byte and would have been
        // read as mojibake and written into user_id exactly like that.
        int? number = session.GetInt32(key);

        if (number.HasValue) return number.Value.ToString(CultureInfo.InvariantCulture);

        return System.Text.Encoding.UTF8.GetString(raw);
    }

    private string ReadClaim(params string[] types)
    {
        ClaimsPrincipal? user = User;

        if (user == null) return string.Empty;

        foreach (string type in types)
        {
            string? value = user.FindFirst(type)?.Value;

            if (!string.IsNullOrWhiteSpace(value)) return value.Trim();
        }

        return string.Empty;
    }

    /// <summary>
    /// The real client address.
    ///
    /// The page read HTTP_X_FORWARDED_FOR first, which the caller sets, so
    /// every audit row could be stamped with an address of the visitor's
    /// choosing. RemoteIpAddress is used instead - behind a proxy that is the
    /// proxy, which is at least true, and ForwardedHeaders is the master's job
    /// to configure, not this module's.
    ///
    /// Anything longer than the column is recorded EMPTY rather than cut: a
    /// truncated "2001:0db8:85a3" looks like an address and identifies nobody.
    /// </summary>
    private string ClientIp()
    {
        try
        {
            IPAddress? address = HttpContext?.Connection?.RemoteIpAddress;

            if (address == null) return string.Empty;

            if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();

            string text = address.ToString();

            return text.Length <= 15 ? text : string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }
}
