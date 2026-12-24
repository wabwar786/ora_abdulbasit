#nullable enable

using System.Collections.Generic;

namespace Orapmshms.Models;

/// <summary>What the Save button sends. Hotels are "hotelId|userId", as the legacy ListBox used.</summary>
public sealed class AssignHotelActionPermissionsSaveRequest
{
    /// <summary>
    /// Upper bounds, so a hand-made post cannot ask the server to build an unbounded
    /// write set. Generous next to any real hotel estate.
    /// </summary>
    public const int MaxHotels = 500;
    public const int MaxPermissions = 20000;


    public List<string> Hotels { get; set; } = new();

    public List<AssignHotelActionPermissionsSaveItem> Permissions { get; set; } = new();
}

/// <summary>One checkbox: a page (menu) and one of its actions, on or off.</summary>
public sealed class AssignHotelActionPermissionsSaveItem
{
    public int MenuId { get; set; }

    public int ActionId { get; set; }

    public bool Allowed { get; set; }
}
