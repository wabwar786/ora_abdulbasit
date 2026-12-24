#nullable enable

using System.Collections.Generic;

namespace Orapmshms.Models;

/// <summary>
/// The page as it first loads: the header, the Hotels multi-select and the first empty
/// card. Users and permissions arrive later, as the selection is made.
/// </summary>
public sealed class SuperActionPermissionsViewModel
{
    public List<SuperActionPermissionsHotelOption> Hotels { get; set; } = new();

    /// <summary>Shown in the red strip when the hotel list could not be read.</summary>
    public string? ErrorMessage { get; set; }

    /// <summary>True when the signed-in account may work on hotels other than its own.</summary>
    public bool CanChooseAnyHotel { get; set; }

    public int MaxHotels { get; set; } = SuperActionPermissionsSaveRequest.MaxHotels;

    public int MaxUsers { get; set; } = SuperActionPermissionsSaveRequest.MaxUsers;
}
