namespace Orapmshms.Models;

/// <summary>
/// User Management as one workspace (route /hmssignup): the hotel's users on the left, the selected
/// user's Details and Pages &amp; Permissions on the right. It joins what used to be three pages -
/// User Management (hmssignup), Pages Allocate To Users (PagesToUsers) and Assign User Action
/// Permissions (AssignUserActionPermissions). The build number is printed on the page and is on the
/// page root as data-build, so F12 shows in two seconds whether the new files are live.
/// </summary>
public static class StaffWorkspaceInfo
{
    public const string Build = "20261228s3";
    public const string Version = "1.2";
    public const string BuildDate = "28 Dec 2026";
}

/// <summary>What the /hmssignup view renders. Everything comes from the signed-in session's hotel.</summary>
public sealed class StaffWorkspacePageViewModel
{
    public List<HmssignupUserRow> Users { get; set; } = new();
    public List<string> Roles { get; set; } = new();
    public List<HmssignupHomePageOption> HomePages { get; set; } = new();

    /// <summary>role -> the page_name stored in RolePagesTB for it (restaurant pages are stored as "Respos/page").</summary>
    public Dictionary<string, string> RoleHomes { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Hms_accounts.user_id of the signed-in user: marks "you" and switches off Delete / Make inactive on that row.</summary>
    public string CurrentUserId { get; set; } = string.Empty;

    public string HotelName { get; set; } = string.Empty;

    /// <summary>15 in the legacy Base64 mode, 128 once Security:UpgradeLegacyPasswords is on.</summary>
    public int PasswordMaxLength { get; set; } = 15;

    public bool CanEdit { get; set; }
    public bool LoadFailed { get; set; }

    /// <summary>"details" or "access" - the tab the page opens on (old Pages / Permissions links land on "access").</summary>
    public string Tab { get; set; } = "details";

    /// <summary>Username to open first (from ?user=), or empty for the first user in the list.</summary>
    public string FocusUser { get; set; } = string.Empty;
}

/// <summary>Make a staff user active or inactive (JSON body). The user is identified by its id (hid).</summary>
public sealed class StaffWorkspaceStatusRequest
{
    public string? Id { get; set; }
    public bool Active { get; set; }
}

/// <summary>Edit user: full name and e-mail / phone (JSON body). The username is never changed.</summary>
public sealed class StaffWorkspaceDetailsRequest
{
    public string? Id { get; set; }
    public string? FullName { get; set; }
    public string? Email { get; set; }
}

/// <summary>
/// One user's permissions over ALL of the hotel's pages (not only the pages the user has today), so a
/// page that is switched on in the workspace can show its ticks before anything is saved.
/// Pages = the hotel's pages that have a menu entry, each with only the actions the property is itself
/// allowed; Action.Allowed = this user already has it.
/// </summary>
public sealed class StaffWorkspaceAccess
{
    /// <summary>False when the user id is not an account of this hotel.</summary>
    public bool UserFound { get; set; }

    public List<AssignUserActionPermissionsPage> Pages { get; set; } = new();
}
