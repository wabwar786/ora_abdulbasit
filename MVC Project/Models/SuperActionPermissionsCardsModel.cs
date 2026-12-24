#nullable enable

using System.Collections.Generic;
using System.Linq;

namespace Orapmshms.Models;

/// <summary>
/// What the browser gets back when the user selection changes: the category cards for the
/// pages those users have in common, plus the numbers for the bar under the selectors.
/// </summary>
public sealed class SuperActionPermissionsCardsModel
{
    public List<SuperActionPermissionsCategory> Categories { get; set; } = new();

    /// <summary>How many hotels the counts were worked out for.</summary>
    public int HotelCount { get; set; }

    /// <summary>How many users the counts were worked out for.</summary>
    public int UserCount { get; set; }

    public int PageCount => Categories.Sum(c => c.Pages.Count);

    public int PermissionCount => Categories.Sum(c => c.PermissionCount);

    public int OnCount => Categories.Sum(c => c.OnCount);
}
