using System.Data;
using System.Globalization;
using Microsoft.Data.SqlClient;
using Orapmshms.Models;

namespace Orapmshms.Services;

public interface IPagesToUsersService
{
    /// <summary>All pages of this hotel (PagesToHotelsTB), grouped by category in the same order as before.</summary>
    Task<List<PagesToUsersCategory>> GetHotelPagesAsync(string hotelId, CancellationToken cancellationToken = default);

    /// <summary>Active staff users of this hotel (not the hotel's main account).</summary>
    Task<List<string>> GetActiveUsersAsync(string hotelId, CancellationToken cancellationToken = default);

    /// <summary>page_name values allocated to the user, or null when the user does not exist for this hotel.</summary>
    Task<List<string>?> GetAssignedPagesAsync(string hotelId, string userName, CancellationToken cancellationToken = default);

    /// <summary>Replaces the user's pages with the ticked ones (same as btn_AllocateClick).</summary>
    Task<PagesToUsersResult> AllocateAsync(BulkCheckinUserContext actor, string userName, IReadOnlyCollection<string> pageNames, CancellationToken cancellationToken = default);
}

/// <summary>
/// ASP.NET Core port of PagesToUsers.aspx.cs. Same tables and rules (PagesToHotelsTB, Hms_accounts,
/// PagesToUserTB, LogTB / ErrorLogTB). Differences (safety only):
///  - hotel and acting user come from the signed-in session, not from Base64 query-string values;
///  - the chosen user must be an ACTIVE staff user of this hotel (the drop-down list rule, now checked on the server);
///  - only pages that belong to this hotel are saved, and menu / location / category / order / icon are read
///    from PagesToHotelsTB (the old page trusted the hidden labels posted back by the browser);
///  - delete + inserts run in one transaction, so a failure can no longer leave the user with no pages.
/// </summary>
public sealed class PagesToUsersService : IPagesToUsersService
{
    private const int CommandTimeoutSeconds = 30;
    private readonly string _connectionString;
    private readonly ILogger<PagesToUsersService> _logger;

    public PagesToUsersService(IConfiguration configuration, ILogger<PagesToUsersService> logger)
    {
        _connectionString = configuration.GetConnectionString("con")
            ?? throw new InvalidOperationException("ConnectionStrings:con is missing from configuration.");
        _logger = logger;
    }

    public async Task<List<PagesToUsersCategory>> GetHotelPagesAsync(string hotelId, CancellationToken cancellationToken = default)
    {
        var pages = await LoadHotelPagesAsync(hotelId, cancellationToken);
        // Same as the Web Forms page: distinct categories and their pages in the query's order
        // (ORDER BY category, orderid, menu - so the database decides how orderid sorts, as before).
        return pages
            .GroupBy(p => p.Category)
            .Select(g => new PagesToUsersCategory { Name = g.Key, Pages = g.ToList() })
            .ToList();
    }

    public async Task<List<string>> GetActiveUsersAsync(string hotelId, CancellationToken cancellationToken = default)
    {
        var list = new List<string>();
        await using var cn = await OpenAsync(cancellationToken);
        await using var cmd = Cmd(cn, null, "select username from Hms_accounts where hotel_id=@Hotel and role!='hotel' and activestatus='ACTIVE'");
        cmd.Parameters.Add("@Hotel", SqlDbType.VarChar, 100).Value = hotelId;
        await using var r = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await r.ReadAsync(cancellationToken))
        {
            var u = Str(r["username"]);
            if (u.Length > 0) list.Add(u);
        }
        return list;
    }

    public async Task<List<string>?> GetAssignedPagesAsync(string hotelId, string userName, CancellationToken cancellationToken = default)
    {
        userName = (userName ?? string.Empty).Trim();
        if (userName.Length == 0 || userName.Length > 100) return null;

        await using var cn = await OpenAsync(cancellationToken);
        var empId = await ResolveUserIdAsync(cn, null, hotelId, userName, requireActiveStaff: false, cancellationToken);
        if (empId is null) return null;

        var list = new List<string>();
        await using var cmd = Cmd(cn, null, "select page_name from PagesToUserTB where emp_id=@id and hotel_id=@hotelid");
        cmd.Parameters.Add("@id", SqlDbType.VarChar, 50).Value = empId;
        cmd.Parameters.Add("@hotelid", SqlDbType.VarChar, 100).Value = hotelId;
        await using var r = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await r.ReadAsync(cancellationToken)) list.Add(Str(r["page_name"]));
        return list;
    }

    public async Task<PagesToUsersResult> AllocateAsync(
        BulkCheckinUserContext actor, string userName, IReadOnlyCollection<string> pageNames, CancellationToken cancellationToken = default)
    {
        userName = (userName ?? string.Empty).Trim();
        if (userName.Length == 0 || userName == "0" || userName.Length > 100)
            return new(false, "Select User and try again!");

        var logs = new List<string>();
        try
        {
            await using var cn = await OpenAsync(cancellationToken);
            var empId = await ResolveUserIdAsync(cn, null, actor.HotelId, userName, requireActiveStaff: true, cancellationToken);
            if (empId is null) return new(false, "User Does Not Exist!");

            // Only this hotel's pages, with their details read from the database (in page order).
            var wanted = new HashSet<string>(pageNames.Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => p.Trim()).Take(1000), StringComparer.Ordinal);
            var hotelPages = (await GetHotelPagesAsync(actor.HotelId, cancellationToken)).SelectMany(c => c.Pages)
                .Where(p => wanted.Contains(p.PageName))
                .GroupBy(p => p.PageName, StringComparer.Ordinal).Select(g => g.First())
                .ToList();

            await using var tx = (SqlTransaction)await cn.BeginTransactionAsync(cancellationToken);
            try
            {
                await using (var del = Cmd(cn, tx, "delete from PagesToUserTB where emp_id=@emp_id and hotel_id=@hotelid"))
                {
                    del.Parameters.Add("@emp_id", SqlDbType.VarChar, 50).Value = empId;
                    del.Parameters.Add("@hotelid", SqlDbType.VarChar, 100).Value = actor.HotelId;
                    await del.ExecuteNonQueryAsync(cancellationToken);
                }
                logs.Add("(Delete Allocate Pages To Users)," + actor.UserId + "," + empId);

                foreach (var p in hotelPages)
                {
                    await using var ins = Cmd(cn, tx,
                        "INSERT INTO PagesToUserTB (orderid,category,menu,location, page_name, user_id, hotel_id, icon, systemUser, systemName, ipAddress,emp_id) " +
                        "VALUES (@order,@cat,@Menu,@location, @page_name, @user_id, @hotel_id, @icon, @systemUser, @systemName, @ipAddress,@employee)");
                    ins.Parameters.Add("@order", SqlDbType.NVarChar, 50).Value = p.OrderId;
                    ins.Parameters.Add("@cat", SqlDbType.NVarChar, 200).Value = p.Category;
                    ins.Parameters.Add("@Menu", SqlDbType.NVarChar, 200).Value = p.Menu;
                    ins.Parameters.Add("@location", SqlDbType.NVarChar, 500).Value = p.Location;
                    ins.Parameters.Add("@page_name", SqlDbType.NVarChar, 200).Value = p.PageName;
                    ins.Parameters.Add("@user_id", SqlDbType.VarChar, 100).Value = actor.UserId;
                    ins.Parameters.Add("@hotel_id", SqlDbType.VarChar, 100).Value = actor.HotelId;
                    ins.Parameters.Add("@icon", SqlDbType.NVarChar, 500).Value = p.Icon;
                    ins.Parameters.Add("@systemUser", SqlDbType.NVarChar, 256).Value = actor.IdentityName;
                    ins.Parameters.Add("@systemName", SqlDbType.NVarChar, 256).Value = actor.SystemName;
                    ins.Parameters.Add("@ipAddress", SqlDbType.VarChar, 100).Value = actor.IpAddress;
                    ins.Parameters.Add("@employee", SqlDbType.VarChar, 50).Value = empId;
                    await ins.ExecuteNonQueryAsync(cancellationToken);

                    logs.Add("(Insert Allocate Pages To Hotel)," + p.Menu + "," + p.Location + "," + p.OrderId + "," + p.Category + "," +
                             p.PageName + "," + actor.UserId + "," + empId + "," + p.Icon);
                }

                await tx.CommitAsync(cancellationToken);
            }
            catch
            {
                try { await tx.RollbackAsync(CancellationToken.None); } catch { /* ignore */ }
                throw;
            }

            await InsertLogsAsync(actor, logs);
            return new(true, "Allocate Successfully!");
        }
        catch (Exception ex)
        {
            await LogExceptionAsync(actor, ex);
            return new(false, "Something went wrong. Please try again later.");
        }
    }

    // ------------------------------------------------------------------ helpers
    /// <summary>Same query as bindData().</summary>
    private async Task<List<PagesToUsersPage>> LoadHotelPagesAsync(string hotelId, CancellationToken cancellationToken)
    {
        var list = new List<PagesToUsersPage>();
        await using var cn = await OpenAsync(cancellationToken);
        await using var cmd = Cmd(cn, null, @"
SELECT orderid, category, menu, location, page_name, icon
FROM PagesToHotelsTB
WHERE hotel_id = @hotel_id
ORDER BY category ASC, orderid ASC, menu ASC");
        cmd.Parameters.Add("@hotel_id", SqlDbType.VarChar, 100).Value = hotelId;
        await using var r = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await r.ReadAsync(cancellationToken))
        {
            list.Add(new PagesToUsersPage
            {
                OrderId = Str(r["orderid"]),
                Category = Str(r["category"]),
                Menu = Str(r["menu"]),
                Location = Str(r["location"]),
                PageName = Str(r["page_name"]),
                Icon = Str(r["icon"])
            });
        }
        return list;
    }

    private static async Task<string?> ResolveUserIdAsync(SqlConnection cn, SqlTransaction? tx, string hotelId, string userName, bool requireActiveStaff, CancellationToken cancellationToken)
    {
        var sql = requireActiveStaff
            ? "select top 1 user_id from Hms_accounts where username=@username and hotel_id=@hotelid and role!='hotel' and activestatus='ACTIVE'"
            : "select top 1 user_id from Hms_accounts where username=@username and hotel_id=@hotelid";
        await using var cmd = Cmd(cn, tx, sql);
        cmd.Parameters.Add("@username", SqlDbType.NVarChar, 100).Value = userName;
        cmd.Parameters.Add("@hotelid", SqlDbType.VarChar, 100).Value = hotelId;
        var v = await cmd.ExecuteScalarAsync(cancellationToken);
        return v is null || v is DBNull ? null : Convert.ToString(v, CultureInfo.InvariantCulture);
    }

    private async Task InsertLogsAsync(BulkCheckinUserContext actor, List<string> descriptions)
    {
        try
        {
            await using var cn = await OpenAsync(CancellationToken.None);
            foreach (var description in descriptions)
            {
                await using var cmd = Cmd(cn, null,
                    "INSERT INTO LogTB (hotel_id,description, date, ip, system, username) VALUES (@hotelid,@Description, @Date, @IP, @System, @Username)");
                cmd.Parameters.Add("@hotelid", SqlDbType.VarChar, 100).Value = actor.HotelId;
                cmd.Parameters.Add("@Description", SqlDbType.NVarChar, -1).Value = description;
                cmd.Parameters.Add("@Date", SqlDbType.NVarChar, 50).Value = DateTime.Now.ToString();
                cmd.Parameters.Add("@IP", SqlDbType.VarChar, 50).Value = "ip";
                cmd.Parameters.Add("@System", SqlDbType.NVarChar, 256).Value = actor.IdentityName;
                cmd.Parameters.Add("@Username", SqlDbType.NVarChar, 256).Value = actor.UserName;
                await cmd.ExecuteNonQueryAsync();
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "LogTB insert failed for hotel {HotelId}.", actor.HotelId);
        }
    }

    private async Task LogExceptionAsync(BulkCheckinUserContext actor, Exception exception)
    {
        _logger.LogError(exception, "PagesToUsers action failed for hotel {HotelId}.", actor.HotelId);
        try
        {
            await using var cn = await OpenAsync(CancellationToken.None);
            await using var cmd = Cmd(cn, null,
                "INSERT INTO ErrorLogTB (page_name, description, date, hotel_id, ip, system, username) VALUES (@pagename, @Description, @Date, @hotel, @IP, @System, @Username)");
            cmd.Parameters.Add("@pagename", SqlDbType.NVarChar, 100).Value = "PagesToUser";
            cmd.Parameters.Add("@Description", SqlDbType.NVarChar, -1).Value = exception.Message;
            cmd.Parameters.Add("@Date", SqlDbType.DateTime).Value = DateTime.Now;
            cmd.Parameters.Add("@hotel", SqlDbType.VarChar, 100).Value = actor.HotelId;
            cmd.Parameters.Add("@IP", SqlDbType.VarChar, 50).Value = "ip";
            cmd.Parameters.Add("@System", SqlDbType.NVarChar, 256).Value = actor.SystemName;
            cmd.Parameters.Add("@Username", SqlDbType.NVarChar, 256).Value = actor.UserName;
            await cmd.ExecuteNonQueryAsync();
        }
        catch
        {
            // never throw from the logger
        }
    }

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
