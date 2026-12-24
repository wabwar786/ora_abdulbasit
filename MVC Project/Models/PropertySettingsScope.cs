#nullable enable

using System;

namespace Orapmshms.Models;

/// <summary>
/// What the signed-in account is allowed to touch on this page. A property-level
/// account ("hotel") only ever sees and writes its own hotel; anything else keeps the
/// legacy behaviour of choosing a property from the list.
/// </summary>
public sealed class PropertySettingsScope
{
    public string SessionHotelId { get; set; } = string.Empty;
    public string Role { get; set; } = string.Empty;

    public bool CanChooseAnyProperty
        => !string.Equals(Role.Trim(), "hotel", StringComparison.OrdinalIgnoreCase);
}
