#nullable enable

namespace Orapmshms.Models;

/// <summary>One entry of a Property Settings dropdown (hotel, time zone or plan).</summary>
public sealed class PropertySettingsOption
{
    public string Value { get; set; } = string.Empty;
    public string Text { get; set; } = string.Empty;
}
