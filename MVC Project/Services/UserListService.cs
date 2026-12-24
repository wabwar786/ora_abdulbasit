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
/// User List data access.
///
/// The SQL is the legacy userlist.aspx.cs SQL - the same two tables, the same
/// LEFT JOIN on the CAST hotel ids, the same "role is not 'hotel'" exclusion, the
/// same ORDER BY hid DESC, the same two UPDATEs and the same two log inserts.
/// What is new is the plumbing, and two things that were holes:
///
///  - the hotel id is NO LONGER taken from the caller. The legacy page sent
///    hid + hotel_id in the Repeater's CommandArgument and wrote
///    "WHERE hid = @hid AND hotel_id = @hotelid" with both of them, so a hand-made
///    post decided which row it was writing to. Here the hotel id is read from the
///    row itself, and a row whose role is 'hotel' - one this page never lists - is
///    refused outright.
///  - the status being flipped is read from the row too. The legacy page was told
///    the current status by the caller and flipped whatever it was told.
///
///  - the Email column is not selected at all. It was selected and then hidden with
///    display:none, which keeps it off the screen but not out of the page source.
///  - every parameter is typed and sized; there is no AddWithValue anywhere.
///  - every command has a CommandTimeout, and the page opens in ONE round trip.
///
/// The password is still stored exactly as the legacy page stored it - Base64 of the
/// plain text. That is NOT a hash, and it is not changed here on purpose: the login
/// screen compares against it, so changing it would lock every user out. It is
/// written up in HANDOVER.txt as the one thing worth changing app-wide.
/// </summary>
public sealed class UserListService : IUserListService
{
    private const int CommandTimeoutSeconds = 60;

    private readonly string _connectionString;
    private readonly ILogger<UserListService> _logger;

    public UserListService(IConfiguration configuration, ILogger<UserListService> logger)
    {
        _connectionString =
            configuration.GetConnectionString("con")
            ?? configuration.GetConnectionString("DefaultConnection")
            ?? throw new InvalidOperationException(
                "Connection string 'con' was not found in appsettings.json.");

        _logger = logger;
    }

    // ------------------------------------------------------------------ helpers

    private async Task<SqlConnection> OpenAsync(CancellationToken cancellationToken)
    {
        var connection = new SqlConnection(_connectionString);
        try
        {
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static SqlCommand Command(SqlConnection connection, string sql)
    {
        var command = new SqlCommand(sql, connection);
        command.CommandTimeout = CommandTimeoutSeconds;
        return command;
    }

    /// <summary>
    /// VarChar, not NVarChar, on purpose: when it meets an int or a varchar column
    /// SQL Server converts the PARAMETER, so the index on that column can still be
    /// used. An nvarchar parameter would convert the column instead and force a scan.
    /// </summary>
    private static SqlParameter Text(string name, int size, string? value)
    {
        var parameter = new SqlParameter(name, SqlDbType.VarChar, size);
        parameter.Value = value ?? string.Empty;
        return parameter;
    }

    private static SqlParameter NText(string name, int size, string? value)
    {
        var parameter = new SqlParameter(name, SqlDbType.NVarChar, size);
        parameter.Value = string.IsNullOrEmpty(value) ? (object)DBNull.Value : value;
        return parameter;
    }

    /// <summary>
    /// Like NText, but an empty string stays an empty string instead of becoming
    /// NULL. Used for the audit columns, which the legacy page always filled.
    /// </summary>
    private static SqlParameter Always(string name, int size, string? value)
    {
        var parameter = new SqlParameter(name, SqlDbType.NVarChar, size);
        parameter.Value = value ?? string.Empty;
        return parameter;
    }

    private static SqlParameter Stamp(string name, DateTime value)
    {
        var parameter = new SqlParameter(name, SqlDbType.DateTime);
        parameter.Value = value;
        return parameter;
    }

    private static string Str(object? value) =>
        value == null || value == DBNull.Value ? string.Empty : Convert.ToString(value) ?? string.Empty;

    private static bool IsActive(object? value) =>
        string.Equals(Str(value).Trim(), "ACTIVE", StringComparison.OrdinalIgnoreCase);

    // ------------------------------------------------------------------ the page

    /// <summary>The legacy BindHotelsDropDown() query, unchanged.</summary>
    private const string HotelsSql = @"
SELECT DISTINCT
       ISNULL(NULLIF(LTRIM(RTRIM(name)), ''), 'Unknown Hotel') AS HotelName,
       CAST(hotel_id AS varchar(50)) AS hotel_id
FROM HotelsSignUpTB
WHERE hotel_id IS NOT NULL
  AND LTRIM(RTRIM(CAST(hotel_id AS varchar(50)))) <> ''
ORDER BY HotelName;";

    /// <summary>
    /// The legacy BindPageData() query, with two differences:
    ///   - ha.Email and ha.role are not selected. Email was only ever rendered into a
    ///     display:none cell, and role was never shown at all.
    ///   - there is no @search predicate. Searching is done in the browser now, over
    ///     the rows already on the page, so the server is not asked again on every
    ///     keystroke the way the legacy AutoPostBack textbox asked it.
    /// Everything else - the join, the '0' means every hotel rule, the role filter and
    /// the ORDER BY - is the legacy query's own.
    /// </summary>
    private const string UsersSql = @"
SELECT
    ha.hid,
    CAST(ha.hotel_id AS varchar(50)) AS hotel_id,
    ISNULL(NULLIF(hs.name, ''), ha.hotelname) AS hotelname,
    ha.fullname,
    ha.username,
    ha.activestatus,
    ISNULL(CONVERT(varchar(50), ha.user_id), '') AS user_id
FROM Hms_accounts ha
LEFT JOIN HotelsSignUpTB hs
    ON CAST(hs.hotel_id AS varchar(50)) = CAST(ha.hotel_id AS varchar(50))
WHERE
    (@hotelid = '0' OR CAST(ha.hotel_id AS varchar(50)) = @hotelid)
    AND ISNULL(ha.role, '') <> 'hotel'
ORDER BY ha.hid DESC;";

    private const string IndexSql = "SET NOCOUNT ON;\n" + HotelsSql + "\n" + UsersSql;

    public async Task<UserListViewModel> LoadIndexAsync(
        string hotelId, CancellationToken cancellationToken)
    {
        var model = new UserListViewModel { SelectedHotelId = hotelId };

        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = Command(connection, IndexSql);
        command.Parameters.Add(Text("@hotelid", UserListLimits.MaxHotelIdLength, hotelId));

        await using var reader = await command
            .ExecuteReaderAsync(CommandBehavior.SequentialAccess, cancellationToken)
            .ConfigureAwait(false);

        // The dropdown. "All Hotels" first so the Show All button has something to
        // select - the legacy button set "0" on a dropdown that had no such entry and
        // threw every single time. Then Main Users, which the legacy page added first.
        model.Hotels.Add(new UserListHotelOption
        {
            Value = UserListLimits.AllHotelsId,
            Text = "All Hotels"
        });
        model.Hotels.Add(new UserListHotelOption
        {
            Value = UserListLimits.MainUsersHotelId,
            Text = "Main Users"
        });

        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            model.Hotels.Add(new UserListHotelOption
            {
                Text = Str(reader.GetValue(0)),
                Value = Str(reader.GetValue(1))
            });
        }

        if (await reader.NextResultAsync(cancellationToken).ConfigureAwait(false))
            model.Users = await ReadUsersAsync(reader, cancellationToken).ConfigureAwait(false);

        return model;
    }

    public async Task<List<UserListAccount>> LoadUsersAsync(
        string hotelId, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = Command(connection, "SET NOCOUNT ON;\n" + UsersSql);
        command.Parameters.Add(Text("@hotelid", UserListLimits.MaxHotelIdLength, hotelId));

        await using var reader = await command
            .ExecuteReaderAsync(CommandBehavior.SequentialAccess, cancellationToken)
            .ConfigureAwait(false);

        return await ReadUsersAsync(reader, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<List<UserListAccount>> ReadUsersAsync(
        SqlDataReader reader, CancellationToken cancellationToken)
    {
        var rows = new List<UserListAccount>();

        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            rows.Add(new UserListAccount
            {
                Hid = Str(reader.GetValue(0)),
                HotelId = Str(reader.GetValue(1)),
                HotelName = Str(reader.GetValue(2)),
                FullName = Str(reader.GetValue(3)),
                Username = Str(reader.GetValue(4)),
                Active = IsActive(reader.GetValue(5)),
                UserId = Str(reader.GetValue(6)).Trim()
            });
        }

        return rows;
    }

    // ------------------------------------------------------------------ the writes

    /// <summary>
    /// The legacy ChangeUserPassword() UPDATE, but the hotel id comes from the row,
    /// not from the caller, and a role = 'hotel' account is never touched.
    /// </summary>
    private const string PasswordSql = @"
SET NOCOUNT ON;

DECLARE @hotel varchar(50);

SELECT TOP 1 @hotel = CAST(hotel_id AS varchar(50))
FROM Hms_accounts
WHERE hid = @hid
  AND ISNULL(role, '') <> 'hotel';

IF @hotel IS NULL
    SELECT CAST(0 AS int) AS affected, CAST('' AS varchar(50)) AS hotelid;
ELSE
BEGIN
    /* The role guard is repeated HERE, on the UPDATE itself. Putting it only on
       the lookup above would let a second row that shares this hid - an owner
       account, say - be written as well, and @@ROWCOUNT would report 2 while the
       caller was told one row changed. The hotel id is NOT part of this WHERE:
       hid is the key, and matching on a hotel id read by a TOP 1 with no ORDER BY
       could pick the wrong row when two rows share a hid. */
    UPDATE Hms_accounts
    SET password = @password
    WHERE hid = @hid
      AND ISNULL(role, '') <> 'hotel';

    SELECT @@ROWCOUNT AS affected, @hotel AS hotelid;
END";

    public async Task<UserListResult> ChangePasswordAsync(
        string hid, string newPassword, UserListAudit audit, CancellationToken cancellationToken)
    {
        // Base64 of the plain text, exactly as the legacy page wrote it. The login
        // screen compares against this, so it cannot be changed here on its own.
        var stored = Convert.ToBase64String(Encoding.UTF8.GetBytes(newPassword));

        int affected;
        string hotelId;

        await using (var connection = await OpenAsync(cancellationToken).ConfigureAwait(false))
        await using (var command = Command(connection, PasswordSql))
        {
            command.Parameters.Add(Text("@hid", UserListLimits.MaxHidLength, hid));
            command.Parameters.Add(NText("@password", 500, stored));

            await using var reader = await command
                .ExecuteReaderAsync(CommandBehavior.SequentialAccess, cancellationToken)
                .ConfigureAwait(false);

            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                return UserListResult.Fail("No record updated.");

            affected = Convert.ToInt32(reader.GetValue(0), CultureInfo.InvariantCulture);
            hotelId = Str(reader.GetValue(1));
        }

        if (affected <= 0) return UserListResult.Fail("No record updated.");

        // The legacy log line, same shape, same table. The password is NOT in it.
        await LogAsync(
            hotelId,
            "(Change User Password),HID=" + hid + ",HotelId=" + hotelId,
            audit, cancellationToken).ConfigureAwait(false);

        return UserListResult.Done("Password updated successfully.");
    }

    /// <summary>
    /// The legacy ToggleUserStatus() UPDATE. The status to flip FROM is read here, not
    /// posted, so the caller cannot decide what the row currently is.
    /// </summary>
    private const string StatusSql = @"
SET NOCOUNT ON;

DECLARE @hotel varchar(50);
DECLARE @current varchar(50);
DECLARE @next varchar(50);

SELECT TOP 1
       @hotel = CAST(hotel_id AS varchar(50)),
       @current = ISNULL(activestatus, '')
FROM Hms_accounts
WHERE hid = @hid
  AND ISNULL(role, '') <> 'hotel';

IF @hotel IS NULL
    SELECT CAST(0 AS int) AS affected, CAST('' AS varchar(50)) AS newstatus,
           CAST('' AS varchar(50)) AS hotelid;
ELSE
BEGIN
    SET @next = CASE
                    WHEN UPPER(LTRIM(RTRIM(@current))) = 'ACTIVE' THEN 'INACTIVE'
                    ELSE 'ACTIVE'
                END;

    /* same as the password statement: the role guard is on the UPDATE, and hid
       alone is the key - see the comment there. */
    UPDATE Hms_accounts
    SET activestatus = @next
    WHERE hid = @hid
      AND ISNULL(role, '') <> 'hotel';

    SELECT @@ROWCOUNT AS affected, @next AS newstatus, @hotel AS hotelid;
END";

    public async Task<UserListResult> ToggleStatusAsync(
        string hid, UserListAudit audit, CancellationToken cancellationToken)
    {
        int affected;
        string status;
        string hotelId;

        await using (var connection = await OpenAsync(cancellationToken).ConfigureAwait(false))
        await using (var command = Command(connection, StatusSql))
        {
            command.Parameters.Add(Text("@hid", UserListLimits.MaxHidLength, hid));

            await using var reader = await command
                .ExecuteReaderAsync(CommandBehavior.SequentialAccess, cancellationToken)
                .ConfigureAwait(false);

            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                return UserListResult.Fail("No record updated.");

            affected = Convert.ToInt32(reader.GetValue(0), CultureInfo.InvariantCulture);
            status = Str(reader.GetValue(1));
            hotelId = Str(reader.GetValue(2));
        }

        if (affected <= 0) return UserListResult.Fail("No record updated.");

        await LogAsync(
            hotelId,
            "(Update User Status),HID=" + hid + ",Status=" + status + ",HotelId=" + hotelId,
            audit, cancellationToken).ConfigureAwait(false);

        return UserListResult.Done("User status updated successfully.", status);
    }

    // ------------------------------------------------------------------ delete

    /// <summary>
    /// Deletes one account - only when it is INACTIVE, and never a role = 'hotel'
    /// account. Both rules are in the DELETE's own WHERE, so a row that was made
    /// active again between the confirm and the click is not deleted. The status and
    /// the hotel are read from the row, never from the caller.
    /// </summary>
    private const string DeleteSql = @"
SET NOCOUNT ON;

DECLARE @hotel varchar(50);
DECLARE @user nvarchar(256);
DECLARE @current varchar(50);

SELECT TOP 1
       @hotel = CAST(hotel_id AS varchar(50)),
       @user = ISNULL(username, ''),
       @current = UPPER(LTRIM(RTRIM(ISNULL(activestatus, ''))))
FROM Hms_accounts
WHERE hid = @hid
  AND ISNULL(role, '') <> 'hotel';

IF @hotel IS NULL
    SELECT CAST(0 AS int) AS affected, CAST('missing' AS varchar(20)) AS reason,
           CAST('' AS varchar(50)) AS hotelid, CAST('' AS nvarchar(256)) AS username;
ELSE IF @current <> 'INACTIVE'
    SELECT CAST(0 AS int) AS affected, CAST('active' AS varchar(20)) AS reason,
           @hotel AS hotelid, @user AS username;
ELSE
BEGIN
    DELETE FROM Hms_accounts
    WHERE hid = @hid
      AND ISNULL(role, '') <> 'hotel'
      AND UPPER(LTRIM(RTRIM(ISNULL(activestatus, '')))) = 'INACTIVE';

    SELECT @@ROWCOUNT AS affected, CAST('' AS varchar(20)) AS reason,
           @hotel AS hotelid, @user AS username;
END";

    public async Task<UserListResult> DeleteAsync(
        string hid, UserListAudit audit, CancellationToken cancellationToken)
    {
        int affected;
        string reason, hotelId, username;

        await using (var connection = await OpenAsync(cancellationToken).ConfigureAwait(false))
        await using (var command = Command(connection, DeleteSql))
        {
            command.Parameters.Add(Text("@hid", UserListLimits.MaxHidLength, hid));

            await using var reader = await command
                .ExecuteReaderAsync(CommandBehavior.SequentialAccess, cancellationToken)
                .ConfigureAwait(false);

            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                return UserListResult.Fail("No record deleted.");

            affected = Convert.ToInt32(reader.GetValue(0), CultureInfo.InvariantCulture);
            reason = Str(reader.GetValue(1));
            hotelId = Str(reader.GetValue(2));
            username = Str(reader.GetValue(3));
        }

        if (reason == "active") return UserListResult.Fail("Make the user inactive first, then delete.");
        if (affected <= 0) return UserListResult.Fail("No record deleted.");

        await LogAsync(
            hotelId,
            "(Delete User),HID=" + hid + ",Username=" + username + ",HotelId=" + hotelId,
            audit, cancellationToken).ConfigureAwait(false);

        return UserListResult.Done("User deleted successfully.", string.Empty);
    }

    // ------------------------------------------------------------- sessions / logs

    /// <summary>Accounts per round trip. Well under SQL Server's 2100-parameter cap.</summary>
    private const int LastActiveBatch = 500;

    /// <summary>
    /// ActionLogTB.userid holds the account's user_id or its username (the same two
    /// keys the rest of the app accepts), so a row matches on either.
    /// </summary>
    private const string MatchUser =
        "(a.userid = LTRIM(RTRIM(ha.username)) OR " +
        "(ha.user_id IS NOT NULL AND a.userid = LTRIM(RTRIM(CONVERT(nvarchar(200), ha.user_id)))))" +
        // A hotel's own user: only that hotel's rows, so two hotels that both have a
        // "frontdesk" account never see each other's log. Main Users (-1 / 0) work
        // across hotels, so they are not limited.
        " AND (CAST(ha.hotel_id AS varchar(50)) IN ('-1', '0', '') OR ha.hotel_id IS NULL" +
        " OR CAST(a.hotel_id AS varchar(50)) = CAST(ha.hotel_id AS varchar(50)))";

    public async Task AttachLastActiveAsync(List<UserListAccount> users, CancellationToken cancellationToken)
    {
        if (users == null || users.Count == 0) return;

        var ids = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var u in users)
        {
            var h = (u.Hid ?? string.Empty).Trim();
            if (h.Length > 0 && h.Length <= UserListLimits.MaxHidLength && seen.Add(h)) ids.Add(h);
        }
        if (ids.Count == 0) return;

        var found = new Dictionary<string, (string When, string What)>(StringComparer.Ordinal);

        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);

        for (int start = 0; start < ids.Count; start += LastActiveBatch)
        {
            int count = Math.Min(LastActiveBatch, ids.Count - start);
            var list = new StringBuilder();
            for (int i = 0; i < count; i++)
            {
                if (i > 0) list.Append(',');
                list.Append("@h").Append(i.ToString(CultureInfo.InvariantCulture));
            }

            // The newest ActionLogTB row of each account. ID is the table's identity,
            // so the highest ID is the latest row; date/time are text and are only shown.
            string sql =
                "SET NOCOUNT ON;\n" +
                "SELECT CAST(ha.hid AS varchar(50)), x.[date], x.[time], x.module, x.[action]\n" +
                "FROM Hms_accounts ha\n" +
                "CROSS APPLY (SELECT TOP (1) a.[date], a.[time], a.module, a.[action]\n" +
                "             FROM ActionLogTB a WHERE " + MatchUser + "\n" +
                "             ORDER BY a.ID DESC) x\n" +
                "WHERE ha.hid IN (" + list + ");";

            await using var command = Command(connection, sql);
            for (int i = 0; i < count; i++)
                command.Parameters.Add(Text("@h" + i.ToString(CultureInfo.InvariantCulture),
                    UserListLimits.MaxHidLength, ids[start + i]));

            await using var reader = await command
                .ExecuteReaderAsync(CommandBehavior.SequentialAccess, cancellationToken)
                .ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var hid = Str(reader.GetValue(0));
                var when = FormatStamp(Str(reader.GetValue(1)), Str(reader.GetValue(2)));
                var module = Str(reader.GetValue(3)).Trim();
                var action = Str(reader.GetValue(4)).Trim();
                var what = module.Length > 0 && action.Length > 0 ? module + " - " + action : module + action;
                found[hid] = (when, what);
            }
        }

        foreach (var u in users)
        {
            if (found.TryGetValue((u.Hid ?? string.Empty).Trim(), out var hit))
            {
                u.LastActive = hit.When;
                u.LastActivity = hit.What;
            }
        }
    }

    /// <summary>The account, then its ActionLogTB rows newest first.</summary>
    private const string LogsSql = @"
SET NOCOUNT ON;

DECLARE @uid nvarchar(200);
DECLARE @full nvarchar(200);
DECLARE @hotelname nvarchar(200);

SELECT ISNULL(ha.username, ''), ISNULL(ha.fullname, ''),
       ISNULL(NULLIF(hs.name, ''), ISNULL(ha.hotelname, ''))
FROM Hms_accounts ha
LEFT JOIN HotelsSignUpTB hs
    ON CAST(hs.hotel_id AS varchar(50)) = CAST(ha.hotel_id AS varchar(50))
WHERE ha.hid = @hid;

/* exactly this one account's rows - the same rule the Session column uses */
SELECT TOP (@take) a.ID, a.module, a.[action], a.[date], a.[time], a.pc, a.ip,
       ISNULL(CONVERT(nvarchar(50), a.hotel_id), ''), a.[description],
       ISNULL(hn.name, '')
FROM Hms_accounts ha
JOIN ActionLogTB a ON " + MatchUser + @"
OUTER APPLY (
    /* the name of the hotel the action was done in */
    SELECT TOP (1) LTRIM(RTRIM(hs.name)) AS name
    FROM HotelsSignUpTB hs
    WHERE CAST(hs.hotel_id AS varchar(50)) = LTRIM(RTRIM(CAST(a.hotel_id AS varchar(50))))
) hn
WHERE ha.hid = @hid
ORDER BY a.ID DESC;";

    public async Task<UserListLogsViewModel> LoadLogsAsync(string hid, CancellationToken cancellationToken)
    {
        var model = new UserListLogsViewModel();
        var id = (hid ?? string.Empty).Trim();
        if (id.Length == 0) return model;

        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = Command(connection, LogsSql);
        command.Parameters.Add(Text("@hid", UserListLimits.MaxHidLength, id));
        command.Parameters.Add(new SqlParameter("@take", SqlDbType.Int) { Value = UserListLimits.MaxLogRows + 1 });

        await using var reader = await command
            .ExecuteReaderAsync(CommandBehavior.SequentialAccess, cancellationToken)
            .ConfigureAwait(false);

        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            model.NotFound = true;      // no such account
            return model;
        }
        model.Username = Str(reader.GetValue(0)).Trim();
        model.FullName = Str(reader.GetValue(1));
        model.HotelName = Str(reader.GetValue(2));

        await reader.NextResultAsync(cancellationToken).ConfigureAwait(false);

        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            if (model.Entries.Count >= UserListLimits.MaxLogRows) { model.Truncated = true; break; }

            // SequentialAccess: the columns must be read in order, 0 to 9.
            var logId = Str(reader.GetValue(0));
            var module = Str(reader.GetValue(1));
            var action = Str(reader.GetValue(2));
            var date = Str(reader.GetValue(3));
            var time = Str(reader.GetValue(4));
            var pc = Str(reader.GetValue(5));
            var ip = Str(reader.GetValue(6));
            var hotelId = Str(reader.GetValue(7));
            var description = Str(reader.GetValue(8));
            var hotelName = Str(reader.GetValue(9));

            model.Entries.Add(new UserListLogEntry
            {
                LogId = logId,
                Module = module,
                Action = action,
                When = FormatStamp(date, time),
                Pc = pc,
                Ip = ip,
                HotelId = hotelId,
                HotelName = hotelName,
                Description = description
            });
        }

        return model;
    }

    private static readonly string[] DateFormats =
    {
        "MM-dd-yyyy", "M-d-yyyy", "MM/dd/yyyy", "M/d/yyyy", "yyyy-MM-dd", "dd-MM-yyyy", "dd/MM/yyyy",
        "MM-dd-yyyy hh:mm:ss tt", "M/d/yyyy h:mm:ss tt", "yyyy-MM-dd HH:mm:ss", "yyyy-MM-dd HH:mm:ss.fff"
    };

    private static readonly string[] TimeFormats =
    {
        "hh:mm:ss tt", "h:mm:ss tt", "hh:mm tt", "h:mm tt", "HH:mm:ss", "H:mm:ss", "HH:mm", "HH:mm:ss.fffffff"
    };

    /// <summary>
    /// ActionLogTB keeps the date and the time as text in two columns. Shown as
    /// "12/1/2026 9:27:41 AM". A value that cannot be read is shown exactly as stored,
    /// so a row is never hidden because of its date.
    /// </summary>
    private static string FormatStamp(string rawDate, string rawTime)
    {
        var d = (rawDate ?? string.Empty).Trim();
        var t = (rawTime ?? string.Empty).Trim();
        if (d.Length == 0 && t.Length == 0) return string.Empty;

        if (!DateTime.TryParseExact(d, DateFormats, CultureInfo.InvariantCulture,
                DateTimeStyles.AllowWhiteSpaces, out var day) &&
            !DateTime.TryParse(d, CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces, out day))
        {
            return (d + " " + t).Trim();
        }

        var clock = day.TimeOfDay;
        if (t.Length > 0)
        {
            if (DateTime.TryParseExact(t, TimeFormats, CultureInfo.InvariantCulture,
                    DateTimeStyles.AllowWhiteSpaces | DateTimeStyles.NoCurrentDateDefault, out var tt) ||
                DateTime.TryParse(t, CultureInfo.InvariantCulture,
                    DateTimeStyles.AllowWhiteSpaces | DateTimeStyles.NoCurrentDateDefault, out tt))
            {
                clock = tt.TimeOfDay;
            }
            else
            {
                return day.ToString("M/d/yyyy", CultureInfo.InvariantCulture) + " " + t;
            }
        }
        else if (clock == TimeSpan.Zero)
        {
            return day.ToString("M/d/yyyy", CultureInfo.InvariantCulture);
        }

        return day.Date.Add(clock).ToString("M/d/yyyy h:mm:ss tt", CultureInfo.InvariantCulture);
    }

    // ------------------------------------------------------------------ logging

    /// <summary>The legacy InsertLog() statement and table, unchanged.</summary>
    private const string LogSql = @"
SET NOCOUNT ON;

INSERT INTO LogTB (hotel_id, description, date, ip, system, username)
VALUES (@hotelid, @Description, @Date, @IP, @System, @Username);";

    /// <summary>
    /// The audit row. Wrapped in its own try/catch exactly as the legacy page wrapped
    /// it: a logger that fails must not turn a successful password change into an
    /// error on screen. It is logged through ILogger instead of being swallowed.
    /// </summary>
    private async Task LogAsync(
        string hotelId, string description, UserListAudit audit, CancellationToken cancellationToken)
    {
        try
        {
            await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
            await using var command = Command(connection, LogSql);

            command.Parameters.Add(Text("@hotelid", UserListLimits.MaxHotelIdLength,
                hotelId.Length == 0 ? UserListLimits.AllHotelsId : hotelId));
            command.Parameters.Add(NText("@Description", 1000, description));
            command.Parameters.Add(Stamp("@Date", DateTime.Now));
            // Never NULL: NText() maps "" to DBNull, and a NOT NULL audit column
            // would then reject the INSERT - the password change would succeed and
            // no audit row would exist. The legacy page always sent a string.
            command.Parameters.Add(Always("@IP", 100, audit.IpAddress));
            command.Parameters.Add(Always("@System", 200, audit.ActedBy));
            command.Parameters.Add(Always("@Username", 200, audit.UserName));

            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "The User List audit row could not be written.");
        }
    }

    /// <summary>The legacy LogException() statement and table, unchanged.</summary>
    private const string ErrorLogSql = @"
SET NOCOUNT ON;

INSERT INTO ErrorLogTB (page_name, description, date, hotel_id, ip, system, username)
VALUES (@pagename, @Description, @Date, @hotel, @IP, @System, @Username);";

    /// <summary>
    /// Writes the page's own error row. page_name stays 'userlist', the legacy value,
    /// so any report or filter already built on ErrorLogTB keeps working.
    /// </summary>
    public async Task LogErrorAsync(
        string hotelId, Exception error, UserListAudit audit, CancellationToken cancellationToken)
    {
        try
        {
            await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
            await using var command = Command(connection, ErrorLogSql);

            command.Parameters.Add(Text("@pagename", 100, "userlist"));
            command.Parameters.Add(NText("@Description", 4000, error.ToString()));
            command.Parameters.Add(Stamp("@Date", DateTime.Now));
            command.Parameters.Add(Text("@hotel", UserListLimits.MaxHotelIdLength,
                hotelId.Length == 0 ? UserListLimits.AllHotelsId : hotelId));
            command.Parameters.Add(Always("@IP", 100, audit.IpAddress));
            command.Parameters.Add(Always("@System", 200, audit.MachineName));
            command.Parameters.Add(Always("@Username", 200, audit.UserName));

            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "The User List error row could not be written.");
        }
    }
}
