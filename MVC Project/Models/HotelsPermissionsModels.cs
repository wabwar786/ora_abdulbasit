#nullable enable

using System.Collections.Generic;

namespace Orapmshms.Models;

/// <summary>The Hotels Permissions page: Assign Module + Hotel Permissions on one screen.</summary>
public sealed class HotelsPermissionsViewModel
{
    /// <summary>Shown nowhere on screen; stamped on the page root (F12 -> Elements).</summary>
    public const string Build = "20261126a";

    /// <summary>Exactly what the Assign Module page always had: pages, properties.</summary>
    public PagesToHotelIndexModel Pages { get; set; } = new();

    /// <summary>Every page's actions.</summary>
    public List<HotelsPermissionsAction> Actions { get; set; } = new();

    /// <summary>E-mail to "hotelId|userId", for saving the actions.</summary>
    public List<HotelsPermissionsHotelKey> HotelKeys { get; set; } = new();

    /// <summary>Set when the actions could not be read; the pages still work.</summary>
    public string ActionsMessage { get; set; } = string.Empty;
}

public sealed class HotelsPermissionsAction
{
    public int MenuId { get; set; }
    public string PageName { get; set; } = string.Empty;
    public int ActionId { get; set; }
    public string ActionName { get; set; } = string.Empty;

    /// <summary>
    /// PageActionsTB.action_text - the caption Super Action Permissions shows. Used by
    /// User and Permissions (falls back to ActionName when empty). Hotel Permissions
    /// keeps showing ActionName, as before.
    /// </summary>
    public string ActionText { get; set; } = string.Empty;
}

public sealed class HotelsPermissionsHotelKey
{
    public string Email { get; set; } = string.Empty;
    public string HotelId { get; set; } = string.Empty;
    public string UserId { get; set; } = string.Empty;
}
