#nullable enable

using System.Collections.Generic;
using System.Linq;

namespace Orapmshms.Models;

/// <summary>
/// What the browser gets back when the hotel selection changes: the category cards for the
/// pages those hotels have in common, plus the numbers for the bar under the multi-select.
/// </summary>
public sealed class AssignHotelActionPermissionsCardsModel
{
    public List<AssignHotelActionPermissionsCategory> Categories { get; set; } = new();

    /// <summary>How many hotels the counts were worked out for.</summary>
    public int HotelCount { get; set; }

    public int PageCount => Categories.Sum(c => c.Pages.Count);

    public int PermissionCount => Categories.Sum(c => c.PermissionCount);

    public int OnCount => Categories.Sum(c => c.OnCount);
}
