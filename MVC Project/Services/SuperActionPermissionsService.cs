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
/// Super Action Permissions data access.
///
/// The SQL is the legacy SuperActionPermissions.aspx.cs SQL - the same tables, the same
/// joins, the same "common pages" and "allowed on every hotel" rules, and the same
/// update-or-insert write. What is new is only the plumbing around it:
///
///  - every parameter is typed and sized; there is no AddWithValue anywhere,
///  - the card read runs as one command with three result sets on one connection,
///  - the write is one set-based statement per chunk instead of the legacy loop, which
///    issued one round trip per user x page x action (thousands for one click),
///  - every command has a CommandTimeout,
///  - the caller's own hotel scope is enforced here as well as in the controller, so a
///    hand-made post cannot write to a hotel or a user it may not manage.
///
/// There is NO #temp table anywhere. A command that carries parameters is sent inside
/// sp_executesql, and a #temp table created in there is dropped the moment that batch
/// ends - the next command then fails with "Invalid object name '#...'". Everything here
/// uses parameters and, for the write, a table variable in the same batch.
/// </summary>
public sealed class SuperActionPermissionsService : ISuperActionPermissionsService
{
    private const int CommandTimeoutSeconds = 90;

    private const int MaxHotelsPerRequest = SuperActionPermissionsSaveRequest.MaxHotels;
    private const int MaxUsersPerRequest = SuperActionPermissionsSaveRequest.MaxUsers;

    /// <summary>
    /// How many users, and how many (page, action) pairs, one save statement covers.
    /// A statement therefore uses at most 3 x 25 + 2 x 500 + 5 = 1080 parameters, well
    /// inside SQL Server's limit of 2100, whatever the size of the selection.
    ///
    /// 25 also keeps the row count one statement touches down, so SQL Server is less
    /// likely to escalate its row locks on UserActionPermissionsTB into a table lock
    /// that every other page waiting on permissions would sit behind.
    /// </summary>
    private const int UsersPerStatement = 25;
    private const int PairsPerStatement = 500;

    private readonly string _connectionString;

    public SuperActionPermissionsService(IConfiguration configuration)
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

    /// <summary>Splits a "a|b" or "a|b|c" value and drops anything of the wrong shape.</summary>
    private static string[]? SplitKey(string? key, int parts)
    {
        if (string.IsNullOrWhiteSpace(key)) return null;

        var bits = key.Split('|');
        if (bits.Length != parts) return null;

        for (var i = 0; i < bits.Length; i++)
        {
            bits[i] = bits[i].Trim();
            if (bits[i].Length == 0 || bits[i].Length > 50) return null;
        }
        return bits;
    }

    // ------------------------------------------------------------------ hotels

    /// <summary>
    /// The legacy LoadHotels query. hotel_id '-1' is excluded here because the Main Users
    /// row is added in code, exactly as the legacy page added it at index 0.
    /// </summary>
    private const string HotelsSql = @"
SELECT DISTINCT
       CONVERT(varchar(50), user_id)  AS user_id,
       CONVERT(varchar(50), hotel_id) AS hotel_id,
       ISNULL(hotelname, '')          AS hotelname,
       ISNULL(fullname, username)     AS display_name
FROM dbo.Hms_accounts
WHERE role = 'hotel'
  AND ISNULL(CONVERT(varchar(50), hotel_id), '') <> ''
  AND CONVERT(varchar(50), hotel_id) <> '-1'
  AND (@any_hotel = 1 OR CONVERT(varchar(50), hotel_id) = @session_hotel)
ORDER BY hotelname, display_name;";

    public async Task<List<SuperActionPermissionsHotelOption>> LoadHotelsAsync(
        SuperActionPermissionsScope scope, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        return await ReadHotelsAsync(connection, scope, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<List<SuperActionPermissionsHotelOption>> ReadHotelsAsync(
        SqlConnection connection,
        SuperActionPermissionsScope scope,
        CancellationToken cancellationToken)
    {
        var hotels = new List<SuperActionPermissionsHotelOption>();

        // Main Users are the accounts that belong to no single hotel, so only an account
        // that may work beyond its own hotel is offered them.
        if (scope.CanChooseAnyHotel)
        {
            hotels.Add(new SuperActionPermissionsHotelOption
            {
                HotelId = SuperActionPermissionsHotelOption.MainUsersId,
                UserId = SuperActionPermissionsHotelOption.MainUsersId,
                Text = "Main Users"
            });
        }

        await using var command = Cmd(connection, null, HotelsSql);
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

            hotels.Add(new SuperActionPermissionsHotelOption
            {
                HotelId = hotelId,
                UserId = userId,
                Text = hotelName.Length > 0 ? hotelName : displayName
            });
        }

        return hotels;
    }

    // ------------------------------------------------------------------ users

    /// <summary>The legacy LoadUsers query, with the hotel ids as parameters.</summary>
    private const string UsersSqlTemplate = @"
SELECT DISTINCT
    CONVERT(varchar(50), user_id)  AS user_id,
    CONVERT(varchar(50), user_id)  AS emp_id,
    CONVERT(varchar(50), hotel_id) AS hotel_id,
    CASE
        WHEN CONVERT(varchar(50), hotel_id) = '-1'
            THEN '[Main] ' + ISNULL(fullname, username)
        /* the legacy expression always glued the separator on, so a row with no
           hotelname came out starting with a bare pipe. With no hotel name, show
           just the person. */
        WHEN LTRIM(RTRIM(ISNULL(hotelname, ''))) = ''
            THEN ISNULL(fullname, username)
        ELSE LTRIM(RTRIM(hotelname)) + ' | ' + ISNULL(fullname, username)
    END AS full_name
FROM dbo.Hms_accounts
WHERE CONVERT(varchar(50), hotel_id) IN ({HOTEL_IDS})
  AND ISNULL(CONVERT(varchar(50), user_id), '') <> ''
ORDER BY full_name;";

    public async Task<List<SuperActionPermissionsUserOption>> LoadUsersAsync(
        IReadOnlyList<string> hotelKeys,
        SuperActionPermissionsScope scope,
        CancellationToken cancellationToken)
    {
        var users = new List<SuperActionPermissionsUserOption>();
        if (hotelKeys == null || hotelKeys.Count == 0 || hotelKeys.Count > MaxHotelsPerRequest)
            return users;

        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);

        var allowed = await ReadHotelsAsync(connection, scope, cancellationToken).ConfigureAwait(false);
        var hotels = NarrowHotels(hotelKeys, allowed);
        if (hotels.Count == 0) return users;

        return await ReadUsersAsync(connection, hotels, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<List<SuperActionPermissionsUserOption>> ReadUsersAsync(
        SqlConnection connection,
        List<(string HotelId, string UserId)> hotels,
        CancellationToken cancellationToken)
    {
        var users = new List<SuperActionPermissionsUserOption>();

        await using var command = Cmd(connection, null, Fill(UsersSqlTemplate, hotels));
        AddHotelParameters(command, hotels);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var userId = Text(reader, 0);
            var empId = Text(reader, 1);
            var hotelId = Text(reader, 2);
            if (userId.Length == 0 || hotelId.Length == 0) continue;

            users.Add(new SuperActionPermissionsUserOption
            {
                UserId = userId,
                EmpId = empId,
                HotelId = hotelId,
                Text = Text(reader, 3)
            });
        }

        return users;
    }

    // ------------------------------------------------------------------ cards

    /// <summary>
    /// Result set 1 - the pages every selected user already has. Hotel users come from
    /// PagesToUserTB by emp_id, main users from PagesToGeneralUsersTB by account_user_id,
    /// and the HAVING clause is the legacy rule: a page counts only when all of the
    /// selected users have it.
    /// Result set 2 - the actions. With only Main Users selected that is every active
    /// action; otherwise only the actions allowed on ALL of the selected hotels.
    /// Result set 3 - the user-level permissions already stored for those users.
    /// </summary>
    private const string CardsSqlTemplate = @"
WITH UserAssignedPages AS
(
    SELECT CONVERT(varchar(50), pu.hotel_id) AS src_hotel_id,
           CONVERT(varchar(50), pu.emp_id)   AS src_user_id,
           am.menu_id                        AS menu_id,
           ISNULL(am.category, '')           AS category,
           ISNULL(am.menu, '')               AS menu
    FROM dbo.PagesToUserTB pu
    INNER JOIN dbo.AddMenuTB am
            ON ISNULL(am.category, '') = ISNULL(pu.category, '')
           AND ISNULL(am.menu, '')     = ISNULL(pu.menu, '')
    WHERE {HOTEL_USER_FILTER}

    UNION ALL

    SELECT CONVERT(varchar(50), pgu.hotel_id)         AS src_hotel_id,
           CONVERT(varchar(50), pgu.account_user_id)  AS src_user_id,
           am.menu_id                                 AS menu_id,
           ISNULL(am.category, '')                    AS category,
           ISNULL(am.menu, '')                        AS menu
    FROM dbo.PagesToGeneralUsersTB pgu
    INNER JOIN dbo.AddMenuTB am
            ON ISNULL(am.category, '') = ISNULL(pgu.category, '')
           AND ISNULL(am.menu, '')     = ISNULL(pgu.menu, '')
    WHERE ISNULL(pgu.is_active, 1) = 1
      AND {MAIN_USER_FILTER}
)
SELECT menu_id, category, menu
FROM UserAssignedPages
GROUP BY menu_id, category, menu
HAVING COUNT(DISTINCT src_hotel_id + '|' + src_user_id) = @selected_user_count
ORDER BY category, menu
OPTION (RECOMPILE);

{ACTIONS_SQL}

SELECT uap.menuid,
       uap.action_id,
       CONVERT(varchar(50), uap.hotel_id) AS hotel_id,
       CONVERT(varchar(50), uap.user_id)  AS user_id
FROM dbo.UserActionPermissionsTB uap
INNER JOIN (VALUES {USER_PAIRS}) AS uv(hotel_id, user_id)
        ON uv.hotel_id = CONVERT(varchar(50), uap.hotel_id)
       AND uv.user_id  = CONVERT(varchar(50), uap.user_id)
WHERE LOWER(LTRIM(RTRIM(ISNULL(uap.permission_for, '')))) = 'user'
  AND ISNULL(uap.is_active, 0) = 1
  AND ISNULL(uap.is_allowed, 0) = 1
OPTION (RECOMPILE);";

    /// <summary>Only Main Users selected - the legacy page then offers every active action.</summary>
    private const string AllActionsSql = @"
SELECT pa.menuid,
       pa.action_id,
       ISNULL(pa.action_name, '') AS action_name,
       ISNULL(pa.action_text, '') AS action_text
FROM dbo.PageActionsTB pa
WHERE ISNULL(pa.is_active, 0) = 1
ORDER BY pa.menuid, ISNULL(pa.action_name, '');";

    /// <summary>Otherwise only the actions allowed on every one of the selected hotels.</summary>
    private const string HotelActionsSqlTemplate = @"
SELECT pa.menuid,
       pa.action_id,
       ISNULL(pa.action_name, '') AS action_name,
       ISNULL(pa.action_text, '') AS action_text
FROM dbo.PageActionsTB pa
INNER JOIN dbo.UserActionPermissionsTB huap
        ON huap.action_id = pa.action_id
       AND huap.menuid    = pa.menuid
       AND LOWER(LTRIM(RTRIM(ISNULL(huap.permission_for, '')))) = 'hotel'
       AND ISNULL(huap.is_active, 0) = 1
       AND ISNULL(huap.is_allowed, 0) = 1
INNER JOIN (VALUES {HOTEL_PAIRS}) AS hv(hotel_id, user_id)
        ON hv.hotel_id = CONVERT(varchar(50), huap.hotel_id)
       AND hv.user_id  = CONVERT(varchar(50), huap.user_id)
WHERE ISNULL(pa.is_active, 0) = 1
GROUP BY pa.menuid, pa.action_id, ISNULL(pa.action_name, ''), ISNULL(pa.action_text, '')
HAVING COUNT(DISTINCT hv.hotel_id + '|' + hv.user_id) = @selected_hotel_count
ORDER BY pa.menuid, ISNULL(pa.action_name, '')
OPTION (RECOMPILE);";

    public async Task<SuperActionPermissionsCardsModel> LoadCardsAsync(
        IReadOnlyList<string> hotelKeys,
        IReadOnlyList<string> userKeys,
        SuperActionPermissionsScope scope,
        CancellationToken cancellationToken)
    {
        var model = new SuperActionPermissionsCardsModel();

        if (hotelKeys != null && hotelKeys.Count > MaxHotelsPerRequest) return model;
        if (userKeys != null && userKeys.Count > MaxUsersPerRequest) return model;

        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);

        var allowedHotels = await ReadHotelsAsync(connection, scope, cancellationToken).ConfigureAwait(false);
        var hotels = NarrowHotels(hotelKeys, allowedHotels);
        if (hotels.Count == 0) return model;

        var allowedUsers = await ReadUsersAsync(connection, hotels, cancellationToken).ConfigureAwait(false);
        var users = NarrowUsers(userKeys, allowedUsers);
        if (users.Count == 0) { model.HotelCount = hotels.Count; return model; }

        model.HotelCount = hotels.Count;
        model.UserCount = users.Count;

        await ReadCardsAsync(connection, hotels, users, model, cancellationToken).ConfigureAwait(false);
        return model;
    }

    private static async Task ReadCardsAsync(
        SqlConnection connection,
        List<(string HotelId, string UserId)> hotels,
        List<(string UserId, string EmpId, string HotelId)> users,
        SuperActionPermissionsCardsModel model,
        CancellationToken cancellationToken)
    {
        var pages = new List<SuperActionPermissionsPage>();
        var actionsByMenu = new Dictionary<int, List<SuperActionPermissionsAction>>();
        var allowedCounts = new Dictionary<(int MenuId, int ActionId), int>();

        // The legacy page offers every active action when the whole selection is
        // Main Users; otherwise the actions have to be allowed on every chosen hotel.
        var realHotels = hotels
            .Where(h => h.HotelId != SuperActionPermissionsHotelOption.MainUsersId).ToList();
        var onlyMainUsers = realHotels.Count == 0;

        var sql = BuildCardsSql(hotels, users, realHotels, onlyMainUsers);

        await using (var command = Cmd(connection, null, sql))
        {
            command.Parameters.Add("@selected_user_count", SqlDbType.Int).Value = users.Count;
            if (!onlyMainUsers)
                command.Parameters.Add("@selected_hotel_count", SqlDbType.Int).Value = realHotels.Count;

            AddUserParameters(command, users);
            if (!onlyMainUsers) AddHotelParameters(command, realHotels);

            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var menuId = Number(reader, 0);
                if (menuId <= 0) continue;
                pages.Add(new SuperActionPermissionsPage
                {
                    MenuId = menuId,
                    Category = Text(reader, 1),
                    Menu = Text(reader, 2)
                });
            }

            await reader.NextResultAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var menuId = Number(reader, 0);
                var actionId = Number(reader, 1);
                if (menuId <= 0 || actionId <= 0) continue;

                var name = Text(reader, 2);
                var text = Text(reader, 3);

                if (!actionsByMenu.TryGetValue(menuId, out var list))
                {
                    list = new List<SuperActionPermissionsAction>();
                    actionsByMenu[menuId] = list;
                }

                list.Add(new SuperActionPermissionsAction
                {
                    MenuId = menuId,
                    ActionId = actionId,
                    ActionName = name,
                    ActionText = text.Length > 0 ? text : name
                });
            }

            await reader.NextResultAsync(cancellationToken).ConfigureAwait(false);
            var seen = new HashSet<(string Pair, int MenuId, int ActionId)>();
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var menuId = Number(reader, 0);
                var actionId = Number(reader, 1);
                var pair = Text(reader, 2) + "|" + Text(reader, 3);
                if (menuId <= 0 || actionId <= 0 || pair.Length < 2) continue;

                // One user counts once, even when the table holds more than one row for it.
                if (!seen.Add((pair, menuId, actionId))) continue;

                var key = (menuId, actionId);
                allowedCounts[key] = allowedCounts.TryGetValue(key, out var n) ? n + 1 : 1;
            }
        }

        // The legacy rule: a box is ticked only when every selected user allows the action.
        foreach (var page in pages)
        {
            if (!actionsByMenu.TryGetValue(page.MenuId, out var actions)) continue;

            foreach (var action in actions)
            {
                page.Actions.Add(new SuperActionPermissionsAction
                {
                    MenuId = page.MenuId,
                    ActionId = action.ActionId,
                    ActionName = action.ActionName,
                    ActionText = action.ActionText,
                    Allowed = allowedCounts.TryGetValue((page.MenuId, action.ActionId), out var on) &&
                              on == users.Count
                });
            }
        }

        // The legacy page dropped a page that ended up with no action at all.
        model.Categories = pages
            .Where(p => p.Actions.Count > 0)
            .GroupBy(p => p.Category, StringComparer.OrdinalIgnoreCase)
            .OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
            .Select(g => new SuperActionPermissionsCategory
            {
                Name = g.Key,
                Pages = g.OrderBy(p => p.Menu, StringComparer.OrdinalIgnoreCase).ToList()
            })
            .ToList();
    }

    // ------------------------------------------------------------------ save

    /// <summary>
    /// The whole write, as ONE statement, with a table variable declared in the same batch.
    ///
    /// The (page, action) pairs are NOT re-derived here. They are worked out once, for the
    /// whole selection, by LoadCardsAsync, and handed in. That matters: when the users are
    /// written in chunks, a chunk must never decide for itself what the common pages are -
    /// a smaller group of users has MORE pages in common, and every action of those extra
    /// pages would be written as 0, silently taking permissions away on pages the user
    /// never saw.
    /// </summary>
    private const string SaveSqlTemplate = @"
DECLARE @touched int = 0;

DECLARE @src TABLE
(
    hotel_id   varchar(50) COLLATE DATABASE_DEFAULT NOT NULL,
    user_id    varchar(50) COLLATE DATABASE_DEFAULT NOT NULL,
    emp_id     varchar(50) COLLATE DATABASE_DEFAULT NOT NULL,
    menuid     int         NOT NULL,
    action_id  int         NOT NULL,
    is_allowed bit         NOT NULL,
    PRIMARY KEY (hotel_id, user_id, menuid, action_id)
);

/* one row per user x page x action - exactly the legacy triple loop */
INSERT INTO @src (hotel_id, user_id, emp_id, menuid, action_id, is_allowed)
SELECT DISTINCT u.hotel_id, u.user_id, u.emp_id, p.menuid, p.action_id, CAST(p.is_allowed AS bit)
FROM (VALUES {USER_VALUES}) AS u(user_id, emp_id, hotel_id)
CROSS JOIN (VALUES {PAIR_VALUES}) AS p(menuid, action_id, is_allowed);

/* update what is already there.
   OPTION (RECOMPILE) matters: a table variable carries no statistics, so without it the
   optimiser estimates @src at one row and picks nested loops with a full scan of
   UserActionPermissionsTB on the inside - once per source row. */
UPDATE t
   SET t.is_allowed   = s.is_allowed,
       t.is_active    = 1,
       t.updated_by   = @updated_by,
       t.updated_date = GETDATE(),
       t.systemUser   = @systemUser,
       t.systemName   = @systemName,
       t.ipAddress    = @ipAddress
FROM dbo.UserActionPermissionsTB t
INNER JOIN @src s
        ON LOWER(LTRIM(RTRIM(ISNULL(t.permission_for, '')))) = 'user'
       AND CONVERT(varchar(50), t.hotel_id) = s.hotel_id
       AND CONVERT(varchar(50), t.user_id)  = s.user_id
       AND t.menuid    = s.menuid
       AND t.action_id = s.action_id
OPTION (RECOMPILE);

SET @touched = @@ROWCOUNT;

/* insert the rest */
INSERT INTO dbo.UserActionPermissionsTB
(
    permission_for, hotel_id, menuid, user_id, emp_id, account_user_id, action_id,
    is_allowed, is_active, created_by, created_date, updated_by, updated_date,
    systemUser, systemName, ipAddress
)
SELECT 'user', s.hotel_id, s.menuid, s.user_id, s.emp_id, NULL, s.action_id,
       s.is_allowed, 1, @created_by, GETDATE(), @updated_by, GETDATE(),
       @systemUser, @systemName, @ipAddress
FROM @src s
WHERE NOT EXISTS
(
    SELECT 1
    FROM dbo.UserActionPermissionsTB t
    WHERE LOWER(LTRIM(RTRIM(ISNULL(t.permission_for, '')))) = 'user'
      AND CONVERT(varchar(50), t.hotel_id) = s.hotel_id
      AND CONVERT(varchar(50), t.user_id)  = s.user_id
      AND t.menuid    = s.menuid
      AND t.action_id = s.action_id
)
OPTION (RECOMPILE);

/* the rows the database really changed, so a save that matched nothing can say so */
SELECT @touched + @@ROWCOUNT;";

    public async Task<SuperActionPermissionsSaveResult> SaveAsync(
        SuperActionPermissionsSaveRequest request,
        SuperActionPermissionsScope scope,
        CancellationToken cancellationToken)
    {
        if (request == null)
            return SuperActionPermissionsSaveResult.Fail("Nothing was sent to save.");

        if (request.Hotels.Count > MaxHotelsPerRequest ||
            request.Users.Count > MaxUsersPerRequest ||
            request.Permissions.Count > SuperActionPermissionsSaveRequest.MaxPermissions)
            return SuperActionPermissionsSaveResult.Fail(
                "That is more than one save can carry. Select fewer users and save again.");

        // One row per (page, action); the last value for a repeated pair wins.
        var posted = new Dictionary<(int MenuId, int ActionId), bool>();
        foreach (var item in request.Permissions)
        {
            if (item == null || item.MenuId <= 0 || item.ActionId <= 0) continue;
            posted[(item.MenuId, item.ActionId)] = item.Allowed;
        }

        if (posted.Count == 0)
            return SuperActionPermissionsSaveResult.Fail("No permission was sent to save.");

        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);

        var allowedHotels = await ReadHotelsAsync(connection, scope, cancellationToken).ConfigureAwait(false);
        var hotels = NarrowHotels(request.Hotels, allowedHotels);
        if (hotels.Count == 0)
            return SuperActionPermissionsSaveResult.Fail(
                "Select at least one hotel you are allowed to manage, then save again.");

        var allowedUsers = await ReadUsersAsync(connection, hotels, cancellationToken).ConfigureAwait(false);
        var users = NarrowUsers(request.Users, allowedUsers);
        if (users.Count == 0)
            return SuperActionPermissionsSaveResult.Fail(
                "Select at least one user of those hotels, then save again.");

        // Only the pages and actions the selection really shares may be written. This
        // stops a hand-made post from granting an action the page never offered.
        var cards = new SuperActionPermissionsCardsModel();
        await ReadCardsAsync(connection, hotels, users, cards, cancellationToken).ConfigureAwait(false);

        var real = new HashSet<(int MenuId, int ActionId)>();
        foreach (var category in cards.Categories)
            foreach (var page in category.Pages)
                foreach (var action in page.Actions)
                    real.Add((page.MenuId, action.ActionId));

        var writes = posted.Where(p => real.Contains(p.Key)).ToList();
        if (writes.Count == 0)
            return SuperActionPermissionsSaveResult.Fail(
                "Those permissions do not belong to the selected users. Reload the page and try again.");

        long rowsWritten = 0;
        var usersDone = 0;

        for (var u = 0; u < users.Count; u += UsersPerStatement)
        {
            var userSlice = users.GetRange(u, Math.Min(UsersPerStatement, users.Count - u));

            // One transaction per group of users. A single transaction around the whole
            // save would hold its locks on UserActionPermissionsTB until the last chunk
            // committed, which on a large estate means the table is locked for minutes.
            // Users are independent of each other, so the group is the right unit.
            await using var transaction =
                (SqlTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

            try
            {
                for (var p = 0; p < writes.Count; p += PairsPerStatement)
                {
                    var pairSlice = writes.GetRange(p, Math.Min(PairsPerStatement, writes.Count - p));

                    await using var write =
                        Cmd(connection, transaction, BuildSaveSql(userSlice, pairSlice));

                    AddUserParameters(write, userSlice, withEmpId: true);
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
                usersDone += userSlice.Count;
            }
            catch (Exception) when (usersDone > 0)
            {
                try { await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false); }
                catch { /* the connection is going away anyway */ }

                // Earlier groups are already committed. Saying "nothing was saved" would
                // be untrue, so the message says exactly how far the save got.
                return SuperActionPermissionsSaveResult.Fail(
                    "Saved for the first " + usersDone.ToString(CultureInfo.InvariantCulture) +
                    " user(s), then stopped. Reload the page and save the rest again.");
            }
            catch
            {
                try { await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false); }
                catch { /* the connection is going away anyway */ }
                throw;
            }
        }

        if (rowsWritten == 0)
            return SuperActionPermissionsSaveResult.Fail(
                "Nothing was written. Reload the page and try again.");

        return SuperActionPermissionsSaveResult.Success(users.Count, writes.Count);
    }

    // ------------------------------------------------------------------ narrowing

    /// <summary>
    /// Keeps only the posted hotel keys that are in the caller's own allowed list,
    /// de-duplicated. Anything else is dropped without comment.
    /// </summary>
    private static List<(string HotelId, string UserId)> NarrowHotels(
        IReadOnlyList<string>? posted,
        List<SuperActionPermissionsHotelOption> allowed)
    {
        var chosen = new List<(string HotelId, string UserId)>();
        if (posted == null || posted.Count == 0) return chosen;

        var byKey = new HashSet<string>(allowed.Select(a => a.Value), StringComparer.Ordinal);
        var taken = new HashSet<string>(StringComparer.Ordinal);

        foreach (var key in posted)
        {
            if (chosen.Count >= MaxHotelsPerRequest) break;

            var bits = SplitKey(key, 2);
            if (bits == null) continue;

            var normalised = bits[0] + "|" + bits[1];
            if (!byKey.Contains(normalised)) continue;
            if (!taken.Add(normalised)) continue;

            chosen.Add((bits[0], bits[1]));
        }

        return chosen;
    }

    /// <summary>
    /// Keeps only the posted user keys that really are users of the chosen hotels. The
    /// emp_id is taken from the database row, never from the post, so a hand-made value
    /// cannot reach the emp_id column.
    /// </summary>
    private static List<(string UserId, string EmpId, string HotelId)> NarrowUsers(
        IReadOnlyList<string>? posted,
        List<SuperActionPermissionsUserOption> allowed)
    {
        var chosen = new List<(string UserId, string EmpId, string HotelId)>();
        if (posted == null || posted.Count == 0) return chosen;

        var byKey = new Dictionary<string, SuperActionPermissionsUserOption>(StringComparer.Ordinal);
        foreach (var a in allowed) byKey[a.UserId + "|" + a.HotelId] = a;

        var taken = new HashSet<string>(StringComparer.Ordinal);

        foreach (var key in posted)
        {
            if (chosen.Count >= MaxUsersPerRequest) break;

            var bits = SplitKey(key, 3);
            if (bits == null) continue;

            var lookup = bits[0] + "|" + bits[2];
            if (!byKey.TryGetValue(lookup, out var row)) continue;
            if (!taken.Add(lookup)) continue;

            chosen.Add((row.UserId, row.EmpId.Length == 0 ? row.UserId : row.EmpId, row.HotelId));
        }

        return chosen;
    }

    // ------------------------------------------------------------------ sql builders

    /// <summary>
    /// The chosen hotels and users reach SQL Server as parameters - @h0, @u0, @x0 and so
    /// on. Only the parameter NAMES are ever written into the statement text; no value
    /// from the browser or the database is pasted into SQL.
    /// </summary>
    private static void AddHotelParameters(SqlCommand command, List<(string HotelId, string UserId)> hotels)
    {
        var needsUser = command.CommandText.IndexOf("@hu0", StringComparison.Ordinal) >= 0;

        for (var i = 0; i < hotels.Count; i++)
        {
            var n = i.ToString(CultureInfo.InvariantCulture);
            command.Parameters.Add("@h" + n, SqlDbType.VarChar, 50).Value = hotels[i].HotelId;
            if (needsUser)
                command.Parameters.Add("@hu" + n, SqlDbType.VarChar, 50).Value = hotels[i].UserId;
        }
    }

    private static void AddUserParameters(
        SqlCommand command,
        List<(string UserId, string EmpId, string HotelId)> users,
        bool withEmpId = false)
    {
        for (var i = 0; i < users.Count; i++)
        {
            var n = i.ToString(CultureInfo.InvariantCulture);
            command.Parameters.Add("@su" + n, SqlDbType.VarChar, 50).Value = users[i].UserId;
            command.Parameters.Add("@sh" + n, SqlDbType.VarChar, 50).Value = users[i].HotelId;
            if (withEmpId)
                command.Parameters.Add("@se" + n, SqlDbType.VarChar, 50).Value = users[i].EmpId;
        }
    }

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

    /// <summary>{HOTEL_IDS} -&gt; @h0,@h1,...  {HOTEL_PAIRS} -&gt; (@h0,@hu0),(@h1,@hu1),...</summary>
    private static string Fill(string template, List<(string HotelId, string UserId)> hotels)
    {
        var ids = new StringBuilder();
        var pairs = new StringBuilder();

        for (var i = 0; i < hotels.Count; i++)
        {
            var n = i.ToString(CultureInfo.InvariantCulture);
            if (i > 0) { ids.Append(','); pairs.Append(','); }
            ids.Append("@h").Append(n);
            pairs.Append("(@h").Append(n).Append(",@hu").Append(n).Append(')');
        }

        return template
            .Replace("{HOTEL_IDS}", ids.ToString())
            .Replace("{HOTEL_PAIRS}", pairs.ToString());
    }

    /// <summary>
    /// Fills the card statement. The two page filters are written as EXISTS over a VALUES
    /// table, or as a plain 1 = 0 when that half of the selection is empty - the legacy
    /// page did the same, because an empty VALUES list is not valid T-SQL.
    /// </summary>
    private static string BuildCardsSql(
        List<(string HotelId, string UserId)> hotels,
        List<(string UserId, string EmpId, string HotelId)> users,
        List<(string HotelId, string UserId)> realHotels,
        bool onlyMainUsers)
    {
        var main = SuperActionPermissionsHotelOption.MainUsersId;

        // the index of each user is kept, so the parameter names line up with
        // AddUserParameters, which adds one pair for every user in order
        var hotelUserRows = new List<string>();
        var mainUserRows = new List<string>();
        var allUserRows = new List<string>();

        for (var i = 0; i < users.Count; i++)
        {
            var n = i.ToString(CultureInfo.InvariantCulture);
            var row = "(@sh" + n + ",@su" + n + ")";
            allUserRows.Add(row);
            if (users[i].HotelId == main) mainUserRows.Add(row); else hotelUserRows.Add(row);
        }

        string Filter(List<string> rows, string hotelColumn, string userColumn) =>
            rows.Count == 0
                ? "1 = 0"
                : "EXISTS (SELECT 1 FROM (VALUES " + string.Join(",", rows) +
                  ") AS fv(hotel_id, user_id) WHERE fv.hotel_id = CONVERT(varchar(50), " + hotelColumn +
                  ") AND fv.user_id = CONVERT(varchar(50), " + userColumn + "))";

        var actionsSql = onlyMainUsers
            ? AllActionsSql
            : Fill(HotelActionsSqlTemplate, realHotels);

        return CardsSqlTemplate
            .Replace("{HOTEL_USER_FILTER}", Filter(hotelUserRows, "pu.hotel_id", "pu.emp_id"))
            .Replace("{MAIN_USER_FILTER}", Filter(mainUserRows, "pgu.hotel_id", "pgu.account_user_id"))
            .Replace("{ACTIONS_SQL}", actionsSql)
            .Replace("{USER_PAIRS}", string.Join(",", allUserRows));
    }

    /// <summary>
    /// Fills the save statement. Only parameter names go in, plus the 1 or 0 this code
    /// decides for each pair - never a value from the browser.
    /// </summary>
    private static string BuildSaveSql(
        List<(string UserId, string EmpId, string HotelId)> users,
        List<KeyValuePair<(int MenuId, int ActionId), bool>> pairs)
    {
        var userValues = new StringBuilder();
        for (var i = 0; i < users.Count; i++)
        {
            var n = i.ToString(CultureInfo.InvariantCulture);
            if (i > 0) userValues.Append(',');
            userValues.Append("(@su").Append(n).Append(",@se").Append(n).Append(",@sh").Append(n).Append(')');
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
            .Replace("{USER_VALUES}", userValues.ToString())
            .Replace("{PAIR_VALUES}", pairValues.ToString());
    }
}
