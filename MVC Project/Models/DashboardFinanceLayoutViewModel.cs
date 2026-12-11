namespace Orapmshms.Models;

// Request-scoped only. Never put user grants into the shared Dashboard cache.
public sealed class DashboardFinanceLayoutViewModel
{
    public string Mode { get; set; } = "hidden"; // legacy / receipts / revenue / hidden
    public bool CanViewPayments { get; set; }
    public bool CanViewRent { get; set; }
    public bool CanViewExtras { get; set; }
    public bool CanViewTax { get; set; }
    public bool CanViewExpenses { get; set; }
    public bool CanViewNet { get; set; }
    public decimal? Rent { get; set; }
    public decimal? Extras { get; set; }
    public decimal? GrossRevenue { get; set; }
    // Fresh, permission-scoped receipt total: keep the receipt card and net calculation in sync.
    public decimal? ReceiptTotal { get; set; }
    public bool ReceiptTaxEstimated { get; set; }
    public decimal? Vat { get; set; }
    public decimal? Net { get; set; }
    public string Notice { get; set; } = "";
    // The revenue total has its own layout grant. Rent and extras are independent display grants.
    public bool ShowPrimary => Mode == "revenue" || (Mode == "receipts" && (CanViewPayments || CanViewRent || CanViewExtras));
}
