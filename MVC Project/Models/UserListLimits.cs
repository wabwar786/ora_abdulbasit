#nullable enable

namespace Orapmshms.Models;

/// <summary>Bounds and fixed values shared by the controller, the service and the view.</summary>
public static class UserListLimits
{
    /// <summary>The legacy dropdown's own first entry: accounts that belong to no hotel.</summary>
    public const string MainUsersHotelId = "-1";

    /// <summary>
    /// "All hotels". The legacy grid query already treated '0' this way, but the
    /// dropdown never had an entry for it - which is why the legacy Search button,
    /// which did ddlHotels.SelectedValue = "0", threw every time it was pressed.
    /// </summary>
    public const string AllHotelsId = "0";

    /// <summary>
    /// The shortest password this page will set. The legacy page accepted anything
    /// that was not blank, including a single character.
    /// </summary>
    public const int MinPasswordLength = 6;

    /// <summary>The longest password this page will accept, so one post cannot be huge.</summary>
    public const int MaxPasswordLength = 64;

    /// <summary>A hid longer than this did not come from this page.</summary>
    public const int MaxHidLength = 50;

    /// <summary>A hotel id longer than this did not come from this page.</summary>
    public const int MaxHotelIdLength = 50;

    public const int MaxUsernameLength = 256;

    /// <summary>Most LogTB rows the Logs page reads for one user, newest first.</summary>
    public const int MaxLogRows = 2000;

    /// <summary>The only Session["Role"] that sees the Session column and the Logs page.</summary>
    public const string SessionsRole = "SuperUser";

    public const string Build = "20261202f";
}
