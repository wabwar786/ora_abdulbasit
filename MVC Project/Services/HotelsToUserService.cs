#nullable enable

using System;
using System.Collections.Generic;
using System.Data;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Orapmshms.Models;

namespace Orapmshms.Services;

/// <summary>
/// HotelsToUser - was HotelsToUser.aspx.cs.
///
/// The statements are the old page's, column for column. What changed is mechanical:
/// SELECT * became named columns, AddWithValue became typed parameters with a size,
/// CommandTimeout is set on every command, every connection is in an await using (the old
/// bindData() leaked its connection whenever the query threw), and the per-row INSERT loop
/// became one multi-row INSERT per batch.
///
/// Two things are new, and only these two: ids are checked against the database before the
/// allocate runs, and the allocate is written to LogTB. Both are additions; nothing the old
/// page did was removed or reordered.
/// </summary>
public sealed class HotelsToUserService : IHotelsToUserService
{
    private readonly string _connectionString;
    private readonly ILogger<HotelsToUserService> _logger;

    public HotelsToUserService(IConfiguration configuration, ILogger<HotelsToUserService> logger)
    {
        _connectionString = configuration.GetConnectionString("con") ?? string.Empty;
        _logger = logger;
    }

    // ===================================================================== statements

    // legacy GetDDLHotels(): "select user_id,hotelname, username, Email from Hms_accounts
    // where hotel_id='-1'". Same columns, same filter; the literal is now a parameter.
    // No ORDER BY, exactly as before, so the dropdown keeps the order it has today.
    private const string UsersSql = @"
SELECT user_id, hotelname, username, Email
FROM Hms_accounts
WHERE hotel_id = @NoHotel";

    // legacy bindData(): "select * from HotelsSignUpTB order by name asc".
    // Only the two columns the repeater actually used are read.
    private const string HotelsSql = @"
SELECT hotel_id, name
FROM HotelsSignUpTB
ORDER BY name ASC";

    // the role of the signed-in account, from the database. The old page took it from
    // ?rl= as base64, so rl=U3VwZXJVc2Vy passed the check.
    private const string RoleSql = @"
SELECT TOP 1 role
FROM Hms_accounts
WHERE CONVERT(varchar(200), user_id) = @UserId";

    // the target of an allocate must be a real user account, picked the same way the
    // dropdown is populated
    private const string IsUserSql = @"
SELECT COUNT(1)
FROM Hms_accounts
WHERE CONVERT(varchar(200), user_id) = @UserId
  AND hotel_id = @NoHotel";

    // how many hotels each account already holds, in one grouped read instead of one
    // query per account. Used only to say what an Allocate is about to replace.
    private const string AllocatedCountsSql = @"
SELECT CONVERT(varchar(200), UserId) AS UserId, COUNT(1) AS RowCountValue
FROM UserHotelAccess
GROUP BY CONVERT(varchar(200), UserId)";

    // which hotels each account holds - one read for the whole Create User grid
    private const string AccessSql = @"
SELECT CONVERT(varchar(200), UserId) AS UserId, CONVERT(varchar(200), HotelId) AS HotelId
FROM UserHotelAccess";

    // legacy btn_AllocateClick, unchanged
    private const string DeleteAccessSql = @"
DELETE FROM UserHotelAccess WHERE UserId = @UserId";

    // legacy InsertLog()
    private const string LogSql = @"
INSERT INTO LogTB (hotel_id, description, date, ip, system, username)
VALUES (@hotelid, @Description, @Date, @IP, @System, @Username)";

    // legacy LogException() - with the page name corrected from "PagesToHotel"
    private const string ErrorLogSql = @"
INSERT INTO ErrorLogTB (page_name, description, date, hotel_id, ip, system, username)
VALUES (@pagename, @Description, @Date, @hotel, @IP, @System, @Username)";

    // ========================================================================= reads

    public async Task<List<HotelsToUserAccount>> GetUsersAsync(CancellationToken cancellationToken)
    {
        var rows = new List<HotelsToUserAccount>();

        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

        await using var command = new SqlCommand(UsersSql, connection)
        {
            CommandTimeout = HotelsToUserRules.CommandTimeoutSeconds
        };

        command.Parameters.Add("@NoHotel", SqlDbType.VarChar, 50).Value =
            HotelsToUserRules.UserAccountHotelId;

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

        var oUserId = reader.GetOrdinal("user_id");
        var oHotelName = reader.GetOrdinal("hotelname");
        var oUserName = reader.GetOrdinal("username");
        var oEmail = reader.GetOrdinal("Email");

        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var id = Text(reader, oUserId);
            if (id.Length == 0) { continue; }

            rows.Add(new HotelsToUserAccount
            {
                UserId = id,
                UserName = Text(reader, oUserName),
                Email = Text(reader, oEmail),
                HotelName = Text(reader, oHotelName)
            });
        }

        return rows;
    }

    public async Task<List<HotelsToUserHotel>> GetHotelsAsync(CancellationToken cancellationToken)
    {
        var rows = new List<HotelsToUserHotel>();

        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

        await using var command = new SqlCommand(HotelsSql, connection)
        {
            CommandTimeout = HotelsToUserRules.CommandTimeoutSeconds
        };

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

        var oId = reader.GetOrdinal("hotel_id");
        var oName = reader.GetOrdinal("name");

        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var id = Text(reader, oId);
            if (id.Length == 0) { continue; }

            rows.Add(new HotelsToUserHotel { HotelId = id, Name = Text(reader, oName) });
        }

        return rows;
    }

    public async Task<Dictionary<string, int>?> GetAllocatedCountsAsync(CancellationToken cancellationToken)
    {
        var map = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        try
        {
            await using var connection = new SqlConnection(_connectionString);
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

            await using var command = new SqlCommand(AllocatedCountsSql, connection)
            {
                CommandTimeout = HotelsToUserRules.CommandTimeoutSeconds
            };

            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var id = Text(reader, 0);
                if (id.Length == 0) { continue; }

                map[id] = reader.IsDBNull(1) ? 0 : Convert.ToInt32(reader.GetValue(1));
            }
        }
        catch (Exception) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // null, NOT an empty map: the page still opens, but the confirm step then says
            // "may already have hotels" instead of quietly deciding there are none
            _logger.LogError(ex, "HotelsToUser: the allocated counts could not be read.");
            return null;
        }

        return map;
    }

    public async Task<Dictionary<string, List<string>>> GetAccessAsync(CancellationToken cancellationToken)
    {
        var map = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);

        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

        await using var command = new SqlCommand(AccessSql, connection)
        {
            CommandTimeout = HotelsToUserRules.CommandTimeoutSeconds
        };

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var userId = Text(reader, 0);
            var hotelId = Text(reader, 1);
            if (userId.Length == 0 || hotelId.Length == 0) { continue; }

            if (!map.TryGetValue(userId, out var list))
            {
                list = new List<string>();
                map[userId] = list;
            }

            if (!list.Contains(hotelId, StringComparer.OrdinalIgnoreCase)) { list.Add(hotelId); }
        }

        return map;
    }

    public async Task<string?> GetRoleAsync(string userId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(userId)) { return null; }

        try
        {
            await using var connection = new SqlConnection(_connectionString);
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

            await using var command = new SqlCommand(RoleSql, connection)
            {
                CommandTimeout = HotelsToUserRules.CommandTimeoutSeconds
            };

            command.Parameters.Add("@UserId", SqlDbType.VarChar, HotelsToUserRules.MaxIdLength)
                .Value = userId;

            var value = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);

            // no row for this account - the caller must not read that as "allowed"
            if (value is null || value == DBNull.Value) { return null; }

            return Convert.ToString(value) ?? string.Empty;
        }
        catch (Exception) when (cancellationToken.IsCancellationRequested)
        {
            // SqlClient usually surfaces a cancelled token as SqlException, not as
            // OperationCanceledException. Let it travel; it is not a failure.
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "HotelsToUser: the role lookup failed for user {UserId}.", userId);
            return null;
        }
    }

    public async Task<bool> IsAllocatableUserAsync(string userId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(userId)) { return false; }

        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

        await using var command = new SqlCommand(IsUserSql, connection)
        {
            CommandTimeout = HotelsToUserRules.CommandTimeoutSeconds
        };

        command.Parameters.Add("@UserId", SqlDbType.VarChar, HotelsToUserRules.MaxIdLength).Value = userId;
        command.Parameters.Add("@NoHotel", SqlDbType.VarChar, 50).Value =
            HotelsToUserRules.UserAccountHotelId;

        var value = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);

        return value is not null && value != DBNull.Value && Convert.ToInt32(value) > 0;
    }

    // ====================================================================== allocate

    public async Task<int> ClearAsync(string userId, CancellationToken cancellationToken)
    {
        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

        // the same statement AllocateAsync starts with
        await using var del = new SqlCommand(DeleteAccessSql, connection)
        {
            CommandTimeout = HotelsToUserRules.CommandTimeoutSeconds
        };
        del.Parameters.Add("@UserId", SqlDbType.VarChar, HotelsToUserRules.MaxIdLength).Value = userId;
        return await del.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<int> AllocateAsync(
        string userId,
        IReadOnlyList<string> hotelIds,
        CancellationToken cancellationToken)
    {
        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

        // Only ids that really exist are written. The old page took whatever the hidden
        // field held, so a crafted post could put any value into UserHotelAccess - the
        // table every other module reads to decide which hotel a user may see.
        var asked = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var raw in hotelIds)
        {
            if (string.IsNullOrWhiteSpace(raw)) { continue; }

            var id = raw.Trim();
            if (id.Length > HotelsToUserRules.MaxIdLength) { continue; }
            if (!seen.Add(id)) { continue; }

            asked.Add(id);
        }

        if (asked.Count == 0) { return 0; }

        // the ids are confirmed against the table in batches, with a predicate - the
        // whole hotel list is never pulled into memory
        var wanted = await CanonicalHotelIdsAsync(connection, asked, cancellationToken)
            .ConfigureAwait(false);

        if (wanted.Count == 0) { return 0; }

        await using var transaction =
            (SqlTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            // a) the old mappings, exactly the old statement
            await using (var del = new SqlCommand(DeleteAccessSql, connection, transaction)
            {
                CommandTimeout = HotelsToUserRules.CommandTimeoutSeconds
            })
            {
                del.Parameters.Add("@UserId", SqlDbType.VarChar, HotelsToUserRules.MaxIdLength).Value = userId;
                await del.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            // b) the new ones. The old page ran one INSERT per hotel; this runs one
            //    statement per batch, which is the whole speed difference on a big list.
            const int batchSize = 400;

            for (var start = 0; start < wanted.Count; start += batchSize)
            {
                var end = Math.Min(start + batchSize, wanted.Count);

                var sql = new StringBuilder("INSERT INTO UserHotelAccess (UserId, HotelId) VALUES ");

                await using var ins = new SqlCommand { Connection = connection, Transaction = transaction };
                ins.CommandTimeout = HotelsToUserRules.CommandTimeoutSeconds;
                ins.Parameters.Add("@UserId", SqlDbType.VarChar, HotelsToUserRules.MaxIdLength).Value = userId;

                for (var i = start; i < end; i++)
                {
                    if (i > start) { sql.Append(", "); }

                    var name = "@h" + (i - start).ToString(CultureInfo.InvariantCulture);
                    sql.Append("(@UserId, ").Append(name).Append(')');

                    ins.Parameters.Add(name, SqlDbType.VarChar, HotelsToUserRules.MaxIdLength).Value = wanted[i];
                }

                ins.CommandText = sql.ToString();

                // the return value is NOT used as the count: a trigger with SET NOCOUNT ON
                // makes it -1, which would travel to the page as "-1 hotels allocated"
                await ins.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return wanted.Count;
        }
        catch (Exception)
        {
            // nothing is half-written: either the DELETE and every INSERT went in, or none did
            await SafeRollbackAsync(transaction, cancellationToken).ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// Returns the ids exactly as HotelsSignUpTB spells them - not as the caller spelt
    /// them. On a case-sensitive collation an echoed "htl-a1" would be stored and would
    /// then never join back to "HTL-A1": allocated on paper, no access in practice.
    /// </summary>
    private async Task<List<string>> CanonicalHotelIdsAsync(
        SqlConnection connection,
        IReadOnlyList<string> asked,
        CancellationToken cancellationToken)
    {
        // what comes back IS the answer. Re-matching the rows against the caller's
        // spelling with .NET's OrdinalIgnoreCase would disagree with the column's own
        // collation - an accent- or width-insensitive collation matches in SQL and then
        // misses in .NET, and the hotel is silently dropped from the allocate.
        var canonical = new List<string>();
        var added = new HashSet<string>(StringComparer.Ordinal);

        const int lookupBatch = 400;

        for (var start = 0; start < asked.Count; start += lookupBatch)
        {
            var end = Math.Min(start + lookupBatch, asked.Count);

            var sql = new StringBuilder("SELECT hotel_id FROM HotelsSignUpTB WHERE hotel_id IN (");

            await using var command = new SqlCommand { Connection = connection };
            command.CommandTimeout = HotelsToUserRules.CommandTimeoutSeconds;

            for (var i = start; i < end; i++)
            {
                if (i > start) { sql.Append(", "); }

                var name = "@c" + (i - start).ToString(CultureInfo.InvariantCulture);
                sql.Append(name);

                command.Parameters.Add(name, SqlDbType.VarChar, HotelsToUserRules.MaxIdLength)
                    .Value = asked[i];
            }

            sql.Append(')');
            command.CommandText = sql.ToString();

            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var id = Text(reader, 0);
                if (id.Length > 0 && added.Add(id)) { canonical.Add(id); }
            }
        }

        return canonical;
    }

    private async Task SafeRollbackAsync(SqlTransaction transaction, CancellationToken cancellationToken)
    {
        try
        {
            await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // the transaction may already be gone with the connection; nothing was committed.
            // A cancelled request tears the connection down on purpose, so that is not a fault.
            if (cancellationToken.IsCancellationRequested)
            {
                _logger.LogDebug(ex, "HotelsToUser: the allocate was cancelled before it committed.");
            }
            else
            {
                _logger.LogWarning(ex, "HotelsToUser: the allocate rollback could not be completed.");
            }
        }
    }

    // ========================================================================= logs

    public async Task WriteLogAsync(
        string hotelId,
        string userName,
        string systemUser,
        string description,
        CancellationToken cancellationToken)
    {
        try
        {
            await using var connection = new SqlConnection(_connectionString);
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

            await using var command = new SqlCommand(LogSql, connection)
            {
                CommandTimeout = HotelsToUserRules.CommandTimeoutSeconds
            };

            // the old page wrote the literal "ip" into this column; X-Forwarded-For is a
            // request header anyone can set, so it is still not trusted here
            command.Parameters.Add("@hotelid", SqlDbType.VarChar, 200).Value = Cap(hotelId, 200);
            command.Parameters.Add("@Description", SqlDbType.VarChar, 2000).Value = Cap(description, 2000);
            // the legacy page wrote a culture-formatted STRING here, so this column may be
            // varchar. An invariant yyyy-MM-dd HH:mm:ss is unambiguous for a datetime column
            // too, whatever the server's DATEFORMAT, and it sorts correctly as text.
            command.Parameters.Add("@Date", SqlDbType.VarChar, 23).Value =
                DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
            command.Parameters.Add("@IP", SqlDbType.VarChar, 50).Value = "ip";
            command.Parameters.Add("@System", SqlDbType.VarChar, 200).Value = Cap(systemUser, 200);
            command.Parameters.Add("@Username", SqlDbType.VarChar, 200).Value = Cap(userName, 200);

            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // the audit row is optional - it must never take the allocate down with it,
            // and it must never print the exception into the page the way the old one did
            _logger.LogError(ex, "HotelsToUser: the LogTB row could not be written.");
        }
    }

    public async Task WriteErrorLogAsync(
        string hotelId,
        string userName,
        string description,
        CancellationToken cancellationToken)
    {
        try
        {
            await using var connection = new SqlConnection(_connectionString);
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

            await using var command = new SqlCommand(ErrorLogSql, connection)
            {
                CommandTimeout = HotelsToUserRules.CommandTimeoutSeconds
            };

            command.Parameters.Add("@pagename", SqlDbType.VarChar, 200).Value =
                HotelsToUserRules.LogPageName;
            command.Parameters.Add("@Description", SqlDbType.VarChar, 2000).Value = Cap(description, 2000);
            command.Parameters.Add("@Date", SqlDbType.DateTime).Value = DateTime.Now;
            command.Parameters.Add("@hotel", SqlDbType.VarChar, 200).Value = Cap(hotelId, 200);
            command.Parameters.Add("@IP", SqlDbType.VarChar, 50).Value = "ip";
            command.Parameters.Add("@System", SqlDbType.VarChar, 200).Value = Cap(Environment.MachineName, 200);
            command.Parameters.Add("@Username", SqlDbType.VarChar, 200).Value = Cap(userName, 200);

            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "HotelsToUser: the ErrorLogTB row could not be written.");
        }
    }

    // ======================================================================= helpers

    private static string Text(SqlDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? string.Empty : (reader.GetValue(ordinal)?.ToString() ?? string.Empty).Trim();

    private static string Cap(string? value, int maxLength)
    {
        if (string.IsNullOrEmpty(value)) { return string.Empty; }

        return value.Length <= maxLength ? value : value.Substring(0, maxLength);
    }
}
