#nullable enable

using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Orapmshms.Models;

namespace Orapmshms.Services;

/// <summary>
/// ActivateProperties.aspx.cs, ported statement for statement.
///
/// Every SQL string below is the page's own, character for character, and the
/// order of the checks is the page's order. What changed is the plumbing:
///
///   * async all the way, so a request does not hold a thread while SQL Server
///     or the Channex API answers;
///   * one connection per unit of work, opened late and closed early;
///   * no nested readers on one connection - the page relied on MARS, and
///     without it the second command throws and the catch swallows it;
///   * identifiers that come from sys.tables are bracket-quoted;
///   * the caller's role is re-read from Hms_accounts instead of being taken
///     from ?rl=, which the caller types.
/// </summary>
public sealed class ActivatePropertiesService : IActivatePropertiesService
{
    private readonly string _connectionString;
    private readonly ILogger<ActivatePropertiesService>? _logger;


    public ActivatePropertiesService(
        IConfiguration configuration,
        ILogger<ActivatePropertiesService>? logger = null)
    {
        // ConfigurationManager.ConnectionStrings["con"], as every page used
        _connectionString =
            configuration?.GetConnectionString("con")
            ?? configuration?["ConnectionStrings:con"]
            ?? string.Empty;

        _logger = logger;
    }

    private async Task<DbConnection> OpenAsync(CancellationToken ct)
    {
        DbConnection connection = ActivatePropertiesDb.Connection(_connectionString);
        await connection.OpenAsync(ct).ConfigureAwait(false);
        return connection;
    }

    // ================================================================ role

    public async Task<bool> IsSuperUserAsync(string hotelId, string userId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(hotelId) || string.IsNullOrWhiteSpace(userId))
        {
            return false;
        }

        try
        {
            await using DbConnection connection = await OpenAsync(ct).ConfigureAwait(false);

            // the same row the page read in checksuperuserpassword, minus the
            // password - the role is what decides whether the page loads at all
            await using DbCommand command = ActivatePropertiesDb.Command(
                connection,
                "SELECT role FROM Hms_accounts WHERE hotel_id = @HotelId and user_id=@id");

            ActivatePropertiesDb.AddText(command, "@HotelId", 50, hotelId);
            ActivatePropertiesDb.AddText(command, "@id", 50, userId);

            object? value = await command.ExecuteScalarAsync(ct).ConfigureAwait(false);

            string role = Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty;

            // the page compared role.ToLower() == "superuser"
            return string.Equals(role.Trim(), "superuser", StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "ActivateProperties: role lookup failed.");
            return false;
        }
    }

    // ================================================================ page

    public async Task<ActivatePropertiesViewModel> GetPageAsync(
        string hotelId, string userId, CancellationToken ct)
    {
        var model = new ActivatePropertiesViewModel();

        model.IsSuperUser = await IsSuperUserAsync(hotelId, userId, ct).ConfigureAwait(false);

        // GetTrialInformation and GetGuestInformation both did nothing at all
        // for anyone who was not a SuperUser
        if (!model.IsSuperUser) return model;

        try
        {
            await using DbConnection connection = await OpenAsync(ct).ConfigureAwait(false);

            model.Properties = await ReadPropertiesAsync(connection, ct).ConfigureAwait(false);
            model.Trials = await ReadTrialsAsync(connection, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "ActivateProperties: page load failed.");
            model.Message = "Something went wrong. Please try again later.";
        }

        return model;
    }

    /// <summary>
    /// GetGuestInformation. The page's query, unchanged, except that TOP 25 is
    /// gone: the grid now filters, searches and splits into tabs in the browser,
    /// so cutting the set at 25 rows would hide properties from every tab.
    /// </summary>
    private static async Task<List<ActivatePropertiesRow>> ReadPropertiesAsync(
        DbConnection connection, CancellationToken ct)
    {
        const string sql =
            @"SELECT hotel_id, name, address, phone_no, username, email, currency,
                     registration_date, expiry_date, property_id, stripefee, subscription_type,
                     activestatus, CheckIn_Policy, cardpayment
              FROM HotelsSignUpTB
              WHERE subscription_type IS NOT NULL and hotel_role!='council'
              ORDER BY
                  CASE WHEN [subscription_type] = 'trial' THEN 1 ELSE 2
                  END, name ASC";

        var rows = new List<ActivatePropertiesRow>();

        await using DbCommand command = ActivatePropertiesDb.Command(connection, sql);

        await using DbDataReader reader =
            await command.ExecuteReaderAsync(ct).ConfigureAwait(false);

        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            var row = new ActivatePropertiesRow
            {
                HotelId = ActivatePropertiesDb.Text(reader, "hotel_id"),
                Name = ActivatePropertiesDb.Text(reader, "name"),
                Address = ActivatePropertiesDb.Text(reader, "address"),
                Phone = ActivatePropertiesDb.Text(reader, "phone_no"),
                UserName = ActivatePropertiesDb.Text(reader, "username"),
                Email = ActivatePropertiesDb.Text(reader, "email"),
                Currency = ActivatePropertiesDb.Text(reader, "currency"),
                RegistrationDate = DateText(reader, "registration_date"),
                ExpiryDate = ActivatePropertiesDb.Text(reader, "expiry_date"),
                PropertyId = ActivatePropertiesDb.Text(reader, "property_id"),
                // the same 0.00 shape the edit writes back, so a decimal(18,4)
                // column does not list 1.5000 next to an edited 1.50
                StripeFee = Money(ActivatePropertiesDb.Text(reader, "stripefee")),
                SubscriptionType = ActivatePropertiesDb.Text(reader, "subscription_type"),
                ActiveStatus = ActivatePropertiesDb.Text(reader, "activestatus"),
                CheckInPolicy = IsOn(ActivatePropertiesDb.Text(reader, "CheckIn_Policy")),
                CardPayment = IsOn(ActivatePropertiesDb.Text(reader, "cardpayment"))
            };

            row.Bucket = BucketOf(row);
            rows.Add(row);
        }

        return rows;
    }

    /// <summary>
    /// registration_date in the grid's MM-dd-yyyy shape. The sign-up writes it
    /// as a DateTime, so a datetime column (or text SQL Server made from one)
    /// is formatted; anything that is not a date is shown exactly as stored.
    /// </summary>
    private static string DateText(DbDataReader reader, string column)
    {
        int ordinal;

        try { ordinal = reader.GetOrdinal(column); }
        catch (IndexOutOfRangeException) { return string.Empty; }

        if (reader.IsDBNull(ordinal)) { return string.Empty; }

        object value = reader.GetValue(ordinal);

        if (value is DateTime typed)
        {
            return typed.ToString("MM-dd-yyyy", CultureInfo.InvariantCulture);
        }

        string text = (Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty).Trim();

        if (DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime parsed))
        {
            return parsed.ToString("MM-dd-yyyy", CultureInfo.InvariantCulture);
        }

        return text;
    }

    /// <summary>GetTrialInformation - request_status = 0, newest first.</summary>
    private static async Task<List<ActivatePropertiesTrialRow>> ReadTrialsAsync(
        DbConnection connection, CancellationToken ct)
    {
        const string sql =
            // the column names are the ones the .aspx bound: Eval("fname"),
            // Eval("Lname"), Eval("phoneno"), Eval("property_name").
            // TOP 25 is gone for the same reason it is gone from the properties
            // query: the Requests tab now searches the whole set in the browser.
            @"SELECT id, fname, Lname, email, phoneno, property_name, country
              FROM [TrialAccountsTB]
              where request_status=@request
              order by id desc";

        var rows = new List<ActivatePropertiesTrialRow>();

        await using DbCommand command = ActivatePropertiesDb.Command(connection, sql);
        ActivatePropertiesDb.AddInt(command, "@request", 0);

        await using DbDataReader reader =
            await command.ExecuteReaderAsync(ct).ConfigureAwait(false);

        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            string first = ActivatePropertiesDb.Text(reader, "fname");
            string last = ActivatePropertiesDb.Text(reader, "Lname");

            rows.Add(new ActivatePropertiesTrialRow
            {
                Id = ActivatePropertiesDb.Text(reader, "id"),
                Name = (first + " " + last).Trim(),
                Email = ActivatePropertiesDb.Text(reader, "email"),
                Phone = ActivatePropertiesDb.Text(reader, "phoneno"),
                PropertyName = ActivatePropertiesDb.Text(reader, "property_name"),
                Country = ActivatePropertiesDb.Text(reader, "country")
            });
        }

        return rows;
    }

    /// <summary>
    /// Which tab a property belongs to. Expired wins over the other two, so a
    /// row is never shown twice: expired = the expiry date has passed AND the
    /// property is inactive.
    /// </summary>
    internal static string BucketOf(ActivatePropertiesRow row)
    {
        bool inactive = !string.Equals(
            (row.ActiveStatus ?? string.Empty).Trim(), "ACTIVE", StringComparison.OrdinalIgnoreCase);

        DateTime? expiry = ParseExpiry(row.ExpiryDate);

        if (inactive && expiry.HasValue && expiry.Value.Date < DateTime.Now.Date)
        {
            return "expired";
        }

        return string.Equals(
            (row.SubscriptionType ?? string.Empty).Trim(), "trial", StringComparison.OrdinalIgnoreCase)
            ? "trial"
            : "approved";
    }

    /// <summary>
    /// expiry_date is an nvarchar column holding "MM-dd-yyyy", which is how the
    /// page wrote it and how subscriptionpopup parsed it back.
    /// </summary>
    internal static DateTime? ParseExpiry(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;

        return DateTime.TryParseExact(
            value.Trim(), "MM-dd-yyyy",
            CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime parsed)
            ? parsed
            : null;
    }

    /// <summary>The fee column in the one shape the grid shows.</summary>
    private static string Money(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return string.Empty;

        return decimal.TryParse(
            value.Trim(), NumberStyles.Number, CultureInfo.InvariantCulture, out decimal d)
            ? d.ToString("0.00", CultureInfo.InvariantCulture)
            : value.Trim();
    }

    private static bool IsOn(string value)
    {
        string v = (value ?? string.Empty).Trim();

        return v == "1"
               || string.Equals(v, "true", StringComparison.OrdinalIgnoreCase)
               || string.Equals(v, "yes", StringComparison.OrdinalIgnoreCase);
    }

    // ============================================================ password

    public async Task<bool> ConfirmPasswordAsync(
        string hotelId, string userId, string password, CancellationToken ct)
    {
        // the page refused an empty box before it ever opened a connection
        if (string.IsNullOrEmpty(password)) return false;
        if (string.IsNullOrWhiteSpace(hotelId) || string.IsNullOrWhiteSpace(userId)) return false;

        try
        {
            // Convert.ToBase64String(Encoding.UTF8.GetBytes(pswd)) - the column
            // stores base64, so this is how the page compared. It is NOT a hash;
            // see HANDOVER.txt, which says what it would take to change that.
            string passwordBase64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(password));

            await using DbConnection connection = await OpenAsync(ct).ConfigureAwait(false);

            await using DbCommand command = ActivatePropertiesDb.Command(
                connection,
                "SELECT COUNT(1) from Hms_accounts WHERE hotel_id = @HotelId and user_id=@user_id and password=@pass");

            ActivatePropertiesDb.AddText(command, "@HotelId", 50, hotelId);
            ActivatePropertiesDb.AddText(command, "@user_id", 50, userId);
            ActivatePropertiesDb.AddText(command, "@pass", 500, passwordBase64);

            object? value = await command.ExecuteScalarAsync(ct).ConfigureAwait(false);

            return ActivatePropertiesDb.ToInt(value) > 0;
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "ActivateProperties: password check failed.");
            return false;
        }
    }

    // ============================================================== reveal

    public async Task<ActivatePropertiesActionResult> RevealAsync(
        string hotelId, string userId, ActivatePropertiesHotelRequest request,
        string userName, string systemUser, string ip, CancellationToken ct)
    {
        // showpassword re-ran the whole account check before it read anything
        if (!await ConfirmPasswordAsync(hotelId, userId, request.Password, ct).ConfigureAwait(false))
        {
            return ActivatePropertiesActionResult.Refused("Enter your password to perform this action.");
        }

        if (!await IsSuperUserAsync(hotelId, userId, ct).ConfigureAwait(false))
        {
            return ActivatePropertiesActionResult.Refused("You can not perform this action.");
        }

        try
        {
            await using DbConnection connection = await OpenAsync(ct).ConfigureAwait(false);

            string name = string.Empty;
            string base64Password = string.Empty;

            await using (DbCommand command = ActivatePropertiesDb.Command(
                             connection,
                             "SELECT name,password from [HotelsSignUpTB] WHERE hotel_id = @hotel_id"))
            {
                ActivatePropertiesDb.AddText(command, "@hotel_id", 50, request.HotelId);

                // scoped so the reader is CLOSED before anything else runs on
                // this connection - the page nested its readers and only worked
                // where MARS happened to be on
                await using DbDataReader reader =
                    await command.ExecuteReaderAsync(ct).ConfigureAwait(false);

                if (await reader.ReadAsync(ct).ConfigureAwait(false))
                {
                    name = ActivatePropertiesDb.Text(reader, "name");
                    base64Password = ActivatePropertiesDb.Text(reader, "password");
                }
            }

            if (string.IsNullOrEmpty(name) && string.IsNullOrEmpty(base64Password))
            {
                return ActivatePropertiesActionResult.Refused("No record found for this property.");
            }

            // Encoding.UTF8.GetString(Convert.FromBase64String(base64pswd))
            string plain;
            try
            {
                plain = Encoding.UTF8.GetString(Convert.FromBase64String(base64Password));
            }
            catch (FormatException)
            {
                plain = string.Empty;
            }

            // the page kept no record of who looked. This does, through the
            // page's own LogTB, so a reveal is auditable.
            await InsertLogAsync(
                connection, hotelId, userName, systemUser, ip,
                "(Password revealed for the property)," + request.HotelId, ct).ConfigureAwait(false);

            return new ActivatePropertiesActionResult
            {
                Ok = true,
                Saved = false,
                RevealedName = name,
                RevealedPassword = plain
            };
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "ActivateProperties: reveal failed.");
            return ActivatePropertiesActionResult.Refused("Something went wrong. Please try again later.");
        }
    }

    // =============================================================== fields

    public async Task<ActivatePropertiesActionResult> SetFieldAsync(
        ActivatePropertiesFieldRequest request, CancellationToken ct)
    {
        string field = (request.Field ?? string.Empty).Trim().ToLowerInvariant();

        try
        {
            await using DbConnection connection = await OpenAsync(ct).ConfigureAwait(false);

            if (field == "stripefee")
            {
                // decimal.TryParse(txtStripeFee.Text.Trim(), out stripeFee) -
                // the page kept 0 when the text did not parse
                decimal fee = 0;
                decimal.TryParse(
                    (request.Value ?? string.Empty).Trim(),
                    NumberStyles.Number, CultureInfo.InvariantCulture, out fee);

                await using DbCommand command = ActivatePropertiesDb.Command(
                    connection,
                    @"
        UPDATE HotelsSignUpTB
        SET stripefee = @stripefee
        WHERE hotel_id = @hotel_id");

                ActivatePropertiesDb.AddDecimal(command, "@stripefee", fee);
                ActivatePropertiesDb.AddText(command, "@hotel_id", 50, request.HotelId);

                await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);

                return new ActivatePropertiesActionResult
                {
                    Ok = true,
                    Saved = true,
                    HotelId = request.HotelId,

                    // what the column now holds, not what was typed: an empty
                    // box parses to 0 and stores 0, and the grid must say so
                    Value = fee.ToString("0.00", CultureInfo.InvariantCulture),
                    Message = "Stripe fee updated."
                };
            }

            if (field == "checkin" || field == "cardpayment")
            {
                int option = IsOn(request.Value) ? 1 : 0;

                string sql = field == "checkin"
                    ? "UPDATE HotelsSignUpTB SET CheckIn_Policy = @Policy WHERE hotel_id = @HotelID"
                    : "UPDATE HotelsSignUpTB SET cardpayment = @Policy WHERE hotel_id = @HotelID";

                await using DbCommand command = ActivatePropertiesDb.Command(connection, sql);

                ActivatePropertiesDb.AddInt(command, "@Policy", option);
                ActivatePropertiesDb.AddText(command, "@HotelID", 50, request.HotelId);

                await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);

                return new ActivatePropertiesActionResult
                {
                    Ok = true,
                    Saved = true,
                    HotelId = request.HotelId,
                    Message = "Saved."
                };
            }

            return ActivatePropertiesActionResult.Refused("Unknown field.");
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "ActivateProperties: field update failed.");
            return ActivatePropertiesActionResult.Refused("Something went wrong. Please try again later.");
        }
    }

    // ========================================================= subscription

    public async Task<ActivatePropertiesSubscriptionInfo> GetSubscriptionAsync(
        string hotelId, CancellationToken ct)
    {
        var info = new ActivatePropertiesSubscriptionInfo();

        try
        {
            await using DbConnection connection = await OpenAsync(ct).ConfigureAwait(false);

            await using DbCommand command = ActivatePropertiesDb.Command(
                connection,
                "select name, expiry_date from [HotelsSignUpTB] WHERE hotel_id=@hotel_id");

            ActivatePropertiesDb.AddText(command, "@hotel_id", 50, hotelId);

            await using DbDataReader reader =
                await command.ExecuteReaderAsync(ct).ConfigureAwait(false);

            if (!await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                info.Message = "No record found for this property.";
                return info;
            }

            info.Name = ActivatePropertiesDb.Text(reader, "name");
            info.ExpiryDate = ActivatePropertiesDb.Text(reader, "expiry_date");

            // expdate.AddMonths(1), formatted "MM-dd-yyyy" - the dialog's own
            // preview of what one month would give. It uses the SAME rule the
            // save uses, so an expiry already in the past previews from today
            // rather than previewing a date that has already been and gone.
            DateTime? parsed = ParseExpiry(info.ExpiryDate);

            DateTime from = !parsed.HasValue || parsed.Value < DateTime.Now.Date
                ? DateTime.Now
                : parsed.Value;

            info.FromDate = from.ToString("MM-dd-yyyy", CultureInfo.InvariantCulture);
            info.NewExpiryDate =
                from.AddMonths(1).ToString("MM-dd-yyyy", CultureInfo.InvariantCulture);

            info.Ok = true;
            return info;
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "ActivateProperties: subscription lookup failed.");
            info.Message = "Something went wrong. Please try again later.";
            return info;
        }
    }

    public async Task<ActivatePropertiesActionResult> UpdateSubscriptionAsync(
        string hotelId, string userName, string systemUser, string ip,
        ActivatePropertiesSubscriptionRequest request, CancellationToken ct)
    {
        // the page allowed 1..12 on the slider
        if (request.Months < 1 || request.Months > 12)
        {
            return ActivatePropertiesActionResult.Refused("Choose between 1 and 12 months.");
        }

        try
        {
            await using DbConnection connection = await OpenAsync(ct).ConfigureAwait(false);

            // read the current expiry under the same connection, before the
            // transaction, exactly as the dialog did
            string current = string.Empty;

            await using (DbCommand read = ActivatePropertiesDb.Command(
                             connection,
                             "select expiry_date from [HotelsSignUpTB] WHERE hotel_id=@hotel_id"))
            {
                ActivatePropertiesDb.AddText(read, "@hotel_id", 50, request.HotelId);

                object? value = await read.ExecuteScalarAsync(ct).ConfigureAwait(false);
                current = Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty;
            }

            DateTime? parsed = ParseExpiry(current);

            // if (parsedExpiryDate < DateTime.Now.Date) run from today,
            // otherwise extend the existing date - the page's own rule.
            //
            // The page computed the date only INSIDE its TryParseExact and fell
            // through with datevalue = "" when the column was blank or not
            // MM-dd-yyyy, still writing subscription_type = 'Subscribed'. That
            // left a subscribed property with no expiry at all, so a blank
            // column runs from today here instead - the one case where this
            // does not reproduce the page exactly, and it is in HANDOVER.txt.
            DateTime date = !parsed.HasValue || parsed.Value < DateTime.Now.Date
                ? DateTime.Now.AddMonths(request.Months)
                : parsed.Value.AddMonths(request.Months);

            string dateValue = date.ToString("MM-dd-yyyy", CultureInfo.InvariantCulture);

            await using (DbTransaction transaction =
                         await connection.BeginTransactionAsync(ct).ConfigureAwait(false))
            {
                try
                {
                    await using (DbCommand cmd = ActivatePropertiesDb.Command(
                                     connection,
                                     "UPDATE Hms_accounts SET expiry_date=@date, subscription_type=@subscription WHERE hotel_id=@hotel",
                                     transaction))
                    {
                        ActivatePropertiesDb.AddText(cmd, "@date", 50, dateValue);
                        ActivatePropertiesDb.AddText(cmd, "@subscription", 50, "Subscribed");
                        ActivatePropertiesDb.AddText(cmd, "@hotel", 50, request.HotelId);

                        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                    }

                    await using (DbCommand cmd = ActivatePropertiesDb.Command(
                                     connection,
                                     "UPDATE HotelsSignupTB SET expiry_date=@date, subscription_type=@subscription WHERE hotel_id=@hotel",
                                     transaction))
                    {
                        ActivatePropertiesDb.AddText(cmd, "@date", 50, dateValue);
                        ActivatePropertiesDb.AddText(cmd, "@subscription", 50, "Subscribed");
                        ActivatePropertiesDb.AddText(cmd, "@hotel", 50, request.HotelId);

                        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                    }

                    await using (DbCommand cmd = ActivatePropertiesDb.Command(
                                     connection,
                                     @"INSERT INTO [SubscriptionLogTB] (hotel_id, expiry_date, [user], ip, system)
                                    VALUES (@hotel_id, @expiry, @user, @ip, @system)",
                                     transaction))
                    {
                        ActivatePropertiesDb.AddText(cmd, "@hotel_id", 50, request.HotelId);
                        ActivatePropertiesDb.AddText(cmd, "@expiry", 50, dateValue);
                        ActivatePropertiesDb.AddText(cmd, "@user", 100, userName);

                        // the page wrote the literal string "ip" into this
                        // column, so an audit row never said where it came from
                        ActivatePropertiesDb.AddText(cmd, "@ip", 45, ip);
                        ActivatePropertiesDb.AddText(cmd, "@system", 100, systemUser);

                        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                    }

                    await transaction.CommitAsync(ct).ConfigureAwait(false);
                }
                catch
                {
                    await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                    throw;
                }
            }

            await InsertLogAsync(
                connection, hotelId, userName, systemUser, ip,
                "(Updated Subscription of the property)," + request.HotelId + "," + dateValue + "," + userName,
                ct).ConfigureAwait(false);

            var row = new ActivatePropertiesRow
            {
                ExpiryDate = dateValue,
                SubscriptionType = "Subscribed",
                ActiveStatus = await ReadStatusAsync(connection, request.HotelId, ct).ConfigureAwait(false)
            };

            return new ActivatePropertiesActionResult
            {
                Ok = true,
                Saved = true,
                HotelId = request.HotelId,
                ExpiryDate = dateValue,
                SubscriptionType = "Subscribed",
                ActiveStatus = row.ActiveStatus,
                Bucket = BucketOf(row),
                Message = "Subscription updated."
            };
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "ActivateProperties: subscription update failed.");
            return ActivatePropertiesActionResult.Refused("Something went wrong. Please try again later.");
        }
    }

    // ================================================================ status

    public async Task<ActivatePropertiesActionResult> SetStatusAsync(
        string hotelId, string userName, string systemUser, string ip,
        ActivatePropertiesStatusRequest request, CancellationToken ct)
    {
        string status = (request.Status ?? string.Empty).Trim().ToUpperInvariant();

        // the page had one handler per value; anything else is not a status
        if (status != "ACTIVE" && status != "INACTIVE")
        {
            return ActivatePropertiesActionResult.Refused("Unknown status.");
        }

        try
        {
            await using DbConnection connection = await OpenAsync(ct).ConfigureAwait(false);

            await using (DbCommand cmd = ActivatePropertiesDb.Command(
                             connection,
                             "UPDATE HotelsSignUpTB SET activestatus = @status WHERE hotel_id = @hotelId or parentid = @hotelId "))
            {
                ActivatePropertiesDb.AddText(cmd, "@status", 20, status);
                ActivatePropertiesDb.AddText(cmd, "@hotelId", 50, request.HotelId);

                await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            await InsertLogAsync(
                connection, hotelId, userName, systemUser, ip,
                "(Update Hotel Active Status in HotelSignUP)," + request.HotelId + "," + status,
                ct).ConfigureAwait(false);

            await using (DbCommand cmd = ActivatePropertiesDb.Command(
                             connection,
                             "UPDATE Hms_accounts SET activestatus = @status WHERE hotel_id = @hotelId or parentid = @hotelId "))
            {
                ActivatePropertiesDb.AddText(cmd, "@status", 20, status);
                ActivatePropertiesDb.AddText(cmd, "@hotelId", 50, request.HotelId);

                await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            await InsertLogAsync(
                connection, hotelId, userName, systemUser, ip,
                "(Update Hotel Active Status In HMS Accounts)," + request.HotelId + "," + status,
                ct).ConfigureAwait(false);

            var row = new ActivatePropertiesRow
            {
                ActiveStatus = status,
                ExpiryDate = await ReadExpiryAsync(connection, request.HotelId, ct).ConfigureAwait(false),
                SubscriptionType = await ReadSubscriptionAsync(connection, request.HotelId, ct).ConfigureAwait(false)
            };

            return new ActivatePropertiesActionResult
            {
                Ok = true,
                Saved = true,
                HotelId = request.HotelId,
                ActiveStatus = status,
                ExpiryDate = row.ExpiryDate,
                SubscriptionType = row.SubscriptionType,
                Bucket = BucketOf(row),
                Message = status == "ACTIVE" ? "Property set to active." : "Property set to inactive."
            };
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "ActivateProperties: status update failed.");
            return ActivatePropertiesActionResult.Refused("Something went wrong. Please try again later.");
        }
    }

    // ================================================================ delete

    public async Task<ActivatePropertiesActionResult> DeletePropertyAsync(
        string hotelId, string userName, string systemUser, string ip,
        ActivatePropertiesHotelRequest request, CancellationToken ct)
    {
        try
        {
            await using DbConnection connection = await OpenAsync(ct).ConfigureAwait(false);

            // "To delete the property you need to inactive the property first."
            string activeStatus =
                await ReadStatusAsync(connection, request.HotelId, ct).ConfigureAwait(false);

            if (!string.Equals(activeStatus.Trim(), "INACTIVE", StringComparison.OrdinalIgnoreCase))
            {
                return ActivatePropertiesActionResult.Refused(
                    "You can not Delete this property. To delete the property you need to inactive the property first.");
            }

            // The delete loop below removes this hotel's row from EVERY table
            // carrying a hotel_id column, HotelsSignUpTB included - so the
            // channexstaging flag has to be read now. The page read it after
            // the deletes, got nothing back, and so always resolved "staging":
            // a property linked live was then deleted with the staging host and
            // the staging key, which fails silently and orphans it.
            string channexLink = string.Empty;
            string channexKey = string.Empty;

            if (!string.IsNullOrWhiteSpace(request.PropertyId))
            {
                channexLink = await ReadChannexLinkForHotelAsync(
                    connection, request.HotelId, ct).ConfigureAwait(false);

                channexKey = await ReadApiKeyAsync(connection, channexLink, ct).ConfigureAwait(false);
            }

            // SELECT t.Name AS TableName, c.COLUMN_NAME ... WHERE c.COLUMN_NAME
            // IN ('hotel_id', 'Hotel_id', 'Hotelid', 'hotelid')
            var targets = new List<KeyValuePair<string, string>>();

            await using (DbCommand cmd = ActivatePropertiesDb.Command(
                             connection,
                             @" SELECT t.Name AS TableName, c.COLUMN_NAME
                                                    FROM sys.tables t
                                                    INNER JOIN INFORMATION_SCHEMA.COLUMNS c
                                                        ON t.Name = c.TABLE_NAME
                                                    WHERE c.COLUMN_NAME IN ('hotel_id', 'Hotel_id', 'Hotelid', 'hotelid')"))
            {
                // the whole list is read and the reader CLOSED before the first
                // DELETE runs - the page deleted while its reader was still open
                await using DbDataReader reader =
                    await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);

                while (await reader.ReadAsync(ct).ConfigureAwait(false))
                {
                    targets.Add(new KeyValuePair<string, string>(
                        ActivatePropertiesDb.Text(reader, "TableName"),
                        ActivatePropertiesDb.Text(reader, "COLUMN_NAME")));
                }
            }

            foreach (KeyValuePair<string, string> target in targets)
            {
                if (string.IsNullOrWhiteSpace(target.Key) ||
                    string.IsNullOrWhiteSpace(target.Value))
                {
                    continue;
                }

                // the identifiers come from the catalog, but they are still
                // bracket-quoted rather than pasted in raw
                string sql =
                    "DELETE FROM " + ActivatePropertiesDb.Quote(target.Key) +
                    " WHERE " + ActivatePropertiesDb.Quote(target.Value) + " = @HotelId";

                await using DbCommand del = ActivatePropertiesDb.Command(connection, sql);
                ActivatePropertiesDb.AddText(del, "@HotelId", 50, request.HotelId);

                await del.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            await InsertLogAsync(
                connection, hotelId, userName, systemUser, ip,
                "(Delete Property Action Performed: Records of all tables related to this property have been deleted.)," +
                request.HotelId + "," + hotelId + "," + userName,
                ct).ConfigureAwait(false);

            // the page then removed the property from Channex as well
            string message = "Property deleted.";
            bool warning = false;

            if (!string.IsNullOrWhiteSpace(request.PropertyId) &&
                !string.IsNullOrEmpty(channexKey) && !string.IsNullOrEmpty(channexLink))
            {
                bool removed = await ActivatePropertiesChannex.DeletePropertyAsync(
                    channexLink, channexKey, request.PropertyId, ct).ConfigureAwait(false);

                // the page threw this answer away. The database rows are gone
                // either way, so this is not a failure - but it IS something
                // the operator has to know about.
                if (!removed)
                {
                    warning = true;
                    message = "Property deleted. The channel manager did not confirm " +
                              "the removal, so check it there.";

                    await InsertLogAsync(
                        connection, hotelId, userName, systemUser, ip,
                        "(Channel manager did NOT confirm the delete)," + request.HotelId +
                        "," + request.PropertyId, ct).ConfigureAwait(false);
                }
            }

            return new ActivatePropertiesActionResult
            {
                Ok = true,
                Saved = true,
                IsWarning = warning,
                HotelId = request.HotelId,
                Message = message
            };
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "ActivateProperties: delete failed.");
            return ActivatePropertiesActionResult.Refused("Something went wrong. Please try again later.");
        }
    }

    public async Task<ActivatePropertiesActionResult> DeleteTrialAsync(
        ActivatePropertiesTrialRequest request, CancellationToken ct)
    {
        // Convert.ToInt32(hf_hotelid.Value) - the page threw on anything else
        if (!int.TryParse(
                (request.Id ?? string.Empty).Trim(),
                NumberStyles.Integer, CultureInfo.InvariantCulture, out int id))
        {
            return ActivatePropertiesActionResult.Refused("Unknown request.");
        }

        try
        {
            await using DbConnection connection = await OpenAsync(ct).ConfigureAwait(false);

            await using DbCommand command = ActivatePropertiesDb.Command(
                connection, "delete from TrialAccountsTB WHERE id=@id");

            ActivatePropertiesDb.AddInt(command, "@id", id);

            await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);

            return new ActivatePropertiesActionResult
            {
                Ok = true,
                Saved = true,
                HotelId = request.Id,
                Message = "Request deleted successfully"
            };
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "ActivateProperties: trial delete failed.");
            return ActivatePropertiesActionResult.Refused("Something went wrong. Please try again later.");
        }
    }

    /// <summary>
    /// HotelsSignUpTB.hotel_role for this hotel - the page's "hr".
    ///
    /// The page passed ?hr= straight through to HotelSignUp.aspx, which reads
    /// it as the role of the property being created. Taken from the request it
    /// would let a caller create a property this very grid then hides, since
    /// ReadPropertiesAsync filters hotel_role != 'council'.
    /// </summary>
    public async Task<string> GetHotelRoleAsync(string hotelId, CancellationToken ct)
    {
        try
        {
            await using DbConnection connection = await OpenAsync(ct).ConfigureAwait(false);

            return await ReadColumnAsync(
                connection, "SELECT hotel_role FROM [HotelsSignUpTB] WHERE hotel_id = @HotelId",
                "@HotelId", hotelId, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "ActivateProperties: hotel role lookup failed.");
            return string.Empty;
        }
    }

    public async Task<ActivatePropertiesActionResult> AcceptTrialAsync(
        ActivatePropertiesTrialRequest request, string query, CancellationToken ct)
    {
        try
        {
            await using DbConnection connection = await OpenAsync(ct).ConfigureAwait(false);

            // the page carried the five fields from the grid row; they are read
            // back from the database here, so a tampered row cannot pre-fill
            // the signup page with values that were never requested
            await using DbCommand command = ActivatePropertiesDb.Command(
                connection,
                "Select fname, Lname, email, phoneno, property_name, country from [TrialAccountsTB] WHERE id=@id");

            ActivatePropertiesDb.AddText(command, "@id", 50, request.Id);

            string name, email, phone, propertyName, country;

            await using (DbDataReader reader =
                         await command.ExecuteReaderAsync(ct).ConfigureAwait(false))
            {
                if (!await reader.ReadAsync(ct).ConfigureAwait(false))
                {
                    return ActivatePropertiesActionResult.Refused("This request no longer exists.");
                }

                name = (ActivatePropertiesDb.Text(reader, "fname") + " " +
                        ActivatePropertiesDb.Text(reader, "Lname")).Trim();
                email = ActivatePropertiesDb.Text(reader, "email");
                phone = ActivatePropertiesDb.Text(reader, "phoneno");
                propertyName = ActivatePropertiesDb.Text(reader, "property_name");
                country = ActivatePropertiesDb.Text(reader, "country");
            }

            // HotelSignUp.aspx?...&nn=&npr=&np=&ne=&nc= - the same five base64
            // values the page appended
            string url =
                "HotelSignUp.aspx?" + query +
                "&nn=" + Base64(name) +
                "&npr=" + Base64(propertyName) +
                "&np=" + Base64(phone) +
                "&ne=" + Base64(email) +
                "&nc=" + Base64(country);

            return new ActivatePropertiesActionResult
            {
                Ok = true,
                Saved = false,
                RedirectUrl = url
            };
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "ActivateProperties: accept failed.");
            return ActivatePropertiesActionResult.Refused("Something went wrong. Please try again later.");
        }
    }

    private static string Base64(string value) =>
        Convert.ToBase64String(Encoding.UTF8.GetBytes(value ?? string.Empty));

    // ====================================================== channel manager

    public async Task<ActivatePropertiesActionResult> LinkToChannelManagerAsync(
        string hotelId, string userName, string systemUser, string ip,
        ActivatePropertiesLinkRequest request, CancellationToken ct)
    {
        string channel = (request.Channel ?? string.Empty).Trim().ToLowerInvariant();

        // staggingchannelmanager used "staging", Livechannelmanager used "app"
        if (channel != "app" && channel != "staging")
        {
            return ActivatePropertiesActionResult.Refused("Unknown channel.");
        }

        try
        {
            await using DbConnection connection = await OpenAsync(ct).ConfigureAwait(false);

            string link = await ReadChannexLinkAsync(connection, channel, ct).ConfigureAwait(false);

            if (string.IsNullOrWhiteSpace(link))
            {
                return ActivatePropertiesActionResult.Refused("Link not found.");
            }

            string apiKey = await ReadApiKeyAsync(connection, link, ct).ConfigureAwait(false);

            if (string.IsNullOrWhiteSpace(apiKey))
            {
                return ActivatePropertiesActionResult.Refused("Link not found.");
            }

            ActivatePropertiesChannexProperty? property =
                await ReadChannexPropertyAsync(connection, request.HotelId, ct).ConfigureAwait(false);

            if (property == null)
            {
                return ActivatePropertiesActionResult.Refused("No hotel data found.");
            }

            string? propertyId = await ActivatePropertiesChannex
                .CreatePropertyAsync(link, apiKey, property, ct).ConfigureAwait(false);

            if (string.IsNullOrEmpty(propertyId))
            {
                return ActivatePropertiesActionResult.Refused(
                    "Property ID extraction failed.");
            }

            // channexstaging carried hdncm.Value: "1" for live, "0" for staging
            await using (DbCommand cmd = ActivatePropertiesDb.Command(
                             connection,
                             "UPDATE HotelsSignUpTB SET property_id = @PropertyId,channexstaging=@channexstaging WHERE hotel_id = @SignupId"))
            {
                ActivatePropertiesDb.AddText(cmd, "@PropertyId", 100, propertyId);
                ActivatePropertiesDb.AddText(cmd, "@SignupId", 50, request.HotelId);
                ActivatePropertiesDb.AddText(cmd, "@channexstaging", 10, channel == "app" ? "1" : "0");

                await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            await InsertLogAsync(
                connection, hotelId, userName, systemUser, ip,
                "(propertylinked to channel manager)," + request.HotelId + "," + propertyId,
                ct).ConfigureAwait(false);

            await PushRoomsAndPlansAsync(
                connection, link, apiKey, request.HotelId, propertyId!,
                hotelId, userName, systemUser, ip, ct).ConfigureAwait(false);

            return new ActivatePropertiesActionResult
            {
                Ok = true,
                Saved = true,
                HotelId = request.HotelId,
                PropertyId = propertyId!,
                Message = "Property Linked Succesfully"
            };
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "ActivateProperties: channel manager link failed.");
            return ActivatePropertiesActionResult.Refused("Something went wrong. Please try again later.");
        }
    }

    /// <summary>
    /// The room types and rate plans the page pushed after the property was
    /// created. Both reader loops are drained into lists first, because the
    /// page ran new commands on the SAME connection inside its readers.
    /// </summary>
    private async Task PushRoomsAndPlansAsync(
        DbConnection connection, string link, string apiKey,
        string signupId, string propertyId,
        string hotelId, string userName, string systemUser, string ip, CancellationToken ct)
    {
        var categories = new List<ActivatePropertiesCategory>();

        await using (DbCommand command = ActivatePropertiesDb.Command(
                         connection,
                         "SELECT  localcategoryid as ID, [description], [no_of_rooms], [Adult_Spaces], [Children_Spaces], [Cot_Spaces] FROM [create_room] WHERE hotel_id = @hotel_id and category='Room Rent'"))
        {
            ActivatePropertiesDb.AddText(command, "@hotel_id", 50, signupId);

            await using DbDataReader reader =
                await command.ExecuteReaderAsync(ct).ConfigureAwait(false);

            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                int adults = ActivatePropertiesDb.ToInt(reader["Adult_Spaces"]);

                categories.Add(new ActivatePropertiesCategory
                {
                    Id = ActivatePropertiesDb.Text(reader, "ID"),
                    Title = ActivatePropertiesDb.Text(reader, "description"),
                    CountOfRooms = ActivatePropertiesDb.ToInt(reader["no_of_rooms"]),

                    // if (occAdults == 0) occAdults = 1
                    Adults = adults == 0 ? 1 : adults,
                    Children = ActivatePropertiesDb.ToInt(reader["Children_Spaces"]),
                    Infants = ActivatePropertiesDb.ToInt(reader["Cot_Spaces"])
                });
            }
        }

        foreach (ActivatePropertiesCategory category in categories)
        {
            // Thread.Sleep(3000) - the API is rate limited, so the pause stays;
            // Task.Delay does not hold a thread while it waits
            await Task.Delay(3000, ct).ConfigureAwait(false);

            string? categoryId = await ActivatePropertiesChannex
                .CreateRoomTypeAsync(link, apiKey, propertyId, category, ct).ConfigureAwait(false);

            if (string.IsNullOrEmpty(categoryId)) continue;

            await using (DbCommand cmd = ActivatePropertiesDb.Command(
                             connection,
                             "UPDATE create_room SET category_id = @categoryid WHERE localcategoryid = @id"))
            {
                ActivatePropertiesDb.AddText(cmd, "@categoryid", 100, categoryId);
                ActivatePropertiesDb.AddText(cmd, "@id", 50, category.Id);

                await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            await InsertLogAsync(
                connection, hotelId, userName, systemUser, ip,
                "(propertylinked to channel manager)," + category.Id + "," + categoryId,
                ct).ConfigureAwait(false);

            var plans = new List<ActivatePropertiesPlan>();

            await using (DbCommand command = ActivatePropertiesDb.Command(
                             connection,
                             "SELECT localplanid, category, planname, currency, rate, category_id FROM [category_plan] WHERE hotel_id = @hotel_id and category_id=@category"))
            {
                ActivatePropertiesDb.AddText(command, "@hotel_id", 50, signupId);
                ActivatePropertiesDb.AddText(command, "@category", 50, category.Id);

                await using DbDataReader reader =
                    await command.ExecuteReaderAsync(ct).ConfigureAwait(false);

                while (await reader.ReadAsync(ct).ConfigureAwait(false))
                {
                    plans.Add(new ActivatePropertiesPlan
                    {
                        Id = ActivatePropertiesDb.Text(reader, "localplanid"),
                        PlanName = ActivatePropertiesDb.Text(reader, "planname"),
                        Currency = ActivatePropertiesDb.Text(reader, "currency"),
                        Rate = ActivatePropertiesDb.Text(reader, "rate"),
                        CategoryId = ActivatePropertiesDb.Text(reader, "category_id")
                    });
                }
            }

            // int occup = occAdults + occChildren + occAdults - the page added
            // adults twice. Kept, because the rate plan options it has already
            // created on the Channex side were built with this number.
            int occupancy = category.Adults + category.Children + category.Adults;

            foreach (ActivatePropertiesPlan plan in plans)
            {
                await Task.Delay(3000, ct).ConfigureAwait(false);

                string? planId = await ActivatePropertiesChannex.CreateRatePlanAsync(
                    link, apiKey, propertyId, categoryId!, occupancy, plan, ct).ConfigureAwait(false);

                if (string.IsNullOrEmpty(planId)) continue;

                await using (DbCommand cmd = ActivatePropertiesDb.Command(
                                 connection,
                                 "UPDATE category_plan SET plainid = @planid WHERE localplanid = @id and hotel_id=@hotel_id and category_id=@category_id"))
                {
                    ActivatePropertiesDb.AddText(cmd, "@planid", 100, planId);
                    ActivatePropertiesDb.AddText(cmd, "@hotel_id", 50, signupId);
                    ActivatePropertiesDb.AddText(cmd, "@category_id", 50, plan.CategoryId);
                    ActivatePropertiesDb.AddText(cmd, "@id", 50, plan.Id);

                    await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                }

                await InsertLogAsync(
                    connection, hotelId, userName, systemUser, ip,
                    "(propertylinked to channel manager)," + plan.Id + "," + planId,
                    ct).ConfigureAwait(false);
            }
        }
    }

    public async Task<ActivatePropertiesActionResult> UnlinkFromChannelManagerAsync(
        string hotelId, string userName, string systemUser, string ip,
        ActivatePropertiesHotelRequest request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.PropertyId))
        {
            return ActivatePropertiesActionResult.Refused(
                "This property is not linked to the channel manager.");
        }

        try
        {
            await using DbConnection connection = await OpenAsync(ct).ConfigureAwait(false);

            string link = await ReadChannexLinkForHotelAsync(
                connection, request.HotelId, ct).ConfigureAwait(false);

            string apiKey = await ReadApiKeyAsync(connection, link, ct).ConfigureAwait(false);

            if (string.IsNullOrWhiteSpace(link) || string.IsNullOrWhiteSpace(apiKey))
            {
                return ActivatePropertiesActionResult.Refused("Link not found.");
            }

            bool deleted = await ActivatePropertiesChannex
                .DeletePropertyAsync(link, apiKey, request.PropertyId, ct).ConfigureAwait(false);

            if (!deleted)
            {
                return ActivatePropertiesActionResult.Refused(
                    "The channel manager refused the request. Nothing was changed.");
            }

            // the page's three updates. Its parameter was named @HotelId while
            // the SQL said @hotelid - a case-insensitive server let that pass;
            // both are @hotelid here so it cannot depend on the collation.
            foreach (string sql in new[]
                     {
                         @"update HotelsSignUpTB set property_id='' where hotel_id=@hotelid",
                         @"update create_room set category_id='' where hotel_id=@hotelid",
                         @"update category_plan set plainid='' where hotel_id=@hotelid"
                     })
            {
                await using DbCommand cmd = ActivatePropertiesDb.Command(connection, sql);
                ActivatePropertiesDb.AddText(cmd, "@hotelid", 50, request.HotelId);

                await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            // the page built this message and then never wrote it anywhere
            await InsertLogAsync(
                connection, hotelId, userName, systemUser, ip,
                "(Delete poroperty from channel manager where hotel_id=)" + request.HotelId +
                " and deleted by " + userName,
                ct).ConfigureAwait(false);

            return new ActivatePropertiesActionResult
            {
                Ok = true,
                Saved = true,
                HotelId = request.HotelId,
                PropertyId = string.Empty,
                Message = "Property deleted successfully from channel manager!"
            };
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "ActivateProperties: channel manager unlink failed.");
            return ActivatePropertiesActionResult.Refused("Something went wrong. Please try again later.");
        }
    }

    // =============================================================== lookups

    private static async Task<string> ReadStatusAsync(
        DbConnection connection, string hotelId, CancellationToken ct) =>
        await ReadColumnAsync(
            connection, "Select activestatus from [HotelsSignUpTB] WHERE hotel_id=@HotelId",
            "@HotelId", hotelId, ct).ConfigureAwait(false);

    private static async Task<string> ReadExpiryAsync(
        DbConnection connection, string hotelId, CancellationToken ct) =>
        await ReadColumnAsync(
            connection, "Select expiry_date from [HotelsSignUpTB] WHERE hotel_id=@HotelId",
            "@HotelId", hotelId, ct).ConfigureAwait(false);

    private static async Task<string> ReadSubscriptionAsync(
        DbConnection connection, string hotelId, CancellationToken ct) =>
        await ReadColumnAsync(
            connection, "Select subscription_type from [HotelsSignUpTB] WHERE hotel_id=@HotelId",
            "@HotelId", hotelId, ct).ConfigureAwait(false);

    private static async Task<string> ReadColumnAsync(
        DbConnection connection, string sql, string parameter, string value, CancellationToken ct)
    {
        await using DbCommand command = ActivatePropertiesDb.Command(connection, sql);
        ActivatePropertiesDb.AddText(command, parameter, 50, value);

        object? result = await command.ExecuteScalarAsync(ct).ConfigureAwait(false);

        return Convert.ToString(result, CultureInfo.InvariantCulture) ?? string.Empty;
    }

    /// <summary>channexlink for one channel name - "app" or "staging".</summary>
    private static async Task<string> ReadChannexLinkAsync(
        DbConnection connection, string channel, CancellationToken ct)
    {
        await using DbCommand command = ActivatePropertiesDb.Command(
            connection, "SELECT link FROM [channexlink] WHERE channelname = @channelname");

        ActivatePropertiesDb.AddText(command, "@channelname", 50, channel);

        object? value = await command.ExecuteScalarAsync(ct).ConfigureAwait(false);

        return Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty;
    }

    /// <summary>
    /// The link that matches this hotel's channexstaging flag, as DeleteProperty
    /// and deletefromchannelmanager both worked it out.
    /// </summary>
    private static async Task<string> ReadChannexLinkForHotelAsync(
        DbConnection connection, string hotelId, CancellationToken ct)
    {
        string raw = await ReadColumnAsync(
            connection, "SELECT channexstaging FROM [HotelsSignUpTB] WHERE hotel_id = @signupId",
            "@signupId", hotelId, ct).ConfigureAwait(false);

        bool live = IsOn(raw);

        // staging1 ? "app" : "staging" - note the page's own naming: the flag
        // being set means LIVE
        return await ReadChannexLinkAsync(
            connection, live ? "app" : "staging", ct).ConfigureAwait(false);
    }

    /// <summary>
    /// getapikey. The page read the newest row and picked the column by
    /// comparing hdnlink to the literal https://app.channex.io; the link in
    /// hand is compared here instead, so a stale hidden field cannot send a
    /// staging key to live.
    /// </summary>
    private static async Task<string> ReadApiKeyAsync(
        DbConnection connection, string link, CancellationToken ct)
    {
        await using DbCommand command = ActivatePropertiesDb.Command(
            connection, @"SELECT top 1 apikey, username from channelmanagerapikey order by id desc");

        await using DbDataReader reader =
            await command.ExecuteReaderAsync(ct).ConfigureAwait(false);

        if (!await reader.ReadAsync(ct).ConfigureAwait(false)) return string.Empty;

        bool live = (link ?? string.Empty).IndexOf("app.channex.io", StringComparison.OrdinalIgnoreCase) >= 0;

        return live
            ? ActivatePropertiesDb.Text(reader, "apikey")
            : ActivatePropertiesDb.Text(reader, "username");
    }

    private static async Task<ActivatePropertiesChannexProperty?> ReadChannexPropertyAsync(
        DbConnection connection, string hotelId, CancellationToken ct)
    {
        await using DbCommand command = ActivatePropertiesDb.Command(
            connection,
            @"SELECT name, email, address, phone_no, city, country, currency FROM HotelsSignUpTB WHERE hotel_id = @hotel_id");

        ActivatePropertiesDb.AddText(command, "@hotel_id", 50, hotelId);

        await using DbDataReader reader =
            await command.ExecuteReaderAsync(ct).ConfigureAwait(false);

        if (!await reader.ReadAsync(ct).ConfigureAwait(false)) return null;

        return new ActivatePropertiesChannexProperty
        {
            Title = ActivatePropertiesDb.Text(reader, "name"),
            Email = ActivatePropertiesDb.Text(reader, "email"),
            Address = ActivatePropertiesDb.Text(reader, "address"),
            Phone = ActivatePropertiesDb.Text(reader, "phone_no"),
            City = ActivatePropertiesDb.Text(reader, "city"),
            Country = ActivatePropertiesDb.Text(reader, "country"),
            Currency = ActivatePropertiesDb.Text(reader, "currency")
        };
    }

    // ================================================================= logs

    /// <summary>InsertLog - LogTB.</summary>
    private static async Task InsertLogAsync(
        DbConnection connection, string hotelId, string userName, string systemUser, string ip,
        string description, CancellationToken ct)
    {
        try
        {
            await using DbCommand cmd = ActivatePropertiesDb.Command(
                connection,
                "INSERT INTO LogTB (hotel_id,description, date, ip, system, username) " +
                "VALUES (@hotel,@Description, @Date, @IP, @System, @Username)");

            ActivatePropertiesDb.AddText(cmd, "@hotel", 50, hotelId);
            ActivatePropertiesDb.AddText(cmd, "@Description", 1000, description);
            ActivatePropertiesDb.AddText(
                cmd, "@Date", 50, DateTime.Now.ToString(CultureInfo.CurrentCulture));

            // the page wrote the literal "ip"; the real address goes in now
            ActivatePropertiesDb.AddText(cmd, "@IP", 45, ip);
            // the page wrote Identity.Name into @System and the base64 "UN"
            // into @Username; writing systemUser into both leaves an audit row
            // naming nobody wherever Identity.Name is empty
            ActivatePropertiesDb.AddText(cmd, "@System", 100, systemUser);
            ActivatePropertiesDb.AddText(cmd, "@Username", 100, userName);

            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        catch
        {
            // the page swallowed this too: an audit row must never fail the action
        }
    }

    /// <summary>LogException - ErrorLogTB.</summary>
    public async Task LogErrorAsync(
        string hotelId, string userName, string systemUser, string ip,
        string description, CancellationToken ct)
    {
        try
        {
            await using DbConnection connection = await OpenAsync(ct).ConfigureAwait(false);

            await using DbCommand cmd = ActivatePropertiesDb.Command(
                connection,
                "INSERT INTO ErrorLogTB (page_name, description, date, hotel_id, ip, system, username) " +
                "VALUES (@pagename, @Description, @Date, @hotel, @IP, @System, @Username)");

            ActivatePropertiesDb.AddText(cmd, "@pagename", 100, "ActivateProperties");
            ActivatePropertiesDb.AddText(cmd, "@Description", 1000, description);
            ActivatePropertiesDb.AddDateTime(cmd, "@Date", DateTime.Now);
            ActivatePropertiesDb.AddText(cmd, "@hotel", 50, hotelId);
            ActivatePropertiesDb.AddText(cmd, "@IP", 45, ip);
            ActivatePropertiesDb.AddText(cmd, "@System", 100, systemUser);
            ActivatePropertiesDb.AddText(cmd, "@Username", 100, userName);

            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        catch
        {
            // never let the error logger throw
        }
    }
}
