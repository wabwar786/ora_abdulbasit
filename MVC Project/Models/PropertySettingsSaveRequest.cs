#nullable enable

namespace Orapmshms.Models;

/// <summary>The Property Settings form as it is posted back.</summary>
public sealed class PropertySettingsSaveRequest
{
    public string HotelId { get; set; } = string.Empty;

    // basic details
    public string? Name { get; set; }
    public string? Username { get; set; }
    /// <summary>Blank keeps the stored password; the current one is never sent to the browser.</summary>
    public string? Password { get; set; }
    public string? Email { get; set; }
    public string? Phone { get; set; }
    public string? Website { get; set; }
    public string? Ntn { get; set; }
    public string? Strn { get; set; }
    public string? Address { get; set; }

    // location
    public string? Country { get; set; }
    public string? CountryShortCode { get; set; }
    public string? State { get; set; }
    public string? City { get; set; }
    public string? Postcode { get; set; }
    public string? TimeZoneId { get; set; }
    public string? CouncilType { get; set; }

    // officer block (kept, hidden)
    public string? OfficerName { get; set; }
    public string? Position { get; set; }
    public string? ContactEmail { get; set; }

    // subscription and currency
    public string? PlanId { get; set; }
    public string? MonthlyCharges { get; set; }
    public string? Currency { get; set; }
    public string? CurrencySign { get; set; }
    public string? StripeFee { get; set; }

    // branding - the stored paths, posted back when no new file is chosen
    public string? LogoPath { get; set; }
    public string? ImagePath { get; set; }

    // FBR
    public bool FbrEnabled { get; set; }
    public string? FbrPosId { get; set; }
    public string? FbrApiUrl { get; set; }
    public string? FbrDefaultItemCode { get; set; }
    public string? FbrDefaultPctCode { get; set; }

    // operational
    public string? CheckInPolicy { get; set; }
    public bool ActiveStatus { get; set; }
    public bool ChannexStaging { get; set; }
    public bool ChannexChat { get; set; }
    public bool IsTv { get; set; }
    public bool MonthWise { get; set; }
    public bool IsRestaurant { get; set; }
    public bool IsClosing { get; set; }
    public bool IsRoundTotal { get; set; }
    public bool ShowVatOnInvoice { get; set; }

    // tax
    public bool GstOn { get; set; }
    public bool BedTaxOn { get; set; }
    public bool VatOn { get; set; }
    public bool BankTransferTaxOn { get; set; }
    public string? Gst { get; set; }
    public string? BedTax { get; set; }
    public string? Vat { get; set; }
    public string? BankTransferTax { get; set; }
    public bool IncludeInRate { get; set; }
}
