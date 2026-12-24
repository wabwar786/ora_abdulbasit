#nullable enable

namespace Orapmshms.Models;

/// <summary>
/// One entry of the Hotels multi-select. The legacy ListBox used the same value shape,
/// "hotelId|userId", because a hotel row in UserActionPermissionsTB is keyed by both.
/// </summary>
public sealed class AssignHotelActionPermissionsHotelOption
{
    public string HotelId { get; set; } = string.Empty;

    public string UserId { get; set; } = string.Empty;

    /// <summary>What the user reads - the hotel name, or the account name when it is blank.</summary>
    public string Text { get; set; } = string.Empty;

    /// <summary>"hotelId|userId" - exactly the legacy ListItem value.</summary>
    public string Value => HotelId + "|" + UserId;
}
