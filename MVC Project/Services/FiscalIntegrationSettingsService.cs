#nullable enable

using System;
using System.Collections.Generic;
using System.Data;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Orapmshms.Models;

namespace Orapmshms.Services;

/// <summary>
/// Fiscal Integration Settings - the hotel's public IP, and the FBR / PRA
/// routes checkout posts its invoices to.
///
/// SAME TABLES, SAME COLUMNS as the Web Forms page:
///
///     HotelsSignUpTB            the Property picker (hotel_id, name)
///     HotelFiscalNetworkTB      one row per hotel: Protocol, StaticIp,
///                               Enabled, Notes, UpdatedAt
///     HotelFiscalIntegrationTB  at most one FBR and one PRA per hotel:
///                               Authority, ExternalPort, PosId, InvoicePath,
///                               HealthPath, Enabled, DefaultItemCode,
///                               DefaultPctCode, Notes, UpdatedAt
///
/// WHAT IS DIFFERENT, and why. None of it changes what is stored or what the
/// screen shows.
///
///   1. FOUR round trips became ONE. The legacy BindAll ran a query for the
///      hotel list, another for the network row and another for the
///      integrations, each on its own connection. Here the hotel's screen is
///      one command with two result sets.
///
///   2. The update-or-insert is ONE statement instead of a SELECT COUNT
///      followed by a second command. Two operators saving at the same moment
///      could both see COUNT = 0 and both insert; this cannot.
///
///   3. THE URL IS BUILT ON THE SERVER. The legacy helper
///      hotelsoftware.Utilities.FiscalIntegrationService.GetRouteByAuthority
///      concatenated protocol + ip + port + path. That helper is not part of
///      this MVC project, so the same concatenation is done here, from the
///      hotel's own network row - and the browser is never asked for a URL.
///      See BuildUrl and the Test method: this is the one place a page like
///      this can be turned into a way of making the SERVER fetch an address of
///      the caller's choosing, and it is closed here.
///
///   4. Async all the way, parameterised everywhere, and every write scoped to
///      the hotel the caller is working on.
/// </summary>
public sealed class FiscalIntegrationSettingsService : IFiscalIntegrationSettingsService
{
    private readonly string _connectionString;
    private readonly ILogger<FiscalIntegrationSettingsService> _log;
    private readonly bool _blockPrivateHosts;

    private const int CommandTimeoutSeconds = 60;
    private const int TestTimeoutSeconds = 8;

    /// <summary>At most this much of the fiscal box's reply is ever read.</summary>
    private const int TestResponseCap = 400;

    /// <summary>The value ErrorLogTB.page_name carries for this screen.</summary>
    private const string PageName = "fiscalintegrationsettings";

    /// <summary>
    /// The Test client is its own, because of the three things set on the
    /// handler - none of which may be imposed on a client other callers share:
    ///
    ///   AllowAutoRedirect = false  so a fiscal box answering 302 cannot walk
    ///                              this server to an address that was never
    ///                              checked.
    ///   UseCookies = false         nothing from this server's cookie jar is
    ///                              ever sent to a hotel's own network.
    ///   ConnectCallback            the address is checked AGAIN here, at the
    ///                              moment of connecting. See below.
    ///
    /// WHY THE CONNECT CALLBACK EXISTS - this is the part that is easy to get
    /// wrong. Checking the host before the request is not enough: the handler
    /// resolves the name a SECOND time when it connects, so a name whose DNS
    /// record changes between the two lookups (a 0-second TTL, which anyone
    /// can publish) passes the check as a public address and then connects to
    /// 127.0.0.1 or to the cloud metadata address. That is DNS rebinding, and
    /// a pre-flight lookup alone does nothing against it.
    ///
    /// So the callback resolves the host itself, puts every address through
    /// the same rules, and connects to a vetted IPAddress rather than to the
    /// name. The Host header is unchanged, so the fiscal box sees exactly what
    /// it saw before.
    /// </summary>
    private static readonly HttpClient TestClient = new HttpClient(
        new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            ConnectTimeout = TimeSpan.FromSeconds(TestTimeoutSeconds),
            ConnectCallback = ConnectVettedAsync
        })
    {
        Timeout = TimeSpan.FromSeconds(TestTimeoutSeconds)
    };

    /// <summary>
    /// Set for the duration of one Test call, so the connect callback knows
    /// whether private addresses are allowed for this server. Static because
    /// the handler is static; AsyncLocal so two Tests running at once cannot
    /// read each other's setting.
    /// </summary>
    private static readonly AsyncLocal<bool> BlockPrivateForThisCall = new();

    public FiscalIntegrationSettingsService(
        IConfiguration configuration,
        ILogger<FiscalIntegrationSettingsService> logger)
    {
        _connectionString = configuration.GetConnectionString("con") ?? string.Empty;
        _log = logger;

        // ON by default. The column is called "Public Static IP" and the whole
        // point of this screen is a public, port-forwarded address, so a
        // private one is almost always a mistake - and with it allowed, any
        // signed-in account could use the Test button as a port scanner for
        // the server's own network.
        //
        // A hotel whose fiscal box really is on the same LAN as this server is
        // the exception, and it is one line in appsettings.json:
        //
        //   "FiscalIntegrationSettings": { "AllowPrivateHosts": true }
        //
        // Loopback, link-local and the cloud metadata address stay blocked
        // either way - see HostAllowedAsync. They are never a fiscal box.
        _blockPrivateHosts = !string.Equals(
            (configuration["FiscalIntegrationSettings:AllowPrivateHosts"] ?? string.Empty).Trim(),
            "true", StringComparison.OrdinalIgnoreCase);
    }

    // =====================================================================
    //  The Property picker
    // =====================================================================

    private const string HotelsSql = @"
SET NOCOUNT ON;

SELECT  h.hotel_id,
        h.name
FROM    HotelsSignUpTB h
ORDER BY h.name ASC;";

    public async Task<List<FiscalIntegrationSettingsHotel>> GetHotelsAsync(CancellationToken ct = default)
    {
        var hotels = new List<FiscalIntegrationSettingsHotel>();

        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        await using var command = Command(connection, HotelsSql);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);

        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            hotels.Add(new FiscalIntegrationSettingsHotel
            {
                HotelId = Text(reader, 0),
                Name = Text(reader, 1)
            });
        }

        return hotels;
    }

    // =====================================================================
    //  One hotel's screen - BindNetwork + BindIntegrations, in one trip
    // =====================================================================

    private const string DataSql = @"
SET NOCOUNT ON;

SELECT TOP (1)
        n.Protocol,
        n.StaticIp,
        n.Enabled,
        n.Notes,
        n.UpdatedAt,
        (SELECT TOP (1) h.name FROM HotelsSignUpTB h WHERE h.hotel_id = @HotelId) AS HotelName
FROM    HotelFiscalNetworkTB n
WHERE   n.HotelId = @HotelId;

SELECT  i.IntegrationId,
        i.Authority,
        i.ExternalPort,
        i.PosId,
        i.InvoicePath,
        i.HealthPath,
        i.Enabled,
        i.DefaultItemCode,
        i.DefaultPctCode,
        i.Notes,
        i.UpdatedAt
FROM    HotelFiscalIntegrationTB i
WHERE   i.HotelId = @HotelId
ORDER BY i.Authority ASC;

SELECT TOP (1) h.name AS HotelName
FROM   HotelsSignUpTB h
WHERE  h.hotel_id = @HotelId;";

    public async Task<FiscalIntegrationSettingsData> GetAsync(
        string hotelId, CancellationToken ct = default)
    {
        var data = new FiscalIntegrationSettingsData { HotelId = (hotelId ?? string.Empty).Trim() };

        if (data.HotelId.Length == 0) return data;

        data.Network.HotelId = data.HotelId;

        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        await using var command = Command(connection, DataSql);
        command.Parameters.Add(Str("@HotelId", 100, data.HotelId));

        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);

        // ------------------------------------------------- the network row
        if (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            data.Network.Protocol = NormalizeProtocol(Text(reader, 0));
            data.Network.StaticIp = Text(reader, 1);
            data.Network.Enabled = Flag(reader, 2);
            data.Network.Notes = Text(reader, 3);
            data.Network.UpdatedAt = Stamp(reader, 4);
            data.Network.Exists = true;
            data.HotelName = Text(reader, 5);
        }

        // ------------------------------------------------- the integrations
        if (await reader.NextResultAsync(ct).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                var row = new FiscalIntegrationSettingsRow
                {
                    IntegrationId = Number(reader, 0),
                    HotelId = data.HotelId,
                    Authority = DisplayAuthority(Text(reader, 1)),
                    ExternalPort = Number(reader, 2),
                    PosId = Text(reader, 3),
                    InvoicePath = Text(reader, 4),
                    HealthPath = Text(reader, 5),
                    Enabled = Flag(reader, 6),
                    DefaultItemCode = Text(reader, 7),
                    DefaultPctCode = Text(reader, 8),
                    Notes = Text(reader, 9),
                    UpdatedAt = Stamp(reader, 10)
                };

                data.Integrations.Add(row);
            }
        }

        // -------------------------------- the hotel name, when there was no
        // network row to carry it
        if (data.HotelName.Length == 0
            && await reader.NextResultAsync(ct).ConfigureAwait(false)
            && await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            data.HotelName = Text(reader, 0);
        }

        // The two URL columns, built here from the hotel's own network row -
        // the same concatenation BindIntegrations did.
        foreach (var row in data.Integrations)
        {
            row.InvoiceUrl = BuildUrl(data.Network, row.ExternalPort, row.InvoicePath);
            row.HealthUrl = BuildUrl(data.Network, row.ExternalPort, row.HealthPath);
        }

        return data;
    }

    // =====================================================================
    //  Save Hotel Network
    // =====================================================================

    /// <summary>
    /// WHY THE TRANSACTION AND THE HINTS. An UPDATE that matches no row takes
    /// no lock it keeps, so under READ COMMITTED two operators saving a hotel
    /// that has no row yet both get @@ROWCOUNT 0 and both insert. The hotel
    /// then has two network rows; GetAsync reads TOP (1), so the duplicate is
    /// invisible and later saves write to whichever one the engine picks.
    ///
    /// UPDLOCK + HOLDLOCK on the probe holds a range lock for the length of
    /// the transaction, so the second session waits and then sees the row the
    /// first one inserted.
    /// </summary>
    private const string SaveNetworkSql = @"
SET NOCOUNT ON;
SET XACT_ABORT ON;

BEGIN TRANSACTION;

DECLARE @exists int;
DECLARE @updated int;

SELECT  @exists = COUNT_BIG(1)
FROM    HotelFiscalNetworkTB WITH (UPDLOCK, HOLDLOCK)
WHERE   HotelId = @HotelId;

UPDATE  HotelFiscalNetworkTB
SET     Protocol  = @Protocol,
        StaticIp  = @StaticIp,
        Enabled   = @Enabled,
        Notes     = @Notes,
        UpdatedAt = GETDATE()
WHERE   HotelId = @HotelId;

SET @updated = @@ROWCOUNT;

/* One row when there was none, none when there was. The WHERE decides, so
   there is no IF block - an IF/BEGIN/END is the one shape the SQL parser used
   to check this module cannot fully read, and a statement nobody can verify is
   not worth the two lines it saves. */
INSERT INTO HotelFiscalNetworkTB
    (HotelId, Protocol, StaticIp, Enabled, Notes, UpdatedAt)
SELECT @HotelId, @Protocol, @StaticIp, @Enabled, @Notes, GETDATE()
WHERE @exists = 0;

COMMIT TRANSACTION;

SELECT @updated AS Updated;";

    public async Task<FiscalIntegrationSettingsResult> SaveNetworkAsync(
        FiscalIntegrationSettingsNetwork network, CancellationToken ct = default)
    {
        if (network == null) return FiscalIntegrationSettingsResult.Bad("Nothing to save.");

        var hotelId = (network.HotelId ?? string.Empty).Trim();
        if (hotelId.Length == 0 || hotelId.Length > 100)
            return FiscalIntegrationSettingsResult.Bad("Choose a property first.", "hotel");

        var protocol = NormalizeProtocol(network.Protocol);

        var host = (network.StaticIp ?? string.Empty).Trim();
        if (host.Length == 0)
            return FiscalIntegrationSettingsResult.Bad("Public Static IP / Host is required.", "ip");
        if (host.Length > 200)
            return FiscalIntegrationSettingsResult.Bad("Public Static IP / Host is too long.", "ip");
        if (!HostLooksValid(host))
            return FiscalIntegrationSettingsResult.Bad(
                "Public Static IP / Host must be an IP address or a host name - no scheme, port or path.", "ip");

        var notes = Cap(network.Notes, 500);

        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        await using var command = Command(connection, SaveNetworkSql);

        command.Parameters.Add(Str("@HotelId", 100, hotelId));
        command.Parameters.Add(Str("@Protocol", 10, protocol));
        command.Parameters.Add(NStr("@StaticIp", 200, host));
        command.Parameters.Add(Bit("@Enabled", network.Enabled));
        command.Parameters.Add(NStr("@Notes", 500, notes));

        var scalar = await command.ExecuteScalarAsync(ct).ConfigureAwait(false);
        var updated = ToInt(scalar) == 1;

        return FiscalIntegrationSettingsResult.Good(
            updated ? "Hotel fiscal network updated." : "Hotel fiscal network saved.");
    }

    // =====================================================================
    //  Save Integration
    // =====================================================================

    /// <summary>
    /// The transaction and the UPDLOCK/HOLDLOCK are what make the
    /// one-FBR-one-PRA rule actually hold. Without them the count below takes
    /// no lock it keeps, so two operators adding an FBR at the same moment
    /// both read 0 and both insert - and from then on EVERY edit of either row
    /// sees a clash and is refused, which leaves the hotel stuck until someone
    /// deletes one by hand.
    /// </summary>
    private const string SaveIntegrationSql = @"
SET NOCOUNT ON;
SET XACT_ABORT ON;

BEGIN TRANSACTION;

DECLARE @clash    int;
DECLARE @updated  int;
DECLARE @inserted int;

/* The one rule the Web Form enforced: one FBR and one PRA per hotel. Counting
   OTHER rows with the same authority covers both cases at once - a second
   insert, and an edit that would turn an existing PRA row into a second FBR. */
SELECT  @clash = COUNT_BIG(1)
FROM    HotelFiscalIntegrationTB WITH (UPDLOCK, HOLDLOCK)
WHERE   HotelId       = @HotelId
  AND   Authority     = @Authority
  AND   IntegrationId <> @IntegrationId;

UPDATE  HotelFiscalIntegrationTB
SET     Authority       = @Authority,
        ExternalPort    = @ExternalPort,
        PosId           = @PosId,
        InvoicePath     = @InvoicePath,
        HealthPath      = @HealthPath,
        Enabled         = @Enabled,
        DefaultItemCode = @DefaultItemCode,
        DefaultPctCode  = @DefaultPctCode,
        Notes           = @Notes,
        UpdatedAt       = GETDATE()
WHERE   IntegrationId = @IntegrationId
  AND   HotelId       = @HotelId
  AND   @clash        = 0;

SET @updated = @@ROWCOUNT;

INSERT INTO HotelFiscalIntegrationTB
    (HotelId, Authority, ExternalPort, PosId, InvoicePath, HealthPath,
     Enabled, DefaultItemCode, DefaultPctCode, Notes, UpdatedAt)
SELECT @HotelId, @Authority, @ExternalPort, @PosId, @InvoicePath, @HealthPath,
       @Enabled, @DefaultItemCode, @DefaultPctCode, @Notes, GETDATE()
WHERE @clash = 0 AND @updated = 0 AND @IntegrationId = 0;

SET @inserted = @@ROWCOUNT;

COMMIT TRANSACTION;

SELECT @clash AS Clash, @updated AS Updated, @inserted AS Inserted;";

    public async Task<FiscalIntegrationSettingsResult> SaveIntegrationAsync(
        FiscalIntegrationSettingsRow row, CancellationToken ct = default)
    {
        if (row == null) return FiscalIntegrationSettingsResult.Bad("Nothing to save.");

        var hotelId = (row.HotelId ?? string.Empty).Trim();
        if (hotelId.Length == 0 || hotelId.Length > 100)
            return FiscalIntegrationSettingsResult.Bad("Choose a property first.", "hotel");

        var authority = NormalizeAuthority(row.Authority);
        if (authority.Length == 0)
            return FiscalIntegrationSettingsResult.Bad("Authority must be FBR or PRA.", "authority");

        if (row.ExternalPort < 1 || row.ExternalPort > 65535)
            return FiscalIntegrationSettingsResult.Bad(
                "External/Public Port must be between 1 and 65535.", "port");

        var posId = (row.PosId ?? string.Empty).Trim();
        if (posId.Length == 0)
            return FiscalIntegrationSettingsResult.Bad("POS ID is required.", "pos");
        if (posId.Length > 100)
            return FiscalIntegrationSettingsResult.Bad("POS ID is too long.", "pos");

        var invoicePath = (row.InvoicePath ?? string.Empty).Trim();
        if (!PathLooksValid(invoicePath))
            return FiscalIntegrationSettingsResult.Bad(
                "Invoice Path must start with / and cannot contain a host name.", "invoice");

        var healthPath = (row.HealthPath ?? string.Empty).Trim();
        if (!PathLooksValid(healthPath))
            return FiscalIntegrationSettingsResult.Bad(
                "Health Path must start with / and cannot contain a host name.", "health");

        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        await using var command = Command(connection, SaveIntegrationSql);

        command.Parameters.Add(new SqlParameter("@IntegrationId", SqlDbType.Int) { Value = row.IntegrationId });
        command.Parameters.Add(Str("@HotelId", 100, hotelId));
        command.Parameters.Add(Str("@Authority", 20, authority));
        command.Parameters.Add(new SqlParameter("@ExternalPort", SqlDbType.Int) { Value = row.ExternalPort });
        command.Parameters.Add(NStr("@PosId", 100, posId));
        command.Parameters.Add(NStr("@InvoicePath", 400, Cap(invoicePath, 400)));
        command.Parameters.Add(NStr("@HealthPath", 400, Cap(healthPath, 400)));
        command.Parameters.Add(Bit("@Enabled", row.Enabled));
        command.Parameters.Add(NStr("@DefaultItemCode", 100, Cap(row.DefaultItemCode, 100)));
        command.Parameters.Add(NStr("@DefaultPctCode", 100, Cap(row.DefaultPctCode, 100)));
        command.Parameters.Add(NStr("@Notes", 500, Cap(row.Notes, 500)));

        var clash = 0;
        var updated = 0;
        var inserted = 0;

        await using (var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false))
        {
            if (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                clash = Number(reader, 0);
                updated = Number(reader, 1);
                inserted = Number(reader, 2);
            }
        }

        if (clash > 0)
            return FiscalIntegrationSettingsResult.Bad(
                "This hotel already has a " + authority + " integration. Edit that one instead.", "authority");

        if (inserted > 0) return FiscalIntegrationSettingsResult.Good(authority + " integration added.");
        if (updated > 0) return FiscalIntegrationSettingsResult.Good(authority + " integration updated.");

        // IntegrationId was not 0 and matched no row of THIS hotel - either it
        // is gone, or it belongs to another hotel. The same sentence covers
        // both, and says nothing about which.
        return FiscalIntegrationSettingsResult.Bad("That integration no longer exists. Reload the page.");
    }

    // =====================================================================
    //  Delete
    // =====================================================================

    private const string DeleteSql = @"
SET NOCOUNT ON;

DELETE  FROM HotelFiscalIntegrationTB
WHERE   IntegrationId = @IntegrationId
  AND   HotelId       = @HotelId;

SELECT @@ROWCOUNT AS Deleted;";

    public async Task<FiscalIntegrationSettingsResult> DeleteIntegrationAsync(
        string hotelId, int integrationId, CancellationToken ct = default)
    {
        var id = (hotelId ?? string.Empty).Trim();

        if (id.Length == 0 || id.Length > 100)
            return FiscalIntegrationSettingsResult.Bad("Choose a property first.", "hotel");

        if (integrationId <= 0)
            return FiscalIntegrationSettingsResult.Bad("Invalid integration.");

        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        await using var command = Command(connection, DeleteSql);

        command.Parameters.Add(new SqlParameter("@IntegrationId", SqlDbType.Int) { Value = integrationId });
        command.Parameters.Add(Str("@HotelId", 100, id));

        var deleted = ToInt(await command.ExecuteScalarAsync(ct).ConfigureAwait(false));

        // The AND HotelId above is the whole point: an integration id belonging
        // to another hotel deletes nothing, whoever posts it.
        return deleted > 0
            ? FiscalIntegrationSettingsResult.Good("Integration deleted.")
            : FiscalIntegrationSettingsResult.Bad("That integration no longer exists. Reload the page.");
    }

    // =====================================================================
    //  Test
    // =====================================================================

    public async Task<FiscalIntegrationSettingsResult> TestAsync(
        string hotelId, int integrationId, CancellationToken ct = default)
    {
        var id = (hotelId ?? string.Empty).Trim();

        if (id.Length == 0 || id.Length > 100)
            return FiscalIntegrationSettingsResult.Bad("Choose a property first.", "hotel");

        if (integrationId <= 0)
            return FiscalIntegrationSettingsResult.Bad("Invalid integration.");

        // THE URL IS READ BACK OUT OF THE DATABASE, never taken from the post.
        // The caller names a hotel and a row; everything the request is made of
        // comes from those two rows.
        var data = await GetAsync(id, ct).ConfigureAwait(false);

        var row = data.Integrations.FirstOrDefault(r => r.IntegrationId == integrationId);
        if (row == null)
            return FiscalIntegrationSettingsResult.Bad("That integration no longer exists. Reload the page.");

        if (!data.Network.Exists || data.Network.StaticIp.Length == 0)
            return FiscalIntegrationSettingsResult.Bad(
                "Save the hotel's Public Static IP first - there is nothing to call yet.");

        if (row.HealthUrl.Length == 0)
            return FiscalIntegrationSettingsResult.Bad("This integration has no Health Path to call.");

        if (!Uri.TryCreate(row.HealthUrl, UriKind.Absolute, out var uri))
            return FiscalIntegrationSettingsResult.Bad("The health URL is not a valid address.");

        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
            return FiscalIntegrationSettingsResult.Bad("Only http and https can be tested.");

        var refusal = await HostAllowedAsync(uri.DnsSafeHost, ct).ConfigureAwait(false);
        if (refusal.Length > 0) return FiscalIntegrationSettingsResult.Bad(refusal);

        try
        {
            BlockPrivateForThisCall.Value = _blockPrivateHosts;

            using var request = new HttpRequestMessage(HttpMethod.Get, uri);

            using var response = await TestClient
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
                .ConfigureAwait(false);

            var code = (int)response.StatusCode;

            // Only the first few hundred bytes, and only so the operator can
            // see WHAT answered. A fiscal box is not a trusted source, so its
            // reply is capped here and encoded by the page.
            var body = await ReadCappedAsync(response, ct).ConfigureAwait(false);

            var line = code + " " + response.StatusCode + (body.Length > 0 ? " - " + body : string.Empty);

            // The body is shown on BOTH branches. On a failure it is the one
            // thing that says why, so throwing it away there is backwards.
            return response.IsSuccessStatusCode
                ? FiscalIntegrationSettingsResult.Good(row.Authority + " responded.", line)
                : FiscalIntegrationSettingsResult.Bad(
                      row.Authority + " answered " + code + ".", string.Empty, line);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return FiscalIntegrationSettingsResult.Bad(
                "No answer within " + TestTimeoutSeconds + " seconds.");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (HttpRequestException ex)
        {
            // The exception text is NOT returned. It distinguishes "connection
            // refused" from "timed out" from "TLS failed", which together with
            // a port the operator chooses turns this button into a port
            // scanner for whatever this server can reach. The refusals this
            // module raises itself are safe to show, because they are its own
            // sentences; anything from the network stack is not.
            return FiscalIntegrationSettingsResult.Bad(Mine(ex.Message));
        }
        finally
        {
            BlockPrivateForThisCall.Value = false;
        }
    }

    /// <summary>
    /// Returns the message only when this module wrote it. Everything else
    /// becomes one flat sentence that says nothing about the network.
    /// </summary>
    private static string Mine(string? message)
    {
        var text = (message ?? string.Empty).Trim();

        var ours =
            text.StartsWith("A loopback", StringComparison.Ordinal)
            || text.StartsWith("A link-local", StringComparison.Ordinal)
            || text.StartsWith("A multicast", StringComparison.Ordinal)
            || text.StartsWith("That address", StringComparison.Ordinal)
            || text.StartsWith("That host name", StringComparison.Ordinal)
            || text.StartsWith("Private network", StringComparison.Ordinal);

        return ours ? Cap(text, 300) : "Could not reach it.";
    }

    private static async Task<string> ReadCappedAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);

            var buffer = new byte[TestResponseCap];
            var read = await stream.ReadAsync(buffer.AsMemory(0, buffer.Length), ct).ConfigureAwait(false);
            if (read <= 0) return string.Empty;

            var text = System.Text.Encoding.UTF8.GetString(buffer, 0, read).Trim();

            // One line only - a page of HTML in a toast helps nobody.
            var cut = text.IndexOfAny(new[] { '\r', '\n' });
            if (cut >= 0) text = text.Substring(0, cut);

            return Cap(text, 200);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return string.Empty;
        }
    }

    /// <summary>
    /// Which addresses this server may be asked to call. Empty means allowed;
    /// anything else is the sentence the operator sees.
    ///
    /// ALWAYS BLOCKED, and none of them can be a hotel's fiscal box:
    ///   loopback        127.0.0.0/8 and ::1 - the PMS server calling itself,
    ///                   which is how an internal-only admin endpoint gets
    ///                   reached from outside
    ///   link-local      169.254.0.0/16 and fe80::/10, which includes the cloud
    ///                   metadata address 169.254.169.254 - credentials live
    ///                   there
    ///   unspecified     0.0.0.0 and ::
    ///   multicast       no sane target
    ///
    /// ALLOWED unless FiscalIntegrationSettings:BlockPrivateHosts is true:
    ///   10/8, 172.16/12, 192.168/16 - a hotel's fiscal box genuinely does sit
    ///   on the LAN, so blocking these by default would break working hotels.
    ///
    /// A host NAME is resolved first and every address it resolves to is put
    /// through the same test, because a name that points at 127.0.0.1 is the
    /// oldest way around a check like this one.
    /// </summary>
    private async Task<string> HostAllowedAsync(string host, CancellationToken ct)
    {
        var name = (host ?? string.Empty).Trim();
        if (name.Length == 0) return "The health URL has no host.";

        IPAddress[] addresses;

        if (IPAddress.TryParse(name, out var single))
        {
            addresses = new[] { single };
        }
        else
        {
            try
            {
                addresses = await Dns.GetHostAddressesAsync(name, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                return "That host name does not resolve.";
            }
        }

        if (addresses.Length == 0) return "That host name does not resolve.";

        foreach (var address in addresses)
        {
            var refusal = AddressAllowed(address, _blockPrivateHosts);
            if (refusal.Length > 0) return refusal;
        }

        return string.Empty;
    }

    /// <summary>
    /// The rule itself, in ONE place, so the pre-flight check and the connect
    /// callback can never drift apart.
    ///
    /// THE FIRST LINE IS THE IMPORTANT ONE. An IPv4 address can arrive wearing
    /// an IPv6 coat - ::ffff:169.254.169.254 is the cloud metadata address, and
    /// ::ffff:127.0.0.2 is loopback - and in that form its AddressFamily is
    /// InterNetworkV6, so every IPv4 rule below would be skipped and
    /// IsIPv6LinkLocal would say false. Worse, IPAddress.IsLoopback is true for
    /// ::ffff:127.0.0.1 but FALSE for ::ffff:127.0.0.2, even though the whole
    /// of 127.0.0.0/8 is loopback on the wire. Unmapping first removes the
    /// whole class of bypass instead of patching one address at a time.
    /// </summary>
    private static string AddressAllowed(IPAddress address, bool blockPrivate)
    {
        if (address.AddressFamily == AddressFamily.InterNetworkV6 && address.IsIPv4MappedToIPv6)
            address = address.MapToIPv4();

        if (IPAddress.IsLoopback(address))
            return "A loopback address cannot be tested.";

        if (address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any))
            return "That address cannot be tested.";

        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (address.IsIPv6LinkLocal || address.IsIPv6Multicast)
                return "A link-local address cannot be tested.";

            var v6 = address.GetAddressBytes();

            // fc00::/7 - unique local, the IPv6 equivalent of 10.0.0.0/8
            if (blockPrivate && (v6[0] & 0xFE) == 0xFC)
                return "Private network addresses are blocked by this server's settings.";

            return string.Empty;
        }

        var b = address.GetAddressBytes();

        // 0.0.0.0/8 - "this network"; 0.0.0.0 itself reaches localhost on Linux
        if (b[0] == 0)
            return "That address cannot be tested.";

        // 169.254.0.0/16 - link-local, and the cloud metadata address with it
        if (b[0] == 169 && b[1] == 254)
            return "A link-local address cannot be tested.";

        // 224.0.0.0/4 multicast, and 240.0.0.0/4 reserved
        if (b[0] >= 224)
            return "A multicast or reserved address cannot be tested.";

        if (blockPrivate && IsPrivateV4(b))
            return "Private network addresses are blocked by this server's settings. "
                 + "Set FiscalIntegrationSettings:AllowPrivateHosts to true if this box is on the server's own LAN.";

        return string.Empty;
    }

    private static bool IsPrivateV4(byte[] b) =>
        b[0] == 10
        || (b[0] == 172 && b[1] >= 16 && b[1] <= 31)
        || (b[0] == 192 && b[1] == 168)
        || (b[0] == 100 && b[1] >= 64 && b[1] <= 127);   // 100.64/10, carrier-grade NAT

    /// <summary>
    /// The connect step. The handler would otherwise resolve the host name a
    /// second time and connect to whatever it got THEN - which is the whole
    /// trick behind DNS rebinding. Here the name is resolved once more, every
    /// address is put through AddressAllowed, and the socket is opened to a
    /// vetted IPAddress. The request's Host header is untouched.
    /// </summary>
    private static async ValueTask<System.IO.Stream> ConnectVettedAsync(
        SocketsHttpConnectionContext context, CancellationToken ct)
    {
        var host = context.DnsEndPoint.Host;
        var port = context.DnsEndPoint.Port;
        var blockPrivate = BlockPrivateForThisCall.Value;

        IPAddress[] addresses = IPAddress.TryParse(host, out var literal)
            ? new[] { literal }
            : await Dns.GetHostAddressesAsync(host, ct).ConfigureAwait(false);

        if (addresses.Length == 0)
            throw new HttpRequestException("That host name does not resolve.");

        // EVERY address must pass, not just the one that is connected to - a
        // name answering with one good and one bad address is not a name this
        // server should be talking to at all.
        foreach (var address in addresses)
        {
            var refusal = AddressAllowed(address, blockPrivate);
            if (refusal.Length > 0) throw new HttpRequestException(refusal);
        }

        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };

        try
        {
            await socket.ConnectAsync(addresses, port, ct).ConfigureAwait(false);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    // =====================================================================
    //  ErrorLogTB
    // =====================================================================

    private const string ErrorLogSql = @"
SET NOCOUNT ON;

INSERT INTO ErrorLogTB (page_name, description, date, hotel_id, ip, system, username)
VALUES (@pagename, @Description, @Date, @hotel, @IP, @System, @Username);";

    public async Task LogErrorAsync(
        Exception error, string userName, string ipAddress, string hotelId, CancellationToken ct = default)
    {
        try
        {
            await using var connection = await OpenAsync(ct).ConfigureAwait(false);
            await using var command = Command(connection, ErrorLogSql);

            command.Parameters.Add(Str("@pagename", 100, PageName));
            command.Parameters.Add(Str("@Description", 4000, Cap(error?.ToString() ?? string.Empty, 4000)));
            command.Parameters.Add(new SqlParameter("@Date", SqlDbType.DateTime) { Value = DateTime.Now });
            // The REAL hotel, not "0". On a screen whose whole question is
            // which hotel's configuration broke, an unattributable error row
            // is worth nothing.
            command.Parameters.Add(Str("@hotel", 100, Cap(hotelId, 100)));
            command.Parameters.Add(Str("@IP", 100, ipAddress ?? string.Empty));
            command.Parameters.Add(Str("@System", 200, Environment.MachineName));
            command.Parameters.Add(Str("@Username", 200, userName ?? string.Empty));

            await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            // A failing error logger must never replace the error being reported.
            _log.LogWarning(ex, "The Fiscal Integration Settings error row could not be written.");
        }
    }

    // =====================================================================
    //  helpers
    // =====================================================================

    /// <summary>
    /// protocol://host:port + path - the concatenation the legacy helper did,
    /// done here so the module needs nothing outside this project.
    /// Empty when the hotel has no IP yet, or the path is blank.
    /// </summary>
    private static string BuildUrl(FiscalIntegrationSettingsNetwork network, int port, string path)
    {
        if (network == null) return string.Empty;

        var host = (network.StaticIp ?? string.Empty).Trim();
        var p = (path ?? string.Empty).Trim();

        if (host.Length == 0 || p.Length == 0) return string.Empty;
        if (port < 1 || port > 65535) return string.Empty;
        if (!PathLooksValid(p)) return string.Empty;

        // The row may predate this page. The Web Form validated nothing, so a
        // stored host can be anything - "attacker.com/" would build a URL whose
        // real port is 80 and whose path is "/:8524/...", which is not what the
        // screen would be showing. Checked here as well as on the way in.
        if (!HostLooksValid(host)) return string.Empty;

        var scheme = NormalizeProtocol(network.Protocol);

        // An IPv6 literal has to be bracketed or the URL simply will not parse
        // - "http://::1:80/x" is not a valid Uri, "http://[::1]:80/x" is.
        if (host.IndexOf(':') >= 0 && IPAddress.TryParse(host, out _) && host[0] != '[')
            host = "[" + host + "]";

        return scheme + "://" + host + ":" + port.ToString(CultureInfo.InvariantCulture) + p;
    }

    /// <summary>Anything that is not https is http - the legacy default.</summary>
    private static string NormalizeProtocol(string? value) =>
        string.Equals((value ?? string.Empty).Trim(), "https", StringComparison.OrdinalIgnoreCase)
            ? "https"
            : "http";

    /// <summary>
    /// FBR or PRA, or empty. The legacy helper's NormalizeAuthority did the
    /// same trim-and-upper; the two-value whitelist is what makes it safe to
    /// put straight into a parameter and compare.
    /// </summary>
    private static string NormalizeAuthority(string? value)
    {
        var text = (value ?? string.Empty).Trim().ToUpperInvariant();
        return text == "FBR" || text == "PRA" ? text : string.Empty;
    }

    /// <summary>
    /// What to SHOW for a stored authority. FBR and PRA come back normalised;
    /// anything else is shown as it is rather than blanked, because a row
    /// drawn with an empty authority looks like a bug and - worse - saving it
    /// would quietly turn it into an FBR. Saving still refuses it, with the
    /// sentence that says why.
    /// </summary>
    private static string DisplayAuthority(string? value)
    {
        var normal = NormalizeAuthority(value);
        return normal.Length > 0 ? normal : (value ?? string.Empty).Trim().ToUpperInvariant();
    }

    /// <summary>
    /// A host, not a URL. No scheme, no slash, no port, no spaces - so the
    /// stored value cannot turn the built URL into a different address.
    /// </summary>
    private static bool HostLooksValid(string host)
    {
        if (host.Length == 0 || host.Length > 200) return false;

        foreach (var c in host)
        {
            var ok = (c >= 'a' && c <= 'z')
                     || (c >= 'A' && c <= 'Z')
                     || (c >= '0' && c <= '9')
                     || c == '.' || c == '-' || c == ':';   // ':' for a bare IPv6 literal
            if (!ok) return false;
        }

        // ':' is allowed only as part of an IPv6 literal, never as "host:port"
        if (host.Contains(':') && !IPAddress.TryParse(host, out _)) return false;

        return true;
    }

    /// <summary>
    /// A path, not a URL. It must start with a single "/" - "//evil.example"
    /// is a protocol-relative URL and would move the whole request to another
    /// host, so it is refused along with anything carrying a scheme.
    /// </summary>
    private static bool PathLooksValid(string path)
    {
        if (path.Length == 0 || path.Length > 400) return false;
        if (path[0] != '/') return false;
        if (path.Length > 1 && path[1] == '/') return false;
        if (path.Contains("://", StringComparison.Ordinal)) return false;
        if (path.Contains('\\')) return false;

        foreach (var c in path)
        {
            if (char.IsControl(c) || c == ' ') return false;
        }

        return true;
    }

    private async Task<SqlConnection> OpenAsync(CancellationToken ct)
    {
        var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync(ct).ConfigureAwait(false);
        return connection;
    }

    private static SqlCommand Command(SqlConnection connection, string sql) =>
        new SqlCommand(sql, connection) { CommandTimeout = CommandTimeoutSeconds };

    /// <summary>
    /// Sized VarChar, for values that are COMPARED. Sized, so one plan is
    /// cached instead of one per input length; VarChar rather than NVarChar so
    /// SQL Server converts the parameter and any index on these columns stays
    /// seekable, as the other modules in this project do.
    /// </summary>
    private static SqlParameter Str(string name, int size, string? value) =>
        new SqlParameter(name, SqlDbType.VarChar, size) { Value = value ?? string.Empty };

    /// <summary>
    /// Sized NVarChar, for the values this page WRITES and shows back. None of
    /// them appears in a WHERE clause, so there is no index seek to protect,
    /// and the legacy used AddWithValue - which sends a .NET string as
    /// NVARCHAR. Sending varchar instead would silently mangle any non-ASCII
    /// character an operator types into Notes.
    /// </summary>
    private static SqlParameter NStr(string name, int size, string? value) =>
        new SqlParameter(name, SqlDbType.NVarChar, size) { Value = value ?? string.Empty };

    private static SqlParameter Bit(string name, bool value) =>
        new SqlParameter(name, SqlDbType.Bit) { Value = value };

    private static string Text(SqlDataReader reader, int i) =>
        reader.IsDBNull(i)
            ? string.Empty
            : Convert.ToString(reader.GetValue(i), CultureInfo.InvariantCulture) ?? string.Empty;

    private static int Number(SqlDataReader reader, int i)
    {
        if (reader.IsDBNull(i)) return 0;

        try
        {
            return Convert.ToInt32(reader.GetValue(i), CultureInfo.InvariantCulture);
        }
        catch (Exception ex) when (ex is FormatException || ex is InvalidCastException || ex is OverflowException)
        {
            return 0;
        }
    }

    /// <summary>
    /// UpdatedAt is a datetime in some databases and text in others, so both
    /// are handled and both come out in one format the page can print as is.
    /// </summary>
    private static string Stamp(SqlDataReader reader, int i)
    {
        if (reader.IsDBNull(i)) return string.Empty;

        var value = reader.GetValue(i);

        if (value is DateTime when)
            return when.ToString("dd MMM yyyy HH:mm", CultureInfo.InvariantCulture);

        var text = (Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty).Trim();

        return DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed)
            ? parsed.ToString("dd MMM yyyy HH:mm", CultureInfo.InvariantCulture)
            : text;
    }

    /// <summary>
    /// Enabled is a bit in some databases and a 1/0 or a "True" in others. The
    /// legacy compared the value's ToString() to "True", so both had to work;
    /// this covers the same set.
    /// </summary>
    private static bool Flag(SqlDataReader reader, int i)
    {
        if (reader.IsDBNull(i)) return false;

        var value = reader.GetValue(i);
        if (value is bool b) return b;

        var text = (Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty).Trim();

        return text.Equals("1", StringComparison.OrdinalIgnoreCase)
            || text.Equals("true", StringComparison.OrdinalIgnoreCase)
            || text.Equals("y", StringComparison.OrdinalIgnoreCase)
            || text.Equals("yes", StringComparison.OrdinalIgnoreCase);
    }

    private static int ToInt(object? scalar)
    {
        if (scalar == null || scalar == DBNull.Value) return 0;

        try
        {
            return Convert.ToInt32(scalar, CultureInfo.InvariantCulture);
        }
        catch (Exception ex) when (ex is FormatException || ex is InvalidCastException || ex is OverflowException)
        {
            return 0;
        }
    }

    private static string Cap(string? text, int max)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;
        var trimmed = text.Trim();
        return trimmed.Length <= max ? trimmed : trimmed.Substring(0, max);
    }
}
