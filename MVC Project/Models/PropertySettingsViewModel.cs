#nullable enable

using System.Collections.Generic;

namespace Orapmshms.Models;

/// <summary>Everything the Property Settings page renders for one property.</summary>
public sealed class PropertySettingsViewModel
{
    /// <summary>Inline fallback, so a logo box is never a broken image.</summary>
    public const string PlaceholderImage =
        "data:image/svg+xml;charset=utf-8,%3Csvg xmlns='http://www.w3.org/2000/svg' viewBox='0 0 96 96'%3E"
        + "%3Crect width='96' height='96' fill='%23f8fafc'/%3E"
        + "%3Cg fill='none' stroke='%239aa5b4' stroke-width='3' stroke-linecap='round' stroke-linejoin='round'%3E"
        + "%3Crect x='22' y='26' width='52' height='44' rx='5'/%3E%3Ccircle cx='37' cy='41' r='5'/%3E"
        + "%3Cpath d='m74 60-15-15-22 25'/%3E%3C/g%3E%3C/svg%3E";

    /// <summary>False when no property row could be read; the page then shows the error state only.</summary>
    public bool HasProperty { get; set; }

    /// <summary>Message for the red strip at the top of the page.</summary>
    public string? ErrorMessage { get; set; }

    public string HotelId { get; set; } = string.Empty;

    // dropdowns
    public List<PropertySettingsOption> Hotels { get; set; } = new List<PropertySettingsOption>();
    public List<PropertySettingsOption> TimeZones { get; set; } = new List<PropertySettingsOption>();
    public List<PropertySettingsOption> Plans { get; set; } = new List<PropertySettingsOption>();

    // basic details
    public string Name { get; set; } = string.Empty;
    public string Username { get; set; } = string.Empty;
    public string Email { get; set; } = string.Empty;
    public string Phone { get; set; } = string.Empty;
    public string Website { get; set; } = string.Empty;
    public string Ntn { get; set; } = string.Empty;
    public string Strn { get; set; } = string.Empty;
    public string Address { get; set; } = string.Empty;

    // location
    public string Country { get; set; } = string.Empty;
    public string CountryShortCode { get; set; } = string.Empty;
    public string State { get; set; } = string.Empty;
    public string City { get; set; } = string.Empty;
    public string Postcode { get; set; } = string.Empty;
    public string TimeZoneId { get; set; } = string.Empty;
    public string CouncilType { get; set; } = string.Empty;

    // officer block (kept, hidden)
    public string OfficerName { get; set; } = string.Empty;
    public string Position { get; set; } = string.Empty;
    public string ContactEmail { get; set; } = string.Empty;

    // subscription and currency
    /// <summary>dd/MM/yyyy for display. Set by billing, never edited on this page.</summary>
    public string RegistrationDateText { get; set; } = string.Empty;
    public string ExpiryDateText { get; set; } = string.Empty;
    /// <summary>yyyy-MM-dd, used by the two calendars. Empty when the stored value is blank.</summary>
    public string RegistrationDateIso { get; set; } = string.Empty;
    public string ExpiryDateIso { get; set; } = string.Empty;
    public string SubscriptionType { get; set; } = string.Empty;
    public string PlanId { get; set; } = string.Empty;
    public string MonthlyCharges { get; set; } = string.Empty;
    public string Currency { get; set; } = string.Empty;
    public string CurrencySign { get; set; } = string.Empty;
    public string StripeFee { get; set; } = string.Empty;

    // branding
    /// <summary>Stored value, posted straight back when no new file is chosen.</summary>
    public string LogoPath { get; set; } = string.Empty;
    public string ImagePath { get; set; } = string.Empty;
    /// <summary>Application-rooted url ("~/...") for the img tags.</summary>
    public string LogoUrl { get; set; } = "~/Images/no-image.png";
    public string ImageUrl { get; set; } = "~/Images/no-image.png";

    // FBR
    public bool FbrEnabled { get; set; }
    public string FbrPosId { get; set; } = string.Empty;
    public string FbrApiUrl { get; set; } = string.Empty;
    public string FbrDefaultItemCode { get; set; } = string.Empty;
    public string FbrDefaultPctCode { get; set; } = string.Empty;

    // operational
    public string CheckInPolicy { get; set; } = string.Empty;
    public bool ActiveStatus { get; set; }
    public bool ChannexStaging { get; set; }
    public bool ChannexChat { get; set; }
    public bool IsTv { get; set; }
    public bool MonthWise { get; set; }
    public bool IsRestaurant { get; set; }
    public bool IsClosing { get; set; }
    public bool IsRoundTotal { get; set; }
    public bool ShowVatOnInvoice { get; set; }

    public PropertySettingsTaxModel Tax { get; set; } = new PropertySettingsTaxModel();
}
