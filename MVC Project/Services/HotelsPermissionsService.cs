#nullable enable

using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Orapmshms.Models;

namespace Orapmshms.Services;

/// <summary>
/// Read-only. Two queries, both parameter-free, both with their columns named
/// and a command timeout (set by PagesToHotelDb.Command).
/// </summary>
public sealed class HotelsPermissionsService : IHotelsPermissionsService
{
    private readonly string _connectionString;
    private readonly ILogger<HotelsPermissionsService>? _logger;

    public HotelsPermissionsService(
        IConfiguration configuration,
        ILogger<HotelsPermissionsService>? logger = null)
    {
        if (configuration == null) throw new ArgumentNullException(nameof(configuration));

        // the same names, in the same order, as PagesToHotelService
        _connectionString =
            configuration.GetConnectionString("con")
            ?? configuration.GetConnectionString("DefaultConnection")
            ?? configuration.GetConnectionString("ora_maryam")
            ?? configuration.GetConnectionString("Orapmshms")
            ?? string.Empty;

        _logger = logger;
    }

    /* Actions belong to a menu (PageActionsTB.menuid = AddMenuTB.menu_id);
       the page list on the screen is keyed by AddMenuTB.page_name. Only the
       active actions - the same filter Hotel Permissions uses. */
    private const string ActionsSql = @"
SELECT am.menu_id                     AS menu_id,
       ISNULL(am.page_name, '')       AS page_name,
       pa.action_id                   AS action_id,
       ISNULL(pa.action_name, '')     AS action_name,
       ISNULL(pa.action_text, '')     AS action_text
FROM dbo.PageActionsTB pa
INNER JOIN dbo.AddMenuTB am
        ON am.menu_id = pa.menuid
WHERE ISNULL(pa.is_active, 0) = 1
  AND ISNULL(am.page_name, '') <> ''
ORDER BY ISNULL(am.page_name, ''), ISNULL(pa.action_name, '');";

    /* The hotel accounts, by e-mail. Same filter as Hotel Permissions' own
       hotel list (role = 'hotel', hotel_id set). One row per e-mail: the
       lowest user_id wins if an e-mail was ever used twice. */
    private const string KeysSql = @"
SELECT email, hotel_id, user_id
FROM (
    SELECT LTRIM(RTRIM(ISNULL(email, '')))        AS email,
           CONVERT(varchar(50), hotel_id)        AS hotel_id,
           CONVERT(varchar(50), user_id)         AS user_id,
           ROW_NUMBER() OVER (PARTITION BY LTRIM(RTRIM(ISNULL(email, '')))
                              ORDER BY CONVERT(varchar(50), user_id)) AS rn
    FROM dbo.Hms_accounts
    WHERE role = 'hotel'
      AND ISNULL(CONVERT(varchar(50), hotel_id), '') <> ''
      AND LTRIM(RTRIM(ISNULL(email, ''))) <> ''
) k
WHERE k.rn = 1
ORDER BY k.email;";

    public async Task<List<HotelsPermissionsAction>> GetPageActionsAsync(CancellationToken cancellationToken)
    {
        var rows = new List<HotelsPermissionsAction>();

        await using DbConnection connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using DbCommand command = PagesToHotelDb.Command(connection, ActionsSql);
        await using DbDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            rows.Add(new HotelsPermissionsAction
            {
                MenuId = PagesToHotelDb.ToInt(reader.GetValue(0)),
                PageName = PagesToHotelDb.Text(reader, 1).Trim(),
                ActionId = PagesToHotelDb.ToInt(reader.GetValue(2)),
                ActionName = PagesToHotelDb.Text(reader, 3).Trim(),
                ActionText = PagesToHotelDb.Text(reader, 4).Trim()
            });
        }

        return rows;
    }

    public async Task<List<HotelsPermissionsHotelKey>> GetHotelKeysAsync(CancellationToken cancellationToken)
    {
        var rows = new List<HotelsPermissionsHotelKey>();

        await using DbConnection connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using DbCommand command = PagesToHotelDb.Command(connection, KeysSql);
        await using DbDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            rows.Add(new HotelsPermissionsHotelKey
            {
                Email = PagesToHotelDb.Text(reader, 0).Trim(),
                HotelId = PagesToHotelDb.Text(reader, 1).Trim(),
                UserId = PagesToHotelDb.Text(reader, 2).Trim()
            });
        }

        return rows;
    }

    private async Task<DbConnection> OpenAsync(CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(_connectionString))
        {
            throw new InvalidOperationException(
                "No connection string was found. Hotels Permissions looks for \"con\" " +
                "first, then DefaultConnection, ora_maryam and Orapmshms.");
        }

        DbConnection connection = PagesToHotelDb.Connection(_connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        return connection;
    }
}
