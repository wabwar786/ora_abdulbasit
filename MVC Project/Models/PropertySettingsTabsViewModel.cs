#nullable enable

using System;

namespace Orapmshms.Models;

/// <summary>
/// The Property Control page (route /PropertySettings), laid out as a Hotel
/// Workspace: the property is picked once in the list on the left, and its
/// View Details, Property Settings, Hotel Permissions, Subscription and Fiscal
/// Integration open as tabs on the right. Each part still gets the model its
/// own page always had.
/// </summary>
public sealed class PropertySettingsTabsViewModel
{
    /// <summary>Stamped on the page root (F12 -> Elements) and on every asset link.</summary>
    public const string Build = "20261224b";

    /// <summary>Shown at the foot of the page, with <see cref="BuildDate"/>.</summary>
    public const string Version = "1.3";

    /// <summary>Shown at the foot of the page.</summary>
    public const string BuildDate = "24 Dec 2026";

    /// <summary>The name the Property Control tab had; old links still use it.</summary>
    public const string TabActivate = "activate";

    public const string TabDetails = "details";
    public const string TabSettings = "settings";
    public const string TabPermissions = "permissions";
    public const string TabSubscription = "subscription";
    public const string TabFiscal = "fiscal";

    public ActivatePropertiesViewModel Activate { get; set; } = new();

    public PropertySettingsViewModel Settings { get; set; } = new();

    public HotelsPermissionsViewModel Permissions { get; set; } = new();

    /// <summary>details, settings, permissions, subscription or fiscal - never anything else.</summary>
    public string ActiveTab { get; set; } = TabDetails;

    /// <summary>
    /// A known tab opens that tab. The names the older pages used still work:
    /// "activate" opens View Details, and "pages" and "actions" open Hotel
    /// Permissions. With no tab, a hotelId in the address means the Property
    /// Settings hotel picker (or its Reload button) was used, so that tab
    /// opens; otherwise View Details.
    /// </summary>
    public static string NormalizeTab(string? tab, string? hotelId)
    {
        if (string.Equals(tab, TabActivate, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(tab, TabDetails, StringComparison.OrdinalIgnoreCase)) { return TabDetails; }
        if (string.Equals(tab, TabSettings, StringComparison.OrdinalIgnoreCase)) { return TabSettings; }
        if (string.Equals(tab, TabPermissions, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(tab, "pages", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(tab, "actions", StringComparison.OrdinalIgnoreCase)) { return TabPermissions; }
        if (string.Equals(tab, TabSubscription, StringComparison.OrdinalIgnoreCase)) { return TabSubscription; }
        if (string.Equals(tab, TabFiscal, StringComparison.OrdinalIgnoreCase)) { return TabFiscal; }

        return string.IsNullOrWhiteSpace(hotelId) ? TabDetails : TabSettings;
    }
}
