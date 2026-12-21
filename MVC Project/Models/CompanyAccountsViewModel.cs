using System.ComponentModel.DataAnnotations;

namespace Orapmshms.Models;

public sealed class CompanyAccountInput
{
    public long? Id { get; set; }

    [Required, StringLength(250)]
    [Display(Name = "Company name")]
    public string Company { get; set; } = "";
    [StringLength(250)]
    [Display(Name = "Contact person")]
    public string? ContactPerson { get; set; }
    [StringLength(250), EmailAddress]
    public string? Email { get; set; }
    [StringLength(100)]
    [Display(Name = "Phone number")]
    public string? PhoneNo { get; set; }
    [StringLength(500)]
    [Display(Name = "Billing address")]
    public string? Address { get; set; }
    [StringLength(150)]
    public string? Country { get; set; }
    [StringLength(100)]
    [Display(Name = "Company registration no.")]
    public string? RegistrationNo { get; set; }
    [StringLength(100)]
    [Display(Name = "VAT / Tax number")]
    public string? VatNo { get; set; }
    [DataType(DataType.Date)]
    public DateTime? ContractStartDate { get; set; }
    [DataType(DataType.Date)]
    public DateTime? ContractEndDate { get; set; }
    public bool? TaxIncludedInRate { get; set; }
    public bool IsActive { get; set; } = true;
    public bool AllowCredit { get; set; }
    public bool CreateLogin { get; set; }
    [StringLength(160)]
    public string? FullName { get; set; }
    [StringLength(80)]
    public string? Username { get; set; }
    [StringLength(250), EmailAddress]
    public string? LoginEmail { get; set; }
    [StringLength(100)]
    [DataType(DataType.Password)]
    public string? Password { get; set; }
    [StringLength(100)]
    [DataType(DataType.Password)]
    public string? ConfirmPassword { get; set; }
}

public sealed record CompanyAccountRow(long Id, string Company, string ContactPerson, string Email,
    string PhoneNo, string Address, string Country, string RegistrationNo, string VatNo,
    bool IsActive, bool AllowCredit, string AccountUserId, string FullName, string Username, string LoginEmail, DateTime? ContractStartDate = null, DateTime? ContractEndDate = null, bool? TaxIncludedInRate = null)
{
    public bool HasLogin => AccountUserId.Length != 0;
    public CompanyAccountInput ToInput() => new()
    {
        Id = Id, Company = Company, ContactPerson = ContactPerson, Email = Email, PhoneNo = PhoneNo,
        Address = Address, Country = Country, RegistrationNo = RegistrationNo, VatNo = VatNo,
        IsActive = IsActive, AllowCredit = AllowCredit, ContractStartDate = ContractStartDate, ContractEndDate = ContractEndDate, TaxIncludedInRate = TaxIncludedInRate
    };
}

public sealed class CompanyAccountsViewModel
{
    public string HotelName { get; set; } = "";
    public string HotelId { get; set; } = "";
    public CompanyAccountInput Input { get; set; } = new();
    public IReadOnlyList<CompanyAccountRow> Companies { get; set; } = Array.Empty<CompanyAccountRow>();
    public CompanyAccountRow? Selected { get; set; }
    public string? Error { get; set; }
    public bool CanSave { get; set; } = true;
}


// Explicit browser DTO: no password/hash or linked account identifier is sent.
// Company IDs are represented as strings to avoid JavaScript integer rounding.
public sealed record CompanyAccountClientRow(string Id,string Company,string ContactPerson,string Email,
    string PhoneNo,string Address,string Country,string RegistrationNo,string VatNo,
    bool IsActive,bool AllowCredit,bool HasLogin,string FullName,string Username,string LoginEmail,string? ContractStartDate = null,string? ContractEndDate = null,bool? TaxIncludedInRate = null)
{
    public static CompanyAccountClientRow From(CompanyAccountRow row) => new(
        row.Id.ToString(System.Globalization.CultureInfo.InvariantCulture),row.Company,row.ContactPerson,
        row.Email,row.PhoneNo,row.Address,row.Country,row.RegistrationNo,row.VatNo,
        row.IsActive,row.AllowCredit,row.HasLogin,row.FullName,row.Username,row.LoginEmail,row.ContractStartDate?.ToString("yyyy-MM-dd",System.Globalization.CultureInfo.InvariantCulture),
        row.ContractEndDate?.ToString("yyyy-MM-dd",System.Globalization.CultureInfo.InvariantCulture),row.TaxIncludedInRate);
}
