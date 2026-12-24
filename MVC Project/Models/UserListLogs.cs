#nullable enable

using System.Collections.Generic;

namespace Orapmshms.Models;

/// <summary>One ActionLogTB row on the user's Logs page.</summary>
public sealed class UserListLogEntry
{
    public string LogId { get; set; } = string.Empty;

    /// <summary>date + time columns, shown as "12/1/2026 9:27:41 AM" when they could be read.</summary>
    public string When { get; set; } = string.Empty;

    public string Module { get; set; } = string.Empty;

    public string Action { get; set; } = string.Empty;

    public string Description { get; set; } = string.Empty;

    public string HotelId { get; set; } = string.Empty;

    /// <summary>The name of that hotel (HotelsSignUpTB.name); empty when unknown.</summary>
    public string HotelName { get; set; } = string.Empty;

    public string Pc { get; set; } = string.Empty;

    public string Ip { get; set; } = string.Empty;
}

public sealed class UserListLogsViewModel
{
    public string Username { get; set; } = string.Empty;

    public string FullName { get; set; } = string.Empty;

    public string HotelName { get; set; } = string.Empty;

    public List<UserListLogEntry> Entries { get; set; } = new();

    /// <summary>True when more rows exist than <see cref="UserListLimits.MaxLogRows"/>.</summary>
    public bool Truncated { get; set; }

    /// <summary>The hid in the link matches no account.</summary>
    public bool NotFound { get; set; }

    public string ErrorMessage { get; set; } = string.Empty;

    public string Build { get; set; } = UserListLimits.Build;
}
