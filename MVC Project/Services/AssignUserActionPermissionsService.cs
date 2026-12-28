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
/// Assign User Action Permissions data access.
///
/// The SQL is the legacy AssignUserActionPermissions.aspx.cs SQL - the same four tables,
/// the same joins, the same "pages common to EVERY selected user" rule, the same
/// "only the actions this hotel is itself allowed" rule, and the same update-or-insert
/// write. What is new is only the plumbing around it:
///
///   - the hotel id is the signed-in session's, never the query string's,
///   - every parameter is typed and sized; there is no AddWithValue anywhere,
///   - the page read runs as ONE command with three result sets on one connection
///     instead of three separate commands,
///   - the write is two set-based statements inside one transaction instead of the legacy
///     loop, which issued one round trip per user x page x action - 8 users x 11 pages x
///     6 actions was 528 round trips for one click, with no transaction, so a failure
///     half way left half the permissions written,
///   - every command has a CommandTimeout,
///   - what a save is allowed to touch is re-derived on the server, so a hand-made post
///     cannot grant an action on a page the selection does not include.
/// </summary>
public sealed class AssignUserActionPermissionsService : IAssignUserActionPermissionsService
{
    private const int CommandTimeoutSeconds = 90;

    /// <summary>
    /// The user keys travel as parameters in one batch, so this keeps that batch inside
    /// both of SQL Server's limits - 2100 parameters and 1000 VALUES rows. It is the same
    /// number the view hands the browser, and a request above it is refused rather than
    /// quietly trimmed, so a save can never cover fewer users than it reports.
    /// </summary>
    private const int MaxUsersPerRequest = AssignUserActionPermissionsSaveRequest.MaxUsers;

    /// <summary>
    /// How many users, and how many (page, action) pairs, one save statement covers.
    /// A statement therefore uses at most 2 x 50 + 2 x 500 + 6 = 1106 parameters, well
    /// inside SQL Server's limit of 2100, whatever the size of the selection.
    /// </summary>
    private const int UsersPerStatement = 50;
    private const int PairsPerStatement = 500;

    private readonly string _connectionString;

    public AssignUserActionPermissionsService(IConfiguration configuration)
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
    /// Splits "userId|empId" the way the legacy ListBox value was split, and drops
    /// anything that is not exactly two non-empty halves inside the column widths.
    /// </summary>
    private static bool TrySplitKey(string? key, out string userId, out string empId)
    {
        userId = string.Empty;
        empId = string.Empty;
        if (string.IsNullOrWhiteSpace(key)) return false;

        var parts = key.Split('|');
        if (parts.Length != 2) return false;

        userId = parts[0].Trim();
        empId = parts[1].Trim();
        return userId.Length > 0 && userId.Length <= 50 &&
               empId.Length > 0 && empId.Length <= 50;
    }

    // ------------------------------------------------------------------ users

    /// <summary>
    /// The legacy LoadUsers query, scoped to the SESSION hotel rather than a hidden field
    /// the browser could rewrite. DISTINCT and the ORDER BY are the legacy's own.
    /// </summary>
    private const string UsersSql = @"
SELECT DISTINCT
       CONVERT(varchar(50), user_id) AS user_id,
       CONVERT(varchar(50), user_id) AS emp_id,
       ISNULL(username, '')          AS full_name
FROM dbo.Hms_accounts
WHERE CONVERT(varchar(50), hotel_id) = @hotel_id
  AND ISNULL(CONVERT(varchar(50), user_id), '') <> ''
ORDER BY full_name;";

    public async Task<List<AssignUserActionPermissionsUserOption>> LoadUsersAsync(
        AssignUserActionPermissionsScope scope, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        return await ReadUsersAsync(connection, null, scope, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<List<AssignUserActionPermissionsUserOption>> ReadUsersAsync(
        SqlConnection connection,
        SqlTransaction? transaction,
        AssignUserActionPermissionsScope scope,
        CancellationToken cancellationToken)
    {
        var users = new List<AssignUserActionPermissionsUserOption>();

        await using var command = Cmd(connection, transaction, UsersSql);
        command.Parameters.Add("@hotel_id", SqlDbType.VarChar, 50).Value = scope.HotelId;

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var userId = Text(reader, 0);
            var empId = Text(reader, 1);
            if (userId.Length == 0) continue;

            var name = Text(reader, 2);

            users.Add(new AssignUserActionPermissionsUserOption
            {
                UserId = userId,
                EmpId = empId.Length > 0 ? empId : userId,
                Text = name.Length > 0 ? name : userId
            });
        }

        return users;
    }

    // ------------------------------------------------------------------ cards

    /// <summary>
    /// Result set 1 - the pages EVERY selected user has. The HAVING clause is the legacy
    ///                "common pages" rule, unchanged.
    /// Result set 2 - the active page actions this hotel is ITSELF allowed. That is the
    ///                legacy inner join to the permission_for = 'hotel' rows, rewritten
    ///                as EXISTS. The legacy's plain JOIN returned the same action once
    ///                per matching hotel row, so a duplicate row there drew a duplicate
    ///                checkbox; EXISTS returns each action once however many rows match.
    /// Result set 3 - the user-level permissions already stored for those users.
    ///
    /// {USER_IDS} and {USER_VALUES} are filled with @u0, @e0, @u1, @e1 ... - parameter
    /// NAMES only, never values, so this is still a fully parameterised command.
    /// The third set joins to a VALUES table rather than the legacy's long OR chain, so
    /// the big permissions table is read once instead of once per selected user.
    /// </summary>
    private const string CardsSqlTemplate = @"
SELECT am.menu_id               AS menu_id,
       ISNULL(am.category, '')  AS category,
       ISNULL(am.menu, '')      AS menu
FROM dbo.PagesToUserTB pu
INNER JOIN dbo.AddMenuTB am
        ON ISNULL(am.category, '') = ISNULL(pu.category, '')
       AND ISNULL(am.menu, '')     = ISNULL(pu.menu, '')
WHERE CONVERT(varchar(50), pu.hotel_id) = @hotel_id
  AND CONVERT(varchar(50), pu.emp_id) IN ({USER_IDS})
GROUP BY am.menu_id, ISNULL(am.category, ''), ISNULL(am.menu, '')
HAVING COUNT(DISTINCT CONVERT(varchar(50), pu.emp_id)) = @user_count
ORDER BY ISNULL(am.category, ''), ISNULL(am.menu, '');

SELECT pa.menuid,
       pa.action_id,
       ISNULL(pa.action_name, '') AS action_name,
       ISNULL(pa.action_text, '') AS action_text
FROM dbo.PageActionsTB pa
WHERE ISNULL(pa.is_active, 0) = 1
  AND EXISTS
  (
      SELECT 1
      FROM dbo.UserActionPermissionsTB huap
      WHERE huap.action_id = pa.action_id
        AND huap.menuid    = pa.menuid
        AND LOWER(LTRIM(RTRIM(ISNULL(huap.permission_for, '')))) = 'hotel'
        AND CONVERT(varchar(50), huap.hotel_id) = @hotel_id
        AND ISNULL(huap.is_active, 0)  = 1
        AND ISNULL(huap.is_allowed, 0) = 1
  )
ORDER BY pa.menuid, ISNULL(pa.action_name, '');

SELECT uap.menuid,
       uap.action_id,
       CONVERT(varchar(50), uap.user_id) AS user_id
FROM dbo.UserActionPermissionsTB uap
INNER JOIN (VALUES {USER_VALUES}) AS uv(user_id, emp_id)
        ON uv.user_id = CONVERT(varchar(50), uap.user_id)
WHERE LOWER(LTRIM(RTRIM(ISNULL(uap.permission_for, '')))) = 'user'
  AND CONVERT(varchar(50), uap.hotel_id) = @hotel_id
  AND ISNULL(uap.is_active, 0)  = 1
  AND ISNULL(uap.is_allowed, 0) = 1
OPTION (RECOMPILE);";

    public async Task<AssignUserActionPermissionsCardsModel> LoadCardsAsync(
        IReadOnlyList<string> userKeys,
        AssignUserActionPermissionsScope scope,
        CancellationToken cancellationToken)
    {
        var model = new AssignUserActionPermissionsCardsModel();

        if (scope.HotelId.Length == 0 || !scope.IsAllowed) return model;

        // Above the cap nothing is loaded, rather than a silent subset that would make the
        // counts on screen disagree with what a save would cover.
        if (userKeys != null && userKeys.Count > MaxUsersPerRequest) return model;

        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);

        // The posted keys are only ever used after they have been matched against the list
        // this property is allowed to see.
        var allowed = await ReadUsersAsync(connection, null, scope, cancellationToken).ConfigureAwait(false);
        var chosen = Narrow(userKeys, allowed);
        if (chosen.Count == 0) return model;

        model.UserCount = chosen.Count;
        var distinctUsers = DistinctUsers(chosen);

        var pages = new List<AssignUserActionPermissionsPage>();
        var actionsByMenu = new Dictionary<int, List<AssignUserActionPermissionsAction>>();

        // (menuId, actionId) -> how many of the selected users already have it.
        var allowedCounts = new Dictionary<(int MenuId, int ActionId), int>();

        await using (var command = Cmd(connection, null, Fill(CardsSqlTemplate, chosen)))
        {
            command.Parameters.Add("@hotel_id", SqlDbType.VarChar, 50).Value = scope.HotelId;
            command.Parameters.Add("@user_count", SqlDbType.Int).Value = distinctUsers;
            AddUserParameters(command, chosen);

            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var menuId = Number(reader, 0);
                if (menuId <= 0) continue;
                pages.Add(new AssignUserActionPermissionsPage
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
                if (actionId <= 0 || menuId <= 0) continue;

                var actionName = Text(reader, 2);
                var actionText = Text(reader, 3);

                if (!actionsByMenu.TryGetValue(menuId, out var list))
                {
                    list = new List<AssignUserActionPermissionsAction>();
                    actionsByMenu[menuId] = list;
                }

                list.Add(new AssignUserActionPermissionsAction
                {
                    ActionId = actionId,
                    MenuId = menuId,

                    // The legacy fallback: action_text, or action_name when it is blank.
                    ActionText = actionText.Length > 0 ? actionText : actionName
                });
            }

            await reader.NextResultAsync(cancellationToken).ConfigureAwait(false);
            var seen = new HashSet<(string User, int MenuId, int ActionId)>();
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var menuId = Number(reader, 0);
                var actionId = Number(reader, 1);
                var userId = Text(reader, 2);
                if (userId.Length == 0 || menuId <= 0 || actionId <= 0) continue;

                // One user counts once, even when the table holds more than one row for
                // them. The legacy counted ROWS, so a duplicate row could make an action
                // look granted to everyone when it was not.
                if (!seen.Add((userId, menuId, actionId))) continue;

                var key = (menuId, actionId);
                allowedCounts[key] = allowedCounts.TryGetValue(key, out var n) ? n + 1 : 1;
            }
        }

        // The legacy rule: a box is ticked only when EVERY selected user already has it.
        foreach (var page in pages)
        {
            if (!actionsByMenu.TryGetValue(page.MenuId, out var actions)) continue;

            foreach (var action in actions)
            {
                page.Actions.Add(new AssignUserActionPermissionsAction
                {
                    ActionId = action.ActionId,
                    MenuId = page.MenuId,
                    ActionText = action.ActionText,
                    Allowed = allowedCounts.TryGetValue((page.MenuId, action.ActionId), out var on) &&
                              on == distinctUsers
                });
            }
        }

        // The legacy skipped a page with no hotel-allowed action entirely (continue), so
        // a page with an empty grid never reached the screen. Same here.
        model.Categories = pages
            .Where(p => p.Actions.Count > 0)
            .GroupBy(p => p.Category, StringComparer.OrdinalIgnoreCase)
            .OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
            .Select(g => new AssignUserActionPermissionsCategory
            {
                Name = g.Key,
                Pages = g.OrderBy(p => p.Menu, StringComparer.OrdinalIgnoreCase).ToList()
            })
            .ToList();

        return model;
    }

    // ------------------------------------------------------------------ save

    /// <summary>
    /// The whole write, as one small batch.
    ///
    /// Everything it needs lives in a table VARIABLE declared in the same batch, so there
    /// is no #temp table anywhere in this module. That matters: a command that carries
    /// parameters is sent inside sp_executesql, and a #temp table created in there is gone
    /// the moment that batch ends - the next command then fails with
    /// "Invalid object name '#...'". The columns carry COLLATE DATABASE_DEFAULT so joining
    /// them to the real tables cannot raise "Cannot resolve the collation conflict".
    ///
    /// The (page, action) pairs are NOT re-derived here. They are worked out once, for the
    /// WHOLE selection, by ReadWritablePairsAsync, and handed in. That is deliberate: when
    /// the users are written in chunks, a chunk must never decide for itself what the
    /// common pages are - a smaller group of users has MORE pages in common, and every
    /// action of those extra pages would be written as 0, silently taking permissions away
    /// on pages the operator never saw.
    ///
    /// {USER_VALUES} and {PAIR_VALUES} are filled with parameter NAMES (@u0, @e0, @m0,
    /// @a0 ...) plus the 1/0 this code decides itself. No value from the browser or the
    /// database is ever written into the text.
    /// </summary>
    private const string SaveSqlTemplate = @"
SET NOCOUNT ON;

DECLARE @src TABLE
(
    user_id    varchar(50) COLLATE DATABASE_DEFAULT NOT NULL,
    emp_id     varchar(50) COLLATE DATABASE_DEFAULT NOT NULL,
    menuid     int         NOT NULL,
    action_id  int         NOT NULL,
    is_allowed bit         NOT NULL,
    /* The key does NOT include emp_id, because the match below does not either:
       the legacy keyed its IF EXISTS on (permission_for, hotel_id, menuid,
       user_id, action_id), and adding emp_id would stop a row the legacy wrote
       from matching and insert it a second time. Narrow() therefore guarantees
       one entry per user_id, so the CROSS JOIN cannot violate this key. */
    PRIMARY KEY (user_id, menuid, action_id)
);

DECLARE @written int = 0;

INSERT INTO @src (user_id, emp_id, menuid, action_id, is_allowed)
SELECT u.user_id, u.emp_id, p.menuid, p.action_id, CAST(p.is_allowed AS bit)
FROM (VALUES {USER_VALUES}) AS u(user_id, emp_id)
CROSS JOIN (VALUES {PAIR_VALUES}) AS p(menuid, action_id, is_allowed);

/* update what is already there - the legacy IF EXISTS ... UPDATE branch.
   OPTION (RECOMPILE) matters: a table variable carries no statistics, so without it the
   optimiser estimates @src at one row and picks nested loops with a full scan of
   UserActionPermissionsTB on the inside - once per source row. With it the real row count
   is known and a single hash join is chosen instead. */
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
        ON CONVERT(varchar(50), t.user_id) = s.user_id
       AND t.menuid    = s.menuid
       AND t.action_id = s.action_id
WHERE LOWER(LTRIM(RTRIM(ISNULL(t.permission_for, '')))) = 'user'
  AND CONVERT(varchar(50), t.hotel_id) = @hotel_id
OPTION (RECOMPILE);

SET @written = @@ROWCOUNT;

/* insert the rest - the legacy ELSE ... INSERT branch, same column list and same
   'user' / NULL account_user_id values. */
INSERT INTO dbo.UserActionPermissionsTB
(
    permission_for, hotel_id, menuid, user_id, emp_id, account_user_id, action_id,
    is_allowed, is_active, created_by, created_date, updated_by, updated_date,
    systemUser, systemName, ipAddress
)
SELECT 'user', @hotel_id, s.menuid, s.user_id, s.emp_id, NULL, s.action_id,
       s.is_allowed, 1, @created_by, GETDATE(), @updated_by, GETDATE(),
       @systemUser, @systemName, @ipAddress
FROM @src s
WHERE NOT EXISTS
(
    SELECT 1
    FROM dbo.UserActionPermissionsTB t
    WHERE LOWER(LTRIM(RTRIM(ISNULL(t.permission_for, '')))) = 'user'
      AND CONVERT(varchar(50), t.hotel_id) = @hotel_id
      AND CONVERT(varchar(50), t.user_id)  = s.user_id
      AND t.menuid    = s.menuid
      AND t.action_id = s.action_id
)
OPTION (RECOMPILE);

/* the rows the UPDATE and the INSERT really touched, not the size of @src -
   SET NOCOUNT ON does not affect @@ROWCOUNT, so this is the genuine figure and
   the caller can treat a zero here as a write that did not land. */
SELECT @written + @@ROWCOUNT;";

    public async Task<AssignUserActionPermissionsSaveResult> SaveAsync(
        AssignUserActionPermissionsSaveRequest request,
        AssignUserActionPermissionsScope scope,
        CancellationToken cancellationToken)
    {
        if (request == null)
            return AssignUserActionPermissionsSaveResult.Fail("Nothing was sent to save.");

        if (scope.HotelId.Length == 0)
            return AssignUserActionPermissionsSaveResult.Fail("Your session has ended. Sign in again.");

        if (!scope.IsAllowed)
            return AssignUserActionPermissionsSaveResult.Fail(
                "You do not have permission to change user permissions.");

        if (request.Users.Count > AssignUserActionPermissionsSaveRequest.MaxUsers ||
            request.Permissions.Count > AssignUserActionPermissionsSaveRequest.MaxPermissions)
            return AssignUserActionPermissionsSaveResult.Fail(
                "That is more than one save can carry. Select fewer users and save again.");

        // One row per (page, action); the last value for a repeated pair wins.
        var permissions = new Dictionary<(int MenuId, int ActionId), bool>();
        foreach (var item in request.Permissions)
        {
            if (item == null || item.MenuId <= 0 || item.ActionId <= 0) continue;
            permissions[(item.MenuId, item.ActionId)] = item.Allowed;
        }

        if (permissions.Count == 0)
            return AssignUserActionPermissionsSaveResult.Fail("No permission was sent to save.");

        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);

        var allowed = await ReadUsersAsync(connection, null, scope, cancellationToken).ConfigureAwait(false);
        var chosen = Narrow(request.Users, allowed);

        // The legacy message, kept word for word.
        if (chosen.Count == 0)
            return AssignUserActionPermissionsSaveResult.Fail("Please select at least one user");

        // Only the pages those users really have in common, and only the actions of those
        // pages that this property is itself allowed, may be written. This stops a
        // hand-made post from granting an action the property does not even have.
        var real = await ReadWritablePairsAsync(connection, chosen, scope, cancellationToken)
            .ConfigureAwait(false);

        // The legacy message, kept word for word.
        if (real.Count == 0)
            return AssignUserActionPermissionsSaveResult.Fail(
                "No common assigned pages with permissions found for selected user(s)");

        var writes = permissions.Where(p => real.Contains(p.Key)).ToList();
        if (writes.Count == 0)
            return AssignUserActionPermissionsSaveResult.Fail(
                "Those permissions do not belong to the selected user(s). Reload the page and try again.");

        // The users and the pairs are both written in chunks, so one statement never
        // approaches SQL Server's 2100-parameter limit however large the selection is.
        // Every chunk writes the SAME pair list - the one worked out for the WHOLE
        // selection above - so a chunk can never take permissions away on a page the
        // operator did not see.
        long rowsWritten = 0;
        var committedUsers = 0;

        for (var u = 0; u < chosen.Count; u += UsersPerStatement)
        {
            var userSlice = chosen.GetRange(u, Math.Min(UsersPerStatement, chosen.Count - u));

            // One transaction per group of users. A single transaction around the whole
            // save would hold its locks on UserActionPermissionsTB until the last chunk
            // committed, which on a large property means the table is locked for a long
            // time and every other page that reads permissions waits. Users are
            // independent of each other, so the group is the right unit to be
            // all-or-nothing. The legacy had no transaction at all.
            await using var transaction =
                (SqlTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

            try
            {
                for (var p = 0; p < writes.Count; p += PairsPerStatement)
                {
                    var pairSlice = writes.GetRange(p, Math.Min(PairsPerStatement, writes.Count - p));

                    await using var write =
                        Cmd(connection, transaction, BuildSaveSql(userSlice, pairSlice));

                    write.Parameters.Add("@hotel_id", SqlDbType.VarChar, 50).Value = scope.HotelId;
                    AddUserParameters(write, userSlice);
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
                committedUsers += userSlice.Count;
            }
            catch
            {
                try { await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false); }
                catch { /* the connection is going away anyway */ }

                // An earlier group may already be committed. Saying only "could not be
                // saved" would be false for those users, and the operator would have no
                // way to know which half landed. The write is idempotent, so pressing
                // Save again finishes the rest safely.
                if (committedUsers > 0)
                    return AssignUserActionPermissionsSaveResult.Fail(
                        "Saved for the first " + committedUsers.ToString(CultureInfo.InvariantCulture) +
                        " user(s), then stopped. Press Save again to finish the rest.");

                throw;
            }
        }

        if (rowsWritten == 0)
            return AssignUserActionPermissionsSaveResult.Fail(
                "Nothing was written. Reload the page and try again.");

        return AssignUserActionPermissionsSaveResult.Success(chosen.Count, writes.Count);
    }

    // ------------------------------------------------------------------ shared

    /// <summary>
    /// How many different users the selection covers. The same account posted twice is two
    /// entries but one user, and the "common pages" rule counts users - so a duplicate must
    /// not make every page look uncommon.
    /// </summary>
    private static int DistinctUsers(List<(string UserId, string EmpId)> chosen) =>
        chosen.Select(c => c.EmpId).Distinct(StringComparer.Ordinal).Count();

    /// <summary>
    /// The (page, action) pairs a save is allowed to touch: the actions this hotel is
    /// itself allowed, on the pages every one of the chosen users has. Both halves are the
    /// legacy's own queries, folded into one.
    /// </summary>
    private static async Task<HashSet<(int MenuId, int ActionId)>> ReadWritablePairsAsync(
        SqlConnection connection,
        List<(string UserId, string EmpId)> chosen,
        AssignUserActionPermissionsScope scope,
        CancellationToken cancellationToken)
    {
        const string template = @"
SELECT pa.menuid, pa.action_id
FROM dbo.PageActionsTB pa
WHERE ISNULL(pa.is_active, 0) = 1
  AND EXISTS
  (
      SELECT 1
      FROM dbo.UserActionPermissionsTB huap
      WHERE huap.action_id = pa.action_id
        AND huap.menuid    = pa.menuid
        AND LOWER(LTRIM(RTRIM(ISNULL(huap.permission_for, '')))) = 'hotel'
        AND CONVERT(varchar(50), huap.hotel_id) = @hotel_id
        AND ISNULL(huap.is_active, 0)  = 1
        AND ISNULL(huap.is_allowed, 0) = 1
  )
  AND pa.menuid IN
  (
      SELECT am.menu_id
      FROM dbo.PagesToUserTB pu
      INNER JOIN dbo.AddMenuTB am
              ON ISNULL(am.category, '') = ISNULL(pu.category, '')
             AND ISNULL(am.menu, '')     = ISNULL(pu.menu, '')
      WHERE CONVERT(varchar(50), pu.hotel_id) = @hotel_id
        AND CONVERT(varchar(50), pu.emp_id) IN ({USER_IDS})
      GROUP BY am.menu_id, ISNULL(am.category, ''), ISNULL(am.menu, '')
      HAVING COUNT(DISTINCT CONVERT(varchar(50), pu.emp_id)) = @user_count
  );";

        var pairs = new HashSet<(int MenuId, int ActionId)>();

        await using var command = Cmd(connection, null, Fill(template, chosen));
        command.Parameters.Add("@hotel_id", SqlDbType.VarChar, 50).Value = scope.HotelId;
        command.Parameters.Add("@user_count", SqlDbType.Int).Value = DistinctUsers(chosen);
        AddUserParameters(command, chosen);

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
    /// Keeps only the posted keys that are in this property's own user list, de-duplicated
    /// and capped. Anything else - a user of another hotel, a made-up id, a mismatched
    /// user/emp pair - is dropped without comment.
    /// </summary>
    private static List<(string UserId, string EmpId)> Narrow(
        IReadOnlyList<string>? posted,
        List<AssignUserActionPermissionsUserOption> allowed)
    {
        var chosen = new List<(string UserId, string EmpId)>();
        if (posted == null || posted.Count == 0) return chosen;

        var byKey = new HashSet<string>(
            allowed.Select(a => a.UserId + "|" + a.EmpId), StringComparer.Ordinal);

        // Keyed on user_id ALONE, not on the pair. The save's table variable is keyed
        // the same way - because the legacy's update-or-insert was - so two entries
        // sharing a user_id would violate it and fail the whole save.
        var taken = new HashSet<string>(StringComparer.Ordinal);

        foreach (var key in posted)
        {
            if (chosen.Count >= MaxUsersPerRequest) break;   // the callers check the cap first
            if (!TrySplitKey(key, out var userId, out var empId)) continue;

            if (!byKey.Contains(userId + "|" + empId)) continue;
            if (!taken.Add(userId)) continue;

            chosen.Add((userId, empId));
        }

        return chosen;
    }

    /// <summary>
    /// The chosen users reach SQL Server as parameters - @u0, @e0, @u1, @e1 and so on.
    /// Only the parameter NAMES are ever written into the statement text; no value from
    /// the browser or the database is pasted into SQL.
    ///
    /// This module deliberately does not put the user list in a #temp table. A command
    /// that carries parameters is sent inside sp_executesql, and a #temp table created in
    /// there is dropped as soon as that batch ends - the next command then fails with
    /// "Invalid object name '#...'". Parameters have no such scope.
    /// </summary>
    private static void AddUserParameters(SqlCommand command, List<(string UserId, string EmpId)> chosen)
    {
        // Some statements only need the user id; sending a parameter the text never
        // mentions is legal but wasteful, so it is skipped.
        var needsEmp = command.CommandText.IndexOf("@e0", StringComparison.Ordinal) >= 0;

        for (var i = 0; i < chosen.Count; i++)
        {
            var n = i.ToString(CultureInfo.InvariantCulture);
            command.Parameters.Add("@u" + n, SqlDbType.VarChar, 50).Value = chosen[i].UserId;
            if (needsEmp)
                command.Parameters.Add("@e" + n, SqlDbType.VarChar, 50).Value = chosen[i].EmpId;
        }
    }

    /// <summary>
    /// {USER_IDS}    -> @e0,@e1,...   (the emp_id half - PagesToUserTB is keyed on emp_id)
    /// {USER_VALUES} -> (@u0,@e0),(@u1,@e1),...
    /// </summary>
    private static string Fill(string template, List<(string UserId, string EmpId)> chosen)
    {
        var ids = new StringBuilder();
        var values = new StringBuilder();

        for (var i = 0; i < chosen.Count; i++)
        {
            var n = i.ToString(CultureInfo.InvariantCulture);
            if (i > 0) { ids.Append(','); values.Append(','); }
            ids.Append("@e").Append(n);
            values.Append("(@u").Append(n).Append(",@e").Append(n).Append(')');
        }

        return template
            .Replace("{USER_IDS}", ids.ToString())
            .Replace("{USER_VALUES}", values.ToString());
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
        List<(string UserId, string EmpId)> users,
        List<KeyValuePair<(int MenuId, int ActionId), bool>> pairs)
    {
        var userValues = new StringBuilder();
        for (var i = 0; i < users.Count; i++)
        {
            var n = i.ToString(CultureInfo.InvariantCulture);
            if (i > 0) userValues.Append(',');
            userValues.Append("(@u").Append(n).Append(",@e").Append(n).Append(')');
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
