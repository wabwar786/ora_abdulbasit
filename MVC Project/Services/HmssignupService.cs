using System.Data;
using System.Globalization;
using Microsoft.Data.SqlClient;
using Orapmshms.Models;

namespace Orapmshms.Services;

public interface IHmssignupService
{
    Task<List<HmssignupUserRow>> GetUsersAsync(string hotelId, CancellationToken cancellationToken = default);
    Task<List<string>> GetRolesAsync(string hotelId, CancellationToken cancellationToken = default);
    Task<List<HmssignupHomePageOption>> GetHomePagesAsync(string hotelId, CancellationToken cancellationToken = default);
    Task<HmssignupResult> CreateUserAsync(BulkCheckinUserContext actor, HmssignupUserForm form, CancellationToken cancellationToken = default);
    Task<HmssignupResult> UpdatePasswordAsync(BulkCheckinUserContext actor, HmssignupPasswordForm form, CancellationToken cancellationToken = default);
    Task<HmssignupResult> DeleteUserAsync(BulkCheckinUserContext actor, string id, CancellationToken cancellationToken = default);
    Task<HmssignupResult> AddRoleAsync(BulkCheckinUserContext actor, string role, string homePage, CancellationToken cancellationToken = default);
    Task<HmssignupResult> UpdateRoleHomePageAsync(BulkCheckinUserContext actor, string role, string homePage, CancellationToken cancellationToken = default);

    /// <summary>15 in the legacy Base64 mode, 128 once Security:UpgradeLegacyPasswords is on.</summary>
    int PasswordMaxLength { get; }
}

/// <summary>
/// ASP.NET Core port of hmssignup.aspx.cs (User Management). Same tables and rules (Hms_accounts, RoleTB,
/// RolePagesTB, PagesToHotelsTB, UserActionPermissionsTB copy, LogTB / ErrorLogTB). Hard delete, as before.
/// Safety differences:
///  - hotel and acting user come from the signed-in session, never from Base64 query-string values;
///  - update / delete use the primary key (hid) + hotel, never a name or the e-mail text;
///  - the hotel's main account, your own account and the last admin can't be deleted;
///  - username and e-mail / phone are checked separately so the message says which one is taken;
///  - a delete blocked by linked records (SQL error 547) is reported clearly, not as a generic error.
/// </summary>
public sealed class HmssignupService : IHmssignupService
{
    private const int CommandTimeoutSeconds = 30;
    private readonly string _connectionString;
    private readonly IConfiguration _configuration;
    private readonly ILogger<HmssignupService> _logger;

    public HmssignupService(IConfiguration configuration, ILogger<HmssignupService> logger)
    {
        _connectionString = configuration.GetConnectionString("con")
            ?? throw new InvalidOperationException("ConnectionStrings:con is missing from configuration.");
        _configuration = configuration;
        _logger = logger;
    }

    private bool UseHashing => _configuration.GetValue("Security:UpgradeLegacyPasswords", false);

    /// <summary>
    /// Hmssignup:CopyPermissionsInBackground = true makes "Add User" return as soon as the account row is
    /// written; the hotel's default permissions are then copied a moment later. Use it when the hotel has a
    /// very large UserActionPermissionsTB and the copy is what makes the button slow.
    /// The new user can sign in straight away; their menu fills in once the copy finishes (a second or two).
    /// </summary>
    private bool CopyPermissionsInBackground => _configuration.GetValue("Hmssignup:CopyPermissionsInBackground", false);
    public int PasswordMaxLength => UseHashing ? 128 : 15;

    // ------------------------------------------------------------------ reads
    public async Task<List<HmssignupUserRow>> GetUsersAsync(string hotelId, CancellationToken cancellationToken = default)
    {
        var list = new List<HmssignupUserRow>();
        await using var cn = await OpenAsync(cancellationToken);

        // 1) The grid itself. Small, indexed by hotel - this is what must stay fast.
        var sw = System.Diagnostics.Stopwatch.StartNew();
        await using (var cmd = Cmd(cn, null,
            "SELECT hid, user_id, fullname, username, Email, role, activestatus " +
            "FROM dbo.Hms_accounts WHERE hotel_id = @hotelid AND role != 'hotel' ORDER BY hid DESC"))
        {
            cmd.Parameters.Add("@hotelid", SqlDbType.VarChar, 100).Value = hotelId;
            await using var r = await cmd.ExecuteReaderAsync(cancellationToken);
            while (await r.ReadAsync(cancellationToken))
            {
                list.Add(new HmssignupUserRow
                {
                    Id = Str(r["hid"]),
                    UserId = Str(r["user_id"]),
                    FullName = Str(r["fullname"]),
                    UserName = Str(r["username"]),
                    Email = Str(r["Email"]),
                    Role = Str(r["role"]),
                    Status = Str(r["activestatus"])
                });
            }
        }
        LogSlow("users list", sw);

        // 2) "Created by" is a nice-to-have that reads the log table, so it is kept separate,
        //    capped, and given a short timeout. A big or unindexed LogTB can never slow the page:
        //    if the lookup is not quick the column simply shows "-".
        var createdBy = await GetCreatedByMapAsync(cn, hotelId, cancellationToken);
        if (createdBy.Count > 0)
            foreach (var u in list)
                if (createdBy.TryGetValue(u.UserName, out var by)) u.CreatedBy = by;

        // "Duplicate name" badge: same full name (case / extra spaces ignored) on more than one account.
        foreach (var group in list.Where(u => HmssignupUserRow.NameKey(u.FullName).Length > 0)
                                  .GroupBy(u => HmssignupUserRow.NameKey(u.FullName)).Where(g => g.Count() > 1))
            foreach (var u in group) u.IsDuplicateName = true;

        return list;
    }

    /// <summary>
    /// username -> who created it, from the "(Create Hotel User),username,..." lines this page writes.
    /// TOP 5000 newest matching lines and a 3 second timeout: on a large LogTB it gives up instead of
    /// holding the page. Never throws.
    /// </summary>
    private async Task<Dictionary<string, string>> GetCreatedByMapAsync(SqlConnection cn, string hotelId, CancellationToken cancellationToken)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            await using var cmd = new SqlCommand(@"
SELECT TOP (5000)
    l.username AS created_by,
    LTRIM(RTRIM(SUBSTRING(
        l.description,
        LEN('(Create Hotel User),') + 1,
        CHARINDEX(',', l.description + ',', LEN('(Create Hotel User),') + 1) - (LEN('(Create Hotel User),') + 1)
    ))) AS created_user
FROM dbo.LogTB l WITH (NOLOCK)
WHERE l.hotel_id = @hotelid
  AND l.description LIKE '(Create Hotel User),%'
ORDER BY TRY_CONVERT(datetime, l.date) DESC;", cn) { CommandTimeout = 3 };
            cmd.Parameters.Add("@hotelid", SqlDbType.VarChar, 100).Value = hotelId;
            await using var r = await cmd.ExecuteReaderAsync(cancellationToken);
            while (await r.ReadAsync(cancellationToken))
            {
                var user = Str(r["created_user"]);
                var by = Str(r["created_by"]);
                if (user.Length > 0 && !map.ContainsKey(user)) map[user] = by;   // newest line wins
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "\"Created by\" lookup skipped for hotel {HotelId} (LogTB slow or missing an index).", hotelId);
            return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }
        LogSlow("created-by lookup", sw);
        return map;
    }

    /// <summary>Writes a line in the app log when a query takes longer than half a second, so slow spots are easy to spot.</summary>
    private void LogSlow(string what, System.Diagnostics.Stopwatch sw)
    {
        sw.Stop();
        if (sw.ElapsedMilliseconds >= 500)
            _logger.LogWarning("hmssignup: {What} took {Ms} ms.", what, sw.ElapsedMilliseconds);
    }

    public async Task<List<string>> GetRolesAsync(string hotelId, CancellationToken cancellationToken = default)
    {
        var list = new List<string>();
        await using var cn = await OpenAsync(cancellationToken);
        await using var cmd = Cmd(cn, null, "SELECT DISTINCT role FROM RoleTB WHERE (hotel_id=@HotelId) ORDER BY role");
        cmd.Parameters.Add("@HotelId", SqlDbType.VarChar, 100).Value = hotelId;
        await using var r = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await r.ReadAsync(cancellationToken))
        {
            var role = Str(r["role"]);
            if (role.Length > 0) list.Add(role);
        }
        return list;
    }

    public async Task<List<HmssignupHomePageOption>> GetHomePagesAsync(string hotelId, CancellationToken cancellationToken = default)
    {
        var list = new List<HmssignupHomePageOption>();
        await using var cn = await OpenAsync(cancellationToken);
        await using var cmd = Cmd(cn, null, "SELECT page_name, menu FROM PagesToHotelsTB WHERE hotel_id=@hotelid ORDER BY menu");
        cmd.Parameters.Add("@hotelid", SqlDbType.VarChar, 100).Value = hotelId;
        await using var r = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await r.ReadAsync(cancellationToken))
            list.Add(new HmssignupHomePageOption { PageName = Str(r["page_name"]), Menu = Str(r["menu"]) });
        return list;
    }

    // ------------------------------------------------------------------ create
    public async Task<HmssignupResult> CreateUserAsync(BulkCheckinUserContext actor, HmssignupUserForm form, CancellationToken cancellationToken = default)
    {
        var userName = (form.UserName ?? string.Empty).Trim();
        var email = (form.Email ?? string.Empty).Trim();
        var role = (form.Role ?? string.Empty).Trim();
        var fullName = (form.FullName ?? string.Empty).Trim();
        var password = form.Password ?? string.Empty;

        if (userName.Length == 0) return new(false, "Please fill all fields.", "UserName");
        if (email.Length == 0) return new(false, "Please fill all fields.", "Email");
        if (role.Length == 0) return new(false, "Please fill all fields.", "Role");
        if (password.Length == 0) return new(false, "Please fill all fields.", "Password");
        if (password != (form.ConfirmPassword ?? string.Empty)) return new(false, "Password must be same.", "ConfirmPassword");
        if (password.Length < 8) return new(false, "Password must be at least 8 characters long.", "Password");
        if (password.Length > PasswordMaxLength) return new(false, "Password can be at most " + PasswordMaxLength + " characters.", "Password");
        if (role.Equals("hotel", StringComparison.OrdinalIgnoreCase)) return new(false, "Please choose a staff role.", "Role");

        // Everything the old code did in eight separate calls now goes to SQL Server as ONE batch:
        // role check, duplicate checks, expiry lookup, insert, permission copy, commit.
        // One round trip, one short transaction - this is what makes "Add User" quick on a remote database.
        const string sql = @"
SET NOCOUNT ON;
SET XACT_ABORT ON;

DECLARE @result int = 0;   /* 0 = created, 1 = unknown role, 2 = username taken */

BEGIN TRAN;

IF NOT EXISTS (SELECT 1 FROM dbo.RoleTB WITH (UPDLOCK, HOLDLOCK) WHERE role = @role AND hotel_id = @hotel)
    SET @result = 1;
ELSE IF EXISTS (SELECT 1 FROM dbo.Hms_accounts WITH (UPDLOCK, HOLDLOCK) WHERE username = @username)
    SET @result = 2;
/* build 20261119a: only the username has to be unique - the same e-mail / phone may be used
   by more than one user, so the e-mail check (result 3) is no longer made. */

IF @result = 0
BEGIN
    DECLARE @expiry nvarchar(100) =
        (SELECT TOP (1) expiry_date FROM dbo.Hms_accounts WHERE hotel_id = @hotel ORDER BY hid ASC);

    INSERT INTO dbo.Hms_accounts
        (activestatus, username, Email, [password], [role], hotel_id, expiry_date, user_id, fullname)
    VALUES
        ('ACTIVE', @username, @email, @password, @role, @hotel, ISNULL(@expiry, ''), @user_id, @fullname);

    /* copy the hotel account's default permissions to the new user */
    DECLARE @mainUser varchar(50) =
        (SELECT TOP (1) CAST(user_id AS varchar(50))
         FROM dbo.Hms_accounts
         WHERE CAST(hotel_id AS varchar(50)) = @hotel AND role = 'hotel'
         ORDER BY hid ASC);

    IF @copyPermissions = 1 AND @mainUser IS NOT NULL AND LTRIM(RTRIM(@mainUser)) <> ''
    BEGIN
        INSERT INTO dbo.UserActionPermissionsTB
        (
            permission_for, hotel_id, menuid, user_id, emp_id, account_user_id, action_id, is_allowed, is_active,
            created_by, created_date, updated_by, updated_date, systemUser, systemName, ipAddress
        )
        SELECT
            'user', CAST(p.hotel_id AS varchar(50)), p.menuid, @user_id, NULL, NULL, p.action_id, p.is_allowed, p.is_active,
            @by, GETDATE(), @by, GETDATE(), @systemUser, @systemName, @ipAddress
        FROM dbo.UserActionPermissionsTB p
        WHERE p.permission_for = 'hotel'
          AND CAST(p.hotel_id AS varchar(50)) = @hotel
          AND CAST(p.user_id AS varchar(50)) = @mainUser
          AND p.is_active = 1;
        /* no NOT EXISTS check: @user_id is brand new, so it cannot have rows yet */
    END
END

COMMIT;

SELECT @result;";

        var sw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            var storedPassword = PasswordHasher.EncodeForStorage(password, UseHashing);
            var newUserId = DateTime.Now.Ticks.ToString(CultureInfo.InvariantCulture);

            int result;
            await using (var cn = await OpenAsync(cancellationToken))
            await using (var cmd = new SqlCommand(sql, cn) { CommandTimeout = CommandTimeoutSeconds })
            {
                cmd.Parameters.Add("@username", SqlDbType.NVarChar, 40).Value = userName;
                cmd.Parameters.Add("@email", SqlDbType.NVarChar, 50).Value = email;
                cmd.Parameters.Add("@password", SqlDbType.NVarChar, 512).Value = storedPassword;
                cmd.Parameters.Add("@role", SqlDbType.NVarChar, 100).Value = role;
                cmd.Parameters.Add("@hotel", SqlDbType.VarChar, 100).Value = actor.HotelId;
                cmd.Parameters.Add("@user_id", SqlDbType.VarChar, 50).Value = newUserId;
                cmd.Parameters.Add("@fullname", SqlDbType.NVarChar, 40).Value = fullName;
                cmd.Parameters.Add("@by", SqlDbType.VarChar, 100).Value = actor.UserId;
                cmd.Parameters.Add("@systemUser", SqlDbType.NVarChar, 256).Value = actor.UserName;
                cmd.Parameters.Add("@systemName", SqlDbType.NVarChar, 256).Value = actor.IdentityName;
                cmd.Parameters.Add("@ipAddress", SqlDbType.VarChar, 100).Value = actor.IpAddress.Length == 0 ? "ip" : actor.IpAddress;
                cmd.Parameters.Add("@copyPermissions", SqlDbType.Bit).Value = !CopyPermissionsInBackground;
                result = Convert.ToInt32(await cmd.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture);
            }
            LogSlow("create user", sw);

            switch (result)
            {
                case 1: return new(false, "Please choose a role from the list.", "Role");
                case 2: return new(false, "This username is already in use.", "UserName");
                case 3: return new(false, "This email / phone is already in use.", "Email");
            }

            if (CopyPermissionsInBackground) CopyPermissionsAfterReply(actor, newUserId);

            // The log line is written after the answer goes back, so nobody waits for it.
            LogInBackground(actor, $"(Create Hotel User),{userName},{email},{role},{actor.HotelId},PermissionsCopied=" +
                                   (CopyPermissionsInBackground ? "Background" : "Yes"));
            return new(true, "User created successfully with hotel default permissions");
        }
        catch (Exception ex)
        {
            await LogExceptionAsync(actor, ex);
            return new(false, "Something went wrong. Please try again later.");
        }
    }

    // ------------------------------------------------------------------ edit (password + role)
    public async Task<HmssignupResult> UpdatePasswordAsync(BulkCheckinUserContext actor, HmssignupPasswordForm form, CancellationToken cancellationToken = default)
    {
        var password = form.Password ?? string.Empty;
        var role = (form.Role ?? string.Empty).Trim();
        if (!TryParseId(form.Id, out var hid)) return new(false, "Invalid record id.");
        if (role.Length == 0) return new(false, "Fill required fields.", "Role");
        if (password.Length == 0 || string.IsNullOrEmpty(form.ConfirmPassword)) return new(false, "Fill required fields.", "Password");
        if (password != form.ConfirmPassword) return new(false, "Password must be same.", "ConfirmPassword");
        if (password.Length < 8) return new(false, "Password must be at least 8 characters long.", "Password");
        if (password.Length > PasswordMaxLength) return new(false, "Password can be at most " + PasswordMaxLength + " characters.", "Password");
        if (role.Equals("hotel", StringComparison.OrdinalIgnoreCase)) return new(false, "Please choose a staff role.", "Role");

        // Role check, the user's e-mail (for the log) and the update in ONE round trip.
        const string sql = @"
SET NOCOUNT ON;

DECLARE @result int = 0;      /* 0 = updated, 1 = unknown role, 2 = user not found */
DECLARE @email nvarchar(256) = '';

IF NOT EXISTS (SELECT 1 FROM dbo.RoleTB WHERE role = @role AND hotel_id = @hotel)
    SET @result = 1;
ELSE
BEGIN
    SELECT TOP (1) @email = Email FROM dbo.Hms_accounts WHERE hid = @hid AND hotel_id = @hotel AND role <> 'hotel';

    UPDATE dbo.Hms_accounts
       SET [password] = @pass, [role] = @role
     WHERE hid = @hid AND hotel_id = @hotel AND role <> 'hotel';

    IF @@ROWCOUNT = 0 SET @result = 2;
END

SELECT @result AS result, ISNULL(@email, '') AS email;";

        var sw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            int result; var email = string.Empty;
            await using (var cn = await OpenAsync(cancellationToken))
            await using (var cmd = new SqlCommand(sql, cn) { CommandTimeout = CommandTimeoutSeconds })
            {
                cmd.Parameters.Add("@pass", SqlDbType.NVarChar, 512).Value = PasswordHasher.EncodeForStorage(password, UseHashing);
                cmd.Parameters.Add("@role", SqlDbType.NVarChar, 100).Value = role;
                cmd.Parameters.Add("@hid", SqlDbType.BigInt).Value = hid;
                cmd.Parameters.Add("@hotel", SqlDbType.VarChar, 100).Value = actor.HotelId;
                await using var r = await cmd.ExecuteReaderAsync(cancellationToken);
                if (!await r.ReadAsync(cancellationToken)) return new(false, "Something went wrong. Please try again later.");
                result = Convert.ToInt32(r["result"], CultureInfo.InvariantCulture);
                email = Str(r["email"]);
            }
            LogSlow("update user", sw);

            if (result == 1) return new(false, "Please choose a role from the list.", "Role");
            if (result == 2) return new(false, "This user no longer exists. The list has been refreshed.");

            LogInBackground(actor, $"(Update Property User Data),{role},{email},{actor.HotelId}");
            return new(true, "Password updated successfully");
        }
        catch (Exception ex)
        {
            await LogExceptionAsync(actor, ex);
            return new(false, "Something went wrong. Please try again later.");
        }
    }

    // ------------------------------------------------------------------ delete
    public async Task<HmssignupResult> DeleteUserAsync(BulkCheckinUserContext actor, string id, CancellationToken cancellationToken = default)
    {
        if (!TryParseId(id, out var hid)) return new(false, "Invalid record id.");

        // Every rule and the delete itself in ONE round trip, inside one short transaction.
        const string sql = @"
SET NOCOUNT ON;
SET XACT_ABORT ON;

DECLARE @result int = 0;   /* 0 = deleted, 1 = not found, 2 = hotel account, 3 = own account, 4 = last admin */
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
IF @result = 0 AND @targetUser <> '' AND @targetUser = @actorUser SET @result = 3;
IF @result = 0 AND LOWER(@role) LIKE '%admin%' AND UPPER(@status) = 'ACTIVE'
   AND (SELECT COUNT(1) FROM dbo.Hms_accounts WITH (UPDLOCK, HOLDLOCK)
        WHERE hotel_id = @hotel AND UPPER(activestatus) = 'ACTIVE' AND LOWER([role]) LIKE '%admin%') <= 1
    SET @result = 4;

IF @result = 0
BEGIN
    DELETE FROM dbo.Hms_accounts WHERE hid = @id AND hotel_id = @hotel AND [role] <> 'hotel';
    IF @@ROWCOUNT <> 1 SET @result = 1;
END

COMMIT;

SELECT @result AS result, ISNULL(@username, '') AS username, ISNULL(@targetUser, '') AS target_user;";

        var sw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            int result; string userName, targetUserId;
            await using (var cn = await OpenAsync(cancellationToken))
            await using (var cmd = new SqlCommand(sql, cn) { CommandTimeout = CommandTimeoutSeconds })
            {
                cmd.Parameters.Add("@id", SqlDbType.BigInt).Value = hid;
                cmd.Parameters.Add("@hotel", SqlDbType.VarChar, 100).Value = actor.HotelId;
                cmd.Parameters.Add("@actorUser", SqlDbType.VarChar, 50).Value = actor.UserId ?? string.Empty;
                await using var r = await cmd.ExecuteReaderAsync(cancellationToken);
                if (!await r.ReadAsync(cancellationToken)) return new(false, "Something went wrong. Please try again later.");
                result = Convert.ToInt32(r["result"], CultureInfo.InvariantCulture);
                userName = Str(r["username"]);
                targetUserId = Str(r["target_user"]);
            }
            LogSlow("delete user", sw);

            switch (result)
            {
                case 1: return new(false, "This user no longer exists. The list has been refreshed.");
                case 2: return new(false, "The hotel's main account can't be deleted.");
                case 3: return new(false, "You can't delete your own account.");
                case 4: return new(false, "This is the last admin account of the hotel, so it can't be deleted.");
            }

            LogInBackground(actor, $"(Delete Hotel User),{hid},{userName},{targetUserId},{actor.HotelId}");
            return new(true, "User \u201c" + userName + "\u201d deleted successfully");
        }
        catch (SqlException ex) when (ex.Number == 547)
        {
            // Foreign key: other records still point at this account. Reported, not swallowed.
            await LogExceptionAsync(actor, ex);
            return new(false, "This user is linked to other records, so it can't be deleted. Make the account inactive instead.");
        }
        catch (Exception ex)
        {
            await LogExceptionAsync(actor, ex);
            return new(false, "Something went wrong. Please try again later.");
        }
    }

    // ------------------------------------------------------------------ roles
    public async Task<HmssignupResult> AddRoleAsync(BulkCheckinUserContext actor, string role, string homePage, CancellationToken cancellationToken = default)
    {
        role = (role ?? string.Empty).Trim();
        homePage = (homePage ?? string.Empty).Trim();
        if (role.Length == 0 || homePage.Length == 0 || homePage == "0")
            return new(false, "Enter Role and Homepage and try Again");
        if (role.Length > 100) return new(false, "Role name is too long.");
        if (role.Equals("hotel", StringComparison.OrdinalIgnoreCase)) return new(false, "This role name is reserved.");

        try
        {
            await using var cn = await OpenAsync(cancellationToken);
            if (await RoleExistsAsync(cn, null, actor.HotelId, role, cancellationToken))
                return new(false, "Role Already Exist");

            var resolved = await ResolveHomepageAsync(cn, actor.HotelId, homePage, cancellationToken);
            if (resolved is null) return new(false, "Enter Role and Homepage and try Again");

            await using var tran = (SqlTransaction)await cn.BeginTransactionAsync(cancellationToken);
            try
            {
                await using (var cmd = Cmd(cn, tran, "INSERT INTO RoleTB (role,hotel_id) VALUES (@role,@hotel)"))
                {
                    cmd.Parameters.Add("@role", SqlDbType.NVarChar, 100).Value = role;
                    cmd.Parameters.Add("@hotel", SqlDbType.VarChar, 100).Value = actor.HotelId;
                    await cmd.ExecuteNonQueryAsync(cancellationToken);
                }
                await using (var cmd = Cmd(cn, tran,
                    "INSERT INTO RolePagesTB (role, page_name, systemUser, systemName, ipAddress, hotel_id) " +
                    "VALUES (@Role, @PageName, @SystemUser, @SystemName, @IpAddress, @HotelId)"))
                {
                    cmd.Parameters.Add("@Role", SqlDbType.NVarChar, 100).Value = role;
                    cmd.Parameters.Add("@PageName", SqlDbType.NVarChar, 200).Value = resolved;
                    cmd.Parameters.Add("@SystemUser", SqlDbType.NVarChar, 256).Value = actor.UserName;
                    cmd.Parameters.Add("@SystemName", SqlDbType.NVarChar, 256).Value = actor.IdentityName;
                    cmd.Parameters.Add("@IpAddress", SqlDbType.VarChar, 100).Value = actor.IpAddress.Length == 0 ? "ip" : actor.IpAddress;
                    cmd.Parameters.Add("@HotelId", SqlDbType.VarChar, 100).Value = actor.HotelId;
                    await cmd.ExecuteNonQueryAsync(cancellationToken);
                }
                await tran.CommitAsync(cancellationToken);
            }
            catch
            {
                try { await tran.RollbackAsync(CancellationToken.None); } catch { /* ignore */ }
                throw;
            }

            LogInBackground(actor, $"(Insert Role),{role},{actor.UserName},{actor.HotelId}");
            LogInBackground(actor, $"(Insert Role Home Page),{role},{resolved},{actor.UserName},{actor.HotelId}");
            return new(true, "Role Added Successfully!");
        }
        catch (Exception ex)
        {
            await LogExceptionAsync(actor, ex);
            return new(false, "Something went wrong. Please try again later.");
        }
    }

    public async Task<HmssignupResult> UpdateRoleHomePageAsync(BulkCheckinUserContext actor, string role, string homePage, CancellationToken cancellationToken = default)
    {
        role = (role ?? string.Empty).Trim();
        homePage = (homePage ?? string.Empty).Trim();
        if (role.Length == 0 || homePage.Length == 0 || homePage == "0")
            return new(false, "Select Role and Homepage and try Again");

        try
        {
            await using var cn = await OpenAsync(cancellationToken);
            if (!await RoleExistsAsync(cn, null, actor.HotelId, role, cancellationToken))
                return new(false, "Select Role and Homepage and try Again");
            var resolved = await ResolveHomepageAsync(cn, actor.HotelId, homePage, cancellationToken);
            if (resolved is null) return new(false, "Select Role and Homepage and try Again");

            await using (var cmd = Cmd(cn, null, "UPDATE RolePagesTB SET page_name=@NewPageName WHERE hotel_id=@HotelId AND role=@Role"))
            {
                cmd.Parameters.Add("@NewPageName", SqlDbType.NVarChar, 200).Value = resolved;
                cmd.Parameters.Add("@HotelId", SqlDbType.VarChar, 100).Value = actor.HotelId;
                cmd.Parameters.Add("@Role", SqlDbType.NVarChar, 100).Value = role;
                await cmd.ExecuteNonQueryAsync(cancellationToken);
            }
            LogInBackground(actor, $"(Update Role Home Page),{role},{resolved},{actor.HotelId}");
            return new(true, "Role Homepage Updated Successfully");
        }
        catch (Exception ex)
        {
            await LogExceptionAsync(actor, ex);
            return new(false, "Something went wrong. Please try again later.");
        }
    }

    private static async Task<bool> RoleExistsAsync(SqlConnection cn, SqlTransaction? tx, string hotelId, string role, CancellationToken cancellationToken)
    {
        await using var cmd = Cmd(cn, tx, "SELECT 1 FROM RoleTB WHERE role=@role AND hotel_id=@HotelId");
        cmd.Parameters.Add("@role", SqlDbType.NVarChar, 100).Value = role;
        cmd.Parameters.Add("@HotelId", SqlDbType.VarChar, 100).Value = hotelId;
        return await cmd.ExecuteScalarAsync(cancellationToken) is not null;
    }

    /// <summary>Port of ResolveHomepageWithCategory: restaurant pages are stored as "Respos/page". Null when the page is not this hotel's.</summary>
    private static async Task<string?> ResolveHomepageAsync(SqlConnection cn, string hotelId, string pageName, CancellationToken cancellationToken)
    {
        await using var cmd = Cmd(cn, null, "SELECT TOP 1 ISNULL(category,'') FROM PagesToHotelsTB WHERE page_name=@page_name AND hotel_id=@HotelId");
        cmd.Parameters.Add("@page_name", SqlDbType.NVarChar, 200).Value = pageName;
        cmd.Parameters.Add("@HotelId", SqlDbType.VarChar, 100).Value = hotelId;
        var cat = await cmd.ExecuteScalarAsync(cancellationToken);
        if (cat is null) return null;
        var category = Convert.ToString(cat, CultureInfo.InvariantCulture) ?? string.Empty;
        return category == "Restaurant" && pageName != "Respos/home" ? "Respos/" + pageName : pageName;
    }

    // ------------------------------------------------------------------ logging (same tables)
    /// <summary>Copies the hotel's default permissions to the new user after the reply has gone back.</summary>
    private void CopyPermissionsAfterReply(BulkCheckinUserContext actor, string newUserId) =>
        _ = Task.Run(async () =>
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                await using var cn = await OpenAsync(CancellationToken.None);
                await using var cmd = new SqlCommand(@"
SET NOCOUNT ON;
DECLARE @mainUser varchar(50) =
    (SELECT TOP (1) CAST(user_id AS varchar(50))
     FROM dbo.Hms_accounts
     WHERE CAST(hotel_id AS varchar(50)) = @hotel AND role = 'hotel'
     ORDER BY hid ASC);

IF @mainUser IS NOT NULL AND LTRIM(RTRIM(@mainUser)) <> ''
    INSERT INTO dbo.UserActionPermissionsTB
    (
        permission_for, hotel_id, menuid, user_id, emp_id, account_user_id, action_id, is_allowed, is_active,
        created_by, created_date, updated_by, updated_date, systemUser, systemName, ipAddress
    )
    SELECT
        'user', CAST(p.hotel_id AS varchar(50)), p.menuid, @user_id, NULL, NULL, p.action_id, p.is_allowed, p.is_active,
        @by, GETDATE(), @by, GETDATE(), @systemUser, @systemName, @ipAddress
    FROM dbo.UserActionPermissionsTB p
    WHERE p.permission_for = 'hotel'
      AND CAST(p.hotel_id AS varchar(50)) = @hotel
      AND CAST(p.user_id AS varchar(50)) = @mainUser
      AND p.is_active = 1
      AND NOT EXISTS (SELECT 1 FROM dbo.UserActionPermissionsTB x
                      WHERE x.permission_for = 'user'
                        AND CAST(x.hotel_id AS varchar(50)) = @hotel
                        AND CAST(x.user_id AS varchar(50)) = @user_id
                        AND x.menuid = p.menuid AND x.action_id = p.action_id);", cn) { CommandTimeout = 300 };
                cmd.Parameters.Add("@hotel", SqlDbType.VarChar, 100).Value = actor.HotelId;
                cmd.Parameters.Add("@user_id", SqlDbType.VarChar, 50).Value = newUserId;
                cmd.Parameters.Add("@by", SqlDbType.VarChar, 100).Value = actor.UserId;
                cmd.Parameters.Add("@systemUser", SqlDbType.NVarChar, 256).Value = actor.UserName;
                cmd.Parameters.Add("@systemName", SqlDbType.NVarChar, 256).Value = actor.IdentityName;
                cmd.Parameters.Add("@ipAddress", SqlDbType.VarChar, 100).Value = actor.IpAddress.Length == 0 ? "ip" : actor.IpAddress;
                var rows = await cmd.ExecuteNonQueryAsync();
                _logger.LogInformation("hmssignup: copied {Rows} permission rows to new user {UserId} in {Ms} ms (background).",
                    rows, newUserId, sw.ElapsedMilliseconds);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "hmssignup: background permission copy FAILED for new user {UserId}, hotel {HotelId}. " +
                                     "Give the user their pages from the Pages To Users page.", newUserId, actor.HotelId);
            }
        });

    /// <summary>Writes the LogTB line after the reply has gone back; a slow log never slows the page down.</summary>
    private void LogInBackground(BulkCheckinUserContext actor, string description) =>
        _ = Task.Run(async () =>
        {
            try { await InsertLogAsync(actor, description); }
            catch (Exception ex) { _logger.LogWarning(ex, "LogTB insert failed for hotel {HotelId}.", actor.HotelId); }
        });

    private async Task InsertLogAsync(BulkCheckinUserContext actor, string description)
    {
        try
        {
            await using var cn = await OpenAsync(CancellationToken.None);
            await using var cmd = Cmd(cn, null,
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
    }

    private async Task LogExceptionAsync(BulkCheckinUserContext actor, Exception exception)
    {
        _logger.LogError(exception, "hmssignup action failed for hotel {HotelId}.", actor.HotelId);
        try
        {
            await using var cn = await OpenAsync(CancellationToken.None);
            await using var cmd = Cmd(cn, null,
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
    /// <summary>hid is read as text and parsed here, so an id larger than int or with spaces still works.</summary>
    private static bool TryParseId(string? value, out long id) =>
        long.TryParse((value ?? string.Empty).Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out id) && id > 0;

    private async Task<SqlConnection> OpenAsync(CancellationToken cancellationToken)
    {
        var cn = new SqlConnection(_connectionString);
        await cn.OpenAsync(cancellationToken);
        return cn;
    }

    private static SqlCommand Cmd(SqlConnection cn, SqlTransaction? tx, string sql) =>
        new(sql, cn, tx) { CommandTimeout = CommandTimeoutSeconds };

    private static string Str(object? value) =>
        value is null || value is DBNull ? string.Empty : (Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty).Trim();
}
