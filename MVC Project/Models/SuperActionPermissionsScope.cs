#nullable enable

using System;

namespace Orapmshms.Models;

/// <summary>
/// Who is asking, taken from the session only.
///
/// The legacy page read Request.QueryString["UD"], ["UN"] and ["hd"] (Base64) and wrote
/// them straight into Session, so anyone could become any user of any hotel by editing
/// the address bar. Nothing in this module looks at the query string for identity.
/// </summary>
public sealed class SuperActionPermissionsScope
{
    /// <summary>Session["hotel"] - the hotel the signed-in account belongs to.</summary>
    public string SessionHotelId { get; set; } = string.Empty;

    /// <summary>Session["UserId"].</summary>
    public string UserId { get; set; } = string.Empty;

    /// <summary>Session["UserName"].</summary>
    public string UserName { get; set; } = string.Empty;

    /// <summary>Session["Role"].</summary>
    public string Role { get; set; } = string.Empty;

    /// <summary>HttpContext.Connection.RemoteIpAddress, never X-Forwarded-For.</summary>
    public string IpAddress { get; set; } = string.Empty;

    /// <summary>The name written to the systemName audit column.</summary>
    public string MachineName { get; set; } = string.Empty;

    /// <summary>
    /// The roles that may work on hotels other than their own, when the setting
    /// SuperActionPermissions:AdminRoles is present in appsettings.json. Empty means the
    /// setting was not supplied, and then the fallback rule below applies.
    /// </summary>
    public string[] AdminRoles { get; set; } = Array.Empty<string>();

    /// <summary>
    /// Who may pick a hotel other than their own, and who may touch the Main Users.
    ///
    /// With SuperActionPermissions:AdminRoles configured, only those roles may - that is
    /// the tight rule, and it is the one to use.
    ///
    /// Without it, a property-level account ("hotel") is held to its own hotel and every
    /// other role sees the whole list. That is still narrower than the legacy page, which
    /// had no check of any kind, but it does treat an unknown role as privileged - so set
    /// the roles in appsettings.json. HANDOVER.txt step 3 is that one line.
    /// </summary>
    public bool CanChooseAnyHotel
    {
        get
        {
            var role = Role.Trim();

            if (AdminRoles.Length > 0)
                return Array.Exists(AdminRoles,
                    r => string.Equals(r.Trim(), role, StringComparison.OrdinalIgnoreCase));

            return !string.Equals(role, "hotel", StringComparison.OrdinalIgnoreCase);
        }
    }
}
