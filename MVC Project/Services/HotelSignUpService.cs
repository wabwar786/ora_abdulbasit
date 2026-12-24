#nullable enable

using System;
using System.Collections.Generic;
using System.Data;
using System.Globalization;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Orapmshms.Models;

namespace Orapmshms.Services;

/// <summary>
/// Every database call the HotelSignUp page makes, and nowhere else.
///
/// WHAT IS THE SAME AS THE WEB FORM
///   The tables, the columns, the values and the order of the inserts. A
///   property created here is byte for byte the property the old page created.
///
/// WHAT IS DIFFERENT, AND WHY
///   1. ONE TRANSACTION. The old page ran five separate inserts on an
///      auto-committing connection. If it failed after HotelsSignUpTB but
///      before Hms_accounts - a duplicate key, a dropped connection, a timeout
///      - the property existed with no account to sign in with, and nothing
///      cleaned it up. Now it is all or nothing.
///
///   2. THE PAGE SEEDING IS ONE STATEMENT. The old page read AddMenuTB into a
///      DataSet and then, per row, ran an INSERT into PagesToHotelsTB and a
///      second INSERT into LogTB. With ~80 menu rows that is ~160 round trips
///      for one sign-up. Here it is two INSERT ... SELECT statements: the same
///      rows, the same values, in one trip each.
///
///   3. ONE CONNECTION. The old code called checkexistingaccount() while
///      another connection was already open, so a sign-up held two at once.
///
///   4. Named columns instead of SELECT *.
/// </summary>
public sealed class HotelSignUpService : IHotelSignUpService
{
    private readonly string _connectionString;
    private readonly ILogger<HotelSignUpService> _log;

    private const string PageName = "HotelSignUp";

    /// <summary>The fixed values the legacy page wrote on every sign-up.</summary>
    private const string HotelRole = "parent";
    private const string ActiveStatus = "ACTIVE";
    private const string Role = "hotel";
    private const string Controls = "manual";
    private const string Trial = "trial";
    private const string CountryShortCode = "GB";
    private const int TrialDays = 7;

    public HotelSignUpService(IConfiguration configuration, ILogger<HotelSignUpService> logger)
    {
        _connectionString = configuration.GetConnectionString("con") ?? string.Empty;
        _log = logger;
    }

    // =====================================================================
    // 1. THE DROPDOWNS
    // =====================================================================

    /// <summary>
    /// The legacy page ran getCountries() and getcurrency() on separate
    /// connections. Same two queries, one round trip.
    /// </summary>
    private const string ListsSql = @"
SET NOCOUNT ON;

SELECT CountryName
FROM Countries
ORDER BY CountryName ASC;

SELECT name, display
FROM currencysigns
ORDER BY display ASC;";

    public async Task<(List<HotelSignUpOption> Countries, List<HotelSignUpOption> Currencies)>
        GetListsAsync(CancellationToken ct = default)
    {
        var countries = new List<HotelSignUpOption>();
        var currencies = new List<HotelSignUpOption>();

        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        await using var command = Command(connection, ListsSql);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);

        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            var name = Text(reader, 0);
            if (name.Length > 0) countries.Add(new HotelSignUpOption { Value = name, Text = name });
        }

        if (await reader.NextResultAsync(ct).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                var value = Text(reader, 0);
                var text = Text(reader, 1);
                if (value.Length == 0) continue;
                currencies.Add(new HotelSignUpOption { Value = value, Text = text.Length > 0 ? text : value });
            }
        }

        return (countries, currencies);
    }

    /// <summary>
    /// The legacy Getcity(): one query when a country is chosen, another when
    /// it is not. Both are here, picked by the parameter rather than by
    /// building a string.
    /// </summary>
    private const string CitiesSql = @"
SET NOCOUNT ON;

SELECT city_name
FROM CitiesTB
WHERE (@country = '' OR country_name = @country)
ORDER BY CASE WHEN @country = '' THEN country_name ELSE city_name END ASC,
         city_name ASC;";

    public async Task<List<HotelSignUpOption>> GetCitiesAsync(string country, CancellationToken ct = default)
    {
        var cities = new List<HotelSignUpOption>();

        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        await using var command = Command(connection, CitiesSql);
        command.Parameters.Add(Str("@country", 100, country ?? string.Empty));

        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            var name = Text(reader, 0);
            if (name.Length > 0) cities.Add(new HotelSignUpOption { Value = name, Text = name });
        }

        return cities;
    }

    // =====================================================================
    // 2. IS THE EMAIL OR USERNAME ALREADY TAKEN?
    // =====================================================================

    /// <summary>
    /// The legacy query was SELECT * FROM Hms_accounts WHERE Email = @email or
    /// username = @username, and it only asked whether any row came back.
    /// TOP (1) 1 asks exactly that and reads nothing it does not need.
    /// </summary>
    private const string ExistsSql = @"
SET NOCOUNT ON;
SELECT TOP (1) 1 FROM Hms_accounts WHERE Email = @email OR username = @username;";

    public async Task<bool> IsAvailableAsync(string email, string userName, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        return await IsAvailableAsync(connection, null, email, userName, ct).ConfigureAwait(false);
    }

    private static async Task<bool> IsAvailableAsync(
        SqlConnection connection, SqlTransaction? transaction,
        string email, string userName, CancellationToken ct)
    {
        await using var command = new SqlCommand(ExistsSql, connection, transaction) { CommandTimeout = 30 };
        command.Parameters.Add(Str("@email", HotelSignUpForm.MaxEmail, email));
        command.Parameters.Add(Str("@username", HotelSignUpForm.MaxUser, userName));

        var hit = await command.ExecuteScalarAsync(ct).ConfigureAwait(false);
        return hit is null || hit == DBNull.Value;
    }

    // =====================================================================
    // 3. CREATING THE PROPERTY
    // =====================================================================

    private const string CurrencySignSql =
        @"SELECT TOP (1) currency_sign FROM currencysigns WHERE name = @currency;";

    private const string InsertHotelSql = @"
INSERT INTO HotelsSignUpTB
    (hotel_role, activestatus, currency, currency_sign, email, name, username, password, address, ntn, strn,
     phone_no, role, logo, registration_date, expiry_date, subscription_type, image, country, city, controls,
     hotel_id, postcode, s_state, countryshortCode)
VALUES
    (@hotel_role, @activestatus, @currency, @currency_sign, @Email, @Name, @Username, @Password, @Address, @Ntn, @Strn,
     @PhoneNo, @Role, @Logo, @registration, @expiry, @subscriptiontype, @image, @country, @city, @controls,
     @hotel_id, @postcode, @s_state, @countryshortCode);";

    private const string InsertSubscriptionSql = @"
INSERT INTO [SubscriptionLogTB]
    (hotel_id, hotel_role, activestatus, currency, email, name, username, password, address, ntn, strn,
     phone_no, role, logo, registration_date, expiry_date, subscription_type, ip, system)
VALUES
    (@hotel_id, @hotel_role, @activestatus, @currency, @Email, @Name, @Username, @Password, @Address, @Ntn, @Strn,
     @PhoneNo, @Role, @Logo, @registration, @expiry, @subscriptiontype, @ip, @system);";

    private const string InsertTaxSql = @"
INSERT INTO taxes (bedtax, vat, gst, hotel_id, isincludeinrate)
VALUES (@BedTax, @VAT, @GST, @hotel_id, @isincludeinrate);";

    private const string InsertAccountSql = @"
INSERT INTO Hms_accounts
    (hotel_role, hotelname, activestatus, username, email, password, role, hotel_id,
     registration_date, expiry_date, subscription_type, user_id)
VALUES
    (@hotel_role, @Name, @activestatus, @Username, @Email, @Password, @Role, @hotel_id,
     @registration, @expiry, @subscriptiontype, @user_id);";

    /// <summary>
    /// The legacy page looped AddMenuTB and inserted one row at a time. This is
    /// the same rows with the same values in one statement.
    ///
    /// The WHERE is copied verbatim, including
    /// (category != 'Council' or category != 'Not Used'), which is always true
    /// because a value cannot differ from both at once. Copying the quirk keeps
    /// the new page seeding exactly the menu the old one did; "fixing" it would
    /// silently give every new property a different menu.
    /// </summary>
    private const string SeedPagesSql = @"
INSERT INTO PagesToHotelsTB
    (category, location, page_name, menu, icon, user_id, hotel_id, systemUser, systemName, ipAddress)
SELECT m.category, m.location, m.page_name, m.menu, m.icon,
       @user_id, @hotel_id, @systemUser, @systemName, @ipAddress
FROM AddMenuTB m
WHERE m.show != '0' AND (m.category != 'Council' or m.category != 'Not Used');";

    /// <summary>The per-row LogTB line the legacy InsertLog() wrote, same text, one statement.</summary>
    private const string SeedPagesLogSql = @"
INSERT INTO LogTB (hotel_id, description, date, ip, system)
SELECT '',
       '(Insert Hotel Default Pages In PagesToHotelTB),' + ISNULL(m.location, '') + ',' + ISNULL(m.category, '')
           + ',' + ISNULL(m.page_name, '') + ',' + ISNULL(m.menu, '') + ',' + ISNULL(m.icon, '')
           + ',' + @user_id + ',' + @hotel_id + ',' + @systemUser,
       @logdate, @ip, @system
FROM AddMenuTB m
WHERE m.show != '0' AND (m.category != 'Council' or m.category != 'Not Used');";

    /* Hotel Workspace, "New property": the time zone chosen at sign-up.
       A statement of its own, run only when one was sent, so InsertHotelSql
       above stays the legacy page's own INSERT, character for character.
       The EXISTS keeps the column to values Property Settings itself offers. */
    private const string UpdateTimeZoneSql = @"
UPDATE HotelsSignUpTB
SET [timezone_id] = @timezone_id
WHERE hotel_id = @hotel_id
  AND EXISTS (SELECT 1 FROM TimeZonesTB WHERE timezone_value = @timezone_id AND is_active = 1);";

    private const string RolePageSql =
        @"SELECT TOP (1) page_name FROM RolePagesTB WHERE role = @role;";

    private const string UpdateTrialSql =
        @"UPDATE TrialAccountsTB SET request_status = @request WHERE Email = @email;";

    private const string TrialLogSql = @"
INSERT INTO LogTB (hotel_id, description, date, ip, system)
VALUES ('', @Description, @Date, @IP, @System);";

    public async Task<HotelSignUpResult> CreateAsync(
        HotelSignUpForm form, string logoPath, string imagePath,
        string systemName, string ipAddress, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        await using var transaction = (SqlTransaction)await connection
            .BeginTransactionAsync(IsolationLevel.ReadCommitted, ct).ConfigureAwait(false);

        try
        {
            // Checked again inside the transaction. Two people can post the
            // same username in the same second; the earlier check outside
            // cannot see that, this one can.
            if (!await IsAvailableAsync(connection, transaction, form.Email, form.UserName, ct).ConfigureAwait(false))
            {
                await transaction.RollbackAsync(ct).ConfigureAwait(false);
                return HotelSignUpResult.Failed(
                    "There is already an account with this email or username. Please try another one.");
            }

            // --- the values the legacy page computed -----------------------
            var currencySign = await CurrencySignAsync(connection, transaction, form.Currency, ct).ConfigureAwait(false);
            var encodedPassword = Convert.ToBase64String(Encoding.UTF8.GetBytes(form.Password));
            var registration = DateTime.Now;
            var expiry = registration.AddDays(TrialDays).ToString("MM-dd-yyyy", CultureInfo.InvariantCulture);
            var hotelId = DateTime.Now.Ticks.ToString(CultureInfo.InvariantCulture);
            var userId = DateTime.Now.Ticks.ToString(CultureInfo.InvariantCulture);

            // --- 1. HotelsSignUpTB ----------------------------------------
            await using (var cmd = new SqlCommand(InsertHotelSql, connection, transaction) { CommandTimeout = 60 })
            {
                AddShared(cmd, form, encodedPassword, currencySign, logoPath, registration, expiry, hotelId);
                cmd.Parameters.Add(Str("@image", 400, imagePath));
                cmd.Parameters.Add(Str("@country", HotelSignUpForm.MaxShort, form.Country));
                cmd.Parameters.Add(Str("@city", HotelSignUpForm.MaxShort, form.City));
                cmd.Parameters.Add(Str("@controls", 20, Controls));
                cmd.Parameters.Add(Str("@postcode", HotelSignUpForm.MaxShort, form.PostCode));
                cmd.Parameters.Add(Str("@s_state", HotelSignUpForm.MaxShort, form.State));
                cmd.Parameters.Add(Str("@countryshortCode", 10, CountryShortCode));
                await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            // --- 1b. the time zone, only when the form sent one ------------
            if (form.TimeZoneId.Length > 0)
            {
                await using var cmd = new SqlCommand(UpdateTimeZoneSql, connection, transaction) { CommandTimeout = 60 };
                cmd.Parameters.Add(Str("@timezone_id", HotelSignUpForm.MaxTimeZone, form.TimeZoneId));
                cmd.Parameters.Add(Str("@hotel_id", 64, hotelId));
                await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            // --- 2. SubscriptionLogTB -------------------------------------
            await using (var cmd = new SqlCommand(InsertSubscriptionSql, connection, transaction) { CommandTimeout = 60 })
            {
                AddShared(cmd, form, encodedPassword, currencySign, logoPath, registration, expiry, hotelId);
                cmd.Parameters.Add(Str("@ip", 64, ipAddress));
                cmd.Parameters.Add(Str("@system", 128, systemName));
                await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            // --- 3. taxes, only when at least one box is ticked -----------
            if (form.AnyTax)
            {
                await using var cmd = new SqlCommand(InsertTaxSql, connection, transaction) { CommandTimeout = 30 };
                cmd.Parameters.Add(Str("@BedTax", HotelSignUpForm.MaxTax, form.BedTaxToStore));
                cmd.Parameters.Add(Str("@VAT", HotelSignUpForm.MaxTax, form.VatToStore));
                cmd.Parameters.Add(Str("@GST", HotelSignUpForm.MaxTax, form.GstToStore));
                cmd.Parameters.Add(Str("@hotel_id", 64, hotelId));
                cmd.Parameters.Add(new SqlParameter("@isincludeinrate", SqlDbType.Int)
                { Value = form.IncludeVatInRate ? 1 : 0 });
                await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            // --- 4. Hms_accounts ------------------------------------------
            await using (var cmd = new SqlCommand(InsertAccountSql, connection, transaction) { CommandTimeout = 30 })
            {
                cmd.Parameters.Add(Str("@hotel_role", 32, HotelRole));
                cmd.Parameters.Add(Str("@Name", HotelSignUpForm.MaxName, form.PropertyName));
                cmd.Parameters.Add(Str("@activestatus", 32, ActiveStatus));
                cmd.Parameters.Add(Str("@Username", HotelSignUpForm.MaxUser, form.UserName));
                cmd.Parameters.Add(Str("@Email", HotelSignUpForm.MaxEmail, form.Email));
                cmd.Parameters.Add(Str("@Password", 128, encodedPassword));
                cmd.Parameters.Add(Str("@Role", 32, Role));
                cmd.Parameters.Add(Str("@hotel_id", 64, hotelId));
                cmd.Parameters.Add(new SqlParameter("@registration", SqlDbType.DateTime) { Value = registration });
                cmd.Parameters.Add(Str("@expiry", 32, expiry));
                cmd.Parameters.Add(Str("@subscriptiontype", 32, Trial));
                cmd.Parameters.Add(Str("@user_id", 64, userId));
                await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            // --- 5. the default menu, two statements instead of ~160 ------
            await using (var cmd = new SqlCommand(SeedPagesSql, connection, transaction) { CommandTimeout = 120 })
            {
                AddSeed(cmd, userId, hotelId, form.UserName, systemName, ipAddress);
                await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            await using (var cmd = new SqlCommand(SeedPagesLogSql, connection, transaction) { CommandTimeout = 120 })
            {
                AddSeed(cmd, userId, hotelId, form.UserName, systemName, ipAddress);
                cmd.Parameters.Add(Str("@logdate", 64,
                    registration.ToString(CultureInfo.CurrentCulture)));
                cmd.Parameters.Add(Str("@ip", 64, "ip"));
                cmd.Parameters.Add(Str("@system", 128, systemName));
                await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            // --- 6. the super-user path, exactly as the legacy page ran it -
            var redirect = await SuperUserAsync(connection, transaction, form, registration, ct).ConfigureAwait(false);

            await transaction.CommitAsync(ct).ConfigureAwait(false);

            return new HotelSignUpResult
            {
                Success = true,
                HotelId = hotelId,
                PropertyName = form.PropertyName,
                UserName = form.UserName,
                Redirect = redirect,
                Message = "Account created successfully."
            };
        }
        catch
        {
            try { await transaction.RollbackAsync(ct).ConfigureAwait(false); }
            catch (Exception rollback) { _log.LogError(rollback, "HotelSignUp rollback failed."); }
            throw;
        }
    }

    /// <summary>
    /// The legacy page, when it was opened by a super-user, marked the trial
    /// request as handled and sent the user back where they came from. Same
    /// behaviour, same URLs.
    /// </summary>
    private static async Task<string> SuperUserAsync(
        SqlConnection connection, SqlTransaction transaction,
        HotelSignUpForm form, DateTime now, CancellationToken ct)
    {
        var role = Decode(form.Rl);
        if (!string.Equals(role, "SuperUser", StringComparison.Ordinal)) return string.Empty;

        var query = "?UN=" + Url(form.Un) + "&UD=" + Url(form.Ud) + "&cc=&hd=" + Url(form.Hd) +
                    "&rl=" + Url(form.Rl) + "&RS=&RI=&vs=&hr=" + Url(form.Hr) + "&hn=" + Url(form.Hn);

        var complete = form.Un.Length > 0 && form.Ud.Length > 0 && form.Hd.Length > 0 &&
                       form.Hn.Length > 0 && form.Ne.Length > 0 && form.Hr.Length > 0;

        if (!complete)
        {
            // the role's own landing page
            await using var cmd = new SqlCommand(RolePageSql, connection, transaction) { CommandTimeout = 30 };
            cmd.Parameters.Add(Str("@role", 64, role));

            var value = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
            var page = value is null || value == DBNull.Value
                ? string.Empty
                : Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty;

            // only a page name from our own table ever reaches the browser
            page = Safe(page);
            return page.Length == 0 ? string.Empty : "/" + page + query;
        }

        var newEmail = Decode(form.Ne);
        if (newEmail.Length > 0)
        {
            await using (var cmd = new SqlCommand(UpdateTrialSql, connection, transaction) { CommandTimeout = 30 })
            {
                cmd.Parameters.Add(Str("@email", HotelSignUpForm.MaxEmail, newEmail));
                cmd.Parameters.Add(new SqlParameter("@request", SqlDbType.Int) { Value = 1 });
                await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            await using (var cmd = new SqlCommand(TrialLogSql, connection, transaction) { CommandTimeout = 30 })
            {
                cmd.Parameters.Add(Str("@Description", 400, "(update TrialAccountsTB), " + Decode(form.Hn) + ", 1"));
                cmd.Parameters.Add(Str("@Date", 64, now.ToString(CultureInfo.CurrentCulture)));
                cmd.Parameters.Add(Str("@IP", 64, "ip"));
                cmd.Parameters.Add(Str("@System", 128, Environment.MachineName));
                await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
        }

        return "/ActivateProperties" + query;
    }

    private static async Task<string> CurrencySignAsync(
        SqlConnection connection, SqlTransaction transaction, string currency, CancellationToken ct)
    {
        await using var cmd = new SqlCommand(CurrencySignSql, connection, transaction) { CommandTimeout = 30 };
        cmd.Parameters.Add(Str("@currency", HotelSignUpForm.MaxName, currency));

        var value = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
        return value is null || value == DBNull.Value
            ? string.Empty
            : Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty;
    }

    /// <summary>The columns HotelsSignUpTB and SubscriptionLogTB both take.</summary>
    private static void AddShared(
        SqlCommand cmd, HotelSignUpForm form, string password, string currencySign,
        string logoPath, DateTime registration, string expiry, string hotelId)
    {
        cmd.Parameters.Add(Str("@hotel_role", 32, HotelRole));
        cmd.Parameters.Add(Str("@activestatus", 32, ActiveStatus));
        cmd.Parameters.Add(Str("@currency", HotelSignUpForm.MaxName, form.Currency));
        cmd.Parameters.Add(Str("@currency_sign", 16, currencySign));
        cmd.Parameters.Add(Str("@Email", HotelSignUpForm.MaxEmail, form.Email));
        cmd.Parameters.Add(Str("@Name", HotelSignUpForm.MaxName, form.PropertyName));
        cmd.Parameters.Add(Str("@Username", HotelSignUpForm.MaxUser, form.UserName));
        cmd.Parameters.Add(Str("@Password", 128, password));
        cmd.Parameters.Add(Str("@Address", HotelSignUpForm.MaxAddress, form.Address));
        cmd.Parameters.Add(Str("@Ntn", HotelSignUpForm.MaxShort, form.Ntn));
        cmd.Parameters.Add(Str("@Strn", HotelSignUpForm.MaxShort, form.Strn));
        cmd.Parameters.Add(Str("@PhoneNo", HotelSignUpForm.MaxShort, form.Phone));
        cmd.Parameters.Add(Str("@Role", 32, Role));
        cmd.Parameters.Add(Str("@Logo", 400, logoPath));
        cmd.Parameters.Add(new SqlParameter("@registration", SqlDbType.DateTime) { Value = registration });
        cmd.Parameters.Add(Str("@expiry", 32, expiry));
        cmd.Parameters.Add(Str("@subscriptiontype", 32, Trial));
        cmd.Parameters.Add(Str("@hotel_id", 64, hotelId));
    }

    private static void AddSeed(
        SqlCommand cmd, string userId, string hotelId, string userName, string systemName, string ipAddress)
    {
        cmd.Parameters.Add(Str("@user_id", 64, userId));
        cmd.Parameters.Add(Str("@hotel_id", 64, hotelId));
        cmd.Parameters.Add(Str("@systemUser", HotelSignUpForm.MaxUser, userName));
        cmd.Parameters.Add(Str("@systemName", 128, systemName));
        cmd.Parameters.Add(Str("@ipAddress", 64, ipAddress));
    }

    // =====================================================================
    // 4. THE ERROR LOG
    // =====================================================================

    private const string ErrorLogSql = @"
SET NOCOUNT ON;
INSERT INTO ErrorLogTB (page_name, description, date, hotel_id, ip, system, username)
VALUES (@pagename, @Description, @Date, @hotel, @IP, @System, @Username);";

    public async Task LogErrorAsync(Exception error, string hotelId, string userName, CancellationToken ct = default)
    {
        if (error is null) return;

        try
        {
            await using var connection = await OpenAsync(ct).ConfigureAwait(false);
            await using var command = Command(connection, ErrorLogSql);

            command.Parameters.Add(Str("@pagename", 64, PageName));
            command.Parameters.Add(Str("@Description", 2000, error.ToString()));
            command.Parameters.Add(new SqlParameter("@Date", SqlDbType.DateTime) { Value = DateTime.Now });
            command.Parameters.Add(Str("@hotel", 64, hotelId ?? string.Empty));
            command.Parameters.Add(Str("@IP", 64, string.Empty));
            command.Parameters.Add(Str("@System", 128, Environment.MachineName));
            command.Parameters.Add(Str("@Username", HotelSignUpForm.MaxUser, userName ?? string.Empty));

            await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        catch (Exception logFailure)
        {
            // the log is best effort; it must never replace the real error
            _log.LogError(logFailure, "HotelSignUp could not write to ErrorLogTB.");
        }
    }

    // =====================================================================
    // helpers
    // =====================================================================

    private async Task<SqlConnection> OpenAsync(CancellationToken ct)
    {
        var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync(ct).ConfigureAwait(false);
        return connection;
    }

    private static SqlCommand Command(SqlConnection connection, string sql) =>
        new(sql, connection) { CommandType = CommandType.Text, CommandTimeout = 30 };

    /// <summary>
    /// VarChar, never NVarChar. An NVarChar parameter compared with a varchar
    /// column makes SQL Server convert the COLUMN, and the index stops being
    /// seekable.
    /// </summary>
    private static SqlParameter Str(string name, int size, string? value) =>
        new(name, SqlDbType.VarChar, size) { Value = value ?? string.Empty };

    private static string Text(SqlDataReader reader, int i) =>
        reader.IsDBNull(i) ? string.Empty : Convert.ToString(reader.GetValue(i), CultureInfo.InvariantCulture) ?? string.Empty;

    /// <summary>A base64 query-string value, or empty when it is not valid base64.</summary>
    private static string Decode(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return string.Empty;

        try
        {
            var text = Encoding.UTF8.GetString(Convert.FromBase64String(value));
            return new string(Array.FindAll(text.ToCharArray(), c => !char.IsControl(c)));
        }
        catch (FormatException)
        {
            return string.Empty;
        }
        catch (DecoderFallbackException)
        {
            return string.Empty;
        }
    }

    private static string Url(string? value) =>
        string.IsNullOrEmpty(value) ? string.Empty : Uri.EscapeDataString(value);

    /// <summary>
    /// A page name out of RolePagesTB becomes part of a URL, so only letters,
    /// digits, dash and underscore are allowed through. Anything else - a
    /// slash, a colon, a dot - is dropped, so the value can never turn into a
    /// link to another site.
    /// </summary>
    private static string Safe(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return string.Empty;

        var builder = new StringBuilder(value.Length);
        foreach (var c in value.Trim())
        {
            if (char.IsLetterOrDigit(c) || c == '-' || c == '_') builder.Append(c);
        }
        return builder.ToString();
    }
}
