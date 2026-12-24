#nullable enable

using System;
using System.Collections.Generic;
using System.Data;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Orapmshms.Models;

namespace Orapmshms.Services;

/// <summary>
/// PagesToGeneralUser - was PagesToGeneralUser.aspx.cs.
///
/// Same tables, same columns, same upsert. What changed is mechanical or is listed in
/// HANDOVER.txt:
///
///   * The star-select became named columns; AddWithValue became typed parameters.
///   * Every string parameter is NVarChar with size -1. AddWithValue inferred NVarChar
///     anyway, but an explicit size would silently truncate a value that came out of the
///     database, and VarChar against an nvarchar column corrupts non-ASCII text and then
///     stops matching in a WHERE.
///   * The per-page loop is gone. The legacy page ran one IF EXISTS / UPDATE / INSERT
///     round trip per page per user - 158 pages x 50 users is 7,900 round trips inside
///     one transaction. Here each user costs two set-based statements whatever the page
///     count, and the page details come from AddMenuTB on the server instead of from
///     hidden fields the browser could edit.
///   * DELETE is one statement inside a transaction; the legacy one ran a statement per
///     page with no transaction at all, so a failure half way left a partial state.
///   * CommandTimeout is set on every command and everything is async.
/// </summary>
public sealed class PagesToGeneralUserService : IPagesToGeneralUserService
{
    private const int CommandTimeoutSeconds = 60;

    private readonly string _connectionString;
    private readonly ILogger<PagesToGeneralUserService> _logger;

    public PagesToGeneralUserService(IConfiguration configuration, ILogger<PagesToGeneralUserService> logger)
    {
        if (configuration == null) { throw new ArgumentNullException(nameof(configuration)); }
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _connectionString = configuration.GetConnectionString("con") ?? string.Empty;
    }

    // ------------------------------------------------------------------ helpers

    /// <summary>
    /// A value that is only WRITTEN. -1 is NVARCHAR(MAX): any smaller size can silently
    /// truncate a value that came out of the database.
    /// </summary>
    private static SqlParameter Text(string name, string? value)
    {
        return new SqlParameter(name, SqlDbType.NVarChar, -1) { Value = (object?)value ?? DBNull.Value };
    }

    /// <summary>
    /// A value that sits in a WHERE, a JOIN or an IN list. These must NOT be MAX:
    /// nvarchar(max) outranks nvarchar(n) in SQL Server's type precedence, so the server
    /// converts the COLUMN instead of the parameter and no index seek is possible - every
    /// lookup becomes a table scan, once per user, inside a transaction.
    /// 450 is far longer than any page name or user id and still inside the 900-byte key
    /// limit, so nothing can truncate.
    /// </summary>
    private static SqlParameter Key(string name, string? value)
    {
        return new SqlParameter(name, SqlDbType.NVarChar, PagesToGeneralUserOptions.KeySize)
        { Value = (object?)value ?? DBNull.Value };
    }

    private static string Read(SqlDataReader reader, int index)
    {
        return reader.IsDBNull(index) ? string.Empty : Convert.ToString(reader.GetValue(index), CultureInfo.InvariantCulture) ?? string.Empty;
    }

    private static string Trimmed(SqlDataReader reader, int index)
    {
        return Read(reader, index).Trim();
    }

    private async Task<SqlConnection> OpenAsync(CancellationToken ct)
    {
        if (_connectionString.Length == 0)
        {
            // otherwise this surfaces as "The ConnectionString property has not been
            // initialized", which reads like a transient database fault
            throw new InvalidOperationException(
                "PagesToGeneralUser: the connection string named 'con' is not configured.");
        }

        var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync(ct).ConfigureAwait(false);
        return connection;
    }

    /// <summary>Builds "@n0, @n1, ..." and binds each value. Keeps the IN clause parameterised.</summary>
    private static string BindIn(SqlCommand command, string prefix, IReadOnlyList<string> values)
    {
        var names = new List<string>(values.Count);
        for (var i = 0; i < values.Count; i++)
        {
            var name = "@" + prefix + i.ToString(CultureInfo.InvariantCulture);
            names.Add(name);
            command.Parameters.Add(Key(name, values[i]));
        }
        return string.Join(", ", names);
    }

    private static IEnumerable<List<string>> Batches(IReadOnlyList<string> source, int size)
    {
        var batch = new List<string>(size);
        foreach (var item in source)
        {
            batch.Add(item);
            if (batch.Count == size)
            {
                yield return batch;
                batch = new List<string>(size);
            }
        }
        if (batch.Count > 0) { yield return batch; }
    }

    private static string Display(string fullName, string userName, string email)
    {
        // the legacy display_name CASE expression, in C#
        var text = fullName;
        if (fullName.Length > 0 && userName.Length > 0) { text += " | "; }
        text += userName;
        if (email.Length > 0) { text += " | " + email; }
        return text.Length > 0 ? text : "(no name)";
    }

    // ------------------------------------------------------------------ reads

    public async Task<List<PagesToGeneralUserPageRow>> GetPagesAsync(CancellationToken ct)
    {
        const string sql = @"
SELECT ISNULL(menu, '')          AS menu,
       ISNULL(page_name, '')     AS page_name,
       ISNULL(category, '')      AS category,
       ISNULL(location, '')      AS location,
       ISNULL(CAST([show] AS nvarchar(50)), '') AS show_flag
  FROM AddMenuTB
 ORDER BY TRY_CONVERT(int, categoryorder) ASC, category ASC, menu ASC";

        var rows = new List<PagesToGeneralUserPageRow>();

        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        await using var command = new SqlCommand(sql, connection) { CommandTimeout = CommandTimeoutSeconds };
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);

        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            var pageName = Trimmed(reader, 1);
            if (pageName.Length == 0) { continue; }

            rows.Add(new PagesToGeneralUserPageRow
            {
                Menu = Trimmed(reader, 0),
                PageName = pageName,
                Category = Trimmed(reader, 2),
                Location = Trimmed(reader, 3),
                Show = Trimmed(reader, 4)
            });
        }

        return rows;
    }

    public async Task<List<PagesToGeneralUserAccount>> GetGeneralUsersAsync(CancellationToken ct)
    {
        const string sql = @"
SELECT ISNULL(LTRIM(RTRIM(user_id)), '') AS user_id,
       ISNULL(fullname, '')              AS fullname,
       ISNULL(username, '')              AS username,
       ISNULL(Email, '')                 AS email,
       ISNULL(role, '')                  AS role
  FROM Hms_accounts
 WHERE ISNULL(LTRIM(RTRIM(CAST(hotel_id AS varchar(50)))), '0') = @GeneralHotelId
   AND ISNULL(LTRIM(RTRIM(user_id)), '') <> ''
 ORDER BY fullname, username, Email";

        var list = new List<PagesToGeneralUserAccount>();

        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        await using var command = new SqlCommand(sql, connection) { CommandTimeout = CommandTimeoutSeconds };
        command.Parameters.Add(Key("@GeneralHotelId", PagesToGeneralUserOptions.GeneralUserHotelId));

        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            var id = Trimmed(reader, 0);
            if (id.Length == 0) { continue; }

            var fullName = Read(reader, 1);
            var userName = Read(reader, 2);
            var email = Read(reader, 3);

            list.Add(new PagesToGeneralUserAccount
            {
                Id = id,
                Display = Display(fullName.Trim(), userName.Trim(), email.Trim()),
                Sub = userName.Trim().Length > 0 ? userName.Trim() : email.Trim(),
                FullName = fullName,
                Username = userName,
                Email = email,
                Role = Read(reader, 4)
            });
        }

        return list;
    }

    public async Task<Dictionary<string, int>?> GetAllocatedAsync(string accountUserId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(accountUserId)) { return new Dictionary<string, int>(StringComparer.Ordinal); }

        const string sql = @"
SELECT ISNULL(p.page_name, '') AS page_name,
       ISNULL(p.support, 0)    AS support
  FROM PagesToGeneralUsersTB p
 WHERE p.account_user_id = @account_user_id
   AND EXISTS (SELECT 1
                 FROM Hms_accounts a
                WHERE a.user_id = @account_user_id
                  AND ISNULL(LTRIM(RTRIM(CAST(a.hotel_id AS varchar(50)))), '0') = @GeneralHotelId)";

        try
        {
            var map = new Dictionary<string, int>(StringComparer.Ordinal);

            await using var connection = await OpenAsync(ct).ConfigureAwait(false);
            await using var command = new SqlCommand(sql, connection) { CommandTimeout = CommandTimeoutSeconds };
            command.Parameters.Add(Key("@account_user_id", accountUserId));
            command.Parameters.Add(Key("@GeneralHotelId", PagesToGeneralUserOptions.GeneralUserHotelId));

            await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                var pageName = Trimmed(reader, 0);
                if (pageName.Length == 0) { continue; }

                var support = 0;
                int.TryParse(Read(reader, 1), NumberStyles.Integer, CultureInfo.InvariantCulture, out support);
                map[pageName] = support;
            }

            return map;
        }
        catch (Exception) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // null, never an empty map: an empty map would be rendered as "this user has
            // nothing allocated", which is a lie that invites a destructive re-allocate.
            _logger.LogError(ex, "PagesToGeneralUser: reading the allocated pages for {UserId} failed.", accountUserId);
            return null;
        }
    }

    public async Task<string?> GetRoleAsync(string userId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(userId)) { return null; }

        const string sql = @"SELECT TOP 1 ISNULL(role, '') FROM Hms_accounts WHERE user_id = @user_id ORDER BY user_id";

        try
        {
            await using var connection = await OpenAsync(ct).ConfigureAwait(false);
            await using var command = new SqlCommand(sql, connection) { CommandTimeout = CommandTimeoutSeconds };
            command.Parameters.Add(Key("@user_id", userId.Trim()));

            var value = await command.ExecuteScalarAsync(ct).ConfigureAwait(false);
            if (value == null || value == DBNull.Value) { return null; }
            return Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty;
        }
        catch (Exception) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "PagesToGeneralUser: the role lookup for {UserId} failed.", userId);
            return null;
        }
    }

    /// <summary>The requested ids that really are general users, with their audit columns.</summary>
    private async Task<List<PagesToGeneralUserAccount>> ResolveTargetsAsync(
        SqlConnection connection, IReadOnlyList<string> requested, CancellationToken ct)
    {
        var found = new List<PagesToGeneralUserAccount>();
        if (requested.Count == 0) { return found; }

        const string template = @"
SELECT ISNULL(LTRIM(RTRIM(user_id)), '') AS user_id,
       ISNULL(fullname, '')              AS fullname,
       ISNULL(username, '')              AS username,
       ISNULL(Email, '')                 AS email,
       ISNULL(role, '')                  AS role
  FROM Hms_accounts
 WHERE ISNULL(LTRIM(RTRIM(CAST(hotel_id AS varchar(50)))), '0') = @GeneralHotelId
   AND user_id IN ({0})";

        foreach (var batch in Batches(requested, PagesToGeneralUserOptions.BatchSize))
        {
            await using var command = new SqlCommand { Connection = connection, CommandTimeout = CommandTimeoutSeconds };
            command.Parameters.Add(Key("@GeneralHotelId", PagesToGeneralUserOptions.GeneralUserHotelId));
            var inList = BindIn(command, "u", batch);
            command.CommandText = string.Format(CultureInfo.InvariantCulture, template, inList);

            await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                var id = Trimmed(reader, 0);
                if (id.Length == 0) { continue; }

                var fullName = Read(reader, 1);
                var userName = Read(reader, 2);
                var email = Read(reader, 3);

                found.Add(new PagesToGeneralUserAccount
                {
                    Id = id,
                    Display = Display(fullName.Trim(), userName.Trim(), email.Trim()),
                    Sub = userName.Trim().Length > 0 ? userName.Trim() : email.Trim(),
                    FullName = fullName,
                    Username = userName,
                    Email = email,
                    Role = Read(reader, 4)
                });
            }
        }

        return found;
    }

    /// <summary>The requested page names that really exist in AddMenuTB, in the database's own spelling.</summary>
    private async Task<List<string>> ResolvePagesAsync(
        SqlConnection connection, IReadOnlyList<string> requested, CancellationToken ct)
    {
        var found = new List<string>();
        if (requested.Count == 0) { return found; }

        const string template = @"
SELECT DISTINCT page_name
  FROM AddMenuTB
 WHERE page_name IN ({0})";

        foreach (var batch in Batches(requested, PagesToGeneralUserOptions.BatchSize))
        {
            await using var command = new SqlCommand { Connection = connection, CommandTimeout = CommandTimeoutSeconds };
            var inList = BindIn(command, "p", batch);
            command.CommandText = string.Format(CultureInfo.InvariantCulture, template, inList);

            await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                // the DATABASE's spelling, not the browser's - a trailing space difference
                // would otherwise write a row the WHERE can never find again
                var value = Read(reader, 0);
                if (value.Trim().Length > 0) { found.Add(value); }
            }
        }

        return found;
    }

    // ------------------------------------------------------------------ writes

    public async Task<PagesToGeneralUserResult> AllocateAsync(
        IReadOnlyList<string> pageNames,
        IReadOnlyList<string> accountUserIds,
        bool allGeneralUsers,
        PagesToGeneralUserAudit audit,
        CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct).ConfigureAwait(false);

        // 1. who. Either everyone in the population, or exactly the requested ids that are
        //    in it. An id that is not a general user is counted and skipped, never written.
        List<PagesToGeneralUserAccount> targets;
        var requestedCount = accountUserIds.Count;

        if (allGeneralUsers)
        {
            targets = await GetGeneralUsersAsync(ct).ConfigureAwait(false);
            requestedCount = targets.Count;
        }
        else
        {
            targets = await ResolveTargetsAsync(connection, accountUserIds, ct).ConfigureAwait(false);
        }

        if (targets.Count == 0)
        {
            return new PagesToGeneralUserResult
            {
                Ok = false,
                Message = allGeneralUsers
                    ? "No general users were found to allocate to."
                    : "None of the selected users is a general user any more. Reload the page.",
                Skipped = requestedCount
            };
        }

        // 2. what. The page details come from AddMenuTB, so a crafted post cannot invent a
        //    page or change the menu / category / icon written against it.
        var pages = await ResolvePagesAsync(connection, pageNames, ct).ConfigureAwait(false);
        if (pages.Count == 0)
        {
            return new PagesToGeneralUserResult
            {
                Ok = false,
                Message = "None of the selected pages exists any more. Reload the page."
            };
        }

        var supportOnUpdate = PagesToGeneralUserOptions.PreserveSupportOnUpdate ? "t.support" : "0";

        var updateTemplate = @"
;WITH src AS (
    SELECT page_name,
           ISNULL(orderid, '0')       AS orderid,
           ISNULL(category, '')       AS category,
           ISNULL(menu, '')           AS menu,
           ISNULL(location, '')       AS location,
           ISNULL(icon, '')           AS icon,
           ISNULL(categoryorder, '0') AS categoryorder,
           rn = ROW_NUMBER() OVER (PARTITION BY page_name
                                   ORDER BY TRY_CONVERT(int, categoryorder), category, menu)
      FROM AddMenuTB
     WHERE page_name IN ({0})
)
UPDATE t
   SET t.orderid          = s.orderid,
       t.category         = s.category,
       t.menu             = s.menu,
       t.location         = s.location,
       t.icon             = s.icon,
       t.categoryorder    = s.categoryorder,
       t.support          = " + supportOnUpdate + @",
       t.updated_date     = GETDATE(),
       t.systemUser       = @systemUser,
       t.systemName       = @systemName,
       t.ipAddress        = @ipAddress,
       t.created_by       = @created_by,
       t.account_email    = @account_email,
       t.account_username = @account_username,
       t.account_fullname = @account_fullname,
       t.account_role     = @account_role,
       t.hotel_id         = @hotel_marker
  FROM PagesToGeneralUsersTB t WITH (UPDLOCK)
 INNER JOIN src s
    ON s.rn = 1
   AND s.page_name = t.page_name
 WHERE t.account_user_id = @account_user_id;";

        const string insertTemplate = @"
;WITH src AS (
    SELECT page_name,
           ISNULL(orderid, '0')       AS orderid,
           ISNULL(category, '')       AS category,
           ISNULL(menu, '')           AS menu,
           ISNULL(location, '')       AS location,
           ISNULL(icon, '')           AS icon,
           ISNULL(categoryorder, '0') AS categoryorder,
           rn = ROW_NUMBER() OVER (PARTITION BY page_name
                                   ORDER BY TRY_CONVERT(int, categoryorder), category, menu)
      FROM AddMenuTB
     WHERE page_name IN ({0})
)
INSERT INTO PagesToGeneralUsersTB
    (orderid, category, menu, location, page_name,
     icon, categoryorder, support,
     account_user_id, account_email, account_username, account_fullname, account_role,
     hotel_id, systemUser, systemName, ipAddress, created_by)
SELECT s.orderid, s.category, s.menu, s.location, s.page_name,
       s.icon, s.categoryorder, 0,
       @account_user_id, @account_email, @account_username, @account_fullname, @account_role,
       @hotel_marker, @systemUser, @systemName, @ipAddress, @created_by
  FROM src s
 WHERE s.rn = 1
   AND NOT EXISTS (SELECT 1
                     FROM PagesToGeneralUsersTB x WITH (UPDLOCK, HOLDLOCK)
                    WHERE x.account_user_id = @account_user_id
                      AND x.page_name = s.page_name);";

        var written = 0;
        var failed = 0;

        foreach (var target in targets)
        {
            ct.ThrowIfCancellationRequested();

            // one transaction per user, and a failure on one user does NOT abandon the
            // rest. The legacy loop let the exception escape, so users already committed
            // stayed committed, the remaining ones were never attempted, and the operator
            // was told only "Something went wrong".
            await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
            var committed = false;

            try
            {
                if (PagesToGeneralUserOptions.AllowReplaceAll)
                {
                    await using var delete = new SqlCommand(
                        "DELETE FROM PagesToGeneralUsersTB WHERE account_user_id = @account_user_id",
                        connection, transaction)
                    { CommandTimeout = CommandTimeoutSeconds };
                    delete.Parameters.Add(Key("@account_user_id", target.Id));
                    await delete.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                }

                foreach (var batch in Batches(pages, PagesToGeneralUserOptions.BatchSize))
                {
                    await using (var update = new SqlCommand { Connection = connection, Transaction = transaction, CommandTimeout = CommandTimeoutSeconds })
                    {
                        AddWriteParameters(update, target, audit);
                        var inList = BindIn(update, "p", batch);
                        update.CommandText = string.Format(CultureInfo.InvariantCulture, updateTemplate, inList);
                        await update.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                    }

                    await using (var insert = new SqlCommand { Connection = connection, Transaction = transaction, CommandTimeout = CommandTimeoutSeconds })
                    {
                        AddWriteParameters(insert, target, audit);
                        var inList = BindIn(insert, "p", batch);
                        insert.CommandText = string.Format(CultureInfo.InvariantCulture, insertTemplate, inList);
                        await insert.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                    }
                }

                await transaction.CommitAsync(ct).ConfigureAwait(false);
                committed = true;
                written++;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                failed++;
                _logger.LogError(ex, "PagesToGeneralUser: allocate failed for {UserId}; the other users continue.", target.Id);
            }
            finally
            {
                if (!committed)
                {
                    // after the command scopes have closed, so the rollback itself cannot
                    // throw "the connection is busy" and be logged as the real fault
                    try { await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false); }
                    catch (Exception rollbackError) { _logger.LogWarning(rollbackError, "PagesToGeneralUser: rollback failed for {UserId}.", target.Id); }
                }
            }
        }

        var skipped = Math.Max(0, requestedCount - targets.Count) + failed;

        return new PagesToGeneralUserResult
        {
            Ok = written > 0,
            Users = written,
            Pages = pages.Count,
            Skipped = skipped,
            Failed = failed,
            Message = failed == 0
                ? written + (written == 1 ? " user updated." : " users updated.")
                : written + " of " + (written + failed) + " users updated; "
                  + failed + (failed == 1 ? " failed and was rolled back." : " failed and were rolled back.")
        };
    }

    private static void AddWriteParameters(SqlCommand command, PagesToGeneralUserAccount target, PagesToGeneralUserAudit audit)
    {
        command.Parameters.Add(Key("@account_user_id", target.Id));
        command.Parameters.Add(Text("@account_email", target.Email));
        command.Parameters.Add(Text("@account_username", target.Username));
        command.Parameters.Add(Text("@account_fullname", target.FullName));
        command.Parameters.Add(Text("@account_role", target.Role));
        command.Parameters.Add(Text("@hotel_marker", PagesToGeneralUserOptions.GeneralUserHotelId));
        command.Parameters.Add(Text("@systemUser", audit.UserName));
        command.Parameters.Add(Text("@systemName", audit.SystemName));
        command.Parameters.Add(Text("@ipAddress", audit.Ip));
        command.Parameters.Add(Text("@created_by", audit.UserId));
    }

    public async Task<PagesToGeneralUserResult> RemoveAsync(
        string accountUserId,
        IReadOnlyList<string> pageNames,
        PagesToGeneralUserAudit audit,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(accountUserId))
        {
            return new PagesToGeneralUserResult { Ok = false, Message = "Select a preview user first." };
        }

        await using var connection = await OpenAsync(ct).ConfigureAwait(false);

        var targets = await ResolveTargetsAsync(connection, new[] { accountUserId }, ct).ConfigureAwait(false);
        if (targets.Count == 0)
        {
            return new PagesToGeneralUserResult { Ok = false, Message = "That user is not a general user any more. Reload the page." };
        }

        var target = targets[0];
        var wanted = pageNames.Where(static p => !string.IsNullOrWhiteSpace(p)).Distinct(StringComparer.Ordinal).ToList();
        if (wanted.Count == 0)
        {
            return new PagesToGeneralUserResult { Ok = false, Message = "Tick the pages to remove." };
        }

        const string template = @"
DELETE FROM PagesToGeneralUsersTB
 WHERE account_user_id = @account_user_id
   AND page_name IN ({0})";

        var removed = 0;

        await using (var transaction = (SqlTransaction)await connection.BeginTransactionAsync(ct).ConfigureAwait(false))
        {
            var committed = false;
            try
            {
                foreach (var batch in Batches(wanted, PagesToGeneralUserOptions.BatchSize))
                {
                    await using var command = new SqlCommand { Connection = connection, Transaction = transaction, CommandTimeout = CommandTimeoutSeconds };
                    command.Parameters.Add(Key("@account_user_id", target.Id));
                    var inList = BindIn(command, "p", batch);
                    command.CommandText = string.Format(CultureInfo.InvariantCulture, template, inList);

                    var affected = await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                    if (affected > 0) { removed += affected; }
                }

                await transaction.CommitAsync(ct).ConfigureAwait(false);
                committed = true;
            }
            finally
            {
                if (!committed)
                {
                    try { await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false); }
                    catch (Exception rollbackError) { _logger.LogWarning(rollbackError, "PagesToGeneralUser: rollback failed for {UserId}.", target.Id); }
                }
            }
        }

        return new PagesToGeneralUserResult
        {
            Ok = true,
            Users = 1,
            Pages = removed,
            Message = removed + (removed == 1 ? " page removed." : " pages removed.")
        };
    }

    // ------------------------------------------------------------------ logging

    public async Task WriteLogAsync(string description, PagesToGeneralUserAudit audit, CancellationToken ct)
    {
        if (!PagesToGeneralUserOptions.WriteAuditLog) { return; }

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
            command.Parameters.Add(Text("@System", audit.UserName));
            command.Parameters.Add(Text("@Username", audit.UserName));
            await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // an audit row must never be the reason a save is reported as failed
            _logger.LogWarning(ex, "PagesToGeneralUser: writing the audit row failed.");
        }
    }

    public async Task LogExceptionAsync(string message, PagesToGeneralUserAudit audit, CancellationToken ct)
    {
        const string sql = @"
INSERT INTO ErrorLogTB (page_name, description, date, hotel_id, ip, system, username)
VALUES (@pagename, @Description, @Date, @hotel, @IP, @System, @Username)";

        try
        {
            await using var connection = await OpenAsync(ct).ConfigureAwait(false);
            await using var command = new SqlCommand(sql, connection) { CommandTimeout = CommandTimeoutSeconds };
            command.Parameters.Add(Text("@pagename", "PagesToGeneralUser"));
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
            _logger.LogWarning(ex, "PagesToGeneralUser: writing the error-log row failed.");
        }
    }
}
