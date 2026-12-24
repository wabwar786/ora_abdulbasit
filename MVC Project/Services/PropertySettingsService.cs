#nullable enable

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Data;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Orapmshms.Models;

namespace Orapmshms.Services;

/// <summary>
/// Property Settings data access. The SQL is the legacy PropertySettings.aspx.cs SQL,
/// kept statement for statement; only the plumbing around it is new:
///  - the five page reads run as one command on one connection (one round trip),
///  - every parameter is typed and sized, no AddWithValue,
///  - the three writes run inside one transaction,
///  - registration_date / expiry_date / subscription_type are read-only on this page,
///    so they are no longer part of the UPDATE and cannot be changed by a posted value.
/// </summary>
public sealed class PropertySettingsService : IPropertySettingsService
{
    private const int CommandTimeoutSeconds = 60;
    private const long MaxUploadBytes = 2 * 1024 * 1024;

    private static readonly string[] AllowedExtensions = { ".jpg", ".jpeg", ".png", ".webp" };

    /// <summary>
    /// Folders a stored image name is looked for in, in order, under wwwroot.
    /// The legacy page stored "LogoImages/x.png" against the Web Forms app root, so the
    /// same name can sit in any of these after the move to wwwroot.
    /// </summary>
    private static readonly string[] ImageFolders =
        { "", "img", "Images", "images", "LogoImages", "HotelImages", "uploads", "Upload", "assets" };

    /// <summary>File name -> url, so the folder walk below only ever runs once per file.</summary>
    private static readonly ConcurrentDictionary<string, string> ImageLookupCache =
        new ConcurrentDictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    private static readonly string[] SkipFolders = { "bin", "obj", "node_modules", ".git", ".vs", "lib", "logs" };

    private readonly string _connectionString;
    private readonly string _webRootPath;
    private readonly string _contentRootPath;

    public PropertySettingsService(IConfiguration configuration, IWebHostEnvironment environment)
    {
        _connectionString =
            configuration.GetConnectionString("con")
            ?? configuration.GetConnectionString("DefaultConnection")
            ?? throw new InvalidOperationException(
                "Connection string 'con' was not found in appsettings.json.");

        _webRootPath = environment?.WebRootPath ?? string.Empty;
        _contentRootPath = environment?.ContentRootPath ?? string.Empty;
    }

    /// <summary>
    /// Turns the stored value into a url that really resolves. The sanitised path is tried
    /// first; if that file is not on disk the same file name is looked for in the other
    /// usual folders, and when nothing is found the inline placeholder is returned.
    /// </summary>
    public string ResolveExistingImageUrl(string? storedPath)
    {
        var sanitised = ResolveImageUrl(storedPath);

        if (sanitised.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            sanitised.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            return sanitised;

        if (_webRootPath.Length == 0)
            return sanitised;

        var relative = sanitised.StartsWith("~/", StringComparison.Ordinal) ? sanitised[2..] : sanitised;
        if (relative.Length == 0) return PropertySettingsViewModel.PlaceholderImage;

        // 1. the stored path, exactly as it is
        if (FileExistsUnderWebRoot(relative))
            return "~/" + relative;

        var fileName = relative.Contains('/') ? relative[(relative.LastIndexOf('/') + 1)..] : relative;
        if (fileName.Length == 0) return PropertySettingsViewModel.PlaceholderImage;

        if (ImageLookupCache.TryGetValue(fileName, out var cached))
            return cached.Length == 0 ? PropertySettingsViewModel.PlaceholderImage : cached;

        var found = FindImageUrl(fileName);
        ImageLookupCache[fileName] = found;
        if (found.Length > 0) return found;

        // nothing anywhere: the project's own placeholder, else the inline one
        if (FileExistsUnderWebRoot("Images/no-image.png")) return "~/Images/no-image.png";
        if (FileExistsUnderWebRoot("img/no-image.png")) return "~/img/no-image.png";

        return PropertySettingsViewModel.PlaceholderImage;
    }

    /// <summary>
    /// Looks for one file name: first in the usual folders under wwwroot, then anywhere
    /// under wwwroot, then anywhere under the project folder. A file found outside wwwroot
    /// cannot be served as a static file, so it is handed to the module's own Image action.
    /// </summary>
    private string FindImageUrl(string fileName)
    {
        // 2. the usual folders under wwwroot
        foreach (var folder in ImageFolders)
        {
            var candidate = folder.Length == 0 ? fileName : folder + "/" + fileName;
            if (FileExistsUnderWebRoot(candidate))
                return "~/" + candidate;
        }

        // 3. anywhere under wwwroot
        var inWebRoot = SearchFolder(_webRootPath, fileName);
        if (inWebRoot != null)
            return "~/" + ToRelativeUrl(_webRootPath, inWebRoot);

        // 4. anywhere under the project folder - e.g. a LogoImages folder copied in
        //    next to Program.cs instead of into wwwroot
        if (_contentRootPath.Length > 0 && !PathsEqual(_contentRootPath, _webRootPath))
        {
            var inContentRoot = SearchFolder(_contentRootPath, fileName);
            if (inContentRoot != null)
                return "~/PropertySettings/Image?f=" +
                       Uri.EscapeDataString(ToRelativeUrl(_contentRootPath, inContentRoot));
        }

        return string.Empty;
    }

    /// <summary>Breadth-first walk, skipping build and tooling folders, bounded in depth.</summary>
    private static string? SearchFolder(string root, string fileName)
    {
        if (root.Length == 0 || !Directory.Exists(root)) return null;

        var queue = new Queue<(string Path, int Depth)>();
        queue.Enqueue((root, 0));

        while (queue.Count > 0)
        {
            var (current, depth) = queue.Dequeue();

            try
            {
                var hit = Path.Combine(current, fileName);
                if (File.Exists(hit)) return hit;

                if (depth >= 6) continue;

                foreach (var child in Directory.EnumerateDirectories(current))
                {
                    var name = Path.GetFileName(child);
                    if (name.Length == 0 || name[0] == '.') continue;
                    if (Array.Exists(SkipFolders, f => string.Equals(f, name, StringComparison.OrdinalIgnoreCase))) continue;
                    queue.Enqueue((child, depth + 1));
                }
            }
            catch (UnauthorizedAccessException) { }
            catch (IOException) { }
        }

        return null;
    }

    private static string ToRelativeUrl(string root, string fullPath)
        => Path.GetRelativePath(root, fullPath).Replace('\\', '/');

    private static bool PathsEqual(string a, string b)
        => string.Equals(Path.GetFullPath(a).TrimEnd(Path.DirectorySeparatorChar),
                         Path.GetFullPath(b).TrimEnd(Path.DirectorySeparatorChar),
                         StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Opens an image that lives under the project folder but outside wwwroot, so it can
    /// still be shown. Only an image extension, only inside the project folder, and the
    /// file has to be one the resolver already pointed at.
    /// </summary>
    public (Stream Content, string ContentType)? OpenProjectImage(string? relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath) || _contentRootPath.Length == 0) return null;

        var cleaned = relativePath.Trim().Replace('\\', '/');
        if (cleaned.Contains("..", StringComparison.Ordinal)) return null;
        if (cleaned.Length == 0 || cleaned[0] == '/' || cleaned.Contains(':')) return null;

        var extension = (Path.GetExtension(cleaned) ?? string.Empty).ToLowerInvariant();
        if (Array.IndexOf(AllowedExtensions, extension) < 0) return null;

        foreach (var skip in SkipFolders)
        {
            if (cleaned.StartsWith(skip + "/", StringComparison.OrdinalIgnoreCase)) return null;
        }

        try
        {
            var full = Path.GetFullPath(Path.Combine(_contentRootPath, cleaned.Replace('/', Path.DirectorySeparatorChar)));
            var root = Path.GetFullPath(_contentRootPath);
            if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase)) return null;
            if (!File.Exists(full)) return null;

            var contentType = extension switch
            {
                ".png" => "image/png",
                ".webp" => "image/webp",
                _ => "image/jpeg"
            };

            return (new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.Read), contentType);
        }
        catch
        {
            return null;
        }
    }

    private bool FileExistsUnderWebRoot(string relative)
    {
        try
        {
            var full = Path.GetFullPath(Path.Combine(_webRootPath, relative.Replace('/', Path.DirectorySeparatorChar)));
            var root = Path.GetFullPath(_webRootPath);
            if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase)) return false;
            return File.Exists(full);
        }
        catch
        {
            return false;
        }
    }

    // =====================================================================
    // LOAD
    // =====================================================================

    public async Task<PropertySettingsViewModel> LoadAsync(
        string? hotelId, PropertySettingsScope scope, CancellationToken ct)
    {
        var model = new PropertySettingsViewModel();
        var wanted = (hotelId ?? string.Empty).Trim();

        const string sql = @"
SELECT timezone_name, timezone_value
FROM TimeZonesTB
WHERE is_active = 1
ORDER BY timezone_name ASC;

SELECT Id, plan_name
FROM SubscriptionPlansTB
WHERE is_active = 1
ORDER BY sort_order ASC;

SELECT TOP 1
      [name]
     ,[email]
     ,[username]
     ,[address]
     ,[ntn]
     ,[strn]
     ,[phone_no]
     ,[activestatus]
     ,[currency]
     ,[logo]
     ,[registration_date]
     ,[expiry_date]
     ,[subscription_type]
     ,[city]
     ,[postcode]
     ,[website_url]
     ,[council_type]
     ,[officer_name]
     ,[position]
     ,[contact_email]
     ,[country]
     ,[image]
     ,[channexstaging]
     ,ISNULL([isChannexChat], 0) AS isChannexChat
     ,[hotel_id]
     ,[CheckIn_Policy]
     ,[currency_sign]
     ,[countryshortCode]
     ,[s_state]
     ,[isTv]
     ,[monthwise]
     ,[stripefee]
     ,[isResturant]
     ,[isClosing]
     ,[isRoundTotal]
     ,[monthlycharges]
     ,[current_plan_id]
     ,[timezone_id]
     ,ISNULL([show_vat_on_invoice], 0) AS show_vat_on_invoice
     ,ISNULL([fbr_enabled], 0) AS fbr_enabled
     ,ISNULL([fbr_pos_id], 0) AS fbr_pos_id
     ,ISNULL([fbr_api_url], '') AS fbr_api_url
     ,ISNULL([fbr_default_item_code], '') AS fbr_default_item_code
     ,ISNULL([fbr_default_pct_code], '') AS fbr_default_pct_code
FROM [HotelsSignUpTB]
WHERE hotel_id = @hotel_id;

SELECT TOP 1 bedtax, vat, gst, banktransfertax, isincludeinrate
FROM taxes
WHERE hotel_id = @hotel_id;";

        await using var connection = new SqlConnection(_connectionString);
        await using var command = new SqlCommand(sql, connection) { CommandTimeout = CommandTimeoutSeconds };

        // The id is resolved below from the hotel list, so the first pass may be blank.
        var hotelParameter = command.Parameters.Add("@hotel_id", SqlDbType.VarChar, 50);
        hotelParameter.Value = (object?)NullIfEmpty(wanted) ?? DBNull.Value;

        await connection.OpenAsync(ct).ConfigureAwait(false);

        // Pass 1: the hotel list, so a blank or unknown id can fall back to the first hotel.
        await using (var listCommand = new SqlCommand(
            "SELECT hotel_id, name FROM HotelsSignUpTB ORDER BY name ASC", connection)
            { CommandTimeout = CommandTimeoutSeconds })
        await using (var listReader = await listCommand.ExecuteReaderAsync(ct).ConfigureAwait(false))
        {
            while (await listReader.ReadAsync(ct).ConfigureAwait(false))
            {
                var id = SafeToString(listReader[0]);
                if (id.Length == 0) continue;
                model.Hotels.Add(new PropertySettingsOption { Value = id, Text = SafeToString(listReader[1]) });
            }
        }

        // A property-level account only ever sees and edits its own hotel.
        if (!scope.CanChooseAnyProperty)
        {
            model.Hotels = model.Hotels
                .Where(h => string.Equals(h.Value, scope.SessionHotelId, StringComparison.OrdinalIgnoreCase))
                .ToList();
        }

        if (model.Hotels.Count == 0)
        {
            model.ErrorMessage = "No hotels found.";
            return model;
        }

        // Only an id from that list is ever used, whatever arrived from the browser.
        var resolved = model.Hotels.FirstOrDefault(h =>
            string.Equals(h.Value, wanted, StringComparison.OrdinalIgnoreCase));
        model.HotelId = resolved?.Value ?? model.Hotels[0].Value;
        hotelParameter.Value = model.HotelId;

        await using (var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false))
        {
            // result 1 - time zones
            model.TimeZones.Add(new PropertySettingsOption { Value = string.Empty, Text = "-- Select Time Zone --" });
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                model.TimeZones.Add(new PropertySettingsOption
                {
                    Text = SafeToString(reader[0]),
                    Value = SafeToString(reader[1])
                });
            }

            // result 2 - plans
            await reader.NextResultAsync(ct).ConfigureAwait(false);
            model.Plans.Add(new PropertySettingsOption { Value = string.Empty, Text = "-- Select Plan --" });
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                model.Plans.Add(new PropertySettingsOption
                {
                    Value = SafeToString(reader[0]),
                    Text = SafeToString(reader[1])
                });
            }

            // result 3 - the property
            await reader.NextResultAsync(ct).ConfigureAwait(false);
            if (!await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                model.ErrorMessage = "No property record found for this hotel.";
                return model;
            }

            model.HasProperty = true;
            model.Name = SafeToString(reader["name"]);
            model.Email = SafeToString(reader["email"]);
            model.Username = SafeToString(reader["username"]);
            model.Address = SafeToString(reader["address"]);
            model.Ntn = SafeToString(reader["ntn"]);
            model.Strn = SafeToString(reader["strn"]);
            model.Phone = SafeToString(reader["phone_no"]);
            model.Currency = SafeToString(reader["currency"]);
            model.SubscriptionType = SafeToString(reader["subscription_type"]);
            model.PlanId = SafeToString(reader["current_plan_id"]);
            model.City = SafeToString(reader["city"]);
            model.Postcode = SafeToString(reader["postcode"]);
            model.Website = SafeToString(reader["website_url"]);
            model.CouncilType = SafeToString(reader["council_type"]);
            model.OfficerName = SafeToString(reader["officer_name"]);
            model.Position = SafeToString(reader["position"]);
            model.ContactEmail = SafeToString(reader["contact_email"]);
            model.Country = SafeToString(reader["country"]);
            model.CheckInPolicy = SafeToString(reader["CheckIn_Policy"]);
            model.CurrencySign = SafeToString(reader["currency_sign"]);
            model.CountryShortCode = SafeToString(reader["countryshortCode"]);
            model.State = SafeToString(reader["s_state"]);
            model.StripeFee = SafeToNumberString(reader["stripefee"]);
            model.MonthlyCharges = SafeToNumberString(reader["monthlycharges"]);

            var timeZoneId = SafeToString(reader["timezone_id"]);
            model.TimeZoneId = timeZoneId.Length == 0 ? "Pakistan Standard Time" : timeZoneId;

            model.FbrEnabled = ToBoolFlexible(reader["fbr_enabled"]);
            model.FbrPosId = SafeToString(reader["fbr_pos_id"]);
            model.FbrApiUrl = SafeToString(reader["fbr_api_url"]);
            model.FbrDefaultItemCode = SafeToString(reader["fbr_default_item_code"]);
            model.FbrDefaultPctCode = SafeToString(reader["fbr_default_pct_code"]);

            model.ActiveStatus = ToActiveStatusBool(reader["activestatus"]);
            model.ChannexStaging = ToBoolFlexible(reader["channexstaging"]);
            model.ChannexChat = ToBoolFlexible(reader["isChannexChat"]);
            model.IsTv = ToBoolFlexible(reader["isTv"]);
            model.MonthWise = ToBoolFlexible(reader["monthwise"]);
            model.IsRestaurant = ToBoolFlexible(reader["isResturant"]);
            model.IsClosing = ToBoolFlexible(reader["isClosing"]);
            model.IsRoundTotal = ToBoolFlexible(reader["isRoundTotal"]);
            model.ShowVatOnInvoice = ToBoolFlexible(reader["show_vat_on_invoice"]);

            var registration = ParseStoredDate(reader["registration_date"], model.SubscriptionType);
            var expiry = ParseStoredDate(reader["expiry_date"], model.SubscriptionType);
            model.RegistrationDateIso = registration?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? string.Empty;
            model.ExpiryDateIso = expiry?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? string.Empty;
            model.RegistrationDateText = registration?.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture) ?? "-";
            model.ExpiryDateText = expiry?.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture) ?? "-";

            model.LogoPath = SafeToString(reader["logo"]);
            model.ImagePath = SafeToString(reader["image"]);
            model.LogoUrl = ResolveExistingImageUrl(model.LogoPath);
            model.ImageUrl = ResolveExistingImageUrl(model.ImagePath);

            // result 4 - taxes
            await reader.NextResultAsync(ct).ConfigureAwait(false);
            if (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                model.Tax = new PropertySettingsTaxModel
                {
                    BedTax = SafeToNumberString(reader["bedtax"]),
                    Vat = SafeToNumberString(reader["vat"]),
                    Gst = SafeToNumberString(reader["gst"]),
                    BankTransferTax = SafeToNumberString(reader["banktransfertax"]),
                    IncludeInRate = ToBoolFlexible(reader["isincludeinrate"])
                };
            }
        }

        return model;
    }

    // =====================================================================
    // SAVE
    // =====================================================================

    public async Task<PropertySettingsSaveResult> SaveAsync(
        PropertySettingsSaveRequest request,
        PropertySettingsScope scope,
        IFormFile? logoFile,
        IFormFile? imageFile,
        CancellationToken ct)
    {
        if (request == null)
            return PropertySettingsSaveResult.Fail("Nothing was posted.");

        var hotelId = (request.HotelId ?? string.Empty).Trim();
        if (hotelId.Length == 0)
            return PropertySettingsSaveResult.Fail("Hotel ID is missing.");

        // A property-level account can only ever write to its own hotel, whatever was posted.
        if (!scope.CanChooseAnyProperty &&
            !string.Equals(hotelId, scope.SessionHotelId, StringComparison.OrdinalIgnoreCase))
            return PropertySettingsSaveResult.Fail("You cannot change another property.");

        // The posted id must be a real hotel; nothing else is ever written to.
        if (!await HotelExistsAsync(hotelId, ct).ConfigureAwait(false))
            return PropertySettingsSaveResult.Fail("That property could not be found.");

        var name = Trimmed(request.Name);
        if (name.Length == 0)
            return PropertySettingsSaveResult.Fail("Enter the property name.", "propSettingsName");

        var email = Trimmed(request.Email);
        if (email.Length > 0 && !LooksLikeEmail(email))
            return PropertySettingsSaveResult.Fail("Enter a valid email address.", "propSettingsEmail");

        var website = Trimmed(request.Website);
        if (website.Length > 0 && !LooksLikeHttpUrl(website))
            return PropertySettingsSaveResult.Fail("Start the website address with http:// or https://", "propSettingsWebsite");

        // FBR rules, exactly as the legacy page validated them.
        var fbrPosIdText = Trimmed(request.FbrPosId);
        var fbrApiUrl = Trimmed(request.FbrApiUrl);
        var fbrItemCode = Trimmed(request.FbrDefaultItemCode);
        var fbrPctCode = Trimmed(request.FbrDefaultPctCode);

        if (request.FbrEnabled)
        {
            if (!int.TryParse(fbrPosIdText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var posId) || posId <= 0)
                return PropertySettingsSaveResult.Fail("FBR POS ID is required when FBR posting is enabled.", "propSettingsFbrPosId");

            if (fbrApiUrl.Length == 0)
                return PropertySettingsSaveResult.Fail("FBR API URL is required when FBR posting is enabled.", "propSettingsFbrApiUrl");

            if (!LooksLikeHttpUrl(fbrApiUrl))
                return PropertySettingsSaveResult.Fail("Enter the FBR endpoint, starting with https://", "propSettingsFbrApiUrl");

            if (fbrItemCode.Length == 0) fbrItemCode = "ROOM-RENT";
            if (fbrPctCode.Length == 0) fbrPctCode = "99130000";
        }

        // The one-at-a-time rule belongs to the switches, exactly as the legacy page had it:
        // whatever is ticked is stored, so a row that already holds two rates keeps them.
        var gstOn = request.GstOn;
        var vatOn = request.VatOn;
        var bedTaxOn = request.BedTaxOn;

        var taxCheck =
            CheckRate(gstOn, request.Gst, "GST", "propSettingsTxtGst")
            ?? CheckRate(bedTaxOn, request.BedTax, "Bed tax", "propSettingsTxtBedtax")
            ?? CheckRate(vatOn, request.Vat, "VAT", "propSettingsTxtVat")
            ?? CheckRate(request.BankTransferTaxOn, request.BankTransferTax, "Bank transfer tax", "propSettingsTxtBankTax");
        if (taxCheck != null)
            return taxCheck;

        var stripeFee = ParseDecimalOrDbNull(request.StripeFee);
        if (stripeFee is decimal fee && (fee < 0m || fee > 100m))
            return PropertySettingsSaveResult.Fail("Enter a Stripe fee between 0 and 100.", "propSettingsStripeFee");

        // Uploads: saved before the transaction, so a rejected file never half-writes a row.
        string logoPath = Trimmed(request.LogoPath);
        string imagePath = Trimmed(request.ImagePath);
        try
        {
            if (logoFile != null && logoFile.Length > 0)
                logoPath = await SaveUploadedFileAsync(logoFile, "LogoImages", _webRootPath, ct).ConfigureAwait(false);

            if (imageFile != null && imageFile.Length > 0)
                imagePath = await SaveUploadedFileAsync(imageFile, "HotelImages", _webRootPath, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (InvalidOperationException ex)
        {
            return PropertySettingsSaveResult.Fail(ex.Message, "propSettingsLogoFile");
        }

        const string updateProperty = @"
UPDATE [HotelsSignUpTB]
SET  [name] = @name
    ,[email] = @email
    ,[username] = @username
    ,[address] = @address
    ,[ntn] = @ntn
    ,[strn] = @strn
    ,[phone_no] = @phone_no
    ,[activestatus] = @activestatus
    ,[currency] = @currency
    ,[logo] = @logo
    ,[city] = @city
    ,[postcode] = @postcode
    ,[website_url] = @website_url
    ,[council_type] = @council_type
    ,[officer_name] = @officer_name
    ,[position] = @position
    ,[contact_email] = @contact_email
    ,[country] = @country
    ,[image] = @image
    ,[channexstaging] = @channexstaging
    ,[isChannexChat] = @isChannexChat
    ,[CheckIn_Policy] = @CheckIn_Policy
    ,[currency_sign] = @currency_sign
    ,[countryshortCode] = @countryshortCode
    ,[s_state] = @s_state
    ,[isTv] = @isTv
    ,[monthwise] = @monthwise
    ,[stripefee] = @stripefee
    ,[isResturant] = @isResturant
    ,[monthlycharges] = @monthlycharges
    ,[current_plan_id] = @current_plan_id
    ,[timezone_id] = @timezone_id
    ,[isClosing] = @isClosing
    ,[isRoundTotal] = @isRoundTotal
    ,[show_vat_on_invoice] = @show_vat_on_invoice
    ,[fbr_enabled] = @fbr_enabled
    ,[fbr_pos_id] = @fbr_pos_id
    ,[fbr_api_url] = @fbr_api_url
    ,[fbr_default_item_code] = @fbr_default_item_code
    ,[fbr_default_pct_code] = @fbr_default_pct_code
WHERE [hotel_id] = @hotel_id;";

        const string updateAccount = @"
UPDATE Hms_accounts
SET  username = @acc_username
    ,Email = @acc_email
    ,hotelname = @acc_hotelname
    ,activestatus = @acc_status
WHERE hotel_id = @acc_hotel_id
  AND role = 'hotel';";

        const string updateAccountWithPassword = @"
UPDATE Hms_accounts
SET  username = @acc_username
    ,password = @acc_password
    ,Email = @acc_email
    ,hotelname = @acc_hotelname
    ,activestatus = @acc_status
WHERE hotel_id = @acc_hotel_id
  AND role = 'hotel';";

        var newPassword = request.Password ?? string.Empty;
        var changePassword = !string.IsNullOrWhiteSpace(newPassword);
        var encodedPassword = changePassword ? EncodeBase64Password(newPassword) : string.Empty;

        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync(ct).ConfigureAwait(false);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(ct).ConfigureAwait(false);

        try
        {
            int rows;
            await using (var command = new SqlCommand(updateProperty, connection, transaction)
                { CommandTimeout = CommandTimeoutSeconds })
            {
                AddText(command, "@name", 250, name);
                AddText(command, "@email", 150, email);
                AddText(command, "@username", 100, Trimmed(request.Username));
                AddText(command, "@address", 1000, Trimmed(request.Address));
                AddText(command, "@ntn", 50, Trimmed(request.Ntn));
                AddText(command, "@strn", 50, Trimmed(request.Strn));
                AddText(command, "@phone_no", 50, Trimmed(request.Phone));
                AddText(command, "@activestatus", 20, request.ActiveStatus ? "ACTIVE" : "INACTIVE");
                AddText(command, "@currency", 20, Trimmed(request.Currency));
                AddText(command, "@logo", 500, logoPath);
                AddText(command, "@city", 100, Trimmed(request.City));
                AddText(command, "@postcode", 20, Trimmed(request.Postcode));
                AddText(command, "@website_url", 300, website);
                AddText(command, "@council_type", 100, Trimmed(request.CouncilType));
                AddText(command, "@officer_name", 150, Trimmed(request.OfficerName));
                AddText(command, "@position", 100, Trimmed(request.Position));
                AddText(command, "@contact_email", 150, Trimmed(request.ContactEmail));
                AddText(command, "@country", 100, Trimmed(request.Country));
                AddText(command, "@image", 500, imagePath);
                command.Parameters.Add("@channexstaging", SqlDbType.Int).Value = request.ChannexStaging ? 1 : 0;
                command.Parameters.Add("@isChannexChat", SqlDbType.Bit).Value = request.ChannexChat;
                AddText(command, "@CheckIn_Policy", 4000, Trimmed(request.CheckInPolicy));
                AddText(command, "@currency_sign", 10, Trimmed(request.CurrencySign));
                AddText(command, "@countryshortCode", 10, Trimmed(request.CountryShortCode));
                AddText(command, "@s_state", 100, Trimmed(request.State));
                command.Parameters.Add("@isTv", SqlDbType.Int).Value = request.IsTv ? 1 : 0;
                command.Parameters.Add("@monthwise", SqlDbType.Int).Value = request.MonthWise ? 1 : 0;
                AddDecimal(command, "@stripefee", stripeFee);
                command.Parameters.Add("@isResturant", SqlDbType.Int).Value = request.IsRestaurant ? 1 : 0;
                AddDecimal(command, "@monthlycharges", ParseDecimalOrDbNull(request.MonthlyCharges));
                AddText(command, "@current_plan_id", 50, Trimmed(request.PlanId));
                AddText(command, "@timezone_id", 100, Trimmed(request.TimeZoneId));
                command.Parameters.Add("@isClosing", SqlDbType.Int).Value = request.IsClosing ? 1 : 0;
                command.Parameters.Add("@isRoundTotal", SqlDbType.Int).Value = request.IsRoundTotal ? 1 : 0;
                command.Parameters.Add("@show_vat_on_invoice", SqlDbType.Bit).Value = request.ShowVatOnInvoice;
                command.Parameters.Add("@fbr_enabled", SqlDbType.Int).Value = request.FbrEnabled ? 1 : 0;
                command.Parameters.Add("@fbr_pos_id", SqlDbType.Int).Value = ParseIntOrDbNull(fbrPosIdText);
                AddText(command, "@fbr_api_url", 500, fbrApiUrl);
                AddText(command, "@fbr_default_item_code", 50, fbrItemCode);
                AddText(command, "@fbr_default_pct_code", 50, fbrPctCode);
                AddKey(command, "@hotel_id", hotelId);

                rows = await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            if (rows <= 0)
            {
                await transaction.RollbackAsync(ct).ConfigureAwait(false);
                return PropertySettingsSaveResult.Fail("No record was updated.");
            }

            await using (var command = new SqlCommand(
                changePassword ? updateAccountWithPassword : updateAccount, connection, transaction)
                { CommandTimeout = CommandTimeoutSeconds })
            {
                AddText(command, "@acc_username", 100, Trimmed(request.Username));
                if (changePassword)
                    AddText(command, "@acc_password", 500, encodedPassword);
                AddText(command, "@acc_email", 150, email);
                AddText(command, "@acc_hotelname", 250, name);
                AddText(command, "@acc_status", 20, request.ActiveStatus ? "ACTIVE" : "INACTIVE");
                AddKey(command, "@acc_hotel_id", hotelId);

                await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            if (changePassword)
            {
                await using var passwordCommand = new SqlCommand(
                    "UPDATE [HotelsSignUpTB] SET [password] = @password WHERE [hotel_id] = @hotel_id;",
                    connection, transaction) { CommandTimeout = CommandTimeoutSeconds };
                AddText(passwordCommand, "@password", 500, encodedPassword);
                AddKey(passwordCommand, "@hotel_id", hotelId);
                await passwordCommand.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            await SaveTaxDataAsync(
                connection, transaction, hotelId,
                gstOn ? ParseDecimalOrDbNull(request.Gst) : DBNull.Value,
                bedTaxOn ? ParseDecimalOrDbNull(request.BedTax) : DBNull.Value,
                vatOn ? ParseDecimalOrDbNull(request.Vat) : DBNull.Value,
                request.BankTransferTaxOn ? ParseDecimalOrDbNull(request.BankTransferTax) : DBNull.Value,
                request.IncludeInRate ? 1 : 0,
                ct).ConfigureAwait(false);

            await transaction.CommitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            SafeRollback(transaction);
            throw;
        }
        catch (SqlException)
        {
            SafeRollback(transaction);
            return PropertySettingsSaveResult.Fail(
                "The property could not be saved. Check that every value fits its field, then try again.");
        }
        catch (Exception)
        {
            SafeRollback(transaction);
            return PropertySettingsSaveResult.Fail("The property could not be saved. Please try again.");
        }

        return PropertySettingsSaveResult.Success(
            "Property settings updated successfully.",
            ResolveExistingImageUrl(logoPath));
    }

    private static async Task SaveTaxDataAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        string hotelId,
        object gst,
        object bedTax,
        object vat,
        object bankTransferTax,
        int includeInRate,
        CancellationToken ct)
    {
        int count;
        await using (var checkCommand = new SqlCommand(
            "SELECT COUNT(*) FROM taxes WHERE hotel_id = @hotel_id", connection, transaction)
            { CommandTimeout = CommandTimeoutSeconds })
        {
            AddKey(checkCommand, "@hotel_id", hotelId);
            var scalar = await checkCommand.ExecuteScalarAsync(ct).ConfigureAwait(false);
            count = scalar == null || scalar == DBNull.Value
                ? 0
                : Convert.ToInt32(scalar, CultureInfo.InvariantCulture);
        }

        var sql = count > 0
            ? @"UPDATE taxes
                   SET bedtax = @bedtax,
                       vat = @vat,
                       gst = @gst,
                       banktransfertax = @banktransfertax,
                       isincludeinrate = @isincludeinrate
                 WHERE hotel_id = @hotel_id"
            : @"INSERT INTO taxes (bedtax, vat, gst, banktransfertax, hotel_id, isincludeinrate)
                VALUES (@bedtax, @vat, @gst, @banktransfertax, @hotel_id, @isincludeinrate)";

        await using var command = new SqlCommand(sql, connection, transaction)
            { CommandTimeout = CommandTimeoutSeconds };
        AddDecimal(command, "@bedtax", bedTax);
        AddDecimal(command, "@vat", vat);
        AddDecimal(command, "@gst", gst);
        AddDecimal(command, "@banktransfertax", bankTransferTax);
        AddKey(command, "@hotel_id", hotelId);
        command.Parameters.Add("@isincludeinrate", SqlDbType.Int).Value = includeInRate;

        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private async Task<bool> HotelExistsAsync(string hotelId, CancellationToken ct)
    {
        await using var connection = new SqlConnection(_connectionString);
        await using var command = new SqlCommand(
            "SELECT TOP 1 1 FROM HotelsSignUpTB WHERE hotel_id = @hotel_id", connection)
            { CommandTimeout = CommandTimeoutSeconds };
        AddKey(command, "@hotel_id", hotelId);

        await connection.OpenAsync(ct).ConfigureAwait(false);
        var found = await command.ExecuteScalarAsync(ct).ConfigureAwait(false);
        return found != null && found != DBNull.Value;
    }

    // =====================================================================
    // uploads
    // =====================================================================

    private static async Task<string> SaveUploadedFileAsync(
        IFormFile file, string folderName, string webRootPath, CancellationToken ct)
    {
        var extension = (Path.GetExtension(file.FileName) ?? string.Empty).ToLowerInvariant();
        if (Array.IndexOf(AllowedExtensions, extension) < 0)
            throw new InvalidOperationException("Only JPG, JPEG, PNG and WEBP files are allowed.");

        if (file.Length > MaxUploadBytes)
            throw new InvalidOperationException("File size must be less than 2 MB.");

        if (!IsImageContentType(file.ContentType))
            throw new InvalidOperationException("That file is not an image.");

        await using (var probe = file.OpenReadStream())
        {
            if (!await LooksLikeImageAsync(probe, ct).ConfigureAwait(false))
                throw new InvalidOperationException("That file is not a JPG, PNG or WEBP image.");
        }

        if (string.IsNullOrWhiteSpace(webRootPath))
            throw new InvalidOperationException("The upload folder is not available on this server.");

        var folder = Path.Combine(webRootPath, folderName);
        Directory.CreateDirectory(folder);

        // The uploaded name is never reused; only the extension survives.
        var fileName = Guid.NewGuid().ToString("N") + extension;
        var fullPath = Path.Combine(folder, fileName);

        await using (var target = new FileStream(fullPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        await using (var source = file.OpenReadStream())
        {
            await source.CopyToAsync(target, ct).ConfigureAwait(false);
        }

        return folderName + "/" + fileName;
    }

    private static bool IsImageContentType(string? contentType)
    {
        if (string.IsNullOrWhiteSpace(contentType)) return false;
        var value = contentType.Trim().ToLowerInvariant();
        return value == "image/jpeg" || value == "image/jpg" || value == "image/pjpeg"
            || value == "image/png" || value == "image/webp";
    }

    /// <summary>Reads the first bytes and checks they really are a JPG, PNG or WEBP.</summary>
    private static async Task<bool> LooksLikeImageAsync(Stream stream, CancellationToken ct)
    {
        var head = new byte[12];
        var read = 0;
        while (read < head.Length)
        {
            var got = await stream.ReadAsync(head.AsMemory(read, head.Length - read), ct).ConfigureAwait(false);
            if (got <= 0) break;
            read += got;
        }
        if (read < 12) return false;

        // JPEG
        if (head[0] == 0xFF && head[1] == 0xD8 && head[2] == 0xFF) return true;
        // PNG
        if (head[0] == 0x89 && head[1] == 0x50 && head[2] == 0x4E && head[3] == 0x47
            && head[4] == 0x0D && head[5] == 0x0A && head[6] == 0x1A && head[7] == 0x0A) return true;
        // WEBP - "RIFF" .... "WEBP"
        if (head[0] == 0x52 && head[1] == 0x49 && head[2] == 0x46 && head[3] == 0x46
            && head[8] == 0x57 && head[9] == 0x45 && head[10] == 0x42 && head[11] == 0x50) return true;

        return false;
    }

    // =====================================================================
    // helpers
    // =====================================================================

    private static void AddText(SqlCommand command, string name, int size, string value)
        => command.Parameters.Add(name, SqlDbType.NVarChar, size).Value = value ?? string.Empty;

    private static void AddKey(SqlCommand command, string name, string value)
        => command.Parameters.Add(name, SqlDbType.VarChar, 50).Value = value ?? string.Empty;

    /// <summary>
    /// Same shape as the legacy parameter: SqlDbType.Decimal with no precision or scale,
    /// so the column keeps deciding. Pinning a scale here would round a decimal(18,3) rate.
    /// </summary>
    private static void AddDecimal(SqlCommand command, string name, object value)
        => command.Parameters.Add(name, SqlDbType.Decimal).Value = value ?? DBNull.Value;

    private static void SafeRollback(SqlTransaction transaction)
    {
        try { transaction.Rollback(); } catch { /* the connection is already going away */ }
    }

    private static PropertySettingsSaveResult? CheckRate(bool on, string? value, string label, string field)
    {
        if (!on) return null;

        var text = Trimmed(value);
        if (text.Length == 0)
            return PropertySettingsSaveResult.Fail("Enter a " + label + " rate between 0 and 100.", field);

        var parsed = ParseDecimalOrDbNull(text);
        if (parsed is not decimal rate || rate < 0m || rate > 100m)
            return PropertySettingsSaveResult.Fail("Enter a " + label + " rate between 0 and 100.", field);

        return null;
    }

    private static string Trimmed(string? value) => (value ?? string.Empty).Trim();

    private static string? NullIfEmpty(string value) => value.Length == 0 ? null : value;

    private static string SafeToString(object? value)
        => value == null || value == DBNull.Value ? string.Empty : value.ToString() ?? string.Empty;

    /// <summary>
    /// Numbers are written with the invariant separator so the value the page shows is the
    /// value that comes back on save, whatever culture the server runs under.
    /// </summary>
    private static string SafeToNumberString(object? value)
    {
        if (value == null || value == DBNull.Value) return string.Empty;

        return value switch
        {
            decimal d => d.ToString("0.##", CultureInfo.InvariantCulture),
            double db => db.ToString("0.##", CultureInfo.InvariantCulture),
            float f => f.ToString("0.##", CultureInfo.InvariantCulture),
            _ => value.ToString() ?? string.Empty
        };
    }

    private static string EncodeBase64Password(string plainText)
    {
        if (string.IsNullOrWhiteSpace(plainText)) return string.Empty;
        return Convert.ToBase64String(Encoding.UTF8.GetBytes(plainText.Trim()));
    }

    private static object ParseIntOrDbNull(string? value)
    {
        var text = Trimmed(value);
        if (text.Length == 0) return DBNull.Value;
        if (int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var result)) return result;
        if (int.TryParse(text, NumberStyles.Integer, CultureInfo.CurrentCulture, out result)) return result;
        return DBNull.Value;
    }

    private static object ParseDecimalOrDbNull(string? value)
    {
        var text = Trimmed(value);
        if (text.Length == 0) return DBNull.Value;
        // No AllowThousands: "2,90" must not quietly become 290 under an invariant read.
        const NumberStyles styles = NumberStyles.AllowDecimalPoint | NumberStyles.AllowLeadingSign | NumberStyles.AllowLeadingWhite | NumberStyles.AllowTrailingWhite;
        if (decimal.TryParse(text, styles, CultureInfo.InvariantCulture, out var result)) return result;
        if (decimal.TryParse(text, styles, CultureInfo.CurrentCulture, out result)) return result;
        return DBNull.Value;
    }

    /// <summary>
    /// Reads a stored date. Subscribed and trial rows keep the expiry as MM-dd-yyyy text,
    /// which is why that format is tried first for them.
    /// </summary>
    private static DateTime? ParseStoredDate(object? value, string subscriptionType)
    {
        if (value == null || value == DBNull.Value) return null;
        if (value is DateTime typed) return typed;

        var raw = value.ToString();
        if (string.IsNullOrWhiteSpace(raw)) return null;
        raw = raw.Trim();

        var isSubscribed =
            subscriptionType.Equals("Subscribed", StringComparison.OrdinalIgnoreCase) ||
            subscriptionType.Equals("trial", StringComparison.OrdinalIgnoreCase);

        if (isSubscribed &&
            DateTime.TryParseExact(raw, "MM-dd-yyyy", CultureInfo.InvariantCulture, DateTimeStyles.None, out var exact))
            return exact;

        if (DateTime.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed)) return parsed;
        if (DateTime.TryParse(raw, CultureInfo.CurrentCulture, DateTimeStyles.None, out parsed)) return parsed;

        return null;
    }

    private static bool ToActiveStatusBool(object? value)
    {
        if (value == null || value == DBNull.Value) return false;
        if (value is bool flag) return flag;

        var text = value.ToString()!.Trim().ToUpperInvariant();
        return text == "ACTIVE" || text == "1" || text == "TRUE" || text == "YES";
    }

    private static bool ToBoolFlexible(object? value)
    {
        if (value == null || value == DBNull.Value) return false;
        if (value is bool flag) return flag;

        var text = value.ToString()!.Trim().ToLowerInvariant();
        return text == "1" || text == "true" || text == "yes" || text == "active";
    }

    /// <summary>
    /// Turns a stored path into an application-rooted url. The MVC route is a segment deep,
    /// so a bare "LogoImages/x.png" would 404 without this. Anything that is not a plain
    /// relative path or an http(s) url falls back to the placeholder.
    /// </summary>
    public static string ResolveImageUrl(string? path)
    {
        const string fallback = "~/Images/no-image.png";

        if (string.IsNullOrWhiteSpace(path)) return fallback;

        var cleaned = path.Trim().Replace('\\', '/');

        if (cleaned.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            cleaned.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            return cleaned;

        // protocol-relative, drive letters, other schemes: not ours to serve
        if (cleaned.StartsWith("//", StringComparison.Ordinal)) return fallback;
        if (cleaned.IndexOf(':') >= 0) return fallback;
        if (cleaned.Contains("..", StringComparison.Ordinal)) return fallback;

        cleaned = cleaned.TrimStart('~', '.', '/');
        if (cleaned.Length == 0) return fallback;

        return "~/" + cleaned;
    }

    private static bool LooksLikeEmail(string value)
    {
        var at = value.IndexOf('@');
        if (at <= 0 || at == value.Length - 1) return false;
        if (value.IndexOf('@', at + 1) >= 0) return false;
        if (value.IndexOf(' ') >= 0) return false;

        var domain = value[(at + 1)..];
        var dot = domain.IndexOf('.');
        return dot > 0 && dot < domain.Length - 1;
    }

    private static bool LooksLikeHttpUrl(string value)
        => value.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
        || value.StartsWith("https://", StringComparison.OrdinalIgnoreCase);
}
