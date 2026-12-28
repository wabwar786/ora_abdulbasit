#nullable enable

using System;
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
/// Program.cs adds PmsMasterActionFilter to every PMS controller. When the
/// session is empty that filter signs the operator out and returns a
/// RedirectResult to /LoginHMS. For an ordinary page that is right and the
/// browser simply follows it.
///
/// On this page it is not enough, because the user picker and the Save button
/// post with fetch rather than reloading. fetch FOLLOWS a 302, so the reply is
/// the sign-in page's HTML with status 200: response.ok is true, the JSON parse
/// then fails, and the operator is told the request never reached the server -
/// which is not what happened.
///
/// WHAT IT DOES
///
/// Exactly one thing: when the global filter refuses an AJAX request, the
/// redirect is turned into a 401 with a small JSON body, so the page can say
/// "your session has ended" and send the operator to the sign-in screen itself.
/// Nothing else about the request changes.
///
/// WHAT IT DELIBERATELY DOES NOT DO
///
/// It does NOT rebuild the session from the sign-in cookie's claims, although
/// an earlier module of this set did.
///
/// YourHotelsController.OpenHotel lets one account switch to another property.
/// It rewrites Session["hotel"], Session["UserId"], "Role", "HotelRole" and
/// "HotelName" - and it never re-issues the authentication cookie. So after a
/// property switch the cookie's hotel_id and NameIdentifier claims still hold
/// the property the operator signed in to, not the one they are working in.
///
/// Rebuilding the session from those claims would therefore silently move the
/// operator back to the first property whenever the session had lapsed - and
/// the session lapses routinely, because Program.cs uses
/// AddDistributedMemoryCache, so every app restart throws it away while the
/// sliding auth cookie survives on disk.
///
/// On THIS page that would be as bad as the hole it replaces: the page would
/// list the wrong property's users and write UserActionPermissionsTB rows under
/// the wrong hotel_id, with nothing on screen to show it. So an empty session
/// is left empty, the global filter signs the operator out as it always has,
/// and they sign in and pick the property again. One avoidable sign-out is a
/// far smaller price than one silent write to the wrong property.
///
/// WHY IT IS AN ATTRIBUTE AND WHY Order IS NEGATIVE
///
/// A controller-scoped filter normally runs AFTER a global one of the same
/// order, which would be too late - the redirect has already been decided. A
/// lower Order runs first whatever the scope, so Order is well below zero.
///
/// SELF-CONTAINED. It is applied by the attribute on
/// AssignUserActionPermissionsController and nowhere else. Program.cs is not
/// touched, PmsMasterActionFilter is not touched, and no other page changes
/// behaviour in any way.
/// </summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method, AllowMultiple = false)]
public sealed class AssignUserActionPermissionsSessionAttribute : Attribute, IAsyncActionFilter, IOrderedFilter
{
    /// <summary>
    /// Well below the global filter's default 0, so this runs first. Global
    /// filters otherwise win the tie against controller-scoped ones.
    /// </summary>
    public int Order => -10000;

    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        var http = context.HttpContext;

        // Whether the caller is a fetch from this page or a plain browser
        // navigation. Only the former needs JSON instead of HTML.
        var isAjax =
            string.Equals(http.Request.Headers["X-Requested-With"], "XMLHttpRequest", StringComparison.OrdinalIgnoreCase)
            || http.Request.Headers["RequestVerificationToken"].Count > 0;

        // This filter is the outermost one, so the global PmsMasterActionFilter
        // runs inside this await. If it short-circuits, the context that comes
        // back carries its RedirectResult - which is exactly what is inspected
        // below.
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
