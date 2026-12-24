#nullable enable

using System.Collections.Generic;
using System.Linq;

namespace Orapmshms.Models;

/// <summary>
/// One page (one menu) the selected hotels have in common, with its actions.
/// </summary>
public sealed class AssignHotelActionPermissionsPage
{
    public int MenuId { get; set; }

    public string Category { get; set; } = string.Empty;

    public string Menu { get; set; } = string.Empty;

    public List<AssignHotelActionPermissionsAction> Actions { get; set; } = new();

    /// <summary>"Accounts | Manage Payments" - the title on the page block.</summary>
    public string Title =>
        Category.Length == 0 ? Menu : Category + " | " + Menu;

    public int OnCount => Actions.Count(a => a.Allowed);
}
