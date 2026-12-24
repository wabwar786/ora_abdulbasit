#nullable enable

using System.Collections.Generic;

namespace Orapmshms.Models;

/// <summary>What the sign-up attempt produced.</summary>
public sealed class HotelSignUpResult
{
    public bool Success { get; set; }

    /// <summary>The new hotel_id, so the page can confirm what was created.</summary>
    public string HotelId { get; set; } = string.Empty;
    public string PropertyName { get; set; } = string.Empty;
    public string UserName { get; set; } = string.Empty;

    /// <summary>One message per field that failed, keyed by the page's field name.</summary>
    public Dictionary<string, string> FieldErrors { get; set; } = new();

    /// <summary>A message about the attempt as a whole.</summary>
    public string Message { get; set; } = string.Empty;

    /// <summary>
    /// Where to go next. Set only on the legacy super-user path, which
    /// returned to ActivateProperties or the role's own landing page.
    /// </summary>
    public string Redirect { get; set; } = string.Empty;

    public static HotelSignUpResult Failed(string message) =>
        new() { Success = false, Message = message };

    public static HotelSignUpResult Invalid(Dictionary<string, string> errors) =>
        new() { Success = false, FieldErrors = errors, Message = "Please check the highlighted fields." };
}
