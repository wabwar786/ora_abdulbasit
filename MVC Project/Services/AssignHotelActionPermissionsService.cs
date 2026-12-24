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
using Orapmshms.Models;

namespace Orapmshms.Services;

/// <summary>
/// Assign Hotel Action Permissions data access.
///
/// The SQL is the legacy AssignHotelActionPermissions.aspx.cs SQL - the same tables, the
/// same joins, the same "common pages" rule and the same update-or-insert write. What is
/// new is only the plumbing around it:
///
///  - every parameter is typed and sized; there is no AddWithValue anywhere,
///  - the page read runs as one command with three result sets on one connection,
///  - the write is four set-based statements inside one transaction instead of the legacy
///    loop, which issued one round trip per hotel x page x action and then the same again
///    per user of that hotel (hundreds to thousands of round trips for one click),
///  - every command has a CommandTimeout,
///  - the caller's own hotel scope is enforced here as well as in the controller, so a
///    hand-made post cannot write to a hotel the caller may not manage.
/// </summary>
public sealed class AssignHotelActionPermissionsService : IAssignHotelActionPermissionsService
{
    private const int CommandTimeoutSeconds = 90;

    /// <summary>
    /// The hotel keys travel as parameters in one batch, so this keeps that batch inside
    /// both of SQL Server's limits - 2100 parameters and 1000 VALUES rows. It is the same
    /// number the view hands the browser, and a request above it is refused rather than
    /// quietly trimmed, so a save can never cover fewer hotels than it reports.
    /// </summary>
    private const int MaxHotelsPerRequest = AssignHotelActionPermissionsSaveRequest.MaxHotels;

    /// <summary>
    /// How many hotels, and how many (page, action) pairs, one save statement covers.
    /// A statement therefore uses at most 2 x 50 + 2 x 500 + 6 = 1106 parameters, well
    /// inside SQL Server's limit of 2100, whatever the size of the selection.
    /// </summary>
    private const int HotelsPerStatement = 50;
    private const int PairsPerStatement = 500;

    private readonly string _connectionString;

    public AssignHotelActionPermissionsService(IConfiguration configuration)
    {
        _connectionString =
            configuration.GetConnectionString("con")
            ?? configuration.GetConnectionString("DefaultConnection")
            ?? throw new InvalidOperationException(
                "Connection string 'con' was not found in appsettings.json.");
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

    private static SqlCommand Cmd(SqlConnection connection, SqlTransaction? transaction, string sql)
    {
        var command = new SqlCommand(sql, connection, transaction);
        command.CommandTimeout = CommandTimeoutSeconds;
        return command;
    }

    private static string Text(SqlDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? string.Empty : (reader.GetString(ordinal) ?? string.Empty).Trim();

    private static int Number(SqlDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? 0 : Convert.ToInt32(reader.GetValue(ordinal), CultureInfo.InvariantCulture);

    /// <summary>
    /// Splits "hotelId|userId" the way the legacy ListBox value was split, and drops
    /// anything that is not exactly two non-empty halves.
    /// </summary>
    private static bool TrySplitKey(string? key, out string hotelId, out string userId)
    {
        hotelId = string.Empty;
        userId = string.Empty;
        if (string.IsNullOrWhiteSpace(key)) return false;

        var parts = key.Split('|');
        if (parts.Length != 2) return false;

        hotelId = parts[0].Trim();
        userId = parts[1].Trim();
        return hotelId.Length > 0 && hotelId.Length <= 50 &&
               userId.Length > 0 && userId.Length <= 50;
    }

    // ------------------------------------------------------------------ hotels

    private const string HotelsSql = @"
SELECT DISTINCT
       CONVERT(varchar(50), user_id)  AS user_id,
       CONVERT(varchar(50), hotel_id) AS hotel_id,
       ISNULL(hotelname, '')          AS hotelname,
       ISNULL(fullname, username)     AS display_name
FROM dbo.Hms_accounts
WHERE role = 'hotel'
  AND ISNULL(CONVERT(varchar(50), hotel_id), '') <> ''
  AND (@any_hotel = 1 OR CONVERT(varchar(50), hotel_id) = @session_hotel)
ORDER BY hotelname, display_name;";

    public async Task<List<AssignHotelActionPermissionsHotelOption>> LoadHotelsAsync(
        AssignHotelActionPermissionsScope scope, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        return await ReadHotelsAsync(connection, null, scope, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<List<AssignHotelActionPermissionsHotelOption>> ReadHotelsAsync(
        SqlConnection connection,
        SqlTransaction? transaction,
        AssignHotelActionPermissionsScope scope,
        CancellationToken cancellationToken)
    {
        var hotels = new List<AssignHotelActionPermissionsHotelOption>();

        await using var command = Cmd(connection, transaction, HotelsSql);
        command.Parameters.Add("@any_hotel", SqlDbType.Bit).Value = scope.CanChooseAnyHotel;
        command.Parameters.Add("@session_hotel", SqlDbType.VarChar, 50).Value = scope.SessionHotelId;

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var userId = Text(reader, 0);
            var hotelId = Text(reader, 1);
            if (hotelId.Length == 0 || userId.Length == 0) continue;

            var hotelName = Text(reader, 2);
            var displayName = Text(reader, 3);

            hotels.Add(new AssignHotelActionPermissionsHotelOption
            {
                HotelId = hotelId,
                UserId = userId,
                Text = hotelName.Length > 0 ? hotelName : displayName
            });
        }

        return hotels;
    }

    // ------------------------------------------------------------------ cards

    /// <summary>
    /// Result set 1 - the pages every selected hotel has. The HAVING clause is the legacy
    /// "common pages" rule: a page counts only when all of the selected hotels have it.
    /// Result set 2 - every active page action.
    /// Result set 3 - the hotel-level permissions already stored for those hotels.
    ///
    /// {HOTEL_IDS} and {HOTEL_VALUES} are filled with @h0, @u0, @h1, @u1 ... - parameter
    /// NAMES only, never values, so this is still a fully parameterised command.
    /// The third set joins to a VALUES table rather than a long OR chain, so the big
    /// permissions table is read once instead of once per selected hotel.
    /// </summary>
    private const string CardsSqlTemplate = @"
SELECT am.menu_id                   AS menu_id,
       ISNULL(pth.category, '')     AS category,
       ISNULL(pth.menu, '')         AS menu
FROM dbo.PagesToHotelsTB pth
INNER JOIN dbo.AddMenuTB am
        ON ISNULL(am.category, '') = ISNULL(pth.category, '')
       AND ISNULL(am.menu, '')     = ISNULL(pth.menu, '')
WHERE CONVERT(varchar(50), pth.hotel_id) IN ({HOTEL_IDS})
GROUP BY am.menu_id, ISNULL(pth.category, ''), ISNULL(pth.menu, '')
HAVING COUNT(DISTINCT CONVERT(varchar(50), pth.hotel_id)) = @hotel_count
ORDER BY ISNULL(pth.category, ''), ISNULL(pth.menu, '');

SELECT pa.action_id,
       pa.menuid,
       ISNULL(pa.action_name, '') AS action_name
FROM dbo.PageActionsTB pa
WHERE ISNULL(pa.is_active, 0) = 1
ORDER BY pa.menuid, ISNULL(pa.action_name, '');

SELECT CONVERT(varchar(50), uap.hotel_id) AS hotel_id,
       uap.menuid,
       uap.action_id
FROM dbo.UserActionPermissionsTB uap
INNER JOIN (VALUES {HOTEL_VALUES}) AS hv(hotel_id, user_id)
        ON hv.hotel_id = CONVERT(varchar(50), uap.hotel_id)
       AND hv.user_id  = CONVERT(varchar(50), uap.user_id)
WHERE LOWER(LTRIM(RTRIM(ISNULL(uap.permission_for, '')))) = 'hotel'
  AND ISNULL(uap.is_active, 0) = 1
  AND ISNULL(uap.is_allowed, 0) = 1
OPTION (RECOMPILE);";

    public async Task<AssignHotelActionPermissionsCardsModel> LoadCardsAsync(
        IReadOnlyList<string> hotelKeys,
        AssignHotelActionPermissionsScope scope,
        CancellationToken cancellationToken)
    {
        var model = new AssignHotelActionPermissionsCardsModel();

        // Above the cap nothing is loaded, rather than a silent subset that would make the
        // counts on screen disagree with what a save would cover.
        if (hotelKeys != null && hotelKeys.Count > MaxHotelsPerRequest) return model;

        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);

        // The posted keys are only ever used after they have been matched against the list
        // this caller is allowed to see.
        var allowed = await ReadHotelsAsync(connection, null, scope, cancellationToken).ConfigureAwait(false);
        var chosen = Narrow(hotelKeys, allowed);
        if (chosen.Count == 0) return model;

        model.HotelCount = chosen.Count;
        var distinctHotels = DistinctHotels(chosen);

        var pages = new List<AssignHotelActionPermissionsPage>();
        var actionsByMenu = new Dictionary<int, List<AssignHotelActionPermissionsAction>>();

        // (menuId, actionId) -> how many of the selected hotels already allow it.
        var allowedCounts = new Dictionary<(int MenuId, int ActionId), int>();

        await using (var command = Cmd(connection, null, Fill(CardsSqlTemplate, chosen)))
        {
            command.Parameters.Add("@hotel_count", SqlDbType.Int).Value = distinctHotels;
            AddHotelParameters(command, chosen);

            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var menuId = Number(reader, 0);
                if (menuId <= 0) continue;
                pages.Add(new AssignHotelActionPermissionsPage
                {
                    MenuId = menuId,
                    Category = Text(reader, 1),
                    Menu = Text(reader, 2)
                });
            }

            await reader.NextResultAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var actionId = Number(reader, 0);
                var menuId = Number(reader, 1);
                if (actionId <= 0 || menuId <= 0) continue;

                if (!actionsByMenu.TryGetValue(menuId, out var list))
                {
                    list = new List<AssignHotelActionPermissionsAction>();
                    actionsByMenu[menuId] = list;
                }

                list.Add(new AssignHotelActionPermissionsAction
                {
                    ActionId = actionId,
                    MenuId = menuId,
                    ActionName = Text(reader, 2)
                });
            }

            await reader.NextResultAsync(cancellationToken).ConfigureAwait(false);
            var seen = new HashSet<(string Hotel, int MenuId, int ActionId)>();
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var hotelId = Text(reader, 0);
                var menuId = Number(reader, 1);
                var actionId = Number(reader, 2);
                if (hotelId.Length == 0 || menuId <= 0 || actionId <= 0) continue;

                // One hotel counts once, even when the table holds more than one row for it.
                if (!seen.Add((hotelId, menuId, actionId))) continue;

                var key = (menuId, actionId);
                allowedCounts[key] = allowedCounts.TryGetValue(key, out var n) ? n + 1 : 1;
            }
        }

        // The legacy rule: a box is ticked only when every selected hotel allows the action.
        foreach (var page in pages)
        {
            if (!actionsByMenu.TryGetValue(page.MenuId, out var actions)) continue;

            foreach (var action in actions)
            {
                page.Actions.Add(new AssignHotelActionPermissionsAction
                {
                    ActionId = action.ActionId,
                    MenuId = page.MenuId,
                    ActionName = action.ActionName,
                    Allowed = allowedCounts.TryGetValue((page.MenuId, action.ActionId), out var on) &&
                              on == distinctHotels
                });
            }
        }

        model.Categories = pages
            .GroupBy(p => p.Category, StringComparer.OrdinalIgnoreCase)
            .OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
            .Select(g => new AssignHotelActionPermissionsCategory
            {
                Name = g.Key,
                Pages = g.OrderBy(p => p.Menu, StringComparer.OrdinalIgnoreCase).ToList()
            })
            .ToList();

        return model;
    }

    // ------------------------------------------------------------------ save

    /// <summary>
    /// Builds the whole write set in the database and applies it with one UPDATE and one
    /// INSERT - the same update-or-insert the legacy loop did, one row at a time.
    /// </summary>
    /// <summary>
    /// The whole write, as ONE statement.
    ///
    /// Everything it needs lives in a table VARIABLE declared in the same batch, so there
    /// is no #temp table anywhere in this module. That matters: a command that carries
    /// parameters is sent inside sp_executesql, and a #temp table created in there is gone
    /// the moment that batch ends - the next command then fails with
    /// "Invalid object name '#...'".
    ///
    /// The (page, action) pairs are NOT re-derived here. They are worked out once, for the
    /// whole selection, by ReadWritablePairsAsync, and handed in. That is deliberate: when
    /// the hotels are written in chunks, a chunk must never decide for itself what the
    /// common pages are - a smaller group of hotels has MORE pages in common, and every
    /// action of those extra pages would be written as 0, silently taking permissions away
    /// on pages the user never saw.
    ///
    /// {HOTEL_VALUES} and {PAIR_VALUES} are filled with parameter NAMES (@h0, @u0, @m0,
    /// @a0 ...) plus the 1/0 this code decides itself. No value from the browser or the
    /// database is ever written into the text.
    /// </summary>
    private const string SaveSqlTemplate = @"
DECLARE @src TABLE
(
    permission_for varchar(20) COLLATE DATABASE_DEFAULT NOT NULL,
    hotel_id       varchar(50) COLLATE DATABASE_DEFAULT NOT NULL,
    user_id        varchar(50) COLLATE DATABASE_DEFAULT NOT NULL,
    menuid         int         NOT NULL,
    action_id      int         NOT NULL,
    is_allowed     bit         NOT NULL,
    PRIMARY KEY (permission_for, hotel_id, user_id, menuid, action_id)
);

WITH hotels AS
(
    SELECT hotel_id, user_id FROM (VALUES {HOTEL_VALUES}) AS hv(hotel_id, user_id)
),
pairs AS
(
    SELECT menuid, action_id, CAST(is_allowed AS bit) AS is_allowed
    FROM (VALUES {PAIR_VALUES}) AS pv(menuid, action_id, is_allowed)
),
accounts AS
(
    SELECT DISTINCT CONVERT(varchar(50), hotel_id) AS hotel_id,
                    CONVERT(varchar(50), user_id)  AS user_id
    FROM dbo.Hms_accounts
    WHERE ISNULL(CONVERT(varchar(50), hotel_id), '') <> ''
      AND ISNULL(CONVERT(varchar(50), user_id), '')  <> ''
)
INSERT INTO @src (permission_for, hotel_id, user_id, menuid, action_id, is_allowed)
/* the hotel rows - the legacy outer loop */
SELECT 'hotel', h.hotel_id, h.user_id, p.menuid, p.action_id, p.is_allowed
FROM hotels h
CROSS JOIN pairs p
UNION
/* the user rows - the legacy inner loop over GetAllUsersForHotel.
   UNION, never UNION ALL: two accounts of the same hotel produce the identical 'user'
   row twice, and the primary key above would reject it. */
SELECT 'user', h.hotel_id, ac.user_id, p.menuid, p.action_id, p.is_allowed
FROM hotels h
CROSS JOIN pairs p
INNER JOIN accounts ac ON ac.hotel_id = h.hotel_id;

/* update what is already there.
   OPTION (RECOMPILE) matters: a table variable carries no statistics, so without it the
   optimiser estimates @src at one row and picks nested loops with a full scan of
   UserActionPermissionsTB on the inside - once per source row. With it, the real row
   count is known and a single hash join is chosen instead. */
UPDATE t
   SET t.is_allowed    = s.is_allowed,
       t.is_active     = 1,
       t.updated_by    = @updated_by,
       t.updated_date  = GETDATE(),
       t.systemUser    = @systemUser,
       t.systemName    = @systemName,
       t.ipAddress     = @ipAddress
FROM dbo.UserActionPermissionsTB t
INNER JOIN @src s
        ON LOWER(LTRIM(RTRIM(ISNULL(t.permission_for, '')))) = s.permission_for
       AND CONVERT(varchar(50), t.hotel_id) = s.hotel_id
       AND CONVERT(varchar(50), t.user_id)  = s.user_id
       AND t.menuid    = s.menuid
       AND t.action_id = s.action_id
OPTION (RECOMPILE);

/* insert the rest */
INSERT INTO dbo.UserActionPermissionsTB
(
    permission_for, hotel_id, menuid, user_id, emp_id, account_user_id, action_id,
    is_allowed, is_active, created_by, created_date, updated_by, updated_date,
    systemUser, systemName, ipAddress
)
SELECT s.permission_for, s.hotel_id, s.menuid, s.user_id, NULL, NULL, s.action_id,
       s.is_allowed, 1, @created_by, GETDATE(), @updated_by, GETDATE(),
       @systemUser, @systemName, @ipAddress
FROM @src s
WHERE NOT EXISTS
(
    SELECT 1
    FROM dbo.UserActionPermissionsTB t
    WHERE LOWER(LTRIM(RTRIM(ISNULL(t.permission_for, '')))) = s.permission_for
      AND CONVERT(varchar(50), t.hotel_id) = s.hotel_id
      AND CONVERT(varchar(50), t.user_id)  = s.user_id
      AND t.menuid    = s.menuid
      AND t.action_id = s.action_id
)
OPTION (RECOMPILE);

SELECT COUNT_BIG(*) FROM @src;";

    public async Task<AssignHotelActionPermissionsSaveResult> SaveAsync(
        AssignHotelActionPermissionsSaveRequest request,
        AssignHotelActionPermissionsScope scope,
        CancellationToken cancellationToken)
    {
        if (request == null)
            return AssignHotelActionPermissionsSaveResult.Fail("Nothing was sent to save.");

        if (request.Hotels.Count > AssignHotelActionPermissionsSaveRequest.MaxHotels ||
            request.Permissions.Count > AssignHotelActionPermissionsSaveRequest.MaxPermissions)
            return AssignHotelActionPermissionsSaveResult.Fail(
                "That is more than one save can carry. Select fewer hotels and save again.");

        // One row per (page, action); the last value for a repeated pair wins.
        var permissions = new Dictionary<(int MenuId, int ActionId), bool>();
        foreach (var item in request.Permissions)
        {
            if (item == null || item.MenuId <= 0 || item.ActionId <= 0) continue;
            permissions[(item.MenuId, item.ActionId)] = item.Allowed;
        }

        if (permissions.Count == 0)
            return AssignHotelActionPermissionsSaveResult.Fail("No permission was sent to save.");

        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);

        var allowed = await ReadHotelsAsync(connection, null, scope, cancellationToken).ConfigureAwait(false);
        var chosen = Narrow(request.Hotels, allowed);

        if (chosen.Count == 0)
            return AssignHotelActionPermissionsSaveResult.Fail(
                "Select at least one hotel you are allowed to manage, then save again.");

        // Only the pages those hotels really have in common, and only the active actions of
        // those pages, may be written. This stops a hand-made post from granting an action
        // on a page the selection does not include.
        var real = await ReadWritablePairsAsync(connection, chosen, cancellationToken).ConfigureAwait(false);

        var writes = permissions.Where(p => real.Contains(p.Key)).ToList();
        if (writes.Count == 0)
            return AssignHotelActionPermissionsSaveResult.Fail(
                "Those permissions do not belong to the selected hotel(s). Reload the page and try again.");

        // The hotels and the pairs are both written in chunks, so one statement never
        // approaches SQL Server's 2100-parameter limit however large the selection is.
        // Every chunk writes the SAME pair list - the one worked out for the WHOLE
        // selection above - so a chunk can never take permissions away on a page the
        // user did not see.
        long rowsWritten = 0;

        for (var h = 0; h < chosen.Count; h += HotelsPerStatement)
        {
            var hotelSlice = chosen.GetRange(h, Math.Min(HotelsPerStatement, chosen.Count - h));

            // One transaction per group of hotels. A single transaction around the whole
            // save would hold its locks on UserActionPermissionsTB until the last chunk
            // committed, which on a large estate means the table is locked for minutes
            // and every other page that reads permissions waits. Hotels are independent
            // of each other, so the group is the right unit to be all-or-nothing.
            await using var transaction =
                (SqlTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

            try
            {
                for (var p = 0; p < writes.Count; p += PairsPerStatement)
                {
                    var pairSlice = writes.GetRange(p, Math.Min(PairsPerStatement, writes.Count - p));

                    await using var write =
                        Cmd(connection, transaction, BuildSaveSql(hotelSlice, pairSlice));

                    AddHotelParameters(write, hotelSlice);
                    AddPairParameters(write, pairSlice);

                    var by = scope.UserId.Length == 0 ? "system" : scope.UserId;
                    write.Parameters.Add("@created_by", SqlDbType.VarChar, 100).Value = by;
                    write.Parameters.Add("@updated_by", SqlDbType.VarChar, 100).Value = by;
                    write.Parameters.Add("@systemUser", SqlDbType.NVarChar, 256).Value =
                        scope.UserName.Length == 0 ? by : scope.UserName;
                    write.Parameters.Add("@systemName", SqlDbType.NVarChar, 256).Value =
                        scope.MachineName.Length == 0 ? "ORAPMS" : scope.MachineName;
                    write.Parameters.Add("@ipAddress", SqlDbType.VarChar, 100).Value =
                        scope.IpAddress.Length == 0 ? "ip" : scope.IpAddress;

                    var count = await write.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
                    if (count != null && count != DBNull.Value)
                        rowsWritten += Convert.ToInt64(count, CultureInfo.InvariantCulture);
                }

                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                try { await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false); }
                catch { /* the connection is going away anyway */ }
                throw;
            }
        }

        if (rowsWritten == 0)
            return AssignHotelActionPermissionsSaveResult.Fail(
                "Nothing was written. Reload the page and try again.");

        return AssignHotelActionPermissionsSaveResult.Success(chosen.Count, writes.Count);
    }

    // ------------------------------------------------------------------ shared

    /// <summary>
    /// How many different hotels the selection covers. Two accounts of one hotel are two
    /// entries in the list but one hotel, and the "common pages" rule counts hotels - so
    /// picking both must not make every page look uncommon.
    /// </summary>
    private static int DistinctHotels(List<(string HotelId, string UserId)> chosen) =>
        chosen.Select(c => c.HotelId).Distinct(StringComparer.Ordinal).Count();

    /// <summary>
    /// The (page, action) pairs a save is allowed to touch for the hotels now in
    /// the chosen hotels: the active actions of the pages every one of those hotels has.
    /// The inner query is the legacy "common pages" query.
    /// </summary>
    private static async Task<HashSet<(int MenuId, int ActionId)>> ReadWritablePairsAsync(
        SqlConnection connection,
        List<(string HotelId, string UserId)> chosen,
        CancellationToken cancellationToken)
    {
        const string template = @"
SELECT pa.menuid, pa.action_id
FROM dbo.PageActionsTB pa
WHERE ISNULL(pa.is_active, 0) = 1
  AND pa.menuid IN
  (
      SELECT am.menu_id
      FROM dbo.PagesToHotelsTB pth
      INNER JOIN dbo.AddMenuTB am
              ON ISNULL(am.category, '') = ISNULL(pth.category, '')
             AND ISNULL(am.menu, '')     = ISNULL(pth.menu, '')
      WHERE CONVERT(varchar(50), pth.hotel_id) IN ({HOTEL_IDS})
      GROUP BY am.menu_id, ISNULL(pth.category, ''), ISNULL(pth.menu, '')
      HAVING COUNT(DISTINCT CONVERT(varchar(50), pth.hotel_id)) = @hotel_count
  );";

        var pairs = new HashSet<(int MenuId, int ActionId)>();

        await using var command = Cmd(connection, null, Fill(template, chosen));
        command.Parameters.Add("@hotel_count", SqlDbType.Int).Value = DistinctHotels(chosen);
        AddHotelParameters(command, chosen);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var menuId = Number(reader, 0);
            var actionId = Number(reader, 1);
            if (menuId > 0 && actionId > 0) pairs.Add((menuId, actionId));
        }

        return pairs;
    }

    /// <summary>
    /// Keeps only the posted keys that are in the caller's own allowed list, de-duplicated
    /// and capped. Anything else - a hotel the caller may not manage, a made-up id, a
    /// mismatched hotel/user pair - is dropped without comment.
    /// </summary>
    private static List<(string HotelId, string UserId)> Narrow(
        IReadOnlyList<string>? posted,
        List<AssignHotelActionPermissionsHotelOption> allowed)
    {
        var chosen = new List<(string HotelId, string UserId)>();
        if (posted == null || posted.Count == 0) return chosen;

        var byKey = new HashSet<string>(
            allowed.Select(a => a.HotelId + "|" + a.UserId), StringComparer.Ordinal);
        var taken = new HashSet<string>(StringComparer.Ordinal);

        foreach (var key in posted)
        {
            if (chosen.Count >= MaxHotelsPerRequest) break;   // the callers check the cap first
            if (!TrySplitKey(key, out var hotelId, out var userId)) continue;

            var normalised = hotelId + "|" + userId;
            if (!byKey.Contains(normalised)) continue;
            if (!taken.Add(normalised)) continue;

            chosen.Add((hotelId, userId));
        }

        return chosen;
    }

    /// <summary>
    /// The chosen hotels reach SQL Server as parameters - @h0, @u0, @h1, @u1 and so on.
    /// Only the parameter NAMES are ever written into the statement text; no value from
    /// the browser or the database is pasted into SQL.
    ///
    /// This module deliberately does not put the hotel list in a #temp table. A command
    /// that carries parameters is sent inside sp_executesql, and a #temp table created in
    /// there is dropped as soon as that batch ends - the next command then fails with
    /// "Invalid object name '#...'". Parameters have no such scope.
    /// </summary>
    private static void AddHotelParameters(SqlCommand command, List<(string HotelId, string UserId)> chosen)
    {
        // Some statements only need the hotel id; sending a parameter the text never
        // mentions is legal but wasteful, so it is skipped.
        var needsUser = command.CommandText.IndexOf("@u0", StringComparison.Ordinal) >= 0;

        for (var i = 0; i < chosen.Count; i++)
        {
            var n = i.ToString(CultureInfo.InvariantCulture);
            command.Parameters.Add("@h" + n, SqlDbType.VarChar, 50).Value = chosen[i].HotelId;
            if (needsUser)
                command.Parameters.Add("@u" + n, SqlDbType.VarChar, 50).Value = chosen[i].UserId;
        }
    }

    /// <summary>
    /// {HOTEL_IDS}    -> @h0,@h1,...
    /// {HOTEL_VALUES} -> (@h0,@u0),(@h1,@u1),...
    /// </summary>
    private static string Fill(string template, List<(string HotelId, string UserId)> chosen)
    {
        var ids = new StringBuilder();
        var values = new StringBuilder();

        for (var i = 0; i < chosen.Count; i++)
        {
            var n = i.ToString(CultureInfo.InvariantCulture);
            if (i > 0) { ids.Append(','); values.Append(','); }
            ids.Append("@h").Append(n);
            values.Append("(@h").Append(n).Append(",@u").Append(n).Append(')');
        }

        return template
            .Replace("{HOTEL_IDS}", ids.ToString())
            .Replace("{HOTEL_VALUES}", values.ToString());
    }

    /// <summary>Adds @m0, @a0, @m1, @a1 ... - one pair per permission being written.</summary>
    private static void AddPairParameters(
        SqlCommand command, List<KeyValuePair<(int MenuId, int ActionId), bool>> pairs)
    {
        for (var i = 0; i < pairs.Count; i++)
        {
            var n = i.ToString(CultureInfo.InvariantCulture);
            command.Parameters.Add("@m" + n, SqlDbType.Int).Value = pairs[i].Key.MenuId;
            command.Parameters.Add("@a" + n, SqlDbType.Int).Value = pairs[i].Key.ActionId;
        }
    }

    /// <summary>
    /// Fills the save statement's two placeholders. Only parameter names go in, plus the
    /// 1 or 0 this code decides for each pair - never a value from the browser.
    /// Both lists are non-empty: SaveAsync returns before this is reached otherwise.
    /// </summary>
    private static string BuildSaveSql(
        List<(string HotelId, string UserId)> hotels,
        List<KeyValuePair<(int MenuId, int ActionId), bool>> pairs)
    {
        var hotelValues = new StringBuilder();
        for (var i = 0; i < hotels.Count; i++)
        {
            var n = i.ToString(CultureInfo.InvariantCulture);
            if (i > 0) hotelValues.Append(',');
            hotelValues.Append("(@h").Append(n).Append(",@u").Append(n).Append(')');
        }

        var pairValues = new StringBuilder();
        for (var i = 0; i < pairs.Count; i++)
        {
            var n = i.ToString(CultureInfo.InvariantCulture);
            if (i > 0) pairValues.Append(',');
            pairValues.Append("(@m").Append(n).Append(",@a").Append(n)
                      .Append(pairs[i].Value ? ",1)" : ",0)");
        }

        return SaveSqlTemplate
            .Replace("{HOTEL_VALUES}", hotelValues.ToString())
            .Replace("{PAIR_VALUES}", pairValues.ToString());
    }
}
