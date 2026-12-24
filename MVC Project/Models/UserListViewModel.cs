#nullable enable

using System.Collections.Generic;

namespace Orapmshms.Models;

/// <summary>What the Index view renders.</summary>
public sealed class UserListViewModel
{
    /// <summary>All Hotels, Main Users, then every hotel - in that order.</summary>
    public List<UserListHotelOption> Hotels { get; set; } = new();

    /// <summary>The users of <see cref="SelectedHotelId"/>.</summary>
    public List<UserListAccount> Users { get; set; } = new();

    /// <summary>
    /// The hotel the page opens on. "-1" (Main Users) is what the legacy dropdown
    /// selected by default, because it added that entry first.
    /// </summary>
    public string SelectedHotelId { get; set; } = UserListLimits.MainUsersHotelId;

    /// <summary>Set when the page could not be read; the view then shows the error card.</summary>
    public string ErrorMessage { get; set; } = string.Empty;

    /// <summary>The minimum password length, so the view and the script agree with the server.</summary>
    public int MinPasswordLength { get; set; } = UserListLimits.MinPasswordLength;

    /// <summary>
    /// The Session column and the Logs page are for SuperUser accounts only. When this
    /// is false the column is not rendered and the last-active data is never sent.
    /// </summary>
    public bool ShowSessions { get; set; }

    public string Build { get; set; } = UserListLimits.Build;
}
