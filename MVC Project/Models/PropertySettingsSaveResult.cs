#nullable enable

namespace Orapmshms.Models;

/// <summary>Outcome of a Property Settings save, returned to the page as JSON.</summary>
public sealed class PropertySettingsSaveResult
{
    public bool Ok { get; set; }
    public string Message { get; set; } = string.Empty;

    /// <summary>Element id of the field to highlight, when the failure belongs to one field.</summary>
    public string? Field { get; set; }

    /// <summary>Logo url to show after a successful save, when a new file was uploaded.</summary>
    public string? LogoUrl { get; set; }

    public static PropertySettingsSaveResult Fail(string message, string? field = null)
        => new PropertySettingsSaveResult { Ok = false, Message = message, Field = field };

    public static PropertySettingsSaveResult Success(string message, string? logoUrl = null)
        => new PropertySettingsSaveResult { Ok = true, Message = message, LogoUrl = logoUrl };
}
