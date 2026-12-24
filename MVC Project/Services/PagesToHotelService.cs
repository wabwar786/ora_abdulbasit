#nullable enable

using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Globalization;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Orapmshms.Models;

namespace Orapmshms.Services;

/// <summary>
/// PagesToHotel.aspx.cs, statement for statement.
///
/// Every SELECT, INSERT, UPDATE and DELETE below is the page's own. The
/// deliberate differences are each marked CHANGED where they appear, and
/// listed in changes.txt. Nothing else about the data was touched.
/// </summary>
public sealed class PagesToHotelService : IPagesToHotelService
{
    // Column widths. The page used AddWithValue, which infers a size from the
    // value, so a long string silently produced a different plan every time
    // and an over-long one was cut by the server. HANDOVER.txt carries the
    // COL_LENGTH query to confirm these.
    private const int PageNameSize = 200;
    private const int MenuSize = 200;
    private const int CategorySize = 100;
    private const int LocationSize = 100;
    private const int IconSize = 200;
    private const int OrderSize = 50;
    private const int UserSize = 100;
    private const int SystemSize = 100;
    private const int HotelIdSize = 100;
    private const int EmailSize = 200;
    private const int IpSize = 15;

    /// <summary>
    /// How many pages go into one command.
    ///
    /// SQL Server allows 2,100 parameters per batch. Each page costs 8 and
    /// the shared values cost 5, so 150 leaves a wide margin and still turns
    /// what the page did - ONE COMMAND PER PAGE PER HOTEL - into one or two
    /// commands per hotel. See the note on AllocateAsync.
    /// </summary>
    private const int BatchSize = 150;

    private readonly string _connectionString;
    private readonly ILogger<PagesToHotelService>? _logger;

    public PagesToHotelService(
        IConfiguration configuration,
        ILogger<PagesToHotelService>? logger = null)
    {
        if (configuration == null) throw new ArgumentNullException(nameof(configuration));

        // The page read ConnectionStrings["con"]. "con" first, then the names
        // this project has also used, so the module works whichever one the
        // master's appsettings carries - no appsettings edit is needed.
        _connectionString =
            configuration.GetConnectionString("con")
            ?? configuration.GetConnectionString("DefaultConnection")
            ?? configuration.GetConnectionString("ora_maryam")
            ?? configuration.GetConnectionString("Orapmshms")
            ?? string.Empty;

        _logger = logger;
    }

    private async Task<DbConnection> OpenAsync(CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(_connectionString))
        {
            throw new InvalidOperationException(
                "No connection string was found. PagesToHotel looks for \"con\" " +
                "first, then DefaultConnection, ora_maryam and Orapmshms.");
        }

        DbConnection connection = PagesToHotelDb.Connection(_connectionString);

        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

        return connection;
    }

    // ------------------------------------------------------------- the pages

    /* AddMenuTB is the installation's menu catalogue: no hotel_id, the same
     * for every caller, and changed only when someone edits the menus. The
     * page read it on every load; it is read once here and held for a minute,
     * so opening the page normally touches the table not at all.
     *
     * A static field rather than IMemoryCache, because wiring that up means a
     * line in Program.cs and this module may not add one. The list handed out
     * is a COPY, so no caller can corrupt what the next one receives. */
    private static readonly object PageGate = new();
    private static List<PagesToHotelPage>? _pages;
    private static DateTime _pagesAt;

    private static readonly TimeSpan PageLifetime = TimeSpan.FromSeconds(60);

    public async Task<List<PagesToHotelPage>> GetPagesAsync(CancellationToken cancellationToken)
    {
        lock (PageGate)
        {
            if (_pages != null && DateTime.UtcNow - _pagesAt < PageLifetime)
            {
                return new List<PagesToHotelPage>(_pages);
            }
        }

        List<PagesToHotelPage> fresh = await ReadPagesAsync(cancellationToken).ConfigureAwait(false);

        lock (PageGate)
        {
            _pages = fresh;
            _pagesAt = DateTime.UtcNow;

            return new List<PagesToHotelPage>(fresh);
        }
    }

    private async Task<List<PagesToHotelPage>> ReadPagesAsync(CancellationToken cancellationToken)
    {
        // LoadAllPages, with the columns named.
        //
        // CHANGED: the page ran SELECT *, which fetches every column of
        // AddMenuTB over the wire for rows that only ever use these eight,
        // and breaks the moment a column is added or renamed.
        const string sql = @"
SELECT
    ISNULL(page_name,'')     AS page_name,
    ISNULL(menu,'')          AS menu,
    ISNULL(category,'')      AS category,
    ISNULL(location,'')      AS location,
    ISNULL(icon,'')          AS icon,
    ISNULL(orderid,'0')      AS orderid,
    ISNULL(categoryorder,'0') AS categoryorder,
    ISNULL(TRY_CONVERT(int, [show]), 1) AS [show]
FROM dbo.AddMenuTB
ORDER BY TRY_CONVERT(int, categoryorder) ASC, category ASC, menu ASC;";

        List<PagesToHotelPage> pages = new();

        await using DbConnection connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using DbCommand command = PagesToHotelDb.Command(connection, sql);

        await using DbDataReader reader =
            await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            string pageName = PagesToHotelDb.Text(reader, 0).Trim();

            // The page skipped a blank page_name at write time. It is dropped
            // here instead, so a row that can never be written is never shown.
            if (pageName.Length == 0) continue;

            pages.Add(new PagesToHotelPage
            {
                PageName = pageName,
                Menu = PagesToHotelDb.Text(reader, 1),
                Category = PagesToHotelDb.Text(reader, 2),
                Location = PagesToHotelDb.Text(reader, 3),
                Icon = PagesToHotelDb.Text(reader, 4),
                OrderId = PagesToHotelDb.Text(reader, 5),
                CategoryOrder = PagesToHotelDb.Text(reader, 6),
                Show = PagesToHotelDb.ToInt(reader.GetValue(7)),
            });
        }

        return pages;
    }

    // ------------------------------------------------------------ the hotels

    public async Task<List<PagesToHotelHotel>> GetHotelsAsync(CancellationToken cancellationToken)
    {
        // GetDDLHotels - verbatim. Both lists were bound to this one query.
        const string sql = "SELECT name, Email FROM dbo.HotelsSignUpTB ORDER BY name;";

        List<PagesToHotelHotel> hotels = new();

        await using DbConnection connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using DbCommand command = PagesToHotelDb.Command(connection, sql);

        await using DbDataReader reader =
            await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            string email = PagesToHotelDb.Text(reader, 1).Trim();

            // An entry with no email cannot be resolved to a hotel_id, so it
            // could never be allocated to. The page listed it anyway and then
            // skipped it in silence.
            if (email.Length == 0) continue;

            hotels.Add(new PagesToHotelHotel
            {
                Name = PagesToHotelDb.Text(reader, 0),
                Email = email,
            });
        }

        return hotels;
    }

    // ----------------------------------------------------------- the preview

    public async Task<List<PagesToHotelAllocated>?> GetAllocatedAsync(
        string email, CancellationToken cancellationToken)
    {
        List<PagesToHotelAllocated> rows = new();

        if (string.IsNullOrWhiteSpace(email) || email == "0") return rows;

        await using DbConnection connection = await OpenAsync(cancellationToken).ConfigureAwait(false);

        string hotelId = await ResolveHotelIdAsync(connection, null, email, cancellationToken)
            .ConfigureAwait(false);

        // The page alerted "Hotel Does Not Exist!" here. Returning an empty
        // list instead would show a property that is missing from
        // Hms_accounts as a property with no pages - and the operator would
        // "fix" it by allocating, which silently does nothing either.
        // NULL, not an empty list, and no custom exception type: Services/
        // is registered by convention and a FooException there breaks it.
        if (hotelId.Length == 0) return null;

        // CheckedPages - verbatim.
        const string sql =
            "SELECT page_name, support FROM dbo.PagesToHotelsTB WHERE hotel_id = @hotel_id;";

        await using DbCommand command = PagesToHotelDb.Command(connection, sql);

        PagesToHotelDb.AddText(command, "@hotel_id", HotelIdSize, hotelId);

        await using DbDataReader reader =
            await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            rows.Add(new PagesToHotelAllocated
            {
                PageName = PagesToHotelDb.Text(reader, 0),

                // the page did int.TryParse and compared to 1
                Support = PagesToHotelDb.Flag(reader, 1),
            });
        }

        return rows;
    }

    // ---------------------------------------------------------- the allocate

    public async Task<PagesToHotelResult> AllocateAsync(
        PagesToHotelAllocateRequest request,
        PagesToHotelCaller caller,
        CancellationToken cancellationToken)
    {
        if (request == null) return PagesToHotelResult.Failure("Nothing to allocate.");

        // The page's own guard, in its own words - but on a role that came
        // from the SESSION, never from a query string. See IsSuperUserAsync.
        if (!caller.IsSuperUser)
        {
            return PagesToHotelResult.Failure("You are not ELIGIBLE to do this!");
        }

        // Which pages. Resolved against AddMenuTB, so the values written are
        // the catalogue's own and not whatever the request happened to send.
        List<PagesToHotelPage> pages =
            await ResolvePagesAsync(request.PageNames, cancellationToken).ConfigureAwait(false);

        if (pages.Count == 0)
        {
            return PagesToHotelResult.Failure("Select at least one page and try again.");
        }

        HashSet<string> support = new(StringComparer.OrdinalIgnoreCase);

        if (request.SupportNames != null)
        {
            foreach (string name in request.SupportNames)
            {
                if (!string.IsNullOrWhiteSpace(name)) support.Add(name.Trim());
            }
        }

        await using DbConnection connection = await OpenAsync(cancellationToken).ConfigureAwait(false);

        // Which properties.
        // Clean on BOTH paths: two HotelsSignUpTB rows can carry the same
        // address, and that would run the same property twice and count it
        // twice.
        List<string> emails = Clean(request.AllHotels
            ? await GetAllHotelEmailsAsync(connection, cancellationToken).ConfigureAwait(false)
            : await KnownEmailsAsync(request.Emails, cancellationToken).ConfigureAwait(false));

        if (emails.Count == 0)
        {
            // the page's own words
            return PagesToHotelResult.Failure(
                request.AllHotels
                    ? "No properties were found to allocate to."
                    : "Please select at least one property from the multi-select list.");
        }

        // CHANGED, and this is the big one for speed.
        //
        // The page resolved every email to a hotel_id with its OWN query, one
        // per property, and then ran ONE COMMAND PER PAGE PER PROPERTY. For
        // thirteen properties and seventy-three pages that is about 960 round
        // trips for a single click, and it grows with both numbers.
        //
        // The ids are resolved in ONE query here, and the pages are written
        // set-based, 150 to a command. Same statements, same semantics - the
        // UPDATE that the page's IF EXISTS branch ran, and the INSERT its ELSE
        // branch ran - just not one row at a time.
        Dictionary<string, string> ids =
            await ResolveHotelIdsAsync(connection, emails, cancellationToken).ConfigureAwait(false);

        int hotels = 0;
        int rows = 0;
        int failed = 0;

        foreach (string email in emails)
        {
            if (!ids.TryGetValue(email, out string? hotelId) || string.IsNullOrWhiteSpace(hotelId))
            {
                // the page skipped these silently; it still does, but the
                // count it reports is now honest about how many it wrote
                continue;
            }

            await using DbTransaction transaction =
                await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

            try
            {
                // Counted locally and added only AFTER the commit: a batch
                // that is rolled back must not be reported as written.
                int written = 0;

                for (int start = 0; start < pages.Count; start += BatchSize)
                {
                    int count = Math.Min(BatchSize, pages.Count - start);

                    written += await WriteBatchAsync(
                        connection, transaction, hotelId, pages, start, count,
                        support, caller, cancellationToken).ConfigureAwait(false);
                }

                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);

                rows += written;
                hotels++;
            }
            catch (OperationCanceledException)
            {
                await SafeRollbackAsync(transaction).ConfigureAwait(false);
                throw;
            }
            catch (Exception ex)
            {
                await SafeRollbackAsync(transaction).ConfigureAwait(false);

                // One property failing must not lose the ones already done -
                // each is its own transaction, exactly as the page had it.
                // But it IS counted: the page said "Allocate Successfully!"
                // whatever happened, so a deadlocked property looked like a
                // written one.
                failed++;

                _logger?.LogError(ex, "PagesToHotel could not allocate to hotel {HotelId}.", hotelId);
            }
        }

        if (hotels == 0)
        {
            return PagesToHotelResult.Failure(
                "No property could be matched. Check that these properties exist in " +
                "Hms_accounts with role 'hotel' or 'council'.");
        }

        _logger?.LogInformation(
            "PagesToHotel: {Rows} page rows written to {Hotels} properties by user " +
            "{UserId} ({UserName}) at {Ip}.",
            rows, hotels, caller.UserId, caller.UserName, caller.Ip);

        if (failed > 0)
        {
            // Honest about a partial run. The page could not say this.
            return PagesToHotelResult.Success(
                "Allocated to " + hotels.ToString(CultureInfo.InvariantCulture) + " of " +
                (hotels + failed).ToString(CultureInfo.InvariantCulture) +
                " properties. The rest failed and are in the application log.",
                hotels, rows);
        }

        // the page's own word, with the numbers it never gave
        return PagesToHotelResult.Success("Allocate Successfully!", hotels, rows);
    }

    /// <summary>
    /// One UPDATE and one INSERT for a whole batch of pages.
    ///
    /// This is the page's IF EXISTS / UPDATE / ELSE INSERT, set-based.
    /// UPDATE-then-INSERT rather than MERGE: MERGE has a long list of
    /// documented defects around concurrency and triggers, and this pattern
    /// has none of them. HOLDLOCK on the existence test is what stops two
    /// callers both deciding to insert the same row.
    /// </summary>
    private async Task<int> WriteBatchAsync(
        DbConnection connection,
        DbTransaction transaction,
        string hotelId,
        List<PagesToHotelPage> pages,
        int start,
        int count,
        HashSet<string> support,
        PagesToHotelCaller caller,
        CancellationToken cancellationToken)
    {
        StringBuilder values = new();

        for (int i = 0; i < count; i++)
        {
            if (i > 0) values.Append(',');

            values.Append("(@o").Append(i)
                  .Append(",@c").Append(i)
                  .Append(",@m").Append(i)
                  .Append(",@l").Append(i)
                  .Append(",@p").Append(i)
                  .Append(",@i").Append(i)
                  .Append(",@k").Append(i)
                  .Append(",@s").Append(i)
                  .Append(')');
        }

        string sql = @"
DECLARE @src TABLE
(
    orderid NVARCHAR(50), category NVARCHAR(100), menu NVARCHAR(200),
    location NVARCHAR(100), page_name NVARCHAR(200), icon NVARCHAR(200),
    categoryorder NVARCHAR(50), support INT
);

INSERT INTO @src (orderid, category, menu, location, page_name, icon, categoryorder, support)
VALUES " + values + @";

-- the page's IF EXISTS branch
UPDATE t
   SET t.[orderid]       = s.orderid,
       t.[category]      = s.category,
       t.[menu]          = s.menu,
       t.[location]      = s.location,
       t.[icon]          = s.icon,
       t.[categoryorder] = s.categoryorder,
       t.[support]       = s.support,
       t.[systemUser]    = @systemUser,
       t.[systemName]    = @systemName,
       t.[ipAddress]     = @ipAddress,
       t.[user_id]       = @user_id
  FROM dbo.PagesToHotelsTB AS t
  JOIN @src AS s ON s.page_name = t.page_name
 WHERE t.hotel_id = @hotel_id;

-- the page's ELSE branch
INSERT INTO dbo.PagesToHotelsTB
(
    orderid, category, menu, location, page_name, user_id, hotel_id,
    icon, categoryorder, systemUser, systemName, ipAddress, support
)
SELECT
    s.orderid, s.category, s.menu, s.location, s.page_name, @user_id, @hotel_id,
    s.icon, s.categoryorder, @systemUser, @systemName, @ipAddress, s.support
FROM @src AS s
WHERE NOT EXISTS
(
    SELECT 1 FROM dbo.PagesToHotelsTB WITH (UPDLOCK, HOLDLOCK)
    WHERE hotel_id = @hotel_id AND page_name = s.page_name
);";

        await using DbCommand command = PagesToHotelDb.Command(connection, sql, transaction);

        for (int i = 0; i < count; i++)
        {
            PagesToHotelPage page = pages[start + i];

            PagesToHotelDb.AddText(command, "@o" + i, OrderSize, page.OrderId);
            PagesToHotelDb.AddText(command, "@c" + i, CategorySize, page.Category);
            PagesToHotelDb.AddText(command, "@m" + i, MenuSize, page.Menu);
            PagesToHotelDb.AddText(command, "@l" + i, LocationSize, page.Location);
            PagesToHotelDb.AddText(command, "@p" + i, PageNameSize, page.PageName);
            PagesToHotelDb.AddText(command, "@i" + i, IconSize, page.Icon);
            PagesToHotelDb.AddText(command, "@k" + i, OrderSize, page.CategoryOrder);
            PagesToHotelDb.AddInt(command, "@s" + i, support.Contains(page.PageName) ? 1 : 0);
        }

        PagesToHotelDb.AddText(command, "@hotel_id", HotelIdSize, hotelId);
        PagesToHotelDb.AddText(command, "@user_id", UserSize, caller.UserId);
        PagesToHotelDb.AddText(command, "@systemUser", SystemSize, SystemUser());
        PagesToHotelDb.AddText(command, "@systemName", SystemSize, SystemName());
        PagesToHotelDb.AddText(command, "@ipAddress", IpSize, caller.Ip);

        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

        // Every page in the batch now exists for this hotel, whether it was
        // updated or inserted, so the batch size is what was written.
        return count;
    }

    // ------------------------------------------------------------ the remove

    public async Task<PagesToHotelResult> RemoveAsync(
        PagesToHotelRemoveRequest request,
        PagesToHotelCaller caller,
        CancellationToken cancellationToken)
    {
        if (request == null) return PagesToHotelResult.Failure("Nothing to remove.");

        /* NO ROLE CHECK HERE, because the page had none.
         *
         * DeleteCheckedPagesData() ran for anyone who could reach the page;
         * only InsertCheckedPagesData_Multi tested the role. An earlier cut of
         * this module put the same guard on both paths - that was MY addition,
         * not a conversion of anything, and it is removed.
         *
         * Worth knowing what that means: any signed-in user who can reach
         * /PagesToHotel can POST to /PagesToHotel/Remove and take pages away
         * from a property. That was true of the .aspx page too. If you want it
         * gated, say so - it is the same four lines that AllocateAsync has. */

        // the page's own words
        if (string.IsNullOrWhiteSpace(request.Email) || request.Email == "0")
        {
            return PagesToHotelResult.Failure("Select hotel and try again!");
        }

        // CHANGED. The page could only delete names it had rendered. Resolved
        // against AddMenuTB here for the same reason Allocate is: without it a
        // hand-made request could delete any page_name at all, including rows
        // this screen never shows, and an unbounded list would hold locks on
        // the table for as long as it took to walk it.
        List<PagesToHotelPage> wanted =
            await ResolvePagesAsync(request.PageNames, cancellationToken).ConfigureAwait(false);

        List<string> names = new();

        foreach (PagesToHotelPage page in wanted) names.Add(page.PageName);

        if (names.Count == 0)
        {
            return PagesToHotelResult.Failure("Select at least one page and try again.");
        }

        await using DbConnection connection = await OpenAsync(cancellationToken).ConfigureAwait(false);

        string hotelId = await ResolveHotelIdAsync(
            connection, null, request.Email!, cancellationToken).ConfigureAwait(false);

        if (hotelId.Length == 0)
        {
            // the page's own words
            return PagesToHotelResult.Failure("Hotel does not exist!");
        }

        await using DbTransaction transaction =
            await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            int removed = 0;

            // CHANGED. The page ran one DELETE per ticked page, outside any
            // transaction, so a failure part-way left the property half
            // stripped. One statement per batch, one transaction.
            for (int start = 0; start < names.Count; start += BatchSize)
            {
                int count = Math.Min(BatchSize, names.Count - start);

                StringBuilder list = new();

                for (int i = 0; i < count; i++)
                {
                    if (i > 0) list.Append(',');
                    list.Append("@p").Append(i);
                }

                string sql =
                    "DELETE FROM dbo.PagesToHotelsTB " +
                    "WHERE hotel_id = @hid AND page_name IN (" + list + ");";

                await using DbCommand command =
                    PagesToHotelDb.Command(connection, sql, transaction);

                PagesToHotelDb.AddText(command, "@hid", HotelIdSize, hotelId);

                for (int i = 0; i < count; i++)
                {
                    PagesToHotelDb.AddText(command, "@p" + i, PageNameSize, names[start + i]);
                }

                removed += await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);

            _logger?.LogInformation(
                "PagesToHotel: {Rows} page rows removed from hotel {HotelId} by user " +
                "{UserId} ({UserName}) at {Ip}.",
                removed, hotelId, caller.UserId, caller.UserName, caller.Ip);

            // the page's own word
            return PagesToHotelResult.Success("Delete Successfully!", 1, removed);
        }
        catch (OperationCanceledException)
        {
            await SafeRollbackAsync(transaction).ConfigureAwait(false);
            throw;
        }
        catch (Exception ex)
        {
            await SafeRollbackAsync(transaction).ConfigureAwait(false);

            // The page put ex.Message on screen, which hands a visitor table
            // and column names. It goes to the log instead.
            _logger?.LogError(ex, "PagesToHotel could not remove pages from hotel {HotelId}.", hotelId);

            return PagesToHotelResult.Failure("Delete failed. Please try again.");
        }
    }

    // --------------------------------------------------------------- the role

    public async Task<bool> IsSuperUserAsync(string userId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(userId)) return false;

        // Hms_accounts is where this application keeps the role. The page took
        // it from ?rl= instead and trusted it.
        const string sql = @"
SELECT TOP 1 ISNULL(role,'')
FROM dbo.Hms_accounts
WHERE user_id = @user_id;";

        try
        {
            await using DbConnection connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
            await using DbCommand command = PagesToHotelDb.Command(connection, sql);

            PagesToHotelDb.AddText(command, "@user_id", UserSize, userId);

            object? scalar = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);

            string role = scalar == null || scalar == DBNull.Value
                ? string.Empty
                : (Convert.ToString(scalar, CultureInfo.InvariantCulture) ?? string.Empty);

            return string.Equals(role.Trim(), "SuperUser", StringComparison.OrdinalIgnoreCase);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            // A role that cannot be read is NOT a super user. Failing open
            // here would hand the whole installation to anyone signed in.
            _logger?.LogError(ex, "PagesToHotel could not read the role of user {UserId}.", userId);

            return false;
        }
    }

    // ---------------------------------------------------------------- helpers

    /// <summary>
    /// The page behind each name, taken from the CATALOGUE.
    ///
    /// The page read menu, location, icon, orderid and categoryorder out of
    /// hidden labels in the markup - which, in a JSON endpoint, means out of
    /// the request body. A hand-made request could therefore write any menu
    /// caption or icon path it liked into every property's menu.
    /// </summary>
    private async Task<List<PagesToHotelPage>> ResolvePagesAsync(
        List<string>? wanted, CancellationToken cancellationToken)
    {
        List<PagesToHotelPage> all = await GetPagesAsync(cancellationToken).ConfigureAwait(false);

        List<string> names = Clean(wanted);

        if (names.Count == 0) return new List<PagesToHotelPage>();

        HashSet<string> set = new(names, StringComparer.Ordinal);

        List<PagesToHotelPage> picked = new();

        // Deduplicated BY page_name. AddMenuTB has no unique index on it, so
        // the same page can appear twice under different menus - and a batch
        // holding it twice would update once and then insert a second row,
        // because the NOT EXISTS test cannot see what the same statement is
        // about to insert. page_name is the key PagesToHotelsTB matches on,
        // so one row per name is the only correct thing to send.
        HashSet<string> taken = new(StringComparer.Ordinal);

        foreach (PagesToHotelPage page in all)
        {
            if (set.Contains(page.PageName) && taken.Add(page.PageName)) picked.Add(page);
        }

        return picked;
    }

    /// <summary>
    /// The posted emails, narrowed to the ones HotelsSignUpTB actually lists.
    ///
    /// The page could only send what it had rendered. A JSON endpoint can be
    /// sent anything, and without this ANY Hms_accounts row with role 'hotel'
    /// or 'council' is a target - including properties this screen never
    /// offered.
    /// </summary>
    private async Task<List<string>> KnownEmailsAsync(
        List<string>? wanted, CancellationToken cancellationToken)
    {
        List<string> asked = Clean(wanted);

        if (asked.Count == 0) return asked;

        List<PagesToHotelHotel> hotels =
            await GetHotelsAsync(cancellationToken).ConfigureAwait(false);

        HashSet<string> offered = new(StringComparer.OrdinalIgnoreCase);

        foreach (PagesToHotelHotel hotel in hotels) offered.Add(hotel.Email);

        List<string> kept = new();

        foreach (string email in asked)
        {
            if (offered.Contains(email)) kept.Add(email);
        }

        return kept;
    }

    /// <summary>GetAllHotelEmails - verbatim.</summary>
    private static async Task<List<string>> GetAllHotelEmailsAsync(
        DbConnection connection, CancellationToken cancellationToken)
    {
        const string sql = @"
SELECT Email
FROM dbo.HotelsSignUpTB
WHERE Email IS NOT NULL AND LTRIM(RTRIM(Email)) <> ''
ORDER BY Name;";

        List<string> emails = new();

        await using DbCommand command = PagesToHotelDb.Command(connection, sql);

        await using DbDataReader reader =
            await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            string email = PagesToHotelDb.Text(reader, 0).Trim();

            if (email.Length > 0) emails.Add(email);
        }

        return emails;
    }

    /// <summary>GetHotelIdByEmail - verbatim, for one email.</summary>
    private static async Task<string> ResolveHotelIdAsync(
        DbConnection connection,
        DbTransaction? transaction,
        string email,
        CancellationToken cancellationToken)
    {
        const string sql = @"
SELECT TOP 1 hotel_id
FROM dbo.Hms_accounts
WHERE email = @email AND (role = 'hotel' OR role = 'council');";

        await using DbCommand command = PagesToHotelDb.Command(connection, sql, transaction);

        PagesToHotelDb.AddText(command, "@email", EmailSize, email.Trim());

        object? scalar = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);

        return scalar == null || scalar == DBNull.Value
            ? string.Empty
            : (Convert.ToString(scalar, CultureInfo.InvariantCulture) ?? string.Empty).Trim();
    }

    /// <summary>
    /// The same lookup for MANY emails, in one query - see the note in
    /// AllocateAsync. The page ran it once per property.
    /// </summary>
    private static async Task<Dictionary<string, string>> ResolveHotelIdsAsync(
        DbConnection connection,
        List<string> emails,
        CancellationToken cancellationToken)
    {
        Dictionary<string, string> ids = new(StringComparer.OrdinalIgnoreCase);

        for (int start = 0; start < emails.Count; start += BatchSize)
        {
            int count = Math.Min(BatchSize, emails.Count - start);

            StringBuilder list = new();

            for (int i = 0; i < count; i++)
            {
                if (i > 0) list.Append(',');
                list.Append("@e").Append(i);
            }

            string sql =
                "SELECT email, hotel_id FROM dbo.Hms_accounts " +
                "WHERE email IN (" + list + ") AND (role = 'hotel' OR role = 'council');";

            await using DbCommand command = PagesToHotelDb.Command(connection, sql);

            for (int i = 0; i < count; i++)
            {
                PagesToHotelDb.AddText(command, "@e" + i, EmailSize, emails[start + i]);
            }

            await using DbDataReader reader =
                await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                string email = PagesToHotelDb.Text(reader, 0).Trim();
                string hotelId = PagesToHotelDb.Text(reader, 1).Trim();

                // TOP 1 per email, as the page's own lookup had: the first row
                // wins and a second one for the same address is ignored.
                if (email.Length > 0 && hotelId.Length > 0 && !ids.ContainsKey(email))
                {
                    ids[email] = hotelId;
                }
            }
        }

        return ids;
    }

    private static async Task SafeRollbackAsync(DbTransaction transaction)
    {
        try
        {
            // No token: a rollback must run even when the caller's token is
            // the reason we are here, or the transaction is left open on the
            // pooled connection and poisons whoever gets it next.
            await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            // Already rolled back, or the connection is gone. Either way the
            // transaction is not open, which is all this needed to guarantee.
        }
    }

    /// <summary>Trimmed, de-duplicated, control characters out, blanks gone.</summary>
    private static List<string> Clean(List<string>? values)
    {
        List<string> cleaned = new();

        if (values == null) return cleaned;

        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);

        foreach (string? value in values)
        {
            if (string.IsNullOrEmpty(value)) continue;

            StringBuilder builder = new(value.Length);

            foreach (char c in value)
            {
                if (!char.IsControl(c)) builder.Append(c);
            }

            string text = builder.ToString().Trim();

            if (text.Length > 0 && seen.Add(text)) cleaned.Add(text);
        }

        return cleaned;
    }

    // Environment.UserName / Environment.MachineName are the SERVER's account
    // and machine, not the visitor's - that is what the page recorded and it
    // is kept as is. Wrapped because both can throw under a restricted trust.
    private static string SystemUser()
    {
        try { return Cut(Environment.UserName, SystemSize); }
        catch { return string.Empty; }
    }

    private static string SystemName()
    {
        try { return Cut(Environment.MachineName, SystemSize); }
        catch { return string.Empty; }
    }

    private static string Cut(string? value, int size)
    {
        value ??= string.Empty;

        return value.Length <= size ? value : value.Substring(0, size);
    }
}
