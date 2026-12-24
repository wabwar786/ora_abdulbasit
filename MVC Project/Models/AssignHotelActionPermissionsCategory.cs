#nullable enable

using System.Collections.Generic;
using System.Linq;

namespace Orapmshms.Models;

/// <summary>One category card - the pages of that category, grouped as the legacy page grouped them.</summary>
public sealed class AssignHotelActionPermissionsCategory
{
    public string Name { get; set; } = string.Empty;

    public List<AssignHotelActionPermissionsPage> Pages { get; set; } = new();

    public int PermissionCount => Pages.Sum(p => p.Actions.Count);

    public int OnCount => Pages.Sum(p => p.OnCount);

    /// <summary>A plain word for the icon chosen in the view. Never a brand name.</summary>
    public string Display => Name.Length == 0 ? "Other" : Name;

    /// <summary>
    /// The svg path markup for the small tinted icon on the card header, chosen from a
    /// fixed set by the category name. It is this module's own constant text, so the view
    /// may write it out as markup - nothing from the database is ever written unencoded.
    /// </summary>
    public string IconPath
    {
        get
        {
            var name = Name.ToLowerInvariant();

            if (name.Contains("account") || name.Contains("payment") ||
                name.Contains("invoice") || name.Contains("cash"))
                return "<rect x=\"2.5\" y=\"5\" width=\"19\" height=\"14\" rx=\"2.5\"/><path d=\"M2.5 10h19\"/><path d=\"M6.5 15h3\"/>";

            if (name.Contains("report"))
                return "<path d=\"M4 20V9M10 20V4M16 20v-7M22 20H2\"/>";

            if (name.Contains("setting") || name.Contains("config") || name.Contains("admin"))
                return "<circle cx=\"12\" cy=\"12\" r=\"3.2\"/><path d=\"M12 2.6v3M12 18.4v3M2.6 12h3M18.4 12h3M5.3 5.3l2.1 2.1M16.6 16.6l2.1 2.1M18.7 5.3l-2.1 2.1M7.4 16.6l-2.1 2.1\"/>";

            if (name.Contains("room") || name.Contains("house") || name.Contains("keeping"))
                return "<path d=\"M3 18v-6a2 2 0 0 1 2-2h14a2 2 0 0 1 2 2v6\"/><path d=\"M3 18h18\"/><path d=\"M7 10V7a1 1 0 0 1 1-1h3a1 1 0 0 1 1 1v3\"/>";

            if (name.Contains("reserv") || name.Contains("booking") || name.Contains("front"))
                return "<rect x=\"3\" y=\"4.5\" width=\"18\" height=\"16\" rx=\"2.5\"/><path d=\"M3 9.5h18M8 2.5v4M16 2.5v4\"/>";

            if (name.Contains("user") || name.Contains("staff") ||
                name.Contains("employee") || name.Contains("hr"))
                return "<circle cx=\"12\" cy=\"8\" r=\"3.5\"/><path d=\"M4.5 20a7.5 7.5 0 0 1 15 0\"/>";

            return "<rect x=\"3\" y=\"3\" width=\"7.5\" height=\"7.5\" rx=\"1.8\"/><rect x=\"13.5\" y=\"3\" width=\"7.5\" height=\"7.5\" rx=\"1.8\"/><rect x=\"3\" y=\"13.5\" width=\"7.5\" height=\"7.5\" rx=\"1.8\"/><rect x=\"13.5\" y=\"13.5\" width=\"7.5\" height=\"7.5\" rx=\"1.8\"/>";
        }
    }
}
