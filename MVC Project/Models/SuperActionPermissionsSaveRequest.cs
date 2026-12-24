#nullable enable

using System.Collections.Generic;

namespace Orapmshms.Models;

/// <summary>
/// What the Save button sends. Hotels are "hotelId|userId" and users are
/// "userId|empId|hotelId", exactly the shapes the legacy ListBoxes used.
/// </summary>
public sealed class SuperActionPermissionsSaveRequest
{
    /// <summary>
    /// Upper bounds, so a hand-made post cannot ask the server to build an unbounded
    /// write set. Generous next to any real hotel estate.
    /// </summary>
    /// <summary>
    /// The card read sends 2 parameters per user and 2 per hotel in ONE statement - it
    /// cannot be chunked, because the "common pages" rule counts across the whole
    /// selection. These caps keep that statement at 2 x 400 + 2 x 500 + 2 = 1802
    /// parameters, inside SQL Server's limit of 2100. A request above a cap is refused
    /// with a clear message rather than quietly trimmed.
    /// </summary>
    public const int MaxHotels = 500;
    public const int MaxUsers = 400;
    public const int MaxPermissions = 20000;

    public List<string> Hotels { get; set; } = new();

    public List<string> Users { get; set; } = new();

    public List<SuperActionPermissionsSaveItem> Permissions { get; set; } = new();
}

/// <summary>One checkbox: a page (menu) and one of its actions, on or off.</summary>
public sealed class SuperActionPermissionsSaveItem
{
    public int MenuId { get; set; }

    public int ActionId { get; set; }

    public bool Allowed { get; set; }
}
