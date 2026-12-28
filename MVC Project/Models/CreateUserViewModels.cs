#nullable enable

using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace Orapmshms.Models;

/// <summary>
/// CreateUser - the switches the senior may want to change, in one place.
/// Every one is explained in HANDOVER.txt and none needs a code change elsewhere.
///
/// They are static readonly, not const: a const bool is folded by the compiler, and the
/// code after "if (!Switch) { return ...; }" then becomes unreachable - CS0162, which is
/// a build error under TreatWarningsAsErrors.
/// </summary>
public static class CreateUserOptions
{
    /// <summary>
    /// HANDOVER point 1 - READ IT BEFORE CHANGING THIS.
    ///
    /// The legacy page stored passwords as Convert.ToBase64String(UTF8(password)). That
    /// is encoding, not hashing: anyone who can read Hms_accounts can decode every
    /// password in one line.
    ///
    /// Ships FALSE, which keeps the legacy format, because the Login page is NOT part of
    /// this module and it compares the stored value against the same base64. Turning
    /// hashing on here without changing Login would lock every newly created user out.
    ///
    /// The hasher is shipped and ready (Services/CreateUserPasswordHasher.cs). To switch
    /// over: set this to true AND make Login call
    ///     CreateUserPasswordHasher.Verify(typed, storedValue)
    /// which accepts BOTH formats, so existing accounts keep working while new and
    /// changed ones get PBKDF2.
    /// </summary>
    public static readonly bool UsePasswordHashing = false;

    /// <summary>
    /// HANDOVER point 2. The legacy InsertLog wrote the plaintext password into LogTB on
    /// create and the base64 on update. Ships false - the audit row names the user, the
    /// email and the role, never the secret. There is no good reason to turn this on.
    /// </summary>
    public static readonly bool LogPasswordsInAudit = false;

    /// <summary>
    /// HANDOVER point 3. The legacy DELETE and the Allow-Hotel-Pages toggle matched on
    /// hid alone - no hotel_id, no role check - so any hid in the system could be deleted
    /// or toggled by posting a CommandArgument. Both statements are now scoped to the
    /// same population the list shows.
    /// </summary>
    public static readonly bool ScopeWritesToHotel = true;

    /// <summary>
    /// HANDOVER point 4. The legacy page mixed a hard-coded "-1" (the list, the duplicate
    /// check, the insert, the edit) with the decoded ?hd= (the expiry lookup, the role
    /// duplicate check). One value now, matching what actually governed the data.
    /// </summary>
    public const string AccountsHotelId = "-1";

    /// <summary>Roles this page never lists or touches, exactly as the legacy list query did.</summary>
    public const string HiddenRole = "hotel";

    /// <summary>
    /// HANDOVER point 5. SHIPS ON, unlike the gate on the sibling modules.
    ///
    /// This page creates logins and resets passwords. With the gate off, "signed in" is
    /// the only thing standing between any account and
    ///     POST /createuser/save {"hid":"&lt;an admin's hid&gt;","password":"...","role":"SuperUser"}
    /// which is weaker than the page it replaces - the legacy UpdateNewPassword at least
    /// demanded a ?rl= value first.
    ///
    /// If the page comes up read-only, it prints the role the server actually read for
    /// you. Put that word in ManageRoles - one line, no rebuild of anything else.
    /// </summary>
    public static readonly bool EnforceManageRole = true;

    /// <summary>
    /// Roles allowed to create / edit / delete users when EnforceManageRole is true.
    /// Comparison is case-insensitive.
    ///
    /// "hotel" is here because that is the role the server actually read for the account
    /// that tested this page. NOTE it is also CreateUserOptions.HiddenRole - the two mean
    /// different things and do not conflict: HiddenRole is a role this page never ASSIGNS
    /// to a user and never shows in the dropdown; ManageRoles is who may USE the page.
    ///
    /// Trim this list once you know which role word your administrators carry. Anyone
    /// whose role is in it can create a login and reset any password.
    /// </summary>
    public static readonly string[] ManageRoles = { "SuperUser", "hotel" };

    /// <summary>The legacy ValidationExpression on revPassword, enforced on the SERVER this time.</summary>
    public const string PasswordPattern = @"^(?=.*[a-zA-Z])(?=.*\d)(?=.*[@$!%*?&_])[A-Za-z\d@$!%*?&_]{8,}$";

    public const int MaxFullNameLength = 40;
    public const int MaxUserNameLength = 40;
    public const int MaxEmailLength = 50;
    /// <summary>What the input's maxlength says, matching the legacy MaxLength="15".</summary>
    public const int MaxPasswordLength = 15;

    /// <summary>
    /// What the SERVER refuses. Deliberately far above the input hint: a long password is
    /// never a reason to reject a save, and the legacy 15 was a client-only attribute.
    /// </summary>
    public const int MaxPasswordAccepted = 128;
    public const int MaxRoleLength = 40;

    /// <summary>Longest value written into the audit ipAddress column.</summary>
    public const int MaxIpLength = 45;

    /// <summary>Size for every parameter that sits in a WHERE, a JOIN or an IN list.</summary>
    public const int KeySize = 450;
}

/// <summary>Three states, so "not checked yet" can never be mistaken for "allowed".</summary>
public enum CreateUserPermission
{
    Unknown = 0,
    Denied = 1,
    Allowed = 2
}

/// <summary>One Hms_accounts row as the grid shows it. The password never leaves the server.</summary>
public sealed class CreateUserRow
{
    [JsonPropertyName("hid")] public string Hid { get; set; } = string.Empty;
    [JsonPropertyName("full")] public string FullName { get; set; } = string.Empty;
    [JsonPropertyName("user")] public string UserName { get; set; } = string.Empty;
    [JsonPropertyName("mail")] public string Email { get; set; } = string.Empty;
    [JsonPropertyName("role")] public string Role { get; set; } = string.Empty;
    [JsonPropertyName("allow")] public bool AllowHotelPages { get; set; }

    /// <summary>Hms_accounts.user_id - what Hotels to User and User Access key a user by.</summary>
    [JsonPropertyName("uid")] public string UserId { get; set; } = string.Empty;

    /// <summary>The hotel ids this user holds in UserHotelAccess.</summary>
    /// <summary>Null when they could not be read - the form then leaves them alone.</summary>
    [JsonPropertyName("hotels")] public List<string>? Hotels { get; set; }
}

/// <summary>A RoleTB row, plus the page that role opens on.</summary>
public sealed class CreateUserRole
{
    [JsonPropertyName("role")] public string Role { get; set; } = string.Empty;
    [JsonPropertyName("home")] public string HomePage { get; set; } = string.Empty;
}

/// <summary>One AddMenuTB row for the Home Page dropdowns.</summary>
public sealed class CreateUserPage
{
    [JsonPropertyName("page")] public string PageName { get; set; } = string.Empty;
    [JsonPropertyName("menu")] public string Menu { get; set; } = string.Empty;
}

/// <summary>Who is making the change - filled on the server, never from the query string.</summary>
public sealed class CreateUserAudit
{
    public string UserId { get; set; } = string.Empty;
    public string UserName { get; set; } = string.Empty;
    public string HotelId { get; set; } = "0";
    public string SystemName { get; set; } = string.Empty;
    public string Ip { get; set; } = string.Empty;
}

/// <summary>What a write did. Field names the page's script reads verbatim.</summary>
public sealed class CreateUserResult
{
    [JsonPropertyName("ok")] public bool Ok { get; set; }
    [JsonPropertyName("message")] public string Message { get; set; } = string.Empty;

    /// <summary>Which form field the message belongs to, so the page can mark it red.</summary>
    [JsonPropertyName("field")] public string Field { get; set; } = string.Empty;

    /// <summary>The whole grid after the write, so the page never guesses what the database holds.</summary>
    [JsonPropertyName("rows")] public List<CreateUserRow>? Rows { get; set; }

    /// <summary>The role list after an add or an edit.</summary>
    [JsonPropertyName("roles")] public List<CreateUserRole>? Roles { get; set; }

    /// <summary>The user was saved, but something after it was not (its hotels).</summary>
    [JsonPropertyName("warning")] public string Warning { get; set; } = string.Empty;

    /// <summary>What a NEW user was given automatically (Change Property), as a line for the page.</summary>
    [JsonPropertyName("auto")] public string Auto { get; set; } = string.Empty;

    /// <summary>False when <see cref="Auto"/> reports something that was not done.</summary>
    [JsonPropertyName("autoOk")] public bool AutoOk { get; set; }
}

/// <summary>Body of POST /createuser/save.</summary>
public sealed class CreateUserSaveRequest
{
    /// <summary>Empty for a new user; an existing hid for an update.</summary>
    public string? Hid { get; set; }
    public string? FullName { get; set; }
    public string? UserName { get; set; }
    public string? Email { get; set; }
    public string? Role { get; set; }
    public string? Password { get; set; }
    public string? ConfirmPassword { get; set; }
    public bool AllowHotelPages { get; set; }

    /// <summary>
    /// The user's hotels (was Hotels to User). Null leaves the hotels as they are;
    /// a list replaces the user's whole hotel list, exactly like Allocate did.
    /// </summary>
    public List<string>? Hotels { get; set; }
}

/// <summary>Body of POST /createuser/delete and /createuser/toggle.</summary>
/// <summary>The Details tab's hotel list for one user: every hotel that stays ticked.</summary>
public sealed class CreateUserHotelsRequest
{
    public string? Hid { get; set; }
    public List<string>? Hotels { get; set; }
}

public sealed class CreateUserRowRequest
{
    public string? Hid { get; set; }
}

/// <summary>Body of POST /createuser/addrole and /createuser/editrole.</summary>
public sealed class CreateUserRoleRequest
{
    public string? Role { get; set; }
    public string? HomePage { get; set; }
}

/// <summary>Everything Index.cshtml renders.</summary>
public sealed class CreateUserPageViewModel
{
    public List<CreateUserRow> Rows { get; set; } = new();
    public List<CreateUserRole> Roles { get; set; } = new();
    public List<CreateUserPage> Pages { get; set; } = new();

    public CreateUserPermission Permission { get; set; } = CreateUserPermission.Unknown;
    public string RoleRead { get; set; } = string.Empty;

    /// <summary>Set when the page cannot be used at all - a failed load, or header tokens refused.</summary>
    public string ConfigError { get; set; } = string.Empty;

    /// <summary>A non-fatal note shown in an amber strip above the grid.</summary>
    public string Notice { get; set; } = string.Empty;

    public string AntiforgeryHeaderName { get; set; } = string.Empty;
    public string AntiforgeryFieldName { get; set; } = string.Empty;
    public string AntiforgeryToken { get; set; } = string.Empty;

    public bool CanEdit => Permission == CreateUserPermission.Allowed && ConfigError.Length == 0;

    // ---- Create User & Access ----

    /// <summary>Every hotel a user can be given (was the Hotels to User list).</summary>
    public List<HotelsToUserHotel> Hotels { get; set; } = new();

    /// <summary>Set when the hotels could not be read; the form then saves without them.</summary>
    public string HotelsMessage { get; set; } = string.Empty;

    /// <summary>The User Access tab (was Pages to General User + Super Action Permissions).</summary>
    public CreateUserAccessViewModel Access { get; set; } = new();

    /// <summary>The All Users tab - built by UserListController, exactly as /UserList was.</summary>
    public UserListViewModel AllUsers { get; set; } = new();

    /// <summary>users | access</summary>
    public string Tab { get; set; } = CreateUserTabs.Users;

    /// <summary>A general user to open the User Access tab on (?userId=).</summary>
    public string FocusUserId { get; set; } = string.Empty;
}

/// <summary>Create User &amp; Access: the two tabs and the build stamp.</summary>
/// <summary>What a new user is given automatically, by the names the database holds.</summary>
public static class CreateUserAutoAccess
{
    /// <summary>Change Property: AddMenuTB.page_name of /Property.</summary>
    public const string PageName = "YourHotels";

    /// <summary>The action YourHotelsService asks for before a hotel is opened.</summary>
    public const string ActionName = "OpenHotelDashboard";
}

public static class CreateUserTabs
{
    public const string Build = "20261228u4";

    /// <summary>Shown on the page with the build date.</summary>
    public const string Version = "2.3";
    public const string BuildDate = "28 Dec 2026";
    public const string Users = "users";
    public const string Access = "access";

    /// <summary>The third tab: All Users (was the User List page).</summary>
    public const string All = "all";

    public static string Normalize(string? tab)
    {
        var t = (tab ?? string.Empty).Trim();
        if (string.Equals(t, Access, StringComparison.OrdinalIgnoreCase)) return Access;
        if (string.Equals(t, All, StringComparison.OrdinalIgnoreCase)) return All;
        return Users;
    }
}

/// <summary>The User Access tab: pages, general users and each page's actions.</summary>
public sealed class CreateUserAccessViewModel
{
    public List<PagesToGeneralUserPageRow> Pages { get; set; } = new();
    public List<PagesToGeneralUserAccount> Users { get; set; } = new();
    public List<HotelsPermissionsAction> Actions { get; set; } = new();

    /// <summary>Pages to General User refused this caller, or could not load.</summary>
    public string Message { get; set; } = string.Empty;

    /// <summary>The actions could not be read; pages still work.</summary>
    public string ActionsMessage { get; set; } = string.Empty;

    public bool CanAllocate { get; set; }
}
