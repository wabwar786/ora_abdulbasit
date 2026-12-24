#nullable enable

namespace Orapmshms.Models;

/// <summary>
/// One row of the grid - exactly the columns the legacy Repeater showed, and nothing
/// more. The Email column the legacy page selected and then hid with display:none is
/// NOT here: it never appeared on screen, but it did travel to the browser and sit in
/// the page source. The password is obviously not here either.
/// </summary>
public sealed class UserListAccount
{
    /// <summary>Hms_accounts.hid, as text - the column is not an int everywhere.</summary>
    public string Hid { get; set; } = string.Empty;

    /// <summary>The hotel this account belongs to. Shown, never used as a key.</summary>
    public string HotelId { get; set; } = string.Empty;

    /// <summary>HotelsSignUpTB.name, falling back to Hms_accounts.hotelname.</summary>
    public string HotelName { get; set; } = string.Empty;

    public string FullName { get; set; } = string.Empty;

    public string Username { get; set; } = string.Empty;

    /// <summary>
    /// Hms_accounts.user_id - the key the permission tables use for this account. Read for the
    /// Permissions view only; never sent to the page.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string UserId { get; set; } = string.Empty;

    /// <summary>True when activestatus is ACTIVE. The legacy page compared the text.</summary>
    public bool Active { get; set; }

    /// <summary>
    /// When this account last shows up in ActionLogTB, formatted as "12/1/2026 9:27:41 AM".
    /// Filled only for a SuperUser caller; everyone else gets an empty string.
    /// </summary>
    public string LastActive { get; set; } = string.Empty;

    /// <summary>What that last ActionLogTB row was: "module - action".</summary>
    public string LastActivity { get; set; } = string.Empty;
}
