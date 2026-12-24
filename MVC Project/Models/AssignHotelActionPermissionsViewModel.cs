#nullable enable

using System.Collections.Generic;

namespace Orapmshms.Models;

/// <summary>
/// The page as it first loads: the header, the Hotels multi-select and the empty card.
/// Nothing else is rendered until a hotel is picked - the same flow as the live page.
/// </summary>
public sealed class AssignHotelActionPermissionsViewModel
{
    public List<AssignHotelActionPermissionsHotelOption> Hotels { get; set; } = new();

    /// <summary>Shown in the red strip when the hotel list could not be read.</summary>
    public string? ErrorMessage { get; set; }

    /// <summary>True when the signed-in account may work on hotels other than its own.</summary>
    public bool CanChooseAnyHotel { get; set; }

    /// <summary>The largest number of hotels one request may carry.</summary>
    public int MaxHotels { get; set; } = AssignHotelActionPermissionsSaveRequest.MaxHotels;
}
