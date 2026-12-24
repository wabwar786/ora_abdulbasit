#nullable enable

namespace Orapmshms.Models;

/// <summary>
/// The taxes row for one property. A rate is "on" when the stored value is not blank,
/// exactly as the legacy Property Settings page decided it.
/// </summary>
public sealed class PropertySettingsTaxModel
{
    public string Gst { get; set; } = string.Empty;
    public string Vat { get; set; } = string.Empty;
    public string BedTax { get; set; } = string.Empty;
    public string BankTransferTax { get; set; } = string.Empty;
    public bool IncludeInRate { get; set; }

    public bool GstOn => !string.IsNullOrWhiteSpace(Gst);
    public bool VatOn => !string.IsNullOrWhiteSpace(Vat);
    public bool BedTaxOn => !string.IsNullOrWhiteSpace(BedTax);
    public bool BankTransferTaxOn => !string.IsNullOrWhiteSpace(BankTransferTax);
}
