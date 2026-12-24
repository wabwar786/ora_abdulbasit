#nullable enable

using System;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace Orapmshms.Filters;

/// <summary>
/// Runs before the global PmsMasterActionFilter, on THIS CONTROLLER ONLY.
///
/// WHY IT EXISTS
///
/// Program.cs adds PmsMasterActionFilter to every PMS controller. That filter
/// reads Session["UserId"], Session["UserName"] and Session["hotel"], and if any
/// of the three is empty it clears the session, signs the user out and returns a
/// RedirectResult to /LoginHMS.
///
/// The session lives in memory - Program.cs uses AddDistributedMemoryCache - so
/// every app restart throws every session away, which during development is
/// every rebuild. The sign-in cookie does NOT die with it: it is encrypted with
/// Data Protection keys written to disk, so it survives and keeps working. The
/// same gap opens whenever the session idle timeout expires before the sliding
/// auth cookie does.
///
/// Two things then go wrong, and both have been reported on this project:
///
///   1. An operator who is signed in is bounced to the sign-in screen for no
///      reason they can see.
///
///   2. Worse on this page, because every save posts with fetch rather than
///      reloading: a 302 to /LoginHMS is FOLLOWED by fetch, so the reply is the
///      sign-in page's HTML with status 200. response.ok is true, the JSON parse
///      then fails, and the operator is told the request did not reach the
///      server - which is not what happened. On a page that saves an IP and a
///      port, being told the wrong thing about whether a save landed is the
///      worst possible failure.
///
/// WHAT IT DOES
///
/// Before the global filter looks at the session, this rebuilds it from the six
/// claims LoginHMSController wrote at sign-in. Nothing is taken from the
/// request: a claim can only come from a cookie this server itself signed and
/// encrypted. The global filter then runs exactly as before and still checks the
/// account against the database, so the database is still the authority on who
/// may be here. All this removes is the pointless sign-out when the only thing
/// missing was an in-memory session.
///
/// And if the global filter does refuse for a real reason, an AJAX request gets
/// a 401 with a JSON body instead of a page of HTML, so the page can say what
/// happened and send the operator to the sign-in screen.
///
/// WHY IT IS AN ATTRIBUTE AND WHY Order IS NEGATIVE
///
/// A controller-scoped filter normally runs AFTER a global one of the same
/// order, which would be too late - the redirect has already been decided. A
/// lower Order runs first whatever the scope, so Order is well below zero.
///
/// SELF-CONTAINED. It is applied by the attribute on
/// FiscalIntegrationSettingsController and nowhere else. Program.cs is not
/// touched, PmsMasterActionFilter is not touched, and no other page changes
/// behaviour in any way.
/// </summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method, AllowMultiple = false)]
public sealed class FiscalIntegrationSettingsSessionAttribute : Attribute, IAsyncActionFilter, IOrderedFilter
{
    /// <summary>
    /// Well below the global filter's default 0, so this runs first. Global
    /// filters otherwise win the tie against controller-scoped ones.
    /// </summary>
    public int Order => -10000;

    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        var http = context.HttpContext;

        Restore(http);

        // Whether the caller is a fetch from this page or a plain browser
        // navigation. Only the former needs JSON instead of HTML.
        var isAjax =
            string.Equals(http.Request.Headers["X-Requested-With"], "XMLHttpRequest", StringComparison.OrdinalIgnoreCase)
            || http.Request.Headers["RequestVerificationToken"].Count > 0;

        // This filter is the outermost one, so the global PmsMasterActionFilter
        // runs inside this await. If it short-circuits, the context that comes
        // back carries its RedirectResult and Canceled is true - which is
        // exactly what is inspected below.
        var executed = await next().ConfigureAwait(false);

        if (!isAjax || executed == null) return;

        if (executed.Result is RedirectResult redirect)
        {
            executed.Result = Refuse(http, redirect.Url);
        }
        else if (executed.Result is RedirectToActionResult toAction
                 && string.Equals(toAction.ControllerName, "LoginHMS", StringComparison.OrdinalIgnoreCase))
        {
            executed.Result = Refuse(http, "/LoginHMS");
        }
    }

    /// <summary>
    /// Rebuilds the session from the sign-in cookie's claims, and only when
    /// every one of the three values the global filter insists on can be
    /// filled. A half-filled session would be refused anyway.
    /// </summary>
    private static void Restore(HttpContext http)
    {
        var session = http.Session;

        var userId = (session.GetString("UserId") ?? string.Empty).Trim();
        var userName = (session.GetString("UserName") ?? string.Empty).Trim();
        var hotel = (session.GetString("hotel") ?? string.Empty).Trim();

        if (userId.Length > 0 && userName.Length > 0 && hotel.Length > 0) return;

        var user = http.User;
        if (user?.Identity?.IsAuthenticated != true) return;

        var claimUserId = (user.FindFirst(ClaimTypes.NameIdentifier)?.Value ?? string.Empty).Trim();
        var claimUserName = (user.FindFirst(ClaimTypes.Name)?.Value ?? string.Empty).Trim();
        var claimHotel = (user.FindFirst("hotel_id")?.Value ?? string.Empty).Trim();

        if (claimUserId.Length == 0 || claimUserName.Length == 0 || claimHotel.Length == 0) return;

        session.SetString("UserId", claimUserId);
        session.SetString("UserName", claimUserName);
        session.SetString("hotel", claimHotel);
        session.SetString("Role", user.FindFirst(ClaimTypes.Role)?.Value ?? string.Empty);
        session.SetString("HotelRole", user.FindFirst("hotel_role")?.Value ?? string.Empty);
        session.SetString("HotelName", user.FindFirst("hotel_name")?.Value ?? string.Empty);
    }

    private static IActionResult Refuse(HttpContext http, string redirectTo)
    {
        http.Response.Headers["X-Session-Expired"] = "1";

        return new JsonResult(new
        {
            sessionExpired = true,
            message = "Your session has ended. Please sign in again.",
            redirect = string.IsNullOrWhiteSpace(redirectTo) ? "/LoginHMS" : redirectTo
        })
        {
            StatusCode = StatusCodes.Status401Unauthorized
        };
    }
}
