#nullable enable

using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace Orapmshms.Models;

/// <summary>
/// One entry of the Users multi-select.
///
/// The legacy ListBox value was "userId|empId". In LoadUsers both halves came from the
/// SAME column - CAST(user_id AS VARCHAR(50)) twice - so in practice they are equal, but
/// the two are kept apart here because the INSERT writes user_id and emp_id separately and
/// a later schema change could make them differ.
/// </summary>
public sealed class AssignUserActionPermissionsUserOption
{
    public string UserId { get; set; } = string.Empty;

    public string EmpId { get; set; } = string.Empty;

    /// <summary>What the operator reads - Hms_accounts.username.</summary>
    public string Text { get; set; } = string.Empty;

    /// <summary>"userId|empId" - exactly the legacy ListItem value.</summary>
    public string Value => UserId + "|" + EmpId;
}

/// <summary>One active row of PageActionsTB that this property is itself allowed, drawn as one checkbox.</summary>
public sealed class AssignUserActionPermissionsAction
{
    public int ActionId { get; set; }

    public int MenuId { get; set; }

    /// <summary>
    /// action_text when it has anything in it, otherwise action_name - the legacy
    /// fallback, kept exactly.
    /// </summary>
    public string ActionText { get; set; } = string.Empty;

    /// <summary>
    /// Ticked only when EVERY selected user already has it - the legacy rule
    /// (allowedCount == selectedUsers.Count), so a half-granted action starts unticked.
    /// </summary>
    public bool Allowed { get; set; }

    /// <summary>
    /// "perm_&lt;menuId&gt;_&lt;actionId&gt;" - the legacy BuildPermissionInputName, kept so the
    /// markup, and anything that reads it, is unchanged.
    /// </summary>
    public string InputName =>
        "perm_" + MenuId.ToString(CultureInfo.InvariantCulture) + "_" +
        ActionId.ToString(CultureInfo.InvariantCulture);
}

/// <summary>One page (one menu) every selected user has, with the actions this property allows.</summary>
public sealed class AssignUserActionPermissionsPage
{
    public int MenuId { get; set; }

    public string Category { get; set; } = string.Empty;

    public string Menu { get; set; } = string.Empty;

    public List<AssignUserActionPermissionsAction> Actions { get; set; } = new();

    /// <summary>"Front Desk | Reservation List" - the legacy page-title literal.</summary>
    /// <summary>
    /// The legacy wrote Category + " | " + Menu unconditionally, which for a blank
    /// category produced a title starting with " | ". "No Category" is used instead,
    /// so the title reads the same way as the card header above it.
    /// </summary>
    public string Title => (Category.Length == 0 ? "No Category" : Category) + " | " + Menu;

    public int OnCount => Actions.Count(a => a.Allowed);

    /// <summary>
    /// Everything the search box looks through for this page - the category, the page
    /// name and every permission name, lower-cased once here rather than in the browser
    /// on every keystroke. Built in the model so the view needs no System.Linq.
    /// </summary>
    public string Haystack
    {
        get
        {
            var text = new System.Text.StringBuilder();
            text.Append(Category).Append(' ').Append(Menu);
            foreach (var action in Actions) text.Append(' ').Append(action.ActionText);
            return text.ToString().ToLowerInvariant();
        }
    }
}

/// <summary>One category card - the pages of that category, grouped as the legacy page grouped them.</summary>
public sealed class AssignUserActionPermissionsCategory
{
    public string Name { get; set; } = string.Empty;

    public List<AssignUserActionPermissionsPage> Pages { get; set; } = new();

    public int PermissionCount => Pages.Sum(p => p.Actions.Count);

    public int OnCount => Pages.Sum(p => p.OnCount);

    /// <summary>The legacy "No Category" label for a blank category.</summary>
    public string Display => Name.Length == 0 ? "No Category" : Name;
}

/// <summary>
/// What the browser gets back when the user selection changes: the category cards for the
/// pages those users have in common, plus the numbers for the bar and the view chips.
/// </summary>
public sealed class AssignUserActionPermissionsCardsModel
{
    public List<AssignUserActionPermissionsCategory> Categories { get; set; } = new();

    /// <summary>How many users the counts were worked out for.</summary>
    public int UserCount { get; set; }

    public int PageCount => Categories.Sum(c => c.Pages.Count);

    public int PermissionCount => Categories.Sum(c => c.PermissionCount);

    public int OnCount => Categories.Sum(c => c.OnCount);
}

/// <summary>The model the Index view renders.</summary>
public sealed class AssignUserActionPermissionsViewModel
{
    public List<AssignUserActionPermissionsUserOption> Users { get; set; } = new();

    public string ErrorMessage { get; set; } = string.Empty;

    public int MaxUsers => AssignUserActionPermissionsSaveRequest.MaxUsers;
}

/// <summary>What the Save button sends. Users are "userId|empId", as the legacy ListBox used.</summary>
public sealed class AssignUserActionPermissionsSaveRequest
{
    /// <summary>
    /// Upper bounds, so a hand-made post cannot ask the server to build an unbounded
    /// write set. Generous next to any real property's staff list.
    /// </summary>
    public const int MaxUsers = 500;
    public const int MaxPermissions = 20000;

    private List<string> _users = new();
    private List<AssignUserActionPermissionsSaveItem> _permissions = new();

    /// <summary>
    /// The setters refuse null on purpose. System.Text.Json ASSIGNS null when the
    /// JSON names a key explicitly as null ({"users":null}) - the initialiser above
    /// only survives when the key is absent - and every caller dereferences .Count
    /// straight away. Under #nullable enable there is no warning to catch it either,
    /// because the property is declared non-nullable.
    /// </summary>
    public List<string> Users
    {
        get => _users;
        set => _users = value ?? new List<string>();
    }

    public List<AssignUserActionPermissionsSaveItem> Permissions
    {
        get => _permissions;
        set => _permissions = value ?? new List<AssignUserActionPermissionsSaveItem>();
    }
}

/// <summary>One checkbox: a page (menu) and one of its actions, on or off.</summary>
public sealed class AssignUserActionPermissionsSaveItem
{
    public int MenuId { get; set; }

    public int ActionId { get; set; }

    public bool Allowed { get; set; }
}

/// <summary>
/// The outcome of a save. The controller turns this into lowercase-keyed JSON itself, so
/// the reply does not depend on the host's JSON naming policy.
/// </summary>
public sealed class AssignUserActionPermissionsSaveResult
{
    public bool Ok { get; set; }

    public string Message { get; set; } = string.Empty;

    public int Users { get; set; }

    public int Permissions { get; set; }

    public static AssignUserActionPermissionsSaveResult Fail(string message) =>
        new AssignUserActionPermissionsSaveResult { Ok = false, Message = message };

    public static AssignUserActionPermissionsSaveResult Success(int users, int permissions) =>
        new AssignUserActionPermissionsSaveResult
        {
            Ok = true,
            Users = users,
            Permissions = permissions,
            Message = "User permissions saved successfully"
        };
}

/// <summary>
/// Who is asking, taken from the signed-in session only.
///
/// The legacy page read user_id, username and hotel_id from the query string (?UD=, ?UN=,
/// ?hd=, Base64) and wrote them back into Session. Nothing here comes from the request.
/// </summary>
public sealed class AssignUserActionPermissionsScope
{
    public string HotelId { get; set; } = string.Empty;

    public string UserId { get; set; } = string.Empty;

    public string UserName { get; set; } = string.Empty;

    public string Role { get; set; } = string.Empty;

    public string[] AdminRoles { get; set; } = System.Array.Empty<string>();

    /// <summary>The socket's remote address - never an X-Forwarded-For header the caller writes.</summary>
    public string IpAddress { get; set; } = string.Empty;

    public string MachineName { get; set; } = string.Empty;

    /// <summary>
    /// True when no AdminRoles list is configured (the legacy page had no role gate at all,
    /// so the default keeps today's behaviour), or when the caller's role is in it.
    /// </summary>
    public bool IsAllowed =>
        AdminRoles.Length == 0 ||
        AdminRoles.Any(r => string.Equals(r, Role, System.StringComparison.OrdinalIgnoreCase));
}
