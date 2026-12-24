#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http;

namespace Orapmshms.Models;

/// <summary>
/// Everything the sign-up page posts, cleaned and bounded BEFORE it reaches the
/// database.
///
/// The Web Forms page validated in the browser only, so anyone could post
/// whatever they liked straight past it. Every rule the old page applied in
/// JavaScript is repeated here on the server, and the lengths match the old
/// MaxLength attributes exactly so nothing that used to fit is now rejected.
/// </summary>
public sealed class HotelSignUpForm
{
    // the lengths the Web Forms page used, kept to the character
    public const int MaxName = 100;
    public const int MaxShort = 20;
    public const int MaxAddress = 70;
    public const int MaxEmail = 50;
    public const int MaxUser = 40;
    public const int MaxPassword = 30;
    public const int MaxTax = 2;

    /// <summary>The size Property Settings gives HotelsSignUpTB.timezone_id.</summary>
    public const int MaxTimeZone = 100;

    /// <summary>1 MB, exactly as the old UploadFile() allowed.</summary>
    public const long MaxUploadBytes = 1048576;

    private string _propertyName = string.Empty;
    private string _timeZoneId = string.Empty;
    private string _country = string.Empty;
    private string _city = string.Empty;
    private string _postCode = string.Empty;
    private string _state = string.Empty;
    private string _ntn = string.Empty;
    private string _strn = string.Empty;
    private string _address = string.Empty;
    private string _phone = string.Empty;
    private string _email = string.Empty;
    private string _userName = string.Empty;
    private string _password = string.Empty;
    private string _confirmPassword = string.Empty;
    private string _currency = string.Empty;
    private string _gstValue = string.Empty;
    private string _bedTaxValue = string.Empty;
    private string _vatValue = string.Empty;

    public string PropertyName { get => _propertyName; set => _propertyName = Clean(value, MaxName); }
    public string Country { get => _country; set => _country = Clean(value, MaxShort); }
    public string City { get => _city; set => _city = Clean(value, MaxShort); }
    public string PostCode { get => _postCode; set => _postCode = Clean(value, MaxShort); }
    public string State { get => _state; set => _state = Clean(value, MaxShort); }
    public string Ntn { get => _ntn; set => _ntn = Clean(value, MaxShort); }
    public string Strn { get => _strn; set => _strn = Clean(value, MaxShort); }
    public string Address { get => _address; set => _address = Clean(value, MaxAddress); }
    public string Phone { get => _phone; set => _phone = Clean(value, MaxShort); }
    public string Email { get => _email; set => _email = Clean(value, MaxEmail); }
    public string UserName { get => _userName; set => _userName = Clean(value, MaxUser); }
    public string Currency { get => _currency; set => _currency = Clean(value, MaxName); }

    /// <summary>
    /// Optional. The property's time zone: a timezone_value from TimeZonesTB,
    /// the same list Property Settings offers. Sent by the "New property" form
    /// of the Hotel Workspace; a sign-up that leaves it empty is saved exactly
    /// as before. The service stores it only when it is an active row of that
    /// table, so nothing typed by hand can reach the column.
    /// </summary>
    public string TimeZoneId { get => _timeZoneId; set => _timeZoneId = Clean(value, MaxTimeZone); }

    /// <summary>Not trimmed - a password may legitimately start or end with a space.</summary>
    public string Password { get => _password; set => _password = Cut(value, MaxPassword); }
    public string ConfirmPassword { get => _confirmPassword; set => _confirmPassword = Cut(value, MaxPassword); }

    public bool GstChecked { get; set; }
    public bool BedTaxChecked { get; set; }
    public bool VatChecked { get; set; }
    public bool IncludeVatInRate { get; set; }

    public string GstValue { get => _gstValue; set => _gstValue = Digits(value, MaxTax); }
    public string BedTaxValue { get => _bedTaxValue; set => _bedTaxValue = Digits(value, MaxTax); }
    public string VatValue { get => _vatValue; set => _vatValue = Digits(value, MaxTax); }

    public IFormFile? LogoFile { get; set; }
    public IFormFile? CoverFile { get; set; }

    /// <summary>
    /// A field no human can see or fill. Bots fill every input they find, so
    /// anything in here means the post did not come from the page.
    /// </summary>
    public string Website { get => _website; set => _website = Raw(value); }

    // The base64 query-string values the legacy page carried through. They are
    // opaque here - only the service decodes them.
    public string Rl { get => _rl; set => _rl = Raw(value); }
    public string Un { get => _un; set => _un = Raw(value); }
    public string Ud { get => _ud; set => _ud = Raw(value); }
    public string Hd { get => _hd; set => _hd = Raw(value); }
    public string Hr { get => _hr; set => _hr = Raw(value); }
    public string Hn { get => _hn; set => _hn = Raw(value); }
    public string Ne { get => _ne; set => _ne = Raw(value); }

    private string _website = string.Empty;
    private string _rl = string.Empty;
    private string _un = string.Empty;
    private string _ud = string.Empty;
    private string _hd = string.Empty;
    private string _hr = string.Empty;
    private string _hn = string.Empty;
    private string _ne = string.Empty;

    /// <summary>
    /// MVC binds an empty form value as NULL, not as "" - ConvertEmptyStringToNull
    /// is on by default. Every string on this form therefore goes through a
    /// setter, so nothing here is ever null and no read of .Length can throw.
    /// </summary>
    private static string Raw(string? value)
    {
        if (string.IsNullOrEmpty(value)) return string.Empty;
        var text = value.Trim();
        return text.Length <= 400 ? text : text.Substring(0, 400);
    }

    // ------------------------------------------------------------------
    // the same rules the old page applied, now on the server too
    // ------------------------------------------------------------------

    private static readonly Regex PasswordRule = new(@"^(?=.*[a-zA-Z])(?=.*\d).{8,}$", RegexOptions.Compiled);
    private static readonly Regex LettersOnly = new(@"^[a-zA-Z\s]+$", RegexOptions.Compiled);
    private static readonly Regex AddressChars = new(@"^[a-zA-Z0-9\s.,#'/\-]+$", RegexOptions.Compiled);
    private static readonly Regex EmailChars = new(@"^[a-zA-Z0-9@._\-]+$", RegexOptions.Compiled);
    private static readonly Regex EmailShape = new(@"^[^@\s]+@[^@\s.]+(\.[^@\s.]+)+$", RegexOptions.Compiled);
    private static readonly Regex PhoneChars = new(@"^\+?[0-9]+$", RegexOptions.Compiled);
    private static readonly Regex RegNumber = new(@"^[0-9]+(-[0-9]+)?$", RegexOptions.Compiled);

    /// <summary>
    /// Returns one message per field that failed, keyed by the field name the
    /// page uses, so the browser can mark the exact input.
    /// </summary>
    public Dictionary<string, string> Validate()
    {
        var errors = new Dictionary<string, string>(StringComparer.Ordinal);

        void Fail(string field, string message)
        {
            if (!errors.ContainsKey(field)) errors[field] = message;
        }

        // --- step 1: the property ---------------------------------------
        if (PropertyName.Length == 0) Fail("propertyName", "Property name is required.");
        else if (!LettersOnly.IsMatch(PropertyName)) Fail("propertyName", "Letters and spaces only.");

        if (Country.Length == 0) Fail("country", "Please select a country.");
        if (City.Length == 0) Fail("city", "Please select a city.");

        if (Ntn.Length > 0 && !RegNumber.IsMatch(Ntn)) Fail("ntn", "Digits, with one hyphen allowed.");
        if (Strn.Length > 0 && !RegNumber.IsMatch(Strn)) Fail("strn", "Digits, with one hyphen allowed.");

        if (Address.Length == 0) Fail("address", "Address is required.");
        else if (!AddressChars.IsMatch(Address)) Fail("address", "That address contains characters we cannot store.");

        if (Phone.Length == 0) Fail("phone", "Phone number is required.");
        else if (!PhoneChars.IsMatch(Phone.Replace(" ", string.Empty)))
            Fail("phone", "Digits only, with an optional leading +.");

        // --- step 2: the login ------------------------------------------
        if (Email.Length == 0) Fail("email", "Email is required.");
        else if (!EmailChars.IsMatch(Email) || !EmailShape.IsMatch(Email)) Fail("email", "That does not look like an email address.");

        if (UserName.Length == 0) Fail("userName", "Username is required.");
        else if (!LettersOnly.IsMatch(UserName)) Fail("userName", "Letters and spaces only.");

        if (Password.Length == 0) Fail("password", "Password is required.");
        else if (!PasswordRule.IsMatch(Password))
            Fail("password", "At least 8 characters, with one letter and one number.");

        if (ConfirmPassword.Length == 0) Fail("confirmPassword", "Please type the password again.");
        else if (!string.Equals(Password, ConfirmPassword, StringComparison.Ordinal))
            Fail("confirmPassword", "The two passwords do not match.");

        // --- step 3: currency and tax -----------------------------------
        if (Currency.Length == 0) Fail("currency", "Please choose a currency.");

        if (!GstChecked && !BedTaxChecked && !VatChecked)
            Fail("tax", "Tick at least one tax and give it a value.");

        if (GstChecked && GstValue.Length == 0) Fail("tax", "Enter a value for GST.");
        if (BedTaxChecked && BedTaxValue.Length == 0) Fail("tax", "Enter a value for Bed Tax.");
        if (VatChecked && VatValue.Length == 0) Fail("tax", "Enter a value for VAT.");

        // the legacy exclusivity rule, enforced here as well as in the browser
        if (VatChecked && (GstChecked || BedTaxChecked))
            Fail("tax", "VAT cannot be combined with GST or Bed Tax.");

        // --- uploads -----------------------------------------------------
        CheckUpload(LogoFile, "logo", errors);
        CheckUpload(CoverFile, "cover", errors);

        return errors;
    }

    private static void CheckUpload(IFormFile? file, string field, Dictionary<string, string> errors)
    {
        if (file is null || file.Length == 0) return;

        if (file.Length > MaxUploadBytes)
        {
            errors[field] = "Image must be smaller than 1 MB.";
            return;
        }

        if (!HotelSignUpUpload.LooksLikeAnImage(file))
            errors[field] = "Only PNG, JPG, GIF or WEBP images are accepted.";
    }

    /// <summary>The tax value actually written for a box, or empty when unticked.</summary>
    public string GstToStore => GstChecked ? GstValue : string.Empty;
    public string BedTaxToStore => BedTaxChecked ? BedTaxValue : string.Empty;
    public string VatToStore => VatChecked ? VatValue : string.Empty;
    public bool AnyTax => GstChecked || BedTaxChecked || VatChecked;

    // ------------------------------------------------------------------

    private static string Clean(string? value, int max)
    {
        if (string.IsNullOrEmpty(value)) return string.Empty;

        // strip control characters so nothing can smuggle a newline into a log line
        var text = new string(value.Where(c => !char.IsControl(c)).ToArray()).Trim();
        return text.Length <= max ? text : text.Substring(0, max);
    }

    private static string Cut(string? value, int max)
    {
        if (string.IsNullOrEmpty(value)) return string.Empty;
        return value.Length <= max ? value : value.Substring(0, max);
    }

    private static string Digits(string? value, int max)
    {
        if (string.IsNullOrEmpty(value)) return string.Empty;
        var text = new string(value.Where(char.IsDigit).ToArray());
        return text.Length <= max ? text : text.Substring(0, max);
    }
}
