using System.Data;
using System.Globalization;
using Microsoft.Data.SqlClient;
using Orapmshms.Models;

namespace Orapmshms.Services;

/// <summary>
/// Data access for the User Management workspace. Same tables as the three pages it joins
/// (Hms_accounts, RolePagesTB, PagesToHotelsTB, PagesToUserTB, AddMenuTB, PageActionsTB,
/// UserActionPermissionsTB, LogTB / ErrorLogTB) and the same joins and rules as their own services:
///  - the hotel is always the signed-in session's, never a value from the browser;
///  - every parameter is typed and sized, every command has a timeout, nothing runs in a loop;
///  - the status change follows the delete rules of HmssignupService: by primary key (hid) + hotel,
///    never the hotel's main account, never your own account, never the last active admin.
/// </summary>
public sealed class StaffWorkspaceService : IStaffWorkspaceService
{
    private const int CommandTimeoutSeconds = 30;
    private readonly string _connectionString;
    private readonly ILogger<StaffWorkspaceService> _logger;

    public StaffWorkspaceService(IConfiguration configuration, ILogger<StaffWorkspaceService> logger)
    {
        _connectionString = configuration.GetConnectionString("con")
            ?? throw new InvalidOperationException("ConnectionStrings:con is missing from configuration.");
        _logger = logger;
    }

    // ------------------------------------------------------------------ reads
    public async Task<Dictionary<string, string>> GetRoleHomePagesAsync(string hotelId, CancellationToken cancellationToken = default)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        await using var cn = await OpenAsync(cancellationToken);
        await using var cmd = Cmd(cn, "SELECT role, page_name FROM RolePagesTB WHERE hotel_id=@HotelId");
        cmd.Parameters.Add("@HotelId", SqlDbType.VarChar, 100).Value = hotelId;
        await using var r = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await r.ReadAsync(cancellationToken))
        {
            var role = Str(r["role"]);
            if (role.Length > 0 && !map.ContainsKey(role)) map[role] = Str(r["page_name"]);
        }
        return map;
    }

    public async Task<Dictionary<string, int>> GetPageCountsAsync(string hotelId, CancellationToken cancellationToken = default)
    {
        var map = new Dictionary<string, int>(StringComparer.Ordinal);
        await using var cn = await OpenAsync(cancellationToken);

        // Only pages the hotel still has are counted, so the number in the list is the number of
        // switches that are on when the user is opened.
        // COLLATE DATABASE_DEFAULT: this compares columns of two tables that no existing query compares,
        // so it must not depend on both columns having the same collation.
        await using var cmd = Cmd(cn, @"
SELECT CONVERT(varchar(50), pu.emp_id) AS emp_id,
       COUNT(DISTINCT pu.page_name)    AS pages
FROM PagesToUserTB pu
WHERE pu.hotel_id = @hotelid
  AND EXISTS (SELECT 1 FROM PagesToHotelsTB ph WHERE ph.hotel_id = @hotelid
              AND ph.page_name COLLATE DATABASE_DEFAULT = pu.page_name COLLATE DATABASE_DEFAULT)
GROUP BY CONVERT(varchar(50), pu.emp_id)");
        cmd.Parameters.Add("@hotelid", SqlDbType.VarChar, 100).Value = hotelId;
        await using var r = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await r.ReadAsync(cancellationToken))
        {
            var user = Str(r["emp_id"]);
            if (user.Length > 0) map[user] = Convert.ToInt32(r["pages"], CultureInfo.InvariantCulture);
        }
        return map;
    }

    // ------------------------------------------------------------------ permissions of one user
    /// <summary>
    /// Result set 1 - is this user id an account of this hotel.
    /// Result set 2 - the hotel's pages that have a menu entry. The join to AddMenuTB is the one the
    ///                Assign User Action Permissions page uses (category + menu); the only difference is
    ///                that it starts from PagesToHotelsTB (every page of the hotel) and not from
    ///                PagesToUserTB (the pages the user has today).
    /// Result set 3 - the active page actions this hotel is ITSELF allowed. Unchanged from that page.
    /// Result set 4 - what this user is allowed today.
    /// </summary>
    private const string AccessSql = @"
SET NOCOUNT ON;

SELECT CASE WHEN EXISTS (SELECT 1 FROM dbo.Hms_accounts
                         WHERE CONVERT(varchar(50), hotel_id) = @hotel_id
                           AND CONVERT(varchar(50), user_id)  = @user_id)
            THEN 1 ELSE 0 END AS found;

SELECT am.menu_id               AS menu_id,
       ISNULL(am.category, '')  AS category,
       ISNULL(am.menu, '')      AS menu
FROM dbo.PagesToHotelsTB ph
INNER JOIN dbo.AddMenuTB am
        ON ISNULL(am.category, '') COLLATE DATABASE_DEFAULT = ISNULL(ph.category, '') COLLATE DATABASE_DEFAULT
       AND ISNULL(am.menu, '')     COLLATE DATABASE_DEFAULT = ISNULL(ph.menu, '')     COLLATE DATABASE_DEFAULT
WHERE CONVERT(varchar(50), ph.hotel_id) = @hotel_id
GROUP BY am.menu_id, ISNULL(am.category, ''), ISNULL(am.menu, '')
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
       uap.action_id
FROM dbo.UserActionPermissionsTB uap
WHERE LOWER(LTRIM(RTRIM(ISNULL(uap.permission_for, '')))) = 'user'
  AND CONVERT(varchar(50), uap.hotel_id) = @hotel_id
  AND CONVERT(varchar(50), uap.user_id)  = @user_id
  AND ISNULL(uap.is_active, 0)  = 1
  AND ISNULL(uap.is_allowed, 0) = 1;";

    public async Task<StaffWorkspaceAccess> LoadAccessAsync(string hotelId, string userId, CancellationToken cancellationToken = default)
    {
        var model = new StaffWorkspaceAccess();
        hotelId = (hotelId ?? string.Empty).Trim();
        userId = (userId ?? string.Empty).Trim();
        if (hotelId.Length == 0 || userId.Length == 0 || userId.Length > 50) return model;

        var pages = new List<AssignUserActionPermissionsPage>();
        var actionsByMenu = new Dictionary<int, List<AssignUserActionPermissionsAction>>();
        var allowed = new HashSet<(int MenuId, int ActionId)>();

        await using var cn = await OpenAsync(cancellationToken);
        await using (var cmd = Cmd(cn, AccessSql))
        {
            cmd.CommandTimeout = 90;   // the same allowance the permissions page gives this read
            cmd.Parameters.Add("@hotel_id", SqlDbType.VarChar, 50).Value = hotelId;
            cmd.Parameters.Add("@user_id", SqlDbType.VarChar, 50).Value = userId;

            await using var r = await cmd.ExecuteReaderAsync(cancellationToken);

            if (await r.ReadAsync(cancellationToken)) model.UserFound = Num(r.GetValue(0)) == 1;
            if (!model.UserFound) return model;

            await r.NextResultAsync(cancellationToken);
            while (await r.ReadAsync(cancellationToken))
            {
                var menuId = Num(r.GetValue(0));
                if (menuId <= 0) continue;
                pages.Add(new AssignUserActionPermissionsPage { MenuId = menuId, Category = Str(r.GetValue(1)), Menu = Str(r.GetValue(2)) });
            }

            await r.NextResultAsync(cancellationToken);
            while (await r.ReadAsync(cancellationToken))
            {
                int menuId = Num(r.GetValue(0)), actionId = Num(r.GetValue(1));
                if (menuId <= 0 || actionId <= 0) continue;
                string name = Str(r.GetValue(2)), text = Str(r.GetValue(3));
                if (!actionsByMenu.TryGetValue(menuId, out var list)) actionsByMenu[menuId] = list = new List<AssignUserActionPermissionsAction>();

                // action_text, or action_name when it is blank - the caption the permissions page shows
                list.Add(new AssignUserActionPermissionsAction { MenuId = menuId, ActionId = actionId, ActionText = text.Length > 0 ? text : name });
            }

            await r.NextResultAsync(cancellationToken);
            while (await r.ReadAsync(cancellationToken))
            {
                int menuId = Num(r.GetValue(0)), actionId = Num(r.GetValue(1));
                if (menuId > 0 && actionId > 0) allowed.Add((menuId, actionId));
            }
        }

        foreach (var page in pages)
        {
            if (!actionsByMenu.TryGetValue(page.MenuId, out var actions)) continue;
            foreach (var a in actions)
                page.Actions.Add(new AssignUserActionPermissionsAction
                {
                    MenuId = page.MenuId,
                    ActionId = a.ActionId,
                    ActionText = a.ActionText,
                    Allowed = allowed.Contains((page.MenuId, a.ActionId))
                });
        }

        // A page with no action the hotel is allowed has nothing to tick - left out, as on the permissions page.
        model.Pages = pages.Where(p => p.Actions.Count > 0).ToList();
        return model;
    }

    // ------------------------------------------------------------------ active / inactive
    public async Task<HmssignupResult> SetStatusAsync(BulkCheckinUserContext actor, string id, bool active, CancellationToken cancellationToken = default)
    {
        if (!long.TryParse((id ?? string.Empty).Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var hid) || hid <= 0)
            return new(false, "Invalid record id.");

        // Every rule and the update itself in ONE round trip, inside one short transaction -
        // the same shape as the delete in HmssignupService.
        const string sql = @"
SET NOCOUNT ON;
SET XACT_ABORT ON;

DECLARE @result int = 0;   /* 0 = saved, 1 = not found, 2 = hotel account, 3 = own account, 4 = last admin */
DECLARE @username nvarchar(256) = '', @targetUser varchar(50) = '', @role nvarchar(100) = '', @status nvarchar(50) = '';

BEGIN TRAN;

SELECT TOP (1)
    @targetUser = CAST(user_id AS varchar(50)),
    @role = [role],
    @status = activestatus,
    @username = username
FROM dbo.Hms_accounts WITH (UPDLOCK, HOLDLOCK)
WHERE hid = @id AND hotel_id = @hotel;

IF @@ROWCOUNT = 0 SET @result = 1;   /* no such row for this hotel */
IF @result = 0 AND LOWER(@role) = 'hotel' SET @result = 2;
IF @result = 0 AND @next = 'INACTIVE' AND @targetUser <> '' AND @targetUser = @actorUser SET @result = 3;
IF @result = 0 AND @next = 'INACTIVE' AND LOWER(@role) LIKE '%admin%' AND UPPER(@status) = 'ACTIVE'
   AND (SELECT COUNT(1) FROM dbo.Hms_accounts WITH (UPDLOCK, HOLDLOCK)
        WHERE hotel_id = @hotel AND UPPER(activestatus) = 'ACTIVE' AND LOWER([role]) LIKE '%admin%') <= 1
    SET @result = 4;

IF @result = 0
BEGIN
    UPDATE dbo.Hms_accounts SET activestatus = @next WHERE hid = @id AND hotel_id = @hotel AND [role] <> 'hotel';
    IF @@ROWCOUNT <> 1 SET @result = 1;
END

COMMIT;

SELECT @result AS result, ISNULL(@username, '') AS username;";

        var next = active ? "ACTIVE" : "INACTIVE";
        try
        {
            int result; string userName;
            await using (var cn = await OpenAsync(cancellationToken))
            await using (var cmd = Cmd(cn, sql))
            {
                cmd.Parameters.Add("@id", SqlDbType.BigInt).Value = hid;
                cmd.Parameters.Add("@hotel", SqlDbType.VarChar, 100).Value = actor.HotelId;
                cmd.Parameters.Add("@actorUser", SqlDbType.VarChar, 50).Value = actor.UserId ?? string.Empty;
                cmd.Parameters.Add("@next", SqlDbType.VarChar, 20).Value = next;
                await using var r = await cmd.ExecuteReaderAsync(cancellationToken);
                if (!await r.ReadAsync(cancellationToken)) return new(false, "Something went wrong. Please try again later.");
                result = Convert.ToInt32(r["result"], CultureInfo.InvariantCulture);
                userName = Str(r["username"]);
            }

            switch (result)
            {
                case 1: return new(false, "This user no longer exists. The list has been refreshed.");
                case 2: return new(false, "The hotel's main account can't be changed here.");
                case 3: return new(false, "You can't make your own account inactive.");
                case 4: return new(false, "This is the last active admin account of the hotel, so it can't be made inactive.");
            }

            LogInBackground(actor, $"(Update Hotel User Status),{hid},{userName},{next},{actor.HotelId}");
            return new(true, "User \u201c" + userName + "\u201d is now " + (active ? "active" : "inactive"));
        }
        catch (Exception ex)
        {
            await LogExceptionAsync(actor, ex);
            return new(false, "Something went wrong. Please try again later.");
        }
    }

    // ------------------------------------------------------------------ full name and e-mail / phone
    /// <summary>
    /// Edit user: full name and e-mail / phone. Same limits, parameter types and messages as Add User
    /// (HmssignupService.CreateAsync): e-mail / phone is required and at most 50 characters, full name at
    /// most 40; the same e-mail / phone may be used by more than one user (only the username is unique,
    /// and the username is never changed here). By primary key (hid) + the session's hotel, never the
    /// hotel's main account - the same WHERE as the existing update and delete.
    /// </summary>
    public async Task<HmssignupResult> UpdateDetailsAsync(BulkCheckinUserContext actor, string id, string fullName, string email, CancellationToken cancellationToken = default)
    {
        if (!long.TryParse((id ?? string.Empty).Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var hid) || hid <= 0)
            return new(false, "Invalid record id.");

        fullName = (fullName ?? string.Empty).Trim();
        email = (email ?? string.Empty).Trim();
        if (email.Length == 0) return new(false, "Please fill all fields.", "Email");
        if (fullName.Length > 40) return new(false, "Full name can be at most 40 characters.", "FullName");
        if (email.Length > 50) return new(false, "Email / phone can be at most 50 characters.", "Email");

        const string sql = @"
SET NOCOUNT ON;

DECLARE @result int = 0;   /* 0 = saved, 1 = not found, 2 = hotel account */
DECLARE @username nvarchar(256) = '', @role nvarchar(100) = '';

SELECT TOP (1) @username = username, @role = [role]
FROM dbo.Hms_accounts
WHERE hid = @id AND hotel_id = @hotel;

IF @@ROWCOUNT = 0 SET @result = 1;   /* no such row for this hotel */
IF @result = 0 AND LOWER(@role) = 'hotel' SET @result = 2;

IF @result = 0
BEGIN
    UPDATE dbo.Hms_accounts
       SET fullname = @fullname, Email = @email
     WHERE hid = @id AND hotel_id = @hotel AND [role] <> 'hotel';
    IF @@ROWCOUNT <> 1 SET @result = 1;
END

SELECT @result AS result, ISNULL(@username, '') AS username;";

        try
        {
            int result; string userName;
            await using (var cn = await OpenAsync(cancellationToken))
            await using (var cmd = Cmd(cn, sql))
            {
                cmd.Parameters.Add("@id", SqlDbType.BigInt).Value = hid;
                cmd.Parameters.Add("@hotel", SqlDbType.VarChar, 100).Value = actor.HotelId;
                cmd.Parameters.Add("@fullname", SqlDbType.NVarChar, 40).Value = fullName;
                cmd.Parameters.Add("@email", SqlDbType.NVarChar, 50).Value = email;
                await using var r = await cmd.ExecuteReaderAsync(cancellationToken);
                if (!await r.ReadAsync(cancellationToken)) return new(false, "Something went wrong. Please try again later.");
                result = Convert.ToInt32(r["result"], CultureInfo.InvariantCulture);
                userName = Str(r["username"]);
            }

            switch (result)
            {
                case 1: return new(false, "This user no longer exists. The list has been refreshed.");
                case 2: return new(false, "The hotel's main account can't be changed here.");
            }

            LogInBackground(actor, $"(Update Hotel User Details),{hid},{userName},{email},{actor.HotelId}");
            return new(true, "User details updated successfully");
        }
        catch (Exception ex)
        {
            await LogExceptionAsync(actor, ex);
            return new(false, "Something went wrong. Please try again later.");
        }
    }

    // ------------------------------------------------------------------ logging (same tables as hmssignup)
    /// <summary>Writes the LogTB line after the reply has gone back; a slow log never slows the page down.</summary>
    private void LogInBackground(BulkCheckinUserContext actor, string description) =>
        _ = Task.Run(async () =>
        {
            try
            {
                await using var cn = await OpenAsync(CancellationToken.None);
                await using var cmd = Cmd(cn,
                    "INSERT INTO LogTB (hotel_id, description, date, ip, system, username) VALUES (@hotelid, @Description, @Date, @IP, @System, @Username)");
                cmd.Parameters.Add("@hotelid", SqlDbType.VarChar, 100).Value = actor.HotelId;
                cmd.Parameters.Add("@Description", SqlDbType.NVarChar, -1).Value = description;
                cmd.Parameters.Add("@Date", SqlDbType.DateTime).Value = DateTime.Now;
                cmd.Parameters.Add("@IP", SqlDbType.VarChar, 100).Value = actor.IpAddress.Length == 0 ? "ip" : actor.IpAddress;
                cmd.Parameters.Add("@System", SqlDbType.NVarChar, 256).Value = actor.IdentityName;
                cmd.Parameters.Add("@Username", SqlDbType.NVarChar, 256).Value = actor.UserName;
                await cmd.ExecuteNonQueryAsync();
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "LogTB insert failed for hotel {HotelId}.", actor.HotelId);
            }
        });

    private async Task LogExceptionAsync(BulkCheckinUserContext actor, Exception exception)
    {
        _logger.LogError(exception, "User Management workspace action failed for hotel {HotelId}.", actor.HotelId);
        try
        {
            await using var cn = await OpenAsync(CancellationToken.None);
            await using var cmd = Cmd(cn,
                "INSERT INTO ErrorLogTB (page_name, description, date, hotel_id, ip, system, username) " +
                "VALUES (@pagename, @Description, @Date, @hotel, @IP, @System, @Username)");
            cmd.Parameters.Add("@pagename", SqlDbType.NVarChar, 100).Value = "hmssignup";
            cmd.Parameters.Add("@Description", SqlDbType.NVarChar, -1).Value = exception.ToString();
            cmd.Parameters.Add("@Date", SqlDbType.DateTime).Value = DateTime.Now;
            cmd.Parameters.Add("@hotel", SqlDbType.VarChar, 100).Value = actor.HotelId;
            cmd.Parameters.Add("@IP", SqlDbType.VarChar, 100).Value = actor.IpAddress.Length == 0 ? "ip" : actor.IpAddress;
            cmd.Parameters.Add("@System", SqlDbType.NVarChar, 256).Value = actor.SystemName;
            cmd.Parameters.Add("@Username", SqlDbType.NVarChar, 256).Value = actor.UserName;
            await cmd.ExecuteNonQueryAsync();
        }
        catch
        {
            // never throw from the logger
        }
    }

    // ------------------------------------------------------------------ helpers
    private async Task<SqlConnection> OpenAsync(CancellationToken cancellationToken)
    {
        var cn = new SqlConnection(_connectionString);
        try
        {
            await cn.OpenAsync(cancellationToken);
            return cn;
        }
        catch
        {
            await cn.DisposeAsync();
            throw;
        }
    }

    private static SqlCommand Cmd(SqlConnection cn, string sql) =>
        new(sql, cn) { CommandTimeout = CommandTimeoutSeconds };

    private static string Str(object? value) =>
        value is null || value is DBNull ? string.Empty : (Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty).Trim();

    private static int Num(object? value) =>
        value is null || value is DBNull ? 0 : Convert.ToInt32(value, CultureInfo.InvariantCulture);
}
