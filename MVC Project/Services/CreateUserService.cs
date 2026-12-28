#nullable enable

using System;
using System.Collections.Generic;
using System.Data;
using System.Globalization;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Orapmshms.Models;

namespace Orapmshms.Services;

/// <summary>
/// CreateUser - was CreateUser.aspx.cs.
///
/// Same tables and columns. What changed is mechanical, or is listed in HANDOVER.txt:
///
///   * the star-selects became named columns; AddWithValue became typed parameters.
///   * every parameter that sits in a WHERE is NVarChar(450), not MAX: nvarchar(max)
///     outranks nvarchar(n) in SQL Server's type precedence, so the server would convert
///     the COLUMN instead of the parameter and no index seek would be possible.
///   * the writes that spanned two statements (role + its home page, duplicate check +
///     insert) now run in one transaction. The legacy role insert had none, so a failure
///     half way left a role with no home page.
///   * DELETE and the allow_hotel_pages toggle are scoped to the page's own population;
///     the legacy ones matched on hid alone.
///   * the password column goes through CreateUserPasswordHasher, which still writes the
///     legacy format until the switch is turned on. HANDOVER point 1.
///   * CommandTimeout is set on every command and everything is async.
/// </summary>
public sealed class CreateUserService : ICreateUserService
{
    private const int CommandTimeoutSeconds = 60;

    private readonly string _connectionString;
    private readonly ILogger<CreateUserService> _logger;
    private static readonly Regex PasswordRule =
        new Regex(CreateUserOptions.PasswordPattern, RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public CreateUserService(IConfiguration configuration, ILogger<CreateUserService> logger)
    {
        if (configuration == null) { throw new ArgumentNullException(nameof(configuration)); }
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _connectionString = configuration.GetConnectionString("con") ?? string.Empty;
    }

    // ------------------------------------------------------------------ helpers

    /// <summary>A value that is only WRITTEN. -1 is NVARCHAR(MAX), so nothing can truncate.</summary>
    private static SqlParameter Text(string name, string? value)
    {
        return new SqlParameter(name, SqlDbType.NVarChar, -1) { Value = (object?)value ?? DBNull.Value };
    }

    /// <summary>A value in a WHERE or a JOIN. Sized, so an index seek stays possible.</summary>
    private static SqlParameter Key(string name, string? value)
    {
        return new SqlParameter(name, SqlDbType.NVarChar, CreateUserOptions.KeySize)
        { Value = (object?)value ?? DBNull.Value };
    }

    /// <summary>
    /// hid is an integer column. Sending text would raise SQL error 245 on anything
    /// non-numeric, which surfaces as a generic failure plus a junk ErrorLogTB row.
    /// </summary>
    private static SqlParameter Id(string name, string value)
    {
        long parsed;
        long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out parsed);
        return new SqlParameter(name, SqlDbType.BigInt) { Value = parsed };
    }

    /// <summary>True when a value can be used as an hid at all.</summary>
    public static bool IsValidId(string? value)
    {
        long parsed;
        return !string.IsNullOrWhiteSpace(value)
            && long.TryParse(value.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out parsed)
            && parsed > 0;
    }

    private static SqlParameter Flag(string name, bool value)
    {
        return new SqlParameter(name, SqlDbType.Int) { Value = value ? 1 : 0 };
    }

    private static string Read(SqlDataReader reader, int index)
    {
        return reader.IsDBNull(index)
            ? string.Empty
            : Convert.ToString(reader.GetValue(index), CultureInfo.InvariantCulture) ?? string.Empty;
    }

    private static string Trimmed(SqlDataReader reader, int index) { return Read(reader, index).Trim(); }

    private static bool Truthy(SqlDataReader reader, int index)
    {
        if (reader.IsDBNull(index)) { return false; }
        var value = Read(reader, index).Trim();
        return value == "1" || string.Equals(value, "true", StringComparison.OrdinalIgnoreCase);
    }

    private async Task<SqlConnection> OpenAsync(CancellationToken ct)
    {
        if (_connectionString.Length == 0)
        {
            // otherwise this surfaces as "The ConnectionString property has not been
            // initialized", which reads like a transient database fault
            throw new InvalidOperationException("CreateUser: the connection string named 'con' is not configured.");
        }

        var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync(ct).ConfigureAwait(false);
        return connection;
    }

    private static CreateUserResult Fail(string message, string field)
    {
        return new CreateUserResult { Ok = false, Message = message, Field = field };
    }

    // ------------------------------------------------------------------ reads

    public async Task<List<CreateUserRow>> GetUsersAsync(CancellationToken ct)
    {
        const string sql = @"
SELECT CAST(hid AS nvarchar(50))        AS hid_text,
       ISNULL(fullname, '')             AS fullname,
       ISNULL(username, '')             AS username,
       ISNULL(Email, '')                AS email,
       ISNULL([role], '')               AS [role],
       ISNULL(allow_hotel_pages, 0)     AS allow_hotel_pages,
       ISNULL(LTRIM(RTRIM(CONVERT(nvarchar(200), user_id))), '') AS user_id
  FROM Hms_accounts
 WHERE hotel_id = @HotelId
   AND ISNULL([role], '') <> @HiddenRole
 ORDER BY CAST(hid AS bigint) DESC";

        var rows = new List<CreateUserRow>();

        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        await using var command = new SqlCommand(sql, connection) { CommandTimeout = CommandTimeoutSeconds };
        command.Parameters.Add(Key("@HotelId", CreateUserOptions.AccountsHotelId));
        command.Parameters.Add(Key("@HiddenRole", CreateUserOptions.HiddenRole));

        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            rows.Add(new CreateUserRow
            {
                Hid = Trimmed(reader, 0),
                FullName = Trimmed(reader, 1),
                UserName = Trimmed(reader, 2),
                Email = Trimmed(reader, 3),
                Role = Trimmed(reader, 4),
                AllowHotelPages = Truthy(reader, 5),
                UserId = Trimmed(reader, 6)
            });
        }

        return rows;
    }

    public async Task<List<CreateUserRole>> GetRolesAsync(CancellationToken ct)
    {
        return await GetRolesAsync(CreateUserOptions.AccountsHotelId, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// The dropdown's roles. The legacy query was
    ///     WHERE (hotel_id = @HotelId or hotel_id = '-1')
    /// so a role belonging to the caller's own hotel still has to appear, or an existing
    /// user holding it could never be saved again.
    /// </summary>
    public async Task<List<CreateUserRole>> GetRolesAsync(string callerHotelId, CancellationToken ct)
    {
        // OUTER APPLY rather than a LEFT JOIN: RolePagesTB can hold more than one row per
        // role, and a join would then repeat the role in the dropdown.
        const string sql = @"
SELECT r.role, ISNULL(h.page_name, '') AS page_name
  FROM (SELECT DISTINCT LTRIM(RTRIM([role])) AS [role]
          FROM RoleTB
         WHERE (ISNULL(CAST(hotel_id AS varchar(50)), '') = @HotelId
             OR ISNULL(CAST(hotel_id AS varchar(50)), '') = @CallerHotelId)
           AND ISNULL(LTRIM(RTRIM([role])), '') <> ''
           AND LTRIM(RTRIM([role])) <> @HiddenRole) r
 OUTER APPLY (SELECT TOP 1 p.page_name
                FROM RolePagesTB p
               WHERE p.[role] = r.[role]
                 AND p.hotel_id = @HotelId
               ORDER BY p.page_name) h
 ORDER BY r.[role]";

        var roles = new List<CreateUserRole>();

        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        await using var command = new SqlCommand(sql, connection) { CommandTimeout = CommandTimeoutSeconds };
        command.Parameters.Add(Key("@HotelId", CreateUserOptions.AccountsHotelId));
        command.Parameters.Add(Key("@CallerHotelId", string.IsNullOrWhiteSpace(callerHotelId)
            ? CreateUserOptions.AccountsHotelId : callerHotelId.Trim()));
        command.Parameters.Add(Key("@HiddenRole", CreateUserOptions.HiddenRole));

        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            var role = Trimmed(reader, 0);
            if (role.Length == 0) { continue; }
            roles.Add(new CreateUserRole { Role = role, HomePage = Trimmed(reader, 1) });
        }

        return roles;
    }

    public async Task<List<CreateUserPage>> GetPagesAsync(CancellationToken ct)
    {
        const string sql = @"
SELECT DISTINCT ISNULL(page_name, '') AS page_name, ISNULL(menu, '') AS menu
  FROM AddMenuTB
 WHERE ISNULL(page_name, '') <> ''
 ORDER BY menu";

        var pages = new List<CreateUserPage>();

        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        await using var command = new SqlCommand(sql, connection) { CommandTimeout = CommandTimeoutSeconds };

        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            pages.Add(new CreateUserPage { PageName = Trimmed(reader, 0), Menu = Trimmed(reader, 1) });
        }

        return pages;
    }

    public async Task<string?> GetRoleAsync(string userId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(userId)) { return null; }

        // user_id is DateTime.Now.Ticks on a row this page created, but the session may
        // instead carry the username or the email - match any of the three, or the gate
        // would refuse everybody the moment it is switched on
        const string sql = @"
SELECT TOP 1 ISNULL([role], '')
  FROM Hms_accounts
 WHERE user_id = @user_id OR username = @user_id OR Email = @user_id
 ORDER BY hid";

        try
        {
            await using var connection = await OpenAsync(ct).ConfigureAwait(false);
            await using var command = new SqlCommand(sql, connection) { CommandTimeout = CommandTimeoutSeconds };
            command.Parameters.Add(Key("@user_id", userId.Trim()));

            var value = await command.ExecuteScalarAsync(ct).ConfigureAwait(false);
            if (value == null || value == DBNull.Value) { return null; }
            return Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty;
        }
        catch (Exception) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "CreateUser: the role lookup for {UserId} failed.", userId);
            return null;
        }
    }

    /// <summary>
    /// The caller's own hid and hotel, resolved on the SERVER. The legacy page compared
    /// display names, which is not a key and is empty for a principal that carries only a
    /// NameIdentifier claim - so the "do not delete yourself" guard failed open.
    /// </summary>
    public async Task<(string Hid, string HotelId)> GetSelfAsync(string identity, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(identity)) { return (string.Empty, string.Empty); }

        const string sql = @"
SELECT TOP 1 CAST(hid AS nvarchar(50)) AS hid_text,
             ISNULL(CAST(hotel_id AS nvarchar(50)), '') AS hotel_text
  FROM Hms_accounts
 WHERE user_id = @id OR username = @id OR Email = @id
 ORDER BY hid";

        try
        {
            await using var connection = await OpenAsync(ct).ConfigureAwait(false);
            await using var command = new SqlCommand(sql, connection) { CommandTimeout = CommandTimeoutSeconds };
            command.Parameters.Add(Key("@id", identity.Trim()));

            await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            if (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                return (Trimmed(reader, 0), Trimmed(reader, 1));
            }
        }
        catch (Exception) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "CreateUser: resolving the caller's own row failed.");
        }

        return (string.Empty, string.Empty);
    }

    /// <summary>True when the role really is in RoleTB. The browser must not invent one.</summary>
    private static async Task<bool> RoleExistsAsync(SqlConnection connection, SqlTransaction? tx,
                                                    string role, string callerHotelId, CancellationToken ct)
    {
        // the hidden role is never assignable from this page: a user given it vanishes
        // from the list and can then never be edited, deleted or toggled again, because
        // every statement here excludes it
        if (string.Equals(role.Trim(), CreateUserOptions.HiddenRole, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        // the column side is left bare so an index on (hotel_id, role) can still be used;
        // the value is trimmed in C# instead
        const string sql = @"
SELECT COUNT(*)
  FROM RoleTB
 WHERE [role] = @role
   AND (ISNULL(CAST(hotel_id AS varchar(50)), '') = @HotelId
     OR ISNULL(CAST(hotel_id AS varchar(50)), '') = @CallerHotelId)";

        await using var command = new SqlCommand(sql, connection, tx) { CommandTimeout = CommandTimeoutSeconds };
        command.Parameters.Add(Key("@role", role.Trim()));
        command.Parameters.Add(Key("@HotelId", CreateUserOptions.AccountsHotelId));
        command.Parameters.Add(Key("@CallerHotelId", string.IsNullOrWhiteSpace(callerHotelId)
            ? CreateUserOptions.AccountsHotelId : callerHotelId.Trim()));

        var count = await command.ExecuteScalarAsync(ct).ConfigureAwait(false);
        return Convert.ToInt32(count, CultureInfo.InvariantCulture) > 0;
    }

    /// <summary>True when the page really is in AddMenuTB.</summary>
    private static async Task<bool> PageExistsAsync(SqlConnection connection, SqlTransaction? tx, string page, CancellationToken ct)
    {
        const string sql = @"SELECT COUNT(*) FROM AddMenuTB WHERE ISNULL(page_name, '') = @page";

        await using var command = new SqlCommand(sql, connection, tx) { CommandTimeout = CommandTimeoutSeconds };
        command.Parameters.Add(Key("@page", page));

        var count = await command.ExecuteScalarAsync(ct).ConfigureAwait(false);
        return Convert.ToInt32(count, CultureInfo.InvariantCulture) > 0;
    }

    /// <summary>
    /// The legacy "Respos/" prefix: a page whose PagesToHotelsTB category is Restaurant is
    /// stored with that prefix on the role's home page row.
    /// </summary>
    private static async Task<string> HomePageValueAsync(SqlConnection connection, SqlTransaction? tx,
                                                         string page, string hotelId, CancellationToken ct)
    {
        const string sql = @"
SELECT TOP 1 ISNULL(category, '')
  FROM PagesToHotelsTB
 WHERE page_name = @page_name
   AND page_name <> 'Respos/home'
   AND hotel_id = @hotel_id
 ORDER BY category";

        await using var command = new SqlCommand(sql, connection, tx) { CommandTimeout = CommandTimeoutSeconds };
        command.Parameters.Add(Key("@page_name", page));
        // PagesToHotelsTB is a PER-HOTEL mapping, and the legacy page read it with the
        // decoded ?hd=. Collapsing this one to "-1" (as Hms_accounts and RoleTB legitimately
        // are) would find no row, and every Restaurant page would lose its Respos/ prefix.
        command.Parameters.Add(Key("@hotel_id", string.IsNullOrWhiteSpace(hotelId) ? "0" : hotelId.Trim()));

        var value = await command.ExecuteScalarAsync(ct).ConfigureAwait(false);
        var category = value == null || value == DBNull.Value
            ? string.Empty
            : (Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty);

        return string.Equals(category.Trim(), "Restaurant", StringComparison.OrdinalIgnoreCase)
            ? "Respos/" + page
            : page;
    }

    // ------------------------------------------------------------------ create

    public async Task<CreateUserResult> CreateAsync(CreateUserSaveRequest request, CreateUserAudit audit, CancellationToken ct)
    {
        var fullName = (request.FullName ?? string.Empty).Trim();
        var userName = (request.UserName ?? string.Empty).Trim();
        var email = (request.Email ?? string.Empty).Trim();
        var role = (request.Role ?? string.Empty).Trim();
        var password = request.Password ?? string.Empty;

        if (!PasswordIsStrong(password))
        {
            return Fail("Password must be at least 8 characters and include a letter, a number and a symbol.", "Password");
        }

        await using var connection = await OpenAsync(ct).ConfigureAwait(false);

        if (!await RoleExistsAsync(connection, null, role, audit.HotelId, ct).ConfigureAwait(false))
        {
            return Fail("That role cannot be assigned from this page. Reload the page.", "Role");
        }

        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
        var committed = false;

        try
        {
            // the duplicate check and the insert are in ONE transaction. The legacy page
            // checked, then inserted on a separate round trip, so two people registering
            // the same username at the same time both passed the check.
            const string duplicateSql = @"
SELECT COUNT(*)
  FROM Hms_accounts WITH (UPDLOCK, HOLDLOCK)
 WHERE (Email = @email OR username = @username)
   AND hotel_id = @HotelId";

            await using (var check = new SqlCommand(duplicateSql, connection, transaction) { CommandTimeout = CommandTimeoutSeconds })
            {
                check.Parameters.Add(Key("@email", email));
                check.Parameters.Add(Key("@username", userName));
                check.Parameters.Add(Key("@HotelId", CreateUserOptions.AccountsHotelId));

                var count = Convert.ToInt32(await check.ExecuteScalarAsync(ct).ConfigureAwait(false), CultureInfo.InvariantCulture);
                if (count > 0)
                {
                    return Fail("This username or email is already in use.", "UserName");
                }
            }

            // the legacy page read expiry_date off an arbitrary row of the hotel; TOP 1
            // with an ORDER BY at least makes the arbitrary pick deterministic
            var expiry = string.Empty;
            const string expirySql = @"
SELECT TOP 1 ISNULL(CAST(expiry_date AS nvarchar(50)), '')
  FROM Hms_accounts
 WHERE hotel_id = @HotelId
   AND expiry_date IS NOT NULL
 ORDER BY hid";

            await using (var read = new SqlCommand(expirySql, connection, transaction) { CommandTimeout = CommandTimeoutSeconds })
            {
                read.Parameters.Add(Key("@HotelId", CreateUserOptions.AccountsHotelId));
                var value = await read.ExecuteScalarAsync(ct).ConfigureAwait(false);
                if (value != null && value != DBNull.Value)
                {
                    expiry = Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty;
                }
            }

            var userId = DateTime.Now.Ticks.ToString(CultureInfo.InvariantCulture);
            var stored = CreateUserPasswordHasher.Create(password, CreateUserOptions.UsePasswordHashing);

            const string insertSql = @"
INSERT INTO Hms_accounts
    (activestatus, username, Email, [password], [role], hotel_id, expiry_date, user_id, fullname, allow_hotel_pages)
VALUES
    ('ACTIVE', @username, @email, @password, @role, @HotelId, @expiry_date, @user_id, @fullname, @allow_hotel_pages)";

            await using (var insert = new SqlCommand(insertSql, connection, transaction) { CommandTimeout = CommandTimeoutSeconds })
            {
                insert.Parameters.Add(Text("@username", userName));
                insert.Parameters.Add(Text("@email", email));
                insert.Parameters.Add(Text("@password", stored));
                insert.Parameters.Add(Text("@role", role));
                insert.Parameters.Add(Text("@HotelId", CreateUserOptions.AccountsHotelId));
                insert.Parameters.Add(Text("@expiry_date", expiry));
                insert.Parameters.Add(Text("@user_id", userId));
                insert.Parameters.Add(Text("@fullname", fullName));
                insert.Parameters.Add(Flag("@allow_hotel_pages", request.AllowHotelPages));
                await insert.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            await transaction.CommitAsync(ct).ConfigureAwait(false);
            committed = true;
        }
        finally
        {
            if (!committed)
            {
                try { await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false); }
                catch (Exception rollbackError) { _logger.LogWarning(rollbackError, "CreateUser: rollback failed on create."); }
            }
        }

        await WriteLogAsync(
            "(Create Hotel User)," + userName + "," + email + "," + role
            + ",AllowHotelPages=" + (request.AllowHotelPages ? "True" : "False"),
            audit, CancellationToken.None).ConfigureAwait(false);

        return new CreateUserResult { Ok = true, Message = "User created." };
    }

    // ------------------------------------------------------------------ update

    public async Task<CreateUserResult> UpdateAsync(CreateUserSaveRequest request, CreateUserAudit audit, CancellationToken ct)
    {
        var hid = (request.Hid ?? string.Empty).Trim();
        var fullName = (request.FullName ?? string.Empty).Trim();
        var email = (request.Email ?? string.Empty).Trim();
        var role = (request.Role ?? string.Empty).Trim();
        var password = request.Password ?? string.Empty;
        var changePassword = password.Length > 0;

        if (changePassword && !PasswordIsStrong(password))
        {
            return Fail("Password must be at least 8 characters and include a letter, a number and a symbol.", "Password");
        }

        // v2.3: the email / phone can be changed on an edit. Same rules as a new user:
        // it is required, and no other login of this page may already have it.
        if (email.Length == 0) { return Fail("Email or phone is required.", "Email"); }
        if (email.Length > CreateUserOptions.MaxEmailLength) { return Fail("Email is too long.", "Email"); }

        await using var connection = await OpenAsync(ct).ConfigureAwait(false);

        if (!await RoleExistsAsync(connection, null, role, audit.HotelId, ct).ConfigureAwait(false))
        {
            return Fail("That role cannot be assigned from this page. Reload the page.", "Role");
        }

        var scope = CreateUserOptions.ScopeWritesToHotel
            ? "\n   AND hotel_id = @HotelId\n   AND ISNULL([role], '') <> @HiddenRole"
            : string.Empty;

        // the duplicate check and the update are in ONE transaction, as they are for a new user
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
        var committed = false;
        var emailChanged = false;

        try
        {
            // the email this user has now. No row = not a user of this page (or deleted meanwhile).
            var currentSql = @"
SELECT ISNULL(Email, '')
  FROM Hms_accounts WITH (UPDLOCK, HOLDLOCK)
 WHERE hid = @hid" + scope;

            object? current;
            await using (var read = new SqlCommand(currentSql, connection, transaction) { CommandTimeout = CommandTimeoutSeconds })
            {
                read.Parameters.Add(Id("@hid", hid));
                if (CreateUserOptions.ScopeWritesToHotel)
                {
                    read.Parameters.Add(Key("@HotelId", CreateUserOptions.AccountsHotelId));
                    read.Parameters.Add(Key("@HiddenRole", CreateUserOptions.HiddenRole));
                }
                current = await read.ExecuteScalarAsync(ct).ConfigureAwait(false);
            }

            if (current == null || current == DBNull.Value)
            {
                return Fail("That user no longer exists. Reload the page.", string.Empty);
            }

            // only a CHANGED email is checked: an old row that already shares its email with
            // another one can still have its name, role or password saved
            emailChanged = !string.Equals((Convert.ToString(current, CultureInfo.InvariantCulture) ?? string.Empty).Trim(), email, StringComparison.Ordinal);

            if (emailChanged)
            {
                const string duplicateSql = @"
SELECT COUNT(*)
  FROM Hms_accounts WITH (UPDLOCK, HOLDLOCK)
 WHERE Email = @email
   AND hotel_id = @HotelId
   AND hid <> @hid";

                await using var check = new SqlCommand(duplicateSql, connection, transaction) { CommandTimeout = CommandTimeoutSeconds };
                check.Parameters.Add(Key("@email", email));
                check.Parameters.Add(Key("@HotelId", CreateUserOptions.AccountsHotelId));
                check.Parameters.Add(Id("@hid", hid));

                var count = Convert.ToInt32(await check.ExecuteScalarAsync(ct).ConfigureAwait(false), CultureInfo.InvariantCulture);
                if (count > 0)
                {
                    return Fail("This email is already in use.", "Email");
                }
            }

            // the legacy update matched on Email, which is not a key on this page and could
            // hit more than one row. It also required ?rl= to decode to "hotel", which any
            // caller could forge. Both are gone: the key is hid, scoped to this population.
            var sql = @"
UPDATE Hms_accounts
   SET fullname = @fullname,
       [role] = @role,
       allow_hotel_pages = @allow_hotel_pages"
           + (emailChanged ? ",\n       Email = @email" : string.Empty)
           + (changePassword ? ",\n       [password] = @password" : string.Empty) + @"
 WHERE hid = @hid" + scope;

            int affected;

            await using (var command = new SqlCommand(sql, connection, transaction) { CommandTimeout = CommandTimeoutSeconds })
            {
                command.Parameters.Add(Text("@fullname", fullName));
                command.Parameters.Add(Text("@role", role));
                command.Parameters.Add(Flag("@allow_hotel_pages", request.AllowHotelPages));
                command.Parameters.Add(Id("@hid", hid));

                if (emailChanged)
                {
                    command.Parameters.Add(Text("@email", email));
                }
                if (changePassword)
                {
                    command.Parameters.Add(Text("@password",
                        CreateUserPasswordHasher.Create(password, CreateUserOptions.UsePasswordHashing)));
                }
                if (CreateUserOptions.ScopeWritesToHotel)
                {
                    command.Parameters.Add(Key("@HotelId", CreateUserOptions.AccountsHotelId));
                    command.Parameters.Add(Key("@HiddenRole", CreateUserOptions.HiddenRole));
                }

                affected = await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            if (affected <= 0)
            {
                return Fail("That user no longer exists. Reload the page.", string.Empty);
            }

            await transaction.CommitAsync(ct).ConfigureAwait(false);
            committed = true;
        }
        finally
        {
            if (!committed)
            {
                try { await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false); }
                catch (Exception rollbackError) { _logger.LogWarning(rollbackError, "CreateUser: rollback failed on update."); }
            }
        }

        await WriteLogAsync(
            "(Update Property User Data)," + hid + "," + role
            + ",AllowHotelPages=" + (request.AllowHotelPages ? "True" : "False")
            + (emailChanged ? ",Email=" + email : string.Empty)
            + (changePassword ? ",PasswordChanged=True" : string.Empty),
            audit, CancellationToken.None).ConfigureAwait(false);

        return new CreateUserResult { Ok = true, Message = "User updated." };
    }

    // ------------------------------------------------------------------ delete / toggle

    public async Task<CreateUserResult> DeleteAsync(string hid, CreateUserAudit audit, CancellationToken ct)
    {
        var sql = @"DELETE FROM Hms_accounts WHERE hid = @hid"
                + (CreateUserOptions.ScopeWritesToHotel
                     ? "\n   AND hotel_id = @HotelId\n   AND ISNULL([role], '') <> @HiddenRole"
                     : string.Empty);

        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        await using var command = new SqlCommand(sql, connection) { CommandTimeout = CommandTimeoutSeconds };
        command.Parameters.Add(Id("@hid", hid));
        if (CreateUserOptions.ScopeWritesToHotel)
        {
            command.Parameters.Add(Key("@HotelId", CreateUserOptions.AccountsHotelId));
            command.Parameters.Add(Key("@HiddenRole", CreateUserOptions.HiddenRole));
        }

        var affected = await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        if (affected <= 0)
        {
            return Fail("That user no longer exists. Reload the page.", string.Empty);
        }

        await WriteLogAsync("(Delete Hotel User)," + hid, audit, CancellationToken.None).ConfigureAwait(false);
        return new CreateUserResult { Ok = true, Message = "User deleted." };
    }

    public async Task<CreateUserResult> ToggleAllowAsync(string hid, CreateUserAudit audit, CancellationToken ct)
    {
        var sql = @"
UPDATE Hms_accounts
   SET allow_hotel_pages = CASE WHEN ISNULL(allow_hotel_pages, 0) = 1 THEN 0 ELSE 1 END
 WHERE hid = @hid"
       + (CreateUserOptions.ScopeWritesToHotel
            ? "\n   AND hotel_id = @HotelId\n   AND ISNULL([role], '') <> @HiddenRole"
            : string.Empty);

        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        await using var command = new SqlCommand(sql, connection) { CommandTimeout = CommandTimeoutSeconds };
        command.Parameters.Add(Id("@hid", hid));
        if (CreateUserOptions.ScopeWritesToHotel)
        {
            command.Parameters.Add(Key("@HotelId", CreateUserOptions.AccountsHotelId));
            command.Parameters.Add(Key("@HiddenRole", CreateUserOptions.HiddenRole));
        }

        var affected = await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        if (affected <= 0)
        {
            return Fail("That user no longer exists. Reload the page.", string.Empty);
        }

        await WriteLogAsync("(Toggle Allow Hotel Pages)," + hid, audit, CancellationToken.None).ConfigureAwait(false);
        return new CreateUserResult { Ok = true, Message = "Permission saved." };
    }

    // ------------------------------------------------------------------ roles

    public async Task<CreateUserResult> AddRoleAsync(string role, string homePage, CreateUserAudit audit, CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct).ConfigureAwait(false);

        if (!await PageExistsAsync(connection, null, homePage, ct).ConfigureAwait(false))
        {
            return Fail("That page no longer exists. Reload the page.", "HomePage");
        }

        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
        var committed = false;
        string stored;

        try
        {
            // the legacy page checked RoleTB with the DECODED hotel id but inserted with
            // '-1', so the check could pass against a different tenant and let a duplicate
            // through. One value now, and the check and both inserts share a transaction.
            const string duplicateSql = @"
SELECT COUNT(*)
  FROM RoleTB WITH (UPDLOCK, HOLDLOCK)
 WHERE [role] = @role
   AND ISNULL(CAST(hotel_id AS varchar(50)), '') = @HotelId";

            await using (var check = new SqlCommand(duplicateSql, connection, transaction) { CommandTimeout = CommandTimeoutSeconds })
            {
                check.Parameters.Add(Key("@role", role));
                check.Parameters.Add(Key("@HotelId", CreateUserOptions.AccountsHotelId));

                var count = Convert.ToInt32(await check.ExecuteScalarAsync(ct).ConfigureAwait(false), CultureInfo.InvariantCulture);
                if (count > 0) { return Fail("That role already exists.", "Role"); }
            }

            stored = await HomePageValueAsync(connection, transaction, homePage, audit.HotelId, ct).ConfigureAwait(false);

            await using (var insertRole = new SqlCommand(
                "INSERT INTO RoleTB ([role], hotel_id) VALUES (@role, @HotelId)", connection, transaction)
            { CommandTimeout = CommandTimeoutSeconds })
            {
                insertRole.Parameters.Add(Text("@role", role));
                insertRole.Parameters.Add(Text("@HotelId", CreateUserOptions.AccountsHotelId));
                await insertRole.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            const string insertPageSql = @"
INSERT INTO RolePagesTB ([role], page_name, systemUser, systemName, ipAddress, hotel_id)
VALUES (@role, @PageName, @SystemUser, @SystemName, @IpAddress, @HotelId)";

            await using (var insertPage = new SqlCommand(insertPageSql, connection, transaction) { CommandTimeout = CommandTimeoutSeconds })
            {
                insertPage.Parameters.Add(Text("@role", role));
                insertPage.Parameters.Add(Text("@PageName", stored));
                insertPage.Parameters.Add(Text("@SystemUser", audit.UserName));
                insertPage.Parameters.Add(Text("@SystemName", audit.SystemName));
                // the legacy page wrote the literal string "ip" into this column
                insertPage.Parameters.Add(Text("@IpAddress", audit.Ip));
                insertPage.Parameters.Add(Text("@HotelId", CreateUserOptions.AccountsHotelId));
                await insertPage.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            await transaction.CommitAsync(ct).ConfigureAwait(false);
            committed = true;
        }
        finally
        {
            if (!committed)
            {
                try { await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false); }
                catch (Exception rollbackError) { _logger.LogWarning(rollbackError, "CreateUser: rollback failed on add role."); }
            }
        }

        await WriteLogAsync("(Insert Role)," + role + " | (Insert Role Home Page)," + role + "," + stored,
            audit, CancellationToken.None).ConfigureAwait(false);

        return new CreateUserResult { Ok = true, Message = "Role added." };
    }

    public async Task<CreateUserResult> EditRoleAsync(string role, string homePage, CreateUserAudit audit, CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct).ConfigureAwait(false);

        if (!await RoleExistsAsync(connection, null, role, audit.HotelId, ct).ConfigureAwait(false))
        {
            return Fail("That role cannot be changed from this page. Reload the page.", "Role");
        }
        if (!await PageExistsAsync(connection, null, homePage, ct).ConfigureAwait(false))
        {
            return Fail("That page no longer exists. Reload the page.", "HomePage");
        }

        var stored = await HomePageValueAsync(connection, null, homePage, audit.HotelId, ct).ConfigureAwait(false);

        // the legacy statement also wrote role = @NewRole, but both came from the SAME
        // dropdown, so it could only ever set the role to itself. Only the page changes.
        //
        // The UPDATE and the fallback INSERT share a transaction: without one, two people
        // editing a role that has no RolePagesTB row would both read 0 rows affected and
        // both insert, leaving two home pages for one role.
        const string updateSql = @"
UPDATE RolePagesTB WITH (UPDLOCK, HOLDLOCK)
   SET page_name = @NewPageName
 WHERE hotel_id = @HotelId
   AND [role] = @Role";

        const string insertSql = @"
INSERT INTO RolePagesTB ([role], page_name, systemUser, systemName, ipAddress, hotel_id)
VALUES (@role, @PageName, @SystemUser, @SystemName, @IpAddress, @HotelId)";

        await using (var transaction = (SqlTransaction)await connection.BeginTransactionAsync(ct).ConfigureAwait(false))
        {
            var committed = false;
            try
            {
                int affected;
                await using (var command = new SqlCommand(updateSql, connection, transaction) { CommandTimeout = CommandTimeoutSeconds })
                {
                    command.Parameters.Add(Text("@NewPageName", stored));
                    command.Parameters.Add(Key("@HotelId", CreateUserOptions.AccountsHotelId));
                    command.Parameters.Add(Key("@Role", role.Trim()));
                    affected = await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                }

                if (affected <= 0)
                {
                    // a role created outside this page may have no RolePagesTB row at all
                    await using var insert = new SqlCommand(insertSql, connection, transaction) { CommandTimeout = CommandTimeoutSeconds };
                    insert.Parameters.Add(Text("@role", role.Trim()));
                    insert.Parameters.Add(Text("@PageName", stored));
                    insert.Parameters.Add(Text("@SystemUser", audit.UserName));
                    insert.Parameters.Add(Text("@SystemName", audit.SystemName));
                    insert.Parameters.Add(Text("@IpAddress", audit.Ip));
                    insert.Parameters.Add(Text("@HotelId", CreateUserOptions.AccountsHotelId));
                    await insert.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                }

                await transaction.CommitAsync(ct).ConfigureAwait(false);
                committed = true;
            }
            finally
            {
                if (!committed)
                {
                    try { await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false); }
                    catch (Exception rollbackError) { _logger.LogWarning(rollbackError, "CreateUser: rollback failed on edit role."); }
                }
            }
        }

        await WriteLogAsync("(Update Role Home Page)," + role + "," + stored, audit, CancellationToken.None).ConfigureAwait(false);
        return new CreateUserResult { Ok = true, Message = "Role updated." };
    }

    /// <summary>True when the typed password satisfies the legacy ValidationExpression.</summary>
    public static bool PasswordIsStrong(string password)
    {
        return !string.IsNullOrEmpty(password) && PasswordRule.IsMatch(password);
    }

    // ------------------------------------------------------------------ logging

    public async Task WriteLogAsync(string description, CreateUserAudit audit, CancellationToken ct)
    {
        const string sql = @"
INSERT INTO LogTB (hotel_id, description, date, ip, system, username)
VALUES (@hotelid, @Description, @Date, @IP, @System, @Username)";

        try
        {
            await using var connection = await OpenAsync(ct).ConfigureAwait(false);
            await using var command = new SqlCommand(sql, connection) { CommandTimeout = CommandTimeoutSeconds };
            command.Parameters.Add(Text("@hotelid", audit.HotelId));
            command.Parameters.Add(Text("@Description", description));
            // the legacy column takes the string form of DateTime.Now, not a date
            command.Parameters.Add(Text("@Date", DateTime.Now.ToString(CultureInfo.CurrentCulture)));
            command.Parameters.Add(Text("@IP", audit.Ip));
            command.Parameters.Add(Text("@System", audit.SystemName));
            command.Parameters.Add(Text("@Username", audit.UserName));
            await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // an audit row must never be the reason a save is reported as failed
            _logger.LogWarning(ex, "CreateUser: writing the audit row failed.");
        }
    }

    public async Task LogExceptionAsync(string message, CreateUserAudit audit, CancellationToken ct)
    {
        const string sql = @"
INSERT INTO ErrorLogTB (page_name, description, date, hotel_id, ip, system, username)
VALUES (@pagename, @Description, @Date, @hotel, @IP, @System, @Username)";

        try
        {
            await using var connection = await OpenAsync(ct).ConfigureAwait(false);
            await using var command = new SqlCommand(sql, connection) { CommandTimeout = CommandTimeoutSeconds };
            command.Parameters.Add(Text("@pagename", "CreateUser"));
            command.Parameters.Add(Text("@Description", message));
            command.Parameters.Add(new SqlParameter("@Date", SqlDbType.DateTime) { Value = DateTime.Now });
            command.Parameters.Add(Text("@hotel", audit.HotelId));
            command.Parameters.Add(Text("@IP", audit.Ip));
            command.Parameters.Add(Text("@System", audit.SystemName));
            command.Parameters.Add(Text("@Username", audit.UserName));
            await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "CreateUser: writing the error-log row failed.");
        }
    }
}
