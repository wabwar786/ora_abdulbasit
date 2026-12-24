#nullable enable

namespace Orapmshms.Models;

/// <summary>One entry in the Country, City or Currency dropdown.</summary>
public sealed class HotelSignUpOption
{
    public string Value { get; set; } = string.Empty;
    public string Text { get; set; } = string.Empty;
}
