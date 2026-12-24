#nullable enable

using System.Globalization;

namespace Orapmshms.Models;

/// <summary>One active row of PageActionsTB, drawn as one checkbox.</summary>
public sealed class SuperActionPermissionsAction
{
    public int ActionId { get; set; }

    public int MenuId { get; set; }

    public string ActionName { get; set; } = string.Empty;

    /// <summary>What the label shows - action_text, or action_name when it is blank.</summary>
    public string ActionText { get; set; } = string.Empty;

    /// <summary>
    /// Ticked only when every selected user already allows this action - the legacy rule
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
