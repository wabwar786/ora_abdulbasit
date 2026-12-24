#nullable enable

namespace Orapmshms.Models;

/// <summary>
/// One entry of the Users multi-select, for the hotels now selected. The legacy ListBox
/// used the same value shape, "userId|empId|hotelId".
/// </summary>
public sealed class SuperActionPermissionsUserOption
{
    public string UserId { get; set; } = string.Empty;

    public string EmpId { get; set; } = string.Empty;

    public string HotelId { get; set; } = string.Empty;

    /// <summary>"Hotel Name | Full Name", or "[Main] Full Name" for a main user.</summary>
    public string Text { get; set; } = string.Empty;

    /// <summary>"userId|empId|hotelId" - exactly the legacy ListItem value.</summary>
    public string Value => UserId + "|" + EmpId + "|" + HotelId;
}
