#nullable enable

using System.Collections.Generic;

namespace Orapmshms.Models;

/// <summary>What Index.cshtml binds to on the first render.</summary>
public sealed class HotelSignUpViewModel
{
    public List<HotelSignUpOption> Countries { get; set; } = new();
    public List<HotelSignUpOption> Cities { get; set; } = new();
    public List<HotelSignUpOption> Currencies { get; set; } = new();

    /// <summary>
    /// The legacy page pre-filled these from base64 query-string values when a
    /// super-user sent a prospect over from the trial list.
    /// </summary>
    public HotelSignUpForm Form { get; set; } = new();

    /// <summary>Shown in place of the form when the page itself cannot load.</summary>
    public string ErrorMessage { get; set; } = string.Empty;
}
