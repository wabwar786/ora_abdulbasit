#nullable enable

using System.Collections.Generic;
using System.Linq;

namespace Orapmshms.Models;

/// <summary>One page (one menu) the selected users have in common, with its actions.</summary>
public sealed class SuperActionPermissionsPage
{
    public int MenuId { get; set; }

    public string Category { get; set; } = string.Empty;

    public string Menu { get; set; } = string.Empty;

    public List<SuperActionPermissionsAction> Actions { get; set; } = new();

    public int OnCount => Actions.Count(a => a.Allowed);
}
