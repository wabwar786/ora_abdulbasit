#nullable enable

namespace Orapmshms.Models;

/// <summary>
/// One entry of the Hotels multi-select. The legacy ListBox used the same value shape,
/// "hotelId|userId". The first entry is always the Main Users row, value "-1|-1", which
/// is how the legacy page reached the accounts that belong to no single hotel.
/// </summary>
public sealed class SuperActionPermissionsHotelOption
{
    /// <summary>The id the Main Users row uses, exactly as the legacy page wrote it.</summary>
    public const string MainUsersId = "-1";

    public string HotelId { get; set; } = string.Empty;

    public string UserId { get; set; } = string.Empty;

    /// <summary>What the user reads - the hotel name, or the account name when it is blank.</summary>
    public string Text { get; set; } = string.Empty;

    /// <summary>"hotelId|userId" - exactly the legacy ListItem value.</summary>
    public string Value => HotelId + "|" + UserId;

    /// <summary>True for the Main Users row, which the view styles differently.</summary>
    public bool IsMainUsers => HotelId == MainUsersId;
}
